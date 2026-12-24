using TuckPane.Models;
using TuckPane.Services;
using TuckPane.Core;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media.Imaging;

namespace TuckPane;

public sealed partial class AppHost : IDisposable
{
    private sealed record OrganizerReleasePlacement(
        OrganizerDefinition Organizer,
        NativeMethods.RECT Bounds,
        double? RuntimeScale);

    private readonly StateStore _stateStore = new();
    private readonly FolderOrganizerCreation _shellOrganizerCreation = new();
    internal FolderContextMenuService FolderContextMenu { get; } = FolderContextMenuService.CreateForCurrentProcess();
    internal FolderContextMenuService DesktopContextMenu { get; } = FolderContextMenuService.CreateForCurrentProcess(desktop: true);
    private readonly DesktopGridService _desktopGrid = new();
    private readonly Dictionary<Guid, MainWindow> _windows = [];
    private readonly Dictionary<Guid, NoteWindow> _noteWindows = [];
    private readonly Dictionary<string, NoteWindow> _externalNoteWindows = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, TodoWindow> _externalTodoWindows = new(StringComparer.OrdinalIgnoreCase);
    // ponytail: portable document opens are rare; use per-path tasks only if parallel opens become measurable.
    private readonly SemaphoreSlim _externalNoteOpenGate = new(1, 1);
    private readonly HashSet<Guid> _trayHiddenNotes = [];
    private readonly HashSet<string> _trayHiddenExternalNotes = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _trayHiddenExternalTodos = new(StringComparer.OrdinalIgnoreCase);
    private readonly NoteStore _noteStore = new();
    private readonly DispatcherQueue _dispatcher = DispatcherQueue.GetForCurrentThread();
    private DispatcherQueueTimer? _displayChangeDebounceTimer;
    private TrayIconService? _tray;
    private MainWindow? _expandedWindow;
    private MainWindow? _organizerDragHoverSource;
    private MainWindow? _organizerDragHoverTarget;
    private Task? _organizerDragHoverTask;
    private IDisposable? _organizerDragHoverHold;
    private NativeMethods.RECT _organizerDragHoverBounds;
    private bool _transparencyNoticeShown;
    private bool _gridFallbackNoticeShown;
    private bool _disposed;
    private readonly ExitPreparation _exitPreparation = new();
    private BitmapImage? _noteIcon;
    private BitmapImage? _todoIcon;
    private BitmapImage? _organizerIcon;

    public AppStateV2 State { get; private set; } = new();
    public TransferQueue TransferQueue { get; } = new();
    internal ShellLaunchService ShellLauncher { get; } = new();
    internal IconCacheService IconCache { get; } = new();
    internal BitmapImage NoteIcon => _noteIcon ??= new(new Uri("ms-appx:///Assets/Note.png")) { DecodePixelWidth = 128 };
    internal BitmapImage TodoIcon => _todoIcon ??= new(new Uri("ms-appx:///Assets/Todo.png")) { DecodePixelWidth = 128 };
    internal BitmapImage OrganizerIcon => _organizerIcon ??= new(new Uri("ms-appx:///Assets/TuckPane.png")) { DecodePixelWidth = 128 };
    public ConsoleWindow? Console { get; private set; }
    internal AppUpdateService Updates { get; private set; } = null!;
    internal bool IsPreparingUpdate { get; private set; }
    internal bool IsExitInProgress => _exitPreparation.IsActive;
    public IReadOnlyCollection<MainWindow> Windows => _windows.Values;
    internal event Action<ThemeTarget?>? ThemeChanged;

    public async Task SetOrganizerTextColorAsync(OrganizerTextColor color)
    {
        color = GlobalSettings.NormalizeOrganizerTextColor(color);
        if (State.GlobalSettings.OrganizerTextColor == color) return;
        OrganizerTextColor previous = State.GlobalSettings.OrganizerTextColor;
        State.GlobalSettings.OrganizerTextColor = color;
        try
        {
            await SaveStateAsync();
        }
        catch
        {
            State.GlobalSettings.OrganizerTextColor = previous;
            throw;
        }
        ThemeChanged?.Invoke(null);
    }

    internal IReadOnlyList<WindowAlignmentTarget> GetWindowAlignmentTargets(MainWindow source, DisplayInfo display)
    {
        if (_windows.Count <= 1) return [];
        var targets = new List<WindowAlignmentTarget>(_windows.Count - 1);
        IntPtr? displayMonitor = null;
        foreach (MainWindow window in _windows.Values.OrderBy(window => window.OrganizerId))
        {
            if (ReferenceEquals(window, source) || !window.TryGetWindowAlignmentFrame(out NativeMethods.RECT bounds)) continue;
            displayMonitor ??= DisplayPlacementService.ResolveMonitorHandle(display);
            bool sameDisplay = displayMonitor != IntPtr.Zero
                ? DisplayPlacementService.MonitorAtCenter(bounds) == displayMonitor
                : string.Equals(DisplayPlacementService.ForBounds(bounds).Device, display.Device, StringComparison.OrdinalIgnoreCase);
            if (!sameDisplay) continue;
            targets.Add(new(window.OrganizerId, bounds));
        }
        return targets;
    }

    internal IReadOnlyList<WidgetItem> GetContainedOrganizerItems(Guid containerId) =>
        State.Organizers
            .Where(organizer => organizer.ContainerOrganizerId == containerId)
            .Select(organizer => new WidgetItem(
                organizer.Name,
                AppPaths.ResolveStoragePath(organizer),
                OrganizerContainment.ItemKey(organizer.Id),
                WidgetItemKind.Organizer,
                organizerId: organizer.Id))
            .ToArray();

    internal IReadOnlyList<WidgetItem> GetOrganizerPreviewItems(Guid organizerId) =>
        _windows.TryGetValue(organizerId, out MainWindow? window)
            ? window.ItemSnapshot.Take(4).Select(item => item.CopyValue()).ToArray()
            : [];

    internal void NotifyOrganizerPreviewChanged(Guid organizerId)
    {
        Guid currentId = organizerId;
        while (State.Organizers.FirstOrDefault(candidate => candidate.Id == currentId) is
               { ContainerOrganizerId: Guid containerId })
        {
            if (_windows.TryGetValue(containerId, out MainWindow? container))
                container.RefreshOrganizerPreview(currentId);
            currentId = containerId;
        }
    }

    public async Task InitializeAsync()
    {
        AppPaths.EnsureCreated();
        State = await _stateStore.LoadAsync();
        AppStrings.SetLanguage(State.GlobalSettings.Language);
        try { FolderContextMenu.RepairIfOwned(AppStrings.Get("FolderMenuCommand")); }
        catch (Exception ex) { AppLogger.Error("无法修复当前安装副本的文件夹菜单。", ex); }
        try { DesktopContextMenu.InitializeDesktop(AppStrings.Get("DesktopMenuCommand"), FolderContextMenuService.IsInstalledCopy()); }
        catch (Exception ex) { AppLogger.Error("无法初始化桌面右键菜单。", ex); }
        RefreshFolderContextMenuLabel();
        await MigrateLegacyOrganizerNotesAsync();
        StartupService.Apply(State.GlobalSettings.StartWithWindows);

        Updates = new AppUpdateService();
        InitializeResidentOwner();
        _tray = new TrayIconService(
            ResidentOwnerHwnd,
            () => State.GlobalSettings.StartWithWindows,
            () => TransferQueue.IsActive,
            HandleTrayCommand,
            LifecycleWindowCounts,
            onSessionEnding: FlushStateForSystemShutdown,
            onDisplayChanged: QueueDisplayTopologyRefresh,
            onTaskbarRecreated: HandleTaskbarRecreated);
        TransferQueue.StateChanged += (_, _) => _dispatcher.TryEnqueue(() => Console?.UpdateTransferState());

        if (NormalizePositionedPlacementsOnStartup() | NormalizeStationPlacementsOnStartup()) await SaveStateAsync();
        ReconcileUnifiedExpanded();
        if (_unifiedExpandedChanges.Capture(State) is not null) await SaveStateAsync();
        foreach (OrganizerDefinition organizer in State.Organizers) CreateWindow(organizer);
        RefreshLoadedSettings();
        _ = Updates.CheckAsync(false);
    }

    public async Task<OrganizerDefinition> CreateOrganizerAsync(OrganizerDefinition draft, string? storagePath = null)
    {
        draft.ContainerOrganizerId = null;
        OrganizerExpansion.Normalize(draft);
        if (draft.PlacementMode == OrganizerPlacementMode.Station)
            draft.ExpandedContentMode = OrganizerExpandedContentMode.Icon;
        if (draft.PlacementMode == OrganizerPlacementMode.Station)
        {
            if (State.Organizers.Any(item => item.PlacementMode == OrganizerPlacementMode.Station && item.DockEdge == draft.DockEdge))
                throw new InvalidOperationException(AppStrings.Get("StationEdgeOccupiedError"));
        }
        else if (!OrganizerKinds.CanCreate(draft.PlacementMode, State.Organizers))
        {
            throw new ArgumentOutOfRangeException(nameof(draft.PlacementMode));
        }
        Guid id = draft.Id;
        if (id == Guid.Empty || State.Organizers.Any(item => item.Id == id))
            throw new InvalidOperationException(AppStrings.Get("OrganizerIdOccupied"));
        string defaultName = AppPaths.ResolveDefaultOrganizerName(draft.PlacementMode, draft.DockEdge);
        draft.Name = draft.PlacementMode == OrganizerPlacementMode.Station
            ? defaultName
            : string.IsNullOrWhiteSpace(draft.Name) ? defaultName : draft.Name.Trim();
        draft.CreatedAtUtc = DateTimeOffset.UtcNow;
        string itemsPath;
        string? defaultStorageDirectory = null;
        if (string.IsNullOrWhiteSpace(storagePath))
        {
            defaultStorageDirectory = AppPaths.ResolveDefaultStorageDirectory(State.GlobalSettings);
            itemsPath = AppPaths.CreateDefaultOrganizerStoragePath(
                defaultStorageDirectory,
                draft.Name,
                State.Organizers.Select(AppPaths.ResolveStoragePath),
                defaultName);
            draft.StorageRelativePath = string.Empty;
            draft.StorageAbsolutePath = itemsPath;
            draft.StorageOwnedByApp = true;
        }
        else
        {
            itemsPath = FolderOrganizerCreation.BindExistingStorage(draft, storagePath, State.Organizers);
        }

        draft.CompactScale = State.GlobalSettings.ResolveCompactScale(draft.PlacementMode, draft.CompactScale);
        DisplayInfo primary = DisplayPlacementService.GetDisplay();
        DisplayInfo selectedDisplay = DisplayPlacementService.ResolveDisplay(draft.Position, out _);
        NativeMethods.RECT bounds;
        if (draft.PlacementMode == OrganizerPlacementMode.Station)
        {
            bounds = DisplayPlacementService.CalculateStationAnchor(selectedDisplay, draft.DockEdge);
        }
        else if (draft.PlacementMode == OrganizerPlacementMode.Positioned)
        {
            DesktopGridPlacement? placement = FindPositionedPlacement(
                primary,
                desiredCenter: null,
                excludeId: id,
                draft.CompactScale);
            if (placement is null) throw new InvalidOperationException(AppStrings.Get("NoPrimaryGridError"));
            bounds = placement.Bounds;
        }
        else
        {
            int width = Math.Max(1, (int)Math.Round(OrganizerLimits.CompactWindowWidthDip * draft.CompactScale * selectedDisplay.Scale));
            int height = Math.Max(1, (int)Math.Round(OrganizerLimits.CompactWindowHeightDip * draft.CompactScale * selectedDisplay.Scale));
            bounds = DisplayPlacementService.FindAvailable(
                selectedDisplay,
                _windows.Values.Select(window => window.CompactBounds).ToArray(),
                width,
                height);
        }
        draft.Position = DisplayPlacementService.Capture(bounds);

        bool createdStorage = false;
        bool stateAdded = false;
        try
        {
            if (defaultStorageDirectory is not null)
            {
                itemsPath = AppPaths.CreateDefaultOrganizerStorageDirectory(
                    defaultStorageDirectory,
                    draft.Name,
                    State.Organizers.Select(AppPaths.ResolveStoragePath),
                    defaultName);
                draft.StorageAbsolutePath = itemsPath;
                createdStorage = true;
            }
            State.Organizers.Add(draft);
            stateAdded = true;
            ReconcileUnifiedExpanded();
            await SaveStateAsync();
            CreateWindow(draft);
            RefreshLoadedSettings();
            return draft;
        }
        catch
        {
            if (stateAdded)
            {
                State.Organizers.RemoveAll(item => item.Id == draft.Id);
                try { await SaveStateAsync(); }
                catch (Exception rollbackError) { AppLogger.Error("无法回滚创建收纳窗的状态。", rollbackError); }
            }
            if (createdStorage) TryDeleteEmptyCreatedStorage(itemsPath);
            throw;
        }
    }

    public Task CreateDesktopOrganizerAsync()
        => CreateShellOrganizerAsync(static () => null);

    public Task CreateFolderOrganizerAsync(string storagePath)
        => CreateShellOrganizerAsync(() => storagePath);

    internal Task CreateFolderOrganizerFromArgumentsAsync(string[] arguments)
        => CreateShellOrganizerAsync(() => FolderOrganizerCreation.ParseArguments(arguments));

    internal async Task CreateExternalNoteAsync(string directory)
    {
        if (IsPreparingUpdate) return;
        try
        {
            string targetDirectory = NoteStore.ValidatePortableDirectory(directory);
            NativeMethods.POINT anchor;
            if (!NativeMethods.GetCursorPos(out anchor))
            {
                DisplayInfo display = DisplayPlacementService.GetDisplay();
                anchor = new NativeMethods.POINT { X = display.Work.Left + 16, Y = display.Work.Top + 16 };
            }
            var definition = new NoteDefinition
            {
                Name = "新建便签",
                Theme = State.GlobalSettings.NoteTheme,
                FontSize = 14,
                ShowRuledLines = false,
                Placement = CreateNotePlacement(anchor)
            };
            string path = await _noteStore.CreatePortableAsync(
                targetDirectory,
                definition.Name,
                ToPortableDocument(definition, new NoteDocument()));
            await OpenExternalNoteAsync(path);
        }
        catch (Exception ex)
        {
            AppLogger.Error($"无法在目标目录创建便签：{directory}", ex);
            ReportOperationError(AppStrings.Get("PortableNoteCreateErrorTitle"), ex.Message);
        }
    }

    private Task CreateShellOrganizerAsync(Func<string?> resolveStoragePath)
    {
        return FolderOrganizerCreation.RunWithFeedbackAsync(
            () => _shellOrganizerCreation.CreateAsync(resolveStoragePath(), State.GlobalSettings, State.Organizers, async (draft, path) =>
            {
                DisplayInfo display = NativeMethods.GetCursorPos(out NativeMethods.POINT cursor)
                    ? DisplayPlacementService.ForBounds(new NativeMethods.RECT
                    {
                        Left = cursor.X,
                        Top = cursor.Y,
                        Right = cursor.X + 1,
                        Bottom = cursor.Y + 1
                    })
                    : DisplayPlacementService.GetDisplay();
                draft.Position = new WidgetPosition { MonitorDevice = display.Device };
                await CreateOrganizerAsync(draft, path);
            }),
            ShowOrganizerCreationErrorAsync,
            ex => AppLogger.Error("Shell 收纳窗创建或错误提示失败。", ex),
            message => ReportOperationError(AppStrings.Get("CreateErrorTitle"), message));
    }

    private Task ShowOrganizerCreationErrorAsync(string message)
    {
        DisplayInfo display = NativeMethods.GetCursorPos(out NativeMethods.POINT cursor)
            ? DisplayPlacementService.ForBounds(new NativeMethods.RECT
            {
                Left = cursor.X, Top = cursor.Y, Right = cursor.X + 1, Bottom = cursor.Y + 1
            })
            : DisplayPlacementService.GetDisplay();
        return ShowOperationErrorAsync(AppStrings.Get("CreateErrorTitle"), message, monitorDevice: display.Device);
    }

    public async Task<OrganizerDefinition> DuplicateOrganizerAsync(Guid id)
    {
        OrganizerDefinition source = State.Organizers.First(item => item.Id == id);
        if (source.PlacementMode == OrganizerPlacementMode.Station)
            throw new InvalidOperationException(AppStrings.Get("StationDuplicateError"));
        string name = OrganizerInteractionMath.CreateCopyName(
            source.Name,
            State.Organizers.Select(item => item.Name),
            AppStrings.Get("CopyNameSuffix"));
        var draft = OrganizerInteractionMath.CopySettings(source, name);
        draft.Notes.Clear();
        draft.ItemOrder.Clear();
        draft.IconRowCounts.Clear();
        draft.ContainerOrganizerId = null;
        return await CreateOrganizerAsync(draft);
    }

    internal async Task<string> CreateNoteAsync(Guid organizerId, string? text, NativeMethods.POINT anchor)
    {
        OrganizerDefinition organizer = State.Organizers.First(item => item.Id == organizerId);
        var note = new NoteDefinition
        {
            Name = OrganizerNoteRules.CreateDefaultName(organizer.Notes.Select(item => item.Name)),
            Theme = State.GlobalSettings.NoteTheme,
            Placement = CreateNotePlacement(anchor)
        };
        string path = await CreateOrganizerPortableNoteAsync(
            organizer,
            _noteStore,
            note.Name,
            ToPortableDocument(note, new NoteDocument { Html = OrganizerNoteRules.PlainTextToHtml(text) }),
            SaveStateAsync);
        if (_windows.TryGetValue(organizerId, out MainWindow? window))
        {
            try { await window.RefreshNotesAsync(); }
            catch (Exception ex) { AppLogger.Error($"新建便签后刷新失败：{path}", ex); }
        }
        return path;
    }

    internal async Task<string> CreateTodoAsync(Guid organizerId, NativeMethods.POINT anchor)
    {
        OrganizerDefinition organizer = State.Organizers.First(item => item.Id == organizerId);
        string storagePath = AppPaths.ResolveStoragePath(organizer);
        Directory.CreateDirectory(storagePath);
        var document = new PortableTodoDocument
        {
            Theme = State.GlobalSettings.NoteTheme,
            FontSize = 14,
            Placement = CreateTodoPlacement(anchor)
        };
        string path = await _noteStore.CreateTodoAsync(storagePath, "新建待办", document);
        string relativeName = Path.GetFileName(path);
        List<int> previousRows = organizer.IconRowCounts;
        organizer.ItemOrder.Add(relativeName);
        try { await SaveStateAsync(); }
        catch
        {
            organizer.ItemOrder.RemoveAll(key => key.Equals(relativeName, StringComparison.OrdinalIgnoreCase));
            organizer.IconRowCounts = previousRows;
            try { File.Delete(path); }
            catch (Exception cleanupError) { AppLogger.Error($"无法回滚新建待办：{path}", cleanupError); }
            throw;
        }
        if (_windows.TryGetValue(organizerId, out MainWindow? window))
        {
            try { await window.RefreshNotesAsync(); }
            catch (Exception ex) { AppLogger.Error($"新建待办后刷新失败：{path}", ex); }
        }
        await OpenExternalTodoAsync(path);
        return path;
    }

    internal static async Task<string> CreateOrganizerPortableNoteAsync(
        OrganizerDefinition organizer,
        NoteStore noteStore,
        string name,
        PortableNoteDocument document,
        Func<Task> saveStateAsync)
    {
        string storagePath = AppPaths.ResolveStoragePath(organizer);
        Directory.CreateDirectory(storagePath);
        string path = await noteStore.CreatePortableAsync(storagePath, name, document);
        string relativeName = Path.GetFileName(path);
        List<int> previousRows = organizer.IconRowCounts;
        organizer.ItemOrder.Add(relativeName);
        try { await saveStateAsync(); }
        catch
        {
            organizer.ItemOrder.RemoveAll(key => key.Equals(relativeName, StringComparison.OrdinalIgnoreCase));
            organizer.IconRowCounts = previousRows;
            try { File.Delete(path); }
            catch (Exception cleanupError) { AppLogger.Error($"无法回滚新建便签：{path}", cleanupError); }
            throw;
        }
        return path;
    }

    private async Task<IReadOnlyDictionary<Guid, string>> MigrateLegacyOrganizerNotesAsync(OrganizerDefinition? only = null)
    {
        var migrated = new Dictionary<Guid, string>();
        IEnumerable<OrganizerDefinition> organizers = only is null ? State.Organizers : [only!];
        foreach (OrganizerDefinition organizer in organizers)
            foreach ((Guid id, string path) in await MigrateLegacyOrganizerNotesAsync(organizer, _noteStore, SaveStateAsync))
                migrated[id] = path;
        return migrated;
    }

    internal static async Task<IReadOnlyDictionary<Guid, string>> MigrateLegacyOrganizerNotesAsync(
        OrganizerDefinition organizer,
        NoteStore noteStore,
        Func<Task> saveStateAsync)
    {
        var migrated = new Dictionary<Guid, string>();
        if (organizer.Notes.Count == 0) return migrated;
        string storagePath;
        try { storagePath = AppPaths.ResolveStoragePath(organizer); }
        catch (Exception ex)
        {
            AppLogger.Error($"无法解析旧便签迁移目录：{organizer.Id}", ex);
            return migrated;
        }
        if (!Directory.Exists(storagePath)) return migrated;

        foreach (NoteDefinition note in organizer.Notes.ToArray())
        {
            string? createdPath = null;
            int noteIndex = organizer.Notes.IndexOf(note);
            string legacyKey = OrganizerNoteRules.ItemKey(note.Id);
            int orderIndex = organizer.ItemOrder.FindIndex(key => key.Equals(legacyKey, StringComparison.OrdinalIgnoreCase));
            try
            {
                NoteDocument document = await noteStore.LoadAsync(note.Id);
                createdPath = await noteStore.CreatePortableAsync(storagePath, note.Name, ToPortableDocument(note, document));
                _ = await noteStore.LoadPortableAsync(createdPath);
                string relativeName = Path.GetFileName(createdPath);
                List<int> previousRows = organizer.IconRowCounts;
                organizer.Notes.Remove(note);
                organizer.ItemOrder.RemoveAll(key => key.Equals(legacyKey, StringComparison.OrdinalIgnoreCase));
                if (orderIndex >= 0) organizer.ItemOrder.Insert(Math.Min(orderIndex, organizer.ItemOrder.Count), relativeName);
                else organizer.ItemOrder.Add(relativeName);
                try
                {
                    await saveStateAsync();
                }
                catch
                {
                    organizer.Notes.Insert(Math.Min(noteIndex, organizer.Notes.Count), note);
                    organizer.IconRowCounts = previousRows;
                    organizer.ItemOrder.RemoveAll(key => key.Equals(relativeName, StringComparison.OrdinalIgnoreCase));
                    if (orderIndex >= 0) organizer.ItemOrder.Insert(Math.Min(orderIndex, organizer.ItemOrder.Count), legacyKey);
                    throw;
                }
                migrated[note.Id] = createdPath;
                try { await noteStore.DeleteAsync(note.Id); }
                catch (Exception cleanupError) { AppLogger.Error($"无法清理已迁移旧便签：{note.Id}", cleanupError); }
            }
            catch (Exception ex)
            {
                if (createdPath is not null)
                {
                    try { File.Delete(createdPath); }
                    catch (Exception cleanupError) { AppLogger.Error($"无法回滚旧便签迁移文件：{createdPath}", cleanupError); }
                }
                AppLogger.Error($"旧便签迁移失败，将在下次启动重试：{note.Id}", ex);
            }
        }
        return migrated;
    }

    internal void OpenNote(Guid organizerId, Guid noteId)
    {
        if (IsPreparingUpdate) return;
        OrganizerDefinition organizer = State.Organizers.First(item => item.Id == organizerId);
        NoteDefinition note = organizer.Notes.First(item => item.Id == noteId);
        if (!_noteWindows.TryGetValue(noteId, out NoteWindow? window))
        {
            window = new NoteWindow(this, note, _noteStore, organizerId: organizerId);
            window.InitializeHostWindow();
            _noteWindows[noteId] = window;
        }
        window.ShowAndActivate();
    }

    internal async Task OpenExternalNoteAsync(string path)
    {
        if (IsPreparingUpdate) return;
        string fullPath = Path.GetFullPath(path);
        if (!Path.GetExtension(fullPath).Equals(".tucknote", StringComparison.OrdinalIgnoreCase))
        {
            ReportOperationError("TuckPane", AppStrings.Format("PortableNoteOpenErrorFormat", Path.GetFileName(fullPath), AppStrings.Get("PortableNoteExtensionError")));
            return;
        }
        await _externalNoteOpenGate.WaitAsync();
        try
        {
            if (IsPreparingUpdate) return;
            if (_externalNoteWindows.TryGetValue(fullPath, out NoteWindow? existing))
            {
                _trayHiddenExternalNotes.Remove(fullPath);
                existing.ShowAndActivate();
                return;
            }
            PortableNoteDocument portable = await _noteStore.LoadPortableAsync(fullPath);
            if (IsPreparingUpdate) return;
            var definition = new NoteDefinition
            {
                Name = Path.GetFileNameWithoutExtension(fullPath),
                Theme = State.GlobalSettings.NoteTheme,
                FontSize = portable.FontSize,
                ShowRuledLines = portable.ShowRuledLines,
                Placement = FromPortablePlacement(portable.Placement)
            };
            var window = new NoteWindow(this, definition, _noteStore, fullPath, portable);
            window.InitializeHostWindow();
            _externalNoteWindows[fullPath] = window;
            window.ShowAndActivate();
        }
        catch (Exception ex)
        {
            AppLogger.Error($"无法打开便携便签：{fullPath}", ex);
            ReportOperationError("TuckPane", AppStrings.Format("PortableNoteOpenErrorFormat", Path.GetFileName(fullPath), ex.Message));
        }
        finally
        {
            _externalNoteOpenGate.Release();
        }
    }

    internal async Task OpenExternalTodoAsync(string path)
    {
        if (IsPreparingUpdate) return;
        string fullPath = Path.GetFullPath(path);
        if (!Path.GetExtension(fullPath).Equals(".tucktodo", StringComparison.OrdinalIgnoreCase))
        {
            ReportOperationError("TuckPane", AppStrings.Format("PortableTodoOpenErrorFormat", Path.GetFileName(fullPath), AppStrings.Get("PortableTodoExtensionError")));
            return;
        }
        await _externalNoteOpenGate.WaitAsync();
        try
        {
            if (IsPreparingUpdate) return;
            if (_externalTodoWindows.TryGetValue(fullPath, out TodoWindow? existing))
            {
                _trayHiddenExternalTodos.Remove(fullPath);
                existing.ShowAndActivate();
                return;
            }
            PortableTodoDocument document = await _noteStore.LoadTodoAsync(fullPath);
            if (document.Theme != State.GlobalSettings.NoteTheme)
            {
                document.Theme = State.GlobalSettings.NoteTheme;
                await _noteStore.SaveTodoAsync(fullPath, document);
            }
            if (IsPreparingUpdate) return;
            var window = new TodoWindow(this, _noteStore, fullPath, document);
            window.InitializeHostWindow();
            _externalTodoWindows[fullPath] = window;
            window.ShowAndActivate();
        }
        catch (Exception ex)
        {
            AppLogger.Error($"无法打开便携待办：{fullPath}", ex);
            ReportOperationError("TuckPane", AppStrings.Format("PortableTodoOpenErrorFormat", Path.GetFileName(fullPath), ex.Message));
        }
        finally
        {
            _externalNoteOpenGate.Release();
        }
    }

    internal async Task<(string Path, bool RestoreWindow)> PrepareNoteDragAsync(Guid organizerId, Guid noteId)
    {
        OrganizerDefinition organizer = State.Organizers.First(item => item.Id == organizerId);
        NoteDefinition note = organizer.Notes.First(item => item.Id == noteId);
        bool restoreWindow = false;
        try
        {
            if (_noteWindows.TryGetValue(noteId, out NoteWindow? window))
                restoreWindow = await window.FlushAndHideForDragAsync();
            NoteDocument document = await _noteStore.LoadAsync(noteId);
            string path = await _noteStore.CreatePortableStagingAsync(note.Name, ToPortableDocument(note, document));
            return (path, restoreWindow);
        }
        catch
        {
            if (restoreWindow && _noteWindows.TryGetValue(noteId, out NoteWindow? window)) window.RestoreAfterDrag();
            throw;
        }
    }

    internal async Task CompleteNoteDragAsync(
        Guid organizerId,
        Guid noteId,
        string stagingPath,
        bool restoreWindow,
        bool moved)
    {
        try
        {
            if (moved)
            {
                try { await DeleteNoteAsync(organizerId, noteId); }
                catch
                {
                    if (State.Organizers.FirstOrDefault(item => item.Id == organizerId)?.Notes.Any(item => item.Id == noteId) == true)
                        OpenNote(organizerId, noteId);
                    throw;
                }
            }
            else if (restoreWindow && _noteWindows.TryGetValue(noteId, out NoteWindow? window))
            {
                window.RestoreAfterDrag();
            }
        }
        finally
        {
            CleanupNoteDragStaging(stagingPath);
        }
    }

    internal async Task RenameNoteAsync(Guid organizerId, Guid noteId, string name)
    {
        OrganizerDefinition organizer = State.Organizers.First(item => item.Id == organizerId);
        NoteDefinition note = organizer.Notes.First(item => item.Id == noteId);
        string candidate = name.Trim();
        if (candidate.Length == 0) throw new InvalidOperationException(AppStrings.Get("NoteNameRequired"));
        if (!OrganizerNoteRules.IsNameAvailable(
                organizer.Notes.Where(item => item.Id != noteId).Select(item => item.Name),
                candidate))
            throw new InvalidOperationException(AppStrings.Get("NoteNameDuplicate"));
        string previous = note.Name;
        note.Name = candidate;
        try { await SaveStateAsync(); }
        catch
        {
            note.Name = previous;
            throw;
        }
        if (_noteWindows.TryGetValue(noteId, out NoteWindow? noteWindow)) noteWindow.UpdateTitle();
        if (_windows.TryGetValue(organizerId, out MainWindow? window))
        {
            try { await window.RefreshNotesAsync(); }
            catch (Exception ex) { AppLogger.Error($"便签改名后刷新失败：{noteId}", ex); }
        }
    }

    internal async Task<string> RenameExternalNoteAsync(string path, string name)
    {
        string fullPath = Path.GetFullPath(path);
        string candidate = name.Trim();
        if (candidate.Length == 0) throw new InvalidOperationException(AppStrings.Get("NoteNameRequired"));
        if (candidate.Length > 120 || candidate.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || candidate.EndsWith('.'))
            throw new InvalidOperationException(AppStrings.Get("FolderNameInvalidError"));
        if (NoteStore.IsReservedDeviceName(candidate.Split('.', 2)[0]))
            throw new InvalidOperationException(AppStrings.Get("FolderNameReservedError"));

        string directory = Path.GetDirectoryName(fullPath) ?? throw new InvalidOperationException(AppStrings.Get("FolderNameInvalidError"));
        string targetPath = Path.Combine(directory, candidate + ".tucknote");
        if (targetPath.Equals(fullPath, StringComparison.Ordinal)) return fullPath;
        if (!targetPath.Equals(fullPath, StringComparison.OrdinalIgnoreCase) &&
            (File.Exists(targetPath) || Directory.Exists(targetPath)))
            throw new InvalidOperationException(AppStrings.Get("NoteNameDuplicate"));

        OrganizerDefinition? organizer = State.Organizers.FirstOrDefault(item =>
            Path.GetFullPath(AppPaths.ResolveStoragePath(item)).TrimEnd(Path.DirectorySeparatorChar)
                .Equals(directory.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase));
        string oldFileName = Path.GetFileName(fullPath);
        int orderIndex = organizer?.ItemOrder.FindIndex(item =>
            item.Equals(oldFileName, StringComparison.OrdinalIgnoreCase)) ?? -1;
        bool wasHidden = _trayHiddenExternalNotes.Contains(fullPath);
        _externalNoteWindows.TryGetValue(fullPath, out NoteWindow? window);

        try
        {
            await NoteRenameTransaction.RenameAsync(
                fullPath,
                targetPath,
                () => window?.BeginDirectoryRenameAsync() ?? Task.CompletedTask,
                () => window?.EndDirectoryRename(),
                (oldPath, newPath) =>
                {
                    _externalNoteWindows.Remove(oldPath);
                    _trayHiddenExternalNotes.Remove(oldPath);
                    if (window is not null) _externalNoteWindows[newPath] = window;
                    if (wasHidden) _trayHiddenExternalNotes.Add(newPath);
                    if (orderIndex >= 0) organizer!.ItemOrder[orderIndex] = Path.GetFileName(newPath);
                },
                newPath => window?.RebindExternalPath(newPath),
                () => orderIndex >= 0 ? SaveStateAsync() : Task.CompletedTask);
        }
        finally
        {
            // Refresh only after the save gate is released, including a failed rollback that kept the new name.
            if (organizer is not null && _windows.TryGetValue(organizer.Id, out MainWindow? owner))
            {
                try { await owner.RefreshNotesAsync(); }
                catch (Exception ex) { AppLogger.Error($"便携便签改名后刷新失败：{targetPath}", ex); }
            }
        }
        return targetPath;
    }

    internal async Task<string> RenameExternalTodoAsync(string path, string name)
    {
        string fullPath = Path.GetFullPath(path);
        string candidate = name.Trim();
        if (candidate.Length == 0) throw new InvalidOperationException(AppStrings.Get("TodoNameRequired"));
        if (candidate.Length > 120 || candidate.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || candidate.EndsWith('.'))
            throw new InvalidOperationException(AppStrings.Get("FolderNameInvalidError"));
        if (NoteStore.IsReservedDeviceName(candidate.Split('.', 2)[0]))
            throw new InvalidOperationException(AppStrings.Get("FolderNameReservedError"));

        string directory = Path.GetDirectoryName(fullPath) ?? throw new InvalidOperationException(AppStrings.Get("FolderNameInvalidError"));
        string targetPath = Path.Combine(directory, candidate + ".tucktodo");
        if (targetPath.Equals(fullPath, StringComparison.Ordinal)) return fullPath;
        if (!targetPath.Equals(fullPath, StringComparison.OrdinalIgnoreCase) &&
            (File.Exists(targetPath) || Directory.Exists(targetPath)))
            throw new InvalidOperationException(AppStrings.Get("TodoNameDuplicate"));

        OrganizerDefinition? organizer = State.Organizers.FirstOrDefault(item =>
            Path.GetFullPath(AppPaths.ResolveStoragePath(item)).TrimEnd(Path.DirectorySeparatorChar)
                .Equals(directory.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase));
        string oldFileName = Path.GetFileName(fullPath);
        int orderIndex = organizer?.ItemOrder.FindIndex(item =>
            item.Equals(oldFileName, StringComparison.OrdinalIgnoreCase)) ?? -1;
        bool wasHidden = _trayHiddenExternalTodos.Contains(fullPath);
        _externalTodoWindows.TryGetValue(fullPath, out TodoWindow? window);

        try
        {
            await NoteRenameTransaction.RenameAsync(
                fullPath,
                targetPath,
                () => window?.BeginDirectoryRenameAsync() ?? Task.CompletedTask,
                () => window?.EndDirectoryRename(),
                (oldPath, newPath) =>
                {
                    _externalTodoWindows.Remove(oldPath);
                    _trayHiddenExternalTodos.Remove(oldPath);
                    if (window is not null) _externalTodoWindows[newPath] = window;
                    if (wasHidden) _trayHiddenExternalTodos.Add(newPath);
                    if (orderIndex >= 0) organizer!.ItemOrder[orderIndex] = Path.GetFileName(newPath);
                },
                newPath => window?.RebindExternalPath(newPath),
                () => orderIndex >= 0 ? SaveStateAsync() : Task.CompletedTask);
        }
        finally
        {
            if (organizer is not null && _windows.TryGetValue(organizer.Id, out MainWindow? owner))
            {
                try { await owner.RefreshNotesAsync(); }
                catch (Exception ex) { AppLogger.Error($"便携待办改名后刷新失败：{targetPath}", ex); }
            }
        }

        return targetPath;
    }

    internal void RebindPortableWindowAfterMove(string oldPath, string newPath)
    {
        string source = Path.GetFullPath(oldPath);
        string destination = Path.GetFullPath(newPath);
        if (_externalNoteWindows.Remove(source, out NoteWindow? noteWindow))
        {
            bool hidden = _trayHiddenExternalNotes.Remove(source);
            _externalNoteWindows[destination] = noteWindow;
            if (hidden) _trayHiddenExternalNotes.Add(destination);
            noteWindow.RebindExternalPath(destination);
        }
        if (_externalTodoWindows.Remove(source, out TodoWindow? todoWindow))
        {
            bool hidden = _trayHiddenExternalTodos.Remove(source);
            _externalTodoWindows[destination] = todoWindow;
            if (hidden) _trayHiddenExternalTodos.Add(destination);
            todoWindow.RebindExternalPath(destination);
        }
    }

    internal async Task<bool> FlushPortableWindowAsync(string path)
    {
        string fullPath = Path.GetFullPath(path);
        if (_externalNoteWindows.TryGetValue(fullPath, out NoteWindow? noteWindow))
            return await noteWindow.FlushForExitAsync();
        if (_externalTodoWindows.TryGetValue(fullPath, out TodoWindow? todoWindow))
            return await todoWindow.FlushForExitAsync();
        return true;
    }

    internal void ReclaimNoteWindow(NoteWindow window)
    {
        if (IsPreparingUpdate || _exitPreparation.IsActive || window.IsVisible) return;
        if (window.ExternalPath is { } path)
        {
            string fullPath = Path.GetFullPath(path);
            if (_trayHiddenExternalNotes.Contains(fullPath)) return;
            if (!_externalNoteWindows.TryGetValue(fullPath, out NoteWindow? current) || !ReferenceEquals(current, window)) return;
            _externalNoteWindows.Remove(fullPath);
            window.ClosePermanentlyWithoutSave();
            AppLogger.Lifecycle("note-reclaimed-idle", "kind=portable");
            return;
        }
        if (_trayHiddenNotes.Contains(window.Id)) return;
        if (!_noteWindows.TryGetValue(window.Id, out NoteWindow? currentNote) || !ReferenceEquals(currentNote, window)) return;
        _noteWindows.Remove(window.Id);
        window.ClosePermanentlyWithoutSave();
        AppLogger.Lifecycle("note-reclaimed-idle", "kind=legacy");
    }

    internal void ReclaimTodoWindow(TodoWindow window)
    {
        if (IsPreparingUpdate || _exitPreparation.IsActive || window.IsVisible) return;
        string fullPath = Path.GetFullPath(window.ExternalPath);
        if (_trayHiddenExternalTodos.Contains(fullPath)) return;
        if (!_externalTodoWindows.TryGetValue(fullPath, out TodoWindow? current) || !ReferenceEquals(current, window)) return;
        _externalTodoWindows.Remove(fullPath);
        window.ClosePermanentlyWithoutSave();
        AppLogger.Lifecycle("todo-reclaimed-idle");
    }

    internal void ClosePortableWindowWithoutSave(string path)
    {
        string fullPath = Path.GetFullPath(path);
        if (_externalNoteWindows.Remove(fullPath, out NoteWindow? noteWindow))
        {
            _trayHiddenExternalNotes.Remove(fullPath);
            noteWindow.ClosePermanentlyWithoutSave();
        }
        if (_externalTodoWindows.Remove(fullPath, out TodoWindow? todoWindow))
        {
            _trayHiddenExternalTodos.Remove(fullPath);
            todoWindow.ClosePermanentlyWithoutSave();
        }
    }

    internal async Task SetNoteThemeAsync(NoteTheme theme)
    {
        if (!_dispatcher.HasThreadAccess)
            throw new InvalidOperationException("Note themes must be selected on the UI dispatcher.");
        IReadOnlyList<NoteThemeFailure> failures = await _noteThemeSynchronization.SetAsync(
            State.GlobalSettings, () => State.Organizers.SelectMany(organizer => organizer.Notes).ToArray(),
            theme, SaveStateAsync, () => CaptureNoteThemeTargets(theme));
        foreach (NoteThemeFailure failure in failures)
            AppLogger.Error($"主题同步失败：{failure.Target}", failure.Error);
        if (failures.Count > 0)
            throw new InvalidOperationException(AppStrings.Format("NoteThemeSyncErrorFormat", failures.Count),
                new AggregateException(failures.Select(failure => failure.Error)));
    }

    private readonly NoteThemeSynchronization _noteThemeSynchronization = new();

    private IReadOnlyList<NoteThemeTarget> CaptureNoteThemeTargets(NoteTheme theme)
    {
        var targets = new List<NoteThemeTarget>();
        foreach (NoteWindow window in _noteWindows.Values.Concat(_externalNoteWindows.Values).ToArray())
            targets.Add(new($"note:{window.Id}", () => window.ApplyGlobalThemeAsync(theme)));
        foreach (TodoWindow window in _externalTodoWindows.Values.ToArray())
            targets.Add(new($"todo:{window.ExternalPath}", () => window.ApplyGlobalThemeAsync(theme)));
        var openNotePaths = _externalNoteWindows.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var openTodoPaths = _externalTodoWindows.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var visitedRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (OrganizerDefinition organizer in State.Organizers.ToArray())
        {
            string root;
            try { root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(AppPaths.ResolveStoragePath(organizer))); }
            catch (Exception ex)
            {
                targets.Add(new($"directory:{organizer.Id}", () => Task.FromException(ex)));
                continue;
            }
            if (!visitedRoots.Add(root)) continue;
            targets.Add(new($"note-files:{root}", async () =>
            {
                IReadOnlyList<string> failed = await _noteStore.ApplyThemeToTopLevelPortableFilesAsync(root, theme, openNotePaths);
                if (failed.Count > 0) throw new IOException(string.Join(Environment.NewLine, failed));
            }));
            targets.Add(new($"todo-files:{root}", async () =>
            {
                IReadOnlyList<string> failed = await _noteStore.ApplyThemeToTopLevelTodoFilesAsync(root, theme, openTodoPaths);
                if (failed.Count > 0) throw new IOException(string.Join(Environment.NewLine, failed));
            }));
        }
        return targets;
    }

    internal async Task DeleteNoteAsync(Guid organizerId, Guid noteId)
    {
        OrganizerDefinition organizer = State.Organizers.First(item => item.Id == organizerId);
        NoteDefinition note = organizer.Notes.First(item => item.Id == noteId);
        int index = organizer.Notes.IndexOf(note);
        int orderIndex = organizer.ItemOrder.FindIndex(key =>
            key.Equals(OrganizerNoteRules.ItemKey(noteId), StringComparison.OrdinalIgnoreCase));
        if (_noteWindows.Remove(noteId, out NoteWindow? noteWindow)) await noteWindow.ClosePermanentlyAsync();
        _trayHiddenNotes.Remove(noteId);
        organizer.Notes.RemoveAt(index);
        List<int> previousRows = organizer.IconRowCounts;
        if (orderIndex >= 0)
        {
            OrganizerIconRows.RemoveItem(organizer, OrganizerNoteRules.ItemKey(noteId));
        }
        try
        {
            await SaveStateAsync();
        }
        catch
        {
            organizer.Notes.Insert(index, note);
            if (orderIndex >= 0) organizer.ItemOrder.Insert(orderIndex, OrganizerNoteRules.ItemKey(noteId));
            organizer.IconRowCounts = previousRows;
            throw;
        }
        try { await _noteStore.DeleteAsync(noteId); }
        catch (Exception ex) { AppLogger.Error($"无法删除便签文件：{noteId}", ex); }
        if (_windows.TryGetValue(organizerId, out MainWindow? window)) await window.RefreshNotesAsync();
    }

    private static NoteWindowPlacement CreateNotePlacement(NativeMethods.POINT anchor)
    {
        DisplayInfo display = DisplayPlacementService.ForBounds(new NativeMethods.RECT
        {
            Left = anchor.X,
            Top = anchor.Y,
            Right = anchor.X + 1,
            Bottom = anchor.Y + 1
        });
        int width = (int)Math.Round(360 * display.Scale);
        int height = (int)Math.Round(300 * display.Scale);
        int offset = (int)Math.Round(16 * display.Scale);
        NativeMethods.RECT bounds = DisplayPlacementService.Clamp(new NativeMethods.RECT
        {
            Left = anchor.X + offset,
            Top = anchor.Y + offset,
            Right = anchor.X + offset + width,
            Bottom = anchor.Y + offset + height
        }, display.Work);
        return new NoteWindowPlacement
        {
            MonitorDevice = display.Device,
            MonitorId = string.IsNullOrWhiteSpace(display.MonitorId) ? null : display.MonitorId,
            XDip = (bounds.Left - display.Work.Left) / display.Scale,
            YDip = (bounds.Top - display.Work.Top) / display.Scale,
            WidthDip = bounds.Width / display.Scale,
            HeightDip = bounds.Height / display.Scale
        };
    }

    private static PortableNotePlacement CreateTodoPlacement(NativeMethods.POINT anchor)
    {
        DisplayInfo display = DisplayPlacementService.ForBounds(new NativeMethods.RECT
        {
            Left = anchor.X,
            Top = anchor.Y,
            Right = anchor.X + 1,
            Bottom = anchor.Y + 1
        });
        int width = (int)Math.Round(360 * display.Scale);
        int height = (int)Math.Round(480 * display.Scale);
        int offset = (int)Math.Round(16 * display.Scale);
        NativeMethods.RECT bounds = DisplayPlacementService.Clamp(new NativeMethods.RECT
        {
            Left = anchor.X + offset,
            Top = anchor.Y + offset,
            Right = anchor.X + offset + width,
            Bottom = anchor.Y + offset + height
        }, display.Work);
        return new PortableNotePlacement
        {
            MonitorDevice = display.Device,
            MonitorId = string.IsNullOrWhiteSpace(display.MonitorId) ? null : display.MonitorId,
            XDip = (bounds.Left - display.Work.Left) / display.Scale,
            YDip = (bounds.Top - display.Work.Top) / display.Scale,
            WidthDip = bounds.Width / display.Scale,
            HeightDip = bounds.Height / display.Scale
        };
    }

    private static PortableNoteDocument ToPortableDocument(NoteDefinition note, NoteDocument document) => new()
    {
        Theme = note.Theme,
        FontSize = note.FontSize,
        ShowRuledLines = note.ShowRuledLines,
        Placement = note.Placement is null ? null : new PortableNotePlacement
        {
            MonitorDevice = note.Placement.MonitorDevice,
            MonitorId = string.IsNullOrWhiteSpace(note.Placement.MonitorId) ? null : note.Placement.MonitorId,
            XDip = note.Placement.XDip,
            YDip = note.Placement.YDip,
            WidthDip = note.Placement.WidthDip,
            HeightDip = note.Placement.HeightDip
        },
        Html = document.Html
    };

    private static NoteWindowPlacement? FromPortablePlacement(PortableNotePlacement? placement) => placement is null
        ? null
        : new NoteWindowPlacement
        {
            MonitorDevice = placement.MonitorDevice,
            MonitorId = string.IsNullOrWhiteSpace(placement.MonitorId) ? null : placement.MonitorId,
            XDip = placement.XDip,
            YDip = placement.YDip,
            WidthDip = placement.WidthDip,
            HeightDip = placement.HeightDip
        };

    private static void CleanupNoteDragStaging(string path)
    {
        try
        {
            string root = Path.GetFullPath(AppPaths.NoteStagingRoot).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            string fullPath = Path.GetFullPath(path);
            if (!fullPath.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return;
            if (File.Exists(fullPath)) File.Delete(fullPath);
            string? directory = Path.GetDirectoryName(fullPath);
            if (directory is not null && Directory.Exists(directory) && !Directory.EnumerateFileSystemEntries(directory).Any())
                Directory.Delete(directory);
        }
        catch (Exception ex)
        {
            AppLogger.Error($"无法清理便签拖放暂存文件：{path}", ex);
        }
    }

    public string ValidateStoragePath(string path)
    {
        string normalized = AppPaths.ValidateCustomStoragePath(path);
        foreach (OrganizerDefinition organizer in State.Organizers)
        {
            if (AppPaths.PathsOverlap(normalized, AppPaths.ResolveStoragePath(organizer)))
                throw new InvalidOperationException(AppStrings.Get("StoragePathOverlap"));
        }
        return normalized;
    }

    public async Task<string?> ToggleOrganizerModeAsync(Guid id)
    {
        OrganizerDefinition current = State.Organizers.First(item => item.Id == id);
        if (!OrganizerKinds.IsRegular(current.PlacementMode)) return AppStrings.Get("StationManageModeError");
        if (_windows.TryGetValue(id, out MainWindow? window) && window.IsExpanded)
        {
            await window.CollapseForPeerAsync();
        }

        OrganizerDefinition edited = OrganizerInteractionMath.CopySettings(current, current.Name);
        edited.Id = current.Id;
        edited.PlacementMode = current.PlacementMode == OrganizerPlacementMode.Floating
            ? OrganizerPlacementMode.Positioned
            : OrganizerPlacementMode.Floating;
        string? error = ApplyOrganizerRuntime(
            edited,
            OrganizerVisualChange.PlacementMode | OrganizerVisualChange.CompactScale);
        if (error is not null) return error;
        await SaveStateAsync();
        RefreshLoadedSettings(id);
        return null;
    }

    internal async Task<string?> ToggleOrganizerExpandedContentModeAsync(Guid id)
    {
        OrganizerDefinition current = State.Organizers.First(item => item.Id == id);
        OrganizerDefinition edited = OrganizerInteractionMath.CopySettings(current, current.Name);
        edited.Id = current.Id;
        if (!OrganizerInteractionMath.TryToggleExpandedContentMode(edited))
            return AppStrings.Get("StationManageModeError");

        string? error = ApplyOrganizerRuntime(edited, OrganizerVisualChange.ExpandedContentMode);
        if (error is not null) return error;
        await SaveStateAsync();
        RefreshLoadedSettings(id);
        return null;
    }

    internal string? ApplyOrganizerRuntime(OrganizerDefinition edited, OrganizerVisualChange changes)
    {
        OrganizerDefinition current = State.Organizers.First(item => item.Id == edited.Id);
        if (!OrganizerInteractionMath.CanChangePlacementMode(current.PlacementMode, edited.PlacementMode))
            return AppStrings.Get("StationManageModeError");
        if (edited.PlacementMode == OrganizerPlacementMode.Station)
            edited.ExpandedContentMode = OrganizerExpandedContentMode.Icon;
        if (edited.PlacementMode == OrganizerPlacementMode.Station &&
            State.Organizers.Any(item => item.Id != edited.Id &&
                item.PlacementMode == OrganizerPlacementMode.Station && item.DockEdge == edited.DockEdge))
        {
            return AppStrings.Get("StationEdgeOccupiedError");
        }
        BeginUnifiedExpandedEdit(current);
        var unifiedRequested = UnifiedExpandedSize.Get(State.GlobalSettings, edited.ExpandedContentMode);
        bool sameContentMode = current.ExpandedContentMode == edited.ExpandedContentMode;
        bool uniformCompactEditing = UsesUnifiedExpanded(current) && sameContentMode &&
            current.ExpandedContentMode == OrganizerExpandedContentMode.CompactList;
        if (UsesUnifiedExpanded(current) && sameContentMode)
        {
            if ((changes & OrganizerVisualChange.CanvasScale) != 0)
            {
                double previous = current.ExpandedContentMode == OrganizerExpandedContentMode.CompactList
                    ? unifiedRequested.Width / 280 : unifiedRequested.Cell / 128;
                double factor = edited.CanvasScale / Math.Max(.01, previous);
                unifiedRequested = unifiedRequested with
                {
                    Width = unifiedRequested.Width * factor,
                    Height = unifiedRequested.Height * factor,
                    Cell = unifiedRequested.Cell * factor
                };
            }
            if ((changes & OrganizerVisualChange.ItemScale) != 0)
                unifiedRequested = unifiedRequested with { Content = edited.ItemScale };
            UnifiedExpandedSize.Set(State.GlobalSettings, current.ExpandedContentMode, unifiedRequested);
        }
        bool layoutChanged = current.Layout.Mode != edited.Layout.Mode ||
            current.Layout.Rows != edited.Layout.Rows ||
            current.Layout.Columns != edited.Layout.Columns;
        OrganizerPlacementMode previousMode = current.PlacementMode;
        double previousCompactScale = current.CompactScale;
        WidgetPosition? previousPosition = current.Position;
        Guid[] previousContainmentChain = OrganizerContainment.GetAncestorIds(State.Organizers, current.Id).ToArray();
        // Display names are persisted only by RenameOrganizerAsync.
        current.PlacementMode = edited.PlacementMode;
        current.DockEdge = edited.DockEdge;
        if (current.PlacementMode == OrganizerPlacementMode.Dock)
            DockSettings.Apply(current, edited.DockOrientation, edited.DockIconSizeDip, edited.DockSpacingFactor);
        if (edited.PlacementMode == OrganizerPlacementMode.Station &&
            edited.Position is not null &&
            (previousMode != OrganizerPlacementMode.Station ||
             (changes & (OrganizerVisualChange.Docking | OrganizerVisualChange.PlacementMode)) != 0))
        {
            current.Position = edited.Position;
        }
        current.Layout = new OrganizerLayout { Mode = edited.Layout.Mode, Rows = edited.Layout.Rows, Columns = edited.Layout.Columns };
        current.CompactScale = edited.CompactScale;
        if (sameContentMode && !uniformCompactEditing)
        {
            current.CanvasScale = edited.CanvasScale;
            current.ItemScale = edited.ItemScale;
        }
        current.NameScale = edited.NameScale;
        current.CompactListItemScale = edited.CompactListItemScale;
        current.IconContentScale = edited.IconContentScale;
        current.CompactListContentScale = edited.CompactListContentScale;
        current.ExpandedContentMode = edited.ExpandedContentMode;
        current.CompactListCanvasWidthDip = edited.CompactListCanvasWidthDip;
        current.CompactListCanvasHeightDip = edited.CompactListCanvasHeightDip;
        if (layoutChanged)
        {
            current.ManualCanvasBaseWidthDip = null;
            current.ManualCanvasBaseHeightDip = null;
        }
        StateStore.Normalize(State);
        ReconcileUnifiedExpanded();
        IEnumerable<Guid> affectedParentIds = previousContainmentChain;
        if (current.ContainerOrganizerId is Guid currentParent)
            affectedParentIds = affectedParentIds.Append(currentParent);
        affectedParentIds = affectedParentIds
            .Distinct()
            .ToArray();
        foreach (Guid parentId in affectedParentIds)
        {
            if (_windows.TryGetValue(parentId, out MainWindow? parentOrganizer))
                _ = parentOrganizer.RefreshContainedOrganizerItemsAsync();
        }
        if (_windows.TryGetValue(current.Id, out MainWindow? window))
        {
            bool enteringStation = previousMode != OrganizerPlacementMode.Station &&
                current.PlacementMode == OrganizerPlacementMode.Station;
            bool movingStation = current.PlacementMode == OrganizerPlacementMode.Station &&
                ((changes & (OrganizerVisualChange.Docking | OrganizerVisualChange.PlacementMode)) != 0);
            if (enteringStation || movingStation)
            {
                DisplayInfo stationDisplay = DisplayPlacementService.GetDisplay(current.Position?.MonitorDevice, current.Position?.MonitorId);
                NativeMethods.RECT anchor = DisplayPlacementService.CalculateStationAnchor(stationDisplay, current.DockEdge);
                current.Position = DisplayPlacementService.Capture(anchor);
                window.ApplyDefinition(changes & ~(OrganizerVisualChange.CompactScale | OrganizerVisualChange.NameScale | OrganizerVisualChange.PlacementMode | OrganizerVisualChange.Docking));
                window.MoveToStationPlacement(anchor);
                return null;
            }

            bool enteringPositioned = previousMode != OrganizerPlacementMode.Positioned &&
                current.PlacementMode == OrganizerPlacementMode.Positioned;
            bool resizingPositioned = current.PlacementMode == OrganizerPlacementMode.Positioned &&
                (changes & OrganizerVisualChange.CompactScale) != 0;
            if (enteringPositioned || resizingPositioned)
            {
                NativeMethods.RECT currentBounds = window.CompactBounds;
                DisplayInfo display = previousMode == OrganizerPlacementMode.Station
                    ? DisplayPlacementService.GetDisplay(previousPosition?.MonitorDevice, previousPosition?.MonitorId)
                    : DisplayPlacementService.ForBounds(currentBounds);
                NativeMethods.RECT stationAnchor = DisplayPlacementService.CalculateStationAnchor(display, current.DockEdge, previousPosition);
                var center = new NativeMethods.POINT
                {
                    X = previousMode == OrganizerPlacementMode.Station ? stationAnchor.Left : currentBounds.Left + currentBounds.Width / 2,
                    Y = previousMode == OrganizerPlacementMode.Station ? stationAnchor.Top : currentBounds.Top + currentBounds.Height / 2
                };
                DesktopGridPlacement? placement = FindPositionedPlacement(
                    display,
                    center,
                    current.Id,
                    current.CompactScale);
                if (placement is null)
                {
                    current.PlacementMode = previousMode;
                    current.CompactScale = previousCompactScale;
                    current.Position = previousPosition;
                    return AppStrings.Get("PositionedRollbackError");
                }
                current.Position = DisplayPlacementService.Capture(placement.Bounds);
                window.ApplyDefinition(changes & ~(OrganizerVisualChange.CompactScale | OrganizerVisualChange.PlacementMode));
                window.MoveToPositionedPlacement(placement.Bounds, placement.CompactScale);
                if (current.ContainerOrganizerId is not null) window.SetContained(true);
                return null;
            }

            if (previousMode == OrganizerPlacementMode.Station && current.PlacementMode == OrganizerPlacementMode.Floating)
            {
                DisplayInfo display = DisplayPlacementService.GetDisplay(previousPosition?.MonitorDevice, previousPosition?.MonitorId);
                int width = Math.Max(1, (int)Math.Round(OrganizerLimits.CompactWindowWidthDip * current.CompactScale * display.Scale));
                int height = Math.Max(1, (int)Math.Round(OrganizerLimits.CompactWindowHeightDip * current.CompactScale * display.Scale));
                NativeMethods.RECT[] occupied = _windows.Values
                    .Where(candidate => candidate.OrganizerId != current.Id)
                    .Select(candidate => candidate.CompactBounds)
                    .ToArray();
                NativeMethods.RECT bounds = DisplayPlacementService.FindAvailable(display, occupied, width, height);
                current.Position = DisplayPlacementService.Capture(bounds);
                window.ApplyDefinition(changes & ~(OrganizerVisualChange.CompactScale | OrganizerVisualChange.NameScale | OrganizerVisualChange.PlacementMode));
                window.MoveToFloatingPlacement(bounds);
                if (current.ContainerOrganizerId is not null) window.SetContained(true);
                return null;
            }

            window.ApplyDefinition(changes);
            if (current.ContainerOrganizerId is not null) window.SetContained(true);
        }
        return null;
    }

    internal DesktopGridPlacement? FindNearestPositionedPlacement(Guid organizerId, NativeMethods.RECT desiredBounds)
    {
        DisplayInfo display = DisplayPlacementService.ForBounds(desiredBounds);
        var center = new NativeMethods.POINT
        {
            X = desiredBounds.Left + desiredBounds.Width / 2,
            Y = desiredBounds.Top + desiredBounds.Height / 2
        };
        double compactScale = State.Organizers.First(item => item.Id == organizerId).CompactScale;
        return FindPositionedPlacement(display, center, organizerId, compactScale);
    }

    internal async Task<DesktopGridPlacement?> FindCurrentPositionedPlacementAsync(Guid organizerId, NativeMethods.RECT currentBounds)
    {
        OrganizerDefinition? organizer = State.Organizers.FirstOrDefault(item => item.Id == organizerId);
        if (organizer is null) return null;
        DisplayInfo display = DisplayPlacementService.ForBounds(currentBounds);
        double compactScale = organizer.CompactScale;
        DesktopGridSnapshot snapshot = await _desktopGrid.ReadSnapshotAsync(display);
        if (!snapshot.HasExplorerIconPositionsReady && DisplayPlacementService.HasSavedLocation(organizer.Position))
        {
            return null;
        }
        double scale = Math.Min(compactScale, DesktopGridService.CalculatePositionedCompactScale(snapshot));
        (_, _, int tileSize) = DesktopGridService.CalculatePositionedWindowSize(snapshot, scale);
        var center = new NativeMethods.POINT
        {
            X = currentBounds.Left + currentBounds.Width / 2,
            Y = currentBounds.Top + tileSize / 2
        };
        NativeMethods.RECT[] occupied = _windows.Values
            .Where(window => window.OrganizerId != organizerId && window.HasInitializedPlacementBounds)
            .Where(window => State.Organizers.FirstOrDefault(item => item.Id == window.OrganizerId) is
                { PlacementMode: OrganizerPlacementMode.Positioned, ContainerOrganizerId: null })
            .Select(window => window.CompactBounds)
            .Where(bounds => bounds.Width > 0 && bounds.Height > 0)
            .ToArray();
        return DesktopGridService.Find(snapshot, occupied, center, compactScale);
    }

    internal DesktopGridPlacement? FindCurrentPositionedPlacement(Guid organizerId, NativeMethods.RECT currentBounds)
    {
        DisplayInfo display = DisplayPlacementService.ForBounds(currentBounds);
        OrganizerDefinition organizer = State.Organizers.First(item => item.Id == organizerId);
        double compactScale = organizer.CompactScale;
        DesktopGridSnapshot snapshot = ReadGridSnapshot(display);
        if (!snapshot.HasExplorerIconPositionsReady && DisplayPlacementService.HasSavedLocation(organizer.Position))
        {
            return null;
        }
        double scale = Math.Min(compactScale, DesktopGridService.CalculatePositionedCompactScale(snapshot));
        (_, _, int tileSize) = DesktopGridService.CalculatePositionedWindowSize(snapshot, scale);
        var center = new NativeMethods.POINT
        {
            X = currentBounds.Left + currentBounds.Width / 2,
            Y = currentBounds.Top + tileSize / 2
        };
        return FindPositionedPlacement(display, center, organizerId, compactScale);
    }

    private bool TryCreateOrganizerReleasePlan(
        OrganizerDefinition container,
        out IReadOnlyList<OrganizerReleasePlacement> releasePlan,
        out string? error)
    {
        IReadOnlyList<OrganizerDefinition> children = OrganizerContainment.GetDirectChildren(State.Organizers, container.Id);
        if (children.Count == 0)
        {
            releasePlan = [];
            error = null;
            return true;
        }

        NativeMethods.RECT parentBounds = _windows.TryGetValue(container.Id, out MainWindow? parentWindow)
            ? parentWindow.CompactBounds
            : DisplayPlacementService.RestoreToDisplay(
                container.Position,
                DisplayPlacementService.GetDisplay(container.Position?.MonitorDevice),
                1,
                1);
        DisplayInfo display = DisplayPlacementService.ForBounds(parentBounds);
        var planned = new List<OrganizerReleasePlacement>(children.Count);
        OrganizerReleaseItem[] floatingItems = children
            .Where(child => child.PlacementMode == OrganizerPlacementMode.Floating)
            .Select(child =>
            {
                double nameScale = State.GlobalSettings.ResolveCompactNameScale(child.PlacementMode);
                int width = Math.Max(1, (int)Math.Round(
                    OrganizerLimits.CalculateCompactWindowWidthDip(child.CompactScale, nameScale) * display.Scale));
                int height = Math.Max(1, (int)Math.Round(
                    OrganizerLimits.CalculateCompactWindowHeightDip(child.CompactScale, nameScale) * display.Scale));
                return new OrganizerReleaseItem(child.Id, width, height);
            })
            .ToArray();
        IReadOnlyDictionary<Guid, NativeMethods.RECT> floatingBounds = OrganizerReleasePlanner.PlanFloating(
            parentBounds,
            display.Work,
            display.Scale,
            floatingItems);

        foreach (OrganizerDefinition child in children.Where(child => child.PlacementMode == OrganizerPlacementMode.Floating))
            planned.Add(new(child, floatingBounds[child.Id], null));

        OrganizerDefinition[] positionedChildren = children
            .Where(child => child.PlacementMode == OrganizerPlacementMode.Positioned)
            .ToArray();
        if (positionedChildren.Length == 0)
        {
            var floatingById = planned.ToDictionary(item => item.Organizer.Id);
            releasePlan = children.Select(child => floatingById[child.Id]).ToArray();
            error = null;
            return true;
        }

        DesktopGridSnapshot grid = ReadGridSnapshot(display);
        var occupied = _windows.Values
            .Where(window => window.OrganizerId != container.Id)
            .Where(window => State.Organizers.First(candidate => candidate.Id == window.OrganizerId) is
                { PlacementMode: OrganizerPlacementMode.Positioned, ContainerOrganizerId: null })
            .Select(window => window.CompactBounds)
            .ToList();
        var parentCenter = new NativeMethods.POINT
        {
            X = parentBounds.Left + parentBounds.Width / 2,
            Y = parentBounds.Top + parentBounds.Height / 2
        };
        foreach (OrganizerDefinition child in positionedChildren)
        {
            DesktopGridPlacement? placement = DesktopGridService.Find(
                grid,
                occupied,
                parentCenter,
                child.CompactScale);
            if (placement is null)
            {
                releasePlan = [];
                error = AppStrings.Get("OrganizerReleaseNoGridError");
                return false;
            }
            occupied.Add(placement.Bounds);
            planned.Add(new(child, placement.Bounds, placement.CompactScale));
        }

        var byId = planned.ToDictionary(item => item.Organizer.Id);
        releasePlan = children.Select(child => byId[child.Id]).ToArray();
        error = null;
        return true;
    }

    public async Task<TransferOutcome> DeleteOrganizerAsync(Guid id, OrganizerDeleteDisposition disposition)
    {
        if (!Enum.IsDefined(disposition)) throw new ArgumentOutOfRangeException(nameof(disposition));
        if (TransferQueue.IsActive) return new(string.Empty, null, TransferStatus.Failed, AppStrings.Get("TransferBeforeDelete"));
        OrganizerDefinition definition = State.Organizers.First(item => item.Id == id);
        if (!TryCreateOrganizerReleasePlan(definition, out IReadOnlyList<OrganizerReleasePlacement> releasePlan, out string? releaseError))
        {
            return new(
                AppPaths.ResolveStoragePath(definition),
                null,
                TransferStatus.Failed,
                releaseError ?? AppStrings.Get("OrganizerReleaseNoGridError"));
        }
        await CollapseContainedChildrenAsync(definition.Id);
        var legacyWindows = new List<(Guid Id, NoteWindow Window, bool WasVisible, bool WasTrayHidden)>();
        try
        {
            foreach (NoteDefinition note in definition.Notes)
            {
                if (!_noteWindows.TryGetValue(note.Id, out NoteWindow? noteWindow)) continue;
                bool wasVisible = await noteWindow.FlushAndHideForDragAsync();
                legacyWindows.Add((note.Id, noteWindow, wasVisible, _trayHiddenNotes.Contains(note.Id)));
            }
        }
        catch (Exception ex)
        {
            foreach (var item in legacyWindows.Where(item => item.WasVisible)) item.Window.RestoreAfterDrag();
            return new(AppPaths.ResolveStoragePath(definition), null, TransferStatus.Failed, ex.Message);
        }

        IReadOnlyDictionary<Guid, string> migratedPaths = await MigrateLegacyOrganizerNotesAsync(definition);
        foreach (var item in legacyWindows)
        {
            if (!migratedPaths.TryGetValue(item.Id, out string? path))
            {
                if (item.WasVisible) item.Window.RestoreAfterDrag();
                continue;
            }
            _noteWindows.Remove(item.Id);
            _trayHiddenNotes.Remove(item.Id);
            item.Window.ClosePermanentlyWithoutSave();
            await OpenExternalNoteAsync(path);
            if (!item.WasVisible && _externalNoteWindows.TryGetValue(path, out NoteWindow? migratedWindow))
            {
                migratedWindow.HideForTray();
                if (item.WasTrayHidden) _trayHiddenExternalNotes.Add(path);
            }
        }
        if (definition.Notes.Count > 0)
            return new(AppPaths.ResolveStoragePath(definition), null, TransferStatus.Failed, AppStrings.Get("DeleteLegacyNoteMigrationFailed"));

        string sourceRoot = Path.GetFullPath(AppPaths.ResolveStoragePath(definition));
        TransferOutcome outcome;
        if (disposition == OrganizerDeleteDisposition.MoveFolderToDesktop)
        {
            await _externalNoteOpenGate.WaitAsync();
            var movedNotes = new List<(string OldPath, NoteWindow Window, bool WasVisible, bool WasTrayHidden)>();
            var movedTodos = new List<(string OldPath, TodoWindow Window, bool WasVisible, bool WasTrayHidden)>();
            try
            {
            try
            {
                foreach ((string path, NoteWindow noteWindow) in _externalNoteWindows.Where(pair =>
                             OrganizerNoteRules.RebaseTopLevelPortablePath(sourceRoot, sourceRoot, pair.Key) is not null).ToArray())
                {
                    bool wasVisible = await noteWindow.FlushAndHideForDragAsync();
                    movedNotes.Add((path, noteWindow, wasVisible, _trayHiddenExternalNotes.Contains(path)));
                }
                foreach ((string path, TodoWindow todoWindow) in _externalTodoWindows.Where(pair =>
                             OrganizerNoteRules.RebaseTopLevelPortablePath(sourceRoot, sourceRoot, pair.Key) is not null).ToArray())
                {
                    bool wasVisible = await todoWindow.FlushAndHideForDragAsync();
                    movedTodos.Add((path, todoWindow, wasVisible, _trayHiddenExternalTodos.Contains(path)));
                }
            }
            catch (Exception ex)
            {
                foreach (var item in movedNotes.Where(item => item.WasVisible)) item.Window.RestoreAfterDrag();
                foreach (var item in movedTodos.Where(item => item.WasVisible)) item.Window.RestoreAfterDrag();
                return new(sourceRoot, null, TransferStatus.Failed, ex.Message);
            }

            var storage = new StorageService(
                sourceRoot,
                createIfMissing: false,
                ownedContainerPath: AppPaths.GetOwnedStorageContainer(definition),
                exportEmptyDirectory: !definition.StorageOwnedByApp);
            outcome = await TransferQueue.RunAsync(token => storage.ExportToDesktopAsync(definition.Name, null, token));
            if (outcome.Status != TransferStatus.Moved)
            {
                if (outcome is { Status: TransferStatus.CopiedSourceRetained, DestinationPath: not null })
                {
                    foreach (string oldPath in movedNotes.Select(item => item.OldPath).Concat(movedTodos.Select(item => item.OldPath)))
                    {
                        string? recovered = OrganizerNoteRules.RebaseTopLevelPortablePath(sourceRoot, outcome.DestinationPath, oldPath);
                        if (!File.Exists(oldPath) && recovered is not null && File.Exists(recovered))
                            RebindPortableWindowAfterMove(oldPath, recovered);
                    }
                }
                foreach (var item in movedNotes.Where(item => item.WasVisible)) item.Window.RestoreAfterDrag();
                foreach (var item in movedTodos.Where(item => item.WasVisible)) item.Window.RestoreAfterDrag();
                return outcome;
            }
            if (outcome.DestinationPath is not null)
            {
                string destinationRoot = Path.GetFullPath(outcome.DestinationPath);
                foreach (var item in movedNotes)
                {
                    string newPath = OrganizerNoteRules.ResolvePortablePathAfterMove(
                        sourceRoot,
                        destinationRoot,
                        item.OldPath,
                        moveSucceeded: true);
                    _externalNoteWindows.Remove(item.OldPath);
                    _externalNoteWindows[newPath] = item.Window;
                    _trayHiddenExternalNotes.Remove(item.OldPath);
                    if (item.WasTrayHidden) _trayHiddenExternalNotes.Add(newPath);
                    item.Window.RebindExternalPath(newPath);
                    if (item.WasVisible) item.Window.RestoreAfterDrag();
                }
                foreach (var item in movedTodos)
                {
                    string newPath = OrganizerNoteRules.ResolvePortablePathAfterMove(
                        sourceRoot,
                        destinationRoot,
                        item.OldPath,
                        moveSucceeded: true);
                    _externalTodoWindows.Remove(item.OldPath);
                    _externalTodoWindows[newPath] = item.Window;
                    _trayHiddenExternalTodos.Remove(item.OldPath);
                    if (item.WasTrayHidden) _trayHiddenExternalTodos.Add(newPath);
                    item.Window.RebindExternalPath(newPath);
                    if (item.WasVisible) item.Window.RestoreAfterDrag();
                }

                definition.StorageRelativePath = string.Empty;
                definition.StorageAbsolutePath = destinationRoot;
                definition.StorageOwnedByApp = false;
            }
            }
            finally
            {
                foreach (var item in movedNotes.Where(item => item.WasVisible))
                    try { item.Window.RestoreAfterDrag(); } catch (Exception ex) { AppLogger.Error("Restore exported note failed", ex); }
                foreach (var item in movedTodos.Where(item => item.WasVisible))
                    try { item.Window.RestoreAfterDrag(); } catch (Exception ex) { AppLogger.Error("Restore exported todo failed", ex); }
                _externalNoteOpenGate.Release();
            }
        }
        else
        {
            outcome = new(sourceRoot, sourceRoot, TransferStatus.Retained, AppStrings.Format("OrganizerDeletedFilesRetainedFormat", sourceRoot));
        }

        int stateIndex = State.Organizers.IndexOf(definition);
        OrganizerContainmentSnapshot containmentSnapshot = OrganizerContainment.Capture(State.Organizers);
        var positionSnapshot = releasePlan.ToDictionary(item => item.Organizer.Id, item => item.Organizer.Position);
        Guid? previousContainerId = definition.ContainerOrganizerId;
        OrganizerContainment.ReleaseDirectChildren(State.Organizers, definition.Id);
        foreach (OrganizerReleasePlacement placement in releasePlan)
            placement.Organizer.Position = DisplayPlacementService.Capture(placement.Bounds);
        OrganizerContainment.Detach(State.Organizers, definition.Id);
        State.Organizers.Remove(definition);
        try
        {
            await SaveStateAsync();
        }
        catch (Exception ex)
        {
            State.Organizers.Insert(Math.Max(0, stateIndex), definition);
            containmentSnapshot.Restore(State.Organizers);
            foreach (OrganizerReleasePlacement placement in releasePlan)
                placement.Organizer.Position = positionSnapshot[placement.Organizer.Id];
            if (outcome.Status == TransferStatus.Moved && outcome.DestinationPath is not null)
            {
                if (_windows.Remove(id, out MainWindow? staleWindow)) staleWindow.ClosePermanently();
                CreateWindow(definition);
            }
            return new(sourceRoot, outcome.DestinationPath, TransferStatus.Failed, ex.Message);
        }
        if (_windows.Remove(id, out MainWindow? window))
        {
            if (ReferenceEquals(_expandedWindow, window)) _expandedWindow = null;
            window.ClosePermanently();
        }
        foreach (OrganizerReleasePlacement placement in releasePlan)
        {
            if (!_windows.TryGetValue(placement.Organizer.Id, out MainWindow? childWindow)) continue;
            try
            {
                if (placement.RuntimeScale is double runtimeScale)
                    childWindow.MoveToPositionedPlacement(placement.Bounds, runtimeScale);
                else
                    childWindow.MoveToFloatingPlacement(placement.Bounds);
            }
            catch (Exception ex)
            {
                AppLogger.Error("父容器已删除，但子收纳窗位置刷新失败。", ex);
            }
        }
        if (previousContainerId is Guid previousStationId && _windows.TryGetValue(previousStationId, out MainWindow? previousStation))
            await previousStation.RefreshContainedOrganizerItemsAsync();
        RefreshLoadedSettings();
        return outcome;
    }

    public void RecreateStorage(Guid id)
    {
        if (_windows.TryGetValue(id, out MainWindow? window)) window.RecreateStorage();
        RefreshLoadedSettings(id);
    }

    internal bool UpdateGlobalTheme(
        ThemeTarget target,
        uint colorArgb,
        double transparency,
        double blurStrength,
        bool solidColorMode = false,
        double? solidOpacity = null,
        bool? fullyTransparent = null,
        GlassMaterialSettings? material = null)
    {
        GlobalSettings settings = State.GlobalSettings;
        ThemeValues previous = settings.GetTheme(target);
        ThemeValues theme = GlobalSettings.ResolveThemeUpdate(
            previous,
            colorArgb,
            transparency,
            blurStrength,
            solidColorMode,
            solidOpacity,
            fullyTransparent,
            material);
        if (previous == theme) return false;
        settings.SetTheme(target, theme);
        ThemeChanged?.Invoke(target);
        return true;
    }

    public async Task SetStartupAsync(bool enabled)
    {
        if (State.GlobalSettings.StartWithWindows == enabled) return;
        bool previous = State.GlobalSettings.StartWithWindows;
        StartupService.Apply(enabled);
        State.GlobalSettings.StartWithWindows = enabled;
        try
        {
            await SaveStateAsync();
        }
        catch
        {
            State.GlobalSettings.StartWithWindows = previous;
            StartupService.Apply(previous);
            throw;
        }
    }

    private void RefreshFolderContextMenuLabel()
    {
        try { DesktopContextMenu.UpdateLabelIfOwned(AppStrings.Get("DesktopMenuCommand")); }
        catch (Exception ex) { AppLogger.Error("无法更新桌面菜单文字。", ex); }
        try { FolderContextMenu.UpdateLabelIfOwned(AppStrings.Get("FolderMenuCommand")); }
        catch (Exception ex) { AppLogger.Error("无法更新文件夹右键菜单文字；可在系统设置中修复关联。", ex); }
    }

    public async Task SetDefaultStorageDirectoryAsync(string? path)
    {
        string? normalized = string.IsNullOrWhiteSpace(path) ? null : AppPaths.ValidateCustomStoragePath(path);
        string? previous = State.GlobalSettings.DefaultStorageDirectory;
        if (string.Equals(previous, normalized, StringComparison.OrdinalIgnoreCase)) return;
        State.GlobalSettings.DefaultStorageDirectory = normalized;
        try
        {
            await SaveStateAsync();
        }
        catch
        {
            State.GlobalSettings.DefaultStorageDirectory = previous;
            throw;
        }
        RefreshLoadedSettings();

    }

    public async Task SetLanguageAsync(AppLanguage language)
    {
        if (!Enum.IsDefined(language)) language = AppLanguage.ChineseSimplified;
        if (State.GlobalSettings.Language == language)
        {
            Console?.ApplyLanguage();
            return;
        }
        AppLanguage previous = State.GlobalSettings.Language;
        State.GlobalSettings.Language = language;
        AppStrings.SetLanguage(language);
        try
        {
            await SaveStateAsync();
        }
        catch
        {
            State.GlobalSettings.Language = previous;
            AppStrings.SetLanguage(previous);
            throw;
        }
        RefreshFolderContextMenuLabel();
        Console?.ApplyLanguage();
        foreach (MainWindow window in _windows.Values) window.ApplyLanguage();
        foreach (NoteWindow window in _noteWindows.Values) window.ApplyLanguage();
        foreach (NoteWindow window in _externalNoteWindows.Values) window.ApplyLanguage();
        foreach (TodoWindow window in _externalTodoWindows.Values) window.ApplyLanguage();
        _tray?.ApplyLanguage();
        RefreshLoadedSettings();

    }

    public async Task PrepareToExpandAsync(MainWindow source, Func<bool>? isCurrent = null)
    {
        if (isCurrent?.Invoke() == false) return;
        if (source.StaysExpanded) return;
        if (State.GlobalSettings.ExclusiveExpansion)
        {
            MainWindow[] unrelated = _windows.Values
                .Where(window => !ReferenceEquals(window, source) && window.IsExpanded && !window.StaysExpanded &&
                    !IsContainedParentChildPair(window, source) && !window.IsShellDragActive)
                .OrderBy(window => window.ContainerOrganizerId is null ? 1 : 0)
                .ToArray();
            foreach (MainWindow window in unrelated)
            {
                if (isCurrent?.Invoke() == false) return;
                await window.CollapseForPeerAsync();
            }
        }
        if (isCurrent?.Invoke() == false) return;
        _expandedWindow = source;
    }

    internal void RaiseActiveCompactOrganizerDrags(MainWindow target)
    {
        foreach (MainWindow source in _windows.Values.Where(window =>
                     !ReferenceEquals(window, target) && window.IsOrganizerDragVisualActive))
            source.RaiseActiveCompactOrganizerDrag();
    }

    internal async Task CollapseContainedChildrenAsync(Guid containerId, Func<bool>? isCurrent = null)
    {
        foreach (MainWindow child in _windows.Values.Where(window =>
                     window.OrganizerId != containerId &&
                     OrganizerContainment.IsAncestor(State.Organizers, containerId, window.OrganizerId) &&
                     window.IsExpanded).ToArray())
        {
            if (isCurrent?.Invoke() == false) return;
            await child.CollapseForPeerAsync();
        }
    }

    private IEnumerable<Guid> GetContainmentRefreshIds(IEnumerable<Guid?> seeds)
    {
        var result = new HashSet<Guid>();
        foreach (Guid? seed in seeds)
        {
            if (seed is not Guid id) continue;
            result.Add(id);
            foreach (Guid ancestorId in OrganizerContainment.GetAncestorIds(State.Organizers, id))
                result.Add(ancestorId);
        }
        return result;
    }

    private async Task RefreshContainmentParentsAsync(IEnumerable<Guid?> seeds)
    {
        foreach (Guid id in GetContainmentRefreshIds(seeds))
        {
            if (_windows.TryGetValue(id, out MainWindow? window))
                await window.RefreshContainedOrganizerItemsAsync();
        }
    }

    internal async Task ReconcileExclusiveExpansionAsync(MainWindow? preferred = null)
    {
        if (!State.GlobalSettings.ExclusiveExpansion) return;
        MainWindow? keep = preferred is { IsExpanded: true, StaysExpanded: false } ? preferred :
            _expandedWindow is { IsExpanded: true, StaysExpanded: false } ? _expandedWindow :
            _windows.Values.FirstOrDefault(window => window.IsExpanded && !window.StaysExpanded);
        _expandedWindow = keep;
        foreach (MainWindow window in _windows.Values.ToArray())
        {
            if (!ReferenceEquals(window, keep) && window.IsExpanded && !window.StaysExpanded && !window.IsShellDragActive &&
                (keep is null || !IsContainedParentChildPair(window, keep)))
                await window.CollapseForPeerAsync();
        }
    }

    public void NotifyCollapsed(MainWindow source)
    {
        if (!ReferenceEquals(_expandedWindow, source)) return;
        _expandedWindow = OrganizerContainment.GetAncestorIds(State.Organizers, source.OrganizerId)
            .Select(id => _windows.TryGetValue(id, out MainWindow? ancestor) && ancestor.IsExpanded && !ancestor.StaysExpanded ? ancestor : null)
            .FirstOrDefault(ancestor => ancestor is not null);
    }

    internal bool HasExpandedContainedChild(Guid containerId)
    {
        foreach (MainWindow window in _windows.Values)
        {
            if (window.IsExpanded && window.ContainerOrganizerId is not null && window.OrganizerId != containerId &&
                OrganizerContainment.IsAncestor(State.Organizers, containerId, window.OrganizerId)) return true;
        }
        return false;
    }

    internal bool ContainsExpandedContainedChildPoint(Guid containerId, NativeMethods.POINT point) =>
        _windows.Values.Any(window =>
            window.OrganizerId != containerId &&
            OrganizerContainment.IsAncestor(State.Organizers, containerId, window.OrganizerId) &&
            window.IsExpanded && window.ContainsScreenPoint(point));

    private bool IsContainedParentChildPair(MainWindow first, MainWindow second) =>
        OrganizerContainment.IsAncestor(State.Organizers, first.OrganizerId, second.OrganizerId) ||
        OrganizerContainment.IsAncestor(State.Organizers, second.OrganizerId, first.OrganizerId);

    internal bool IsOrganizerContainerDropTarget(MainWindow source, NativeMethods.POINT dropPoint) =>
        _windows.Values.Any(target =>
            !ReferenceEquals(target, source) &&
            !OrganizerContainment.IsAncestor(State.Organizers, source.OrganizerId, target.OrganizerId) &&
            target.TryGetOrganizerDropIndex(dropPoint, out _));

    internal bool IsOrganizerDragHoverTarget(MainWindow source, NativeMethods.POINT point) =>
        _organizerDragHoverSource == source && _organizerDragHoverTarget is not null &&
        (DragBoundaryMath.Contains(_organizerDragHoverBounds, point) ||
         _organizerDragHoverTarget.ContainsScreenPoint(point));

    internal void UpdateOrganizerDragHover(MainWindow source, NativeMethods.POINT point)
        => UpdateOrganizerDragHover(source, source.OrganizerId, point);

    internal void UpdateOrganizerDragHover(MainWindow source, Guid draggedOrganizerId, NativeMethods.POINT point)
    {
        if (ReferenceEquals(_organizerDragHoverSource, source) && _organizerDragHoverTarget is not null &&
            (DragBoundaryMath.Contains(_organizerDragHoverBounds, point) ||
             _organizerDragHoverTarget.ContainsScreenPoint(point)))
        {
            _organizerDragHoverTarget.UpdateIncomingDockGap(point, source);
            return;
        }

        MainWindow? target = _windows.Values.FirstOrDefault(candidate =>
            (!ReferenceEquals(candidate, source) || candidate.IsDock && draggedOrganizerId != source.OrganizerId) &&
            candidate.OrganizerId != draggedOrganizerId &&
            (OrganizerKinds.IsRegular(candidate.DefinitionPlacementMode) || candidate.IsDock) &&
            candidate.ContainerOrganizerId is null &&
            !OrganizerContainment.IsAncestor(State.Organizers, draggedOrganizerId, candidate.OrganizerId) &&
            (candidate.IsExpanded && candidate.ContainsScreenPoint(point) ||
             candidate.TryGetCompactDropBounds(out NativeMethods.RECT bounds) && DragBoundaryMath.Contains(bounds, point)));


        if (target is null)
        {
            EndOrganizerDragHover(source);
            return;
        }

        if (ReferenceEquals(_organizerDragHoverSource, source) &&
            ReferenceEquals(_organizerDragHoverTarget, target)) return;

        _organizerDragHoverTarget?.ClearIncomingDockGap(source);
        _organizerDragHoverHold?.Dispose();
        _organizerDragHoverHold = target.HoldIncomingDrop();
        _organizerDragHoverSource = source;
        _organizerDragHoverTarget = target;
        target.UpdateIncomingDockGap(point, source);
        _ = target.TryGetCompactDropBounds(out _organizerDragHoverBounds);
        _organizerDragHoverTask = target.IsDock ? Task.CompletedTask : target.ExpandForOrganizerDragAsync();
        _ = _organizerDragHoverTask.ContinueWith(
            _ => { }, TaskScheduler.Default);
    }

    internal async Task WaitForOrganizerDragHoverAsync(MainWindow source)
    {
        if (!ReferenceEquals(_organizerDragHoverSource, source)) return;
        Task? task = _organizerDragHoverTask;
        if (task is not null)
        {
            try { await task; }
            catch (Exception ex) { AppLogger.Error("收纳窗拖动悬停展开失败。", ex); }
        }
    }

    internal void EndOrganizerDragHover(MainWindow source)
    {
        if (!ReferenceEquals(_organizerDragHoverSource, source)) return;
        _organizerDragHoverTarget?.ClearIncomingDockGap(source);
        _organizerDragHoverHold?.Dispose();
        _organizerDragHoverHold = null;
        _organizerDragHoverSource = null;
        _organizerDragHoverTarget = null;
        _organizerDragHoverTask = null;
        _organizerDragHoverBounds = default;
    }

    internal async Task<bool> TryContainDraggedOrganizerAsync(MainWindow source, NativeMethods.POINT dropPoint)
    {
        OrganizerDefinition organizer = State.Organizers.First(item => item.Id == source.OrganizerId);
        if (source.IsExpanded ||
            organizer.PlacementMode is not (OrganizerPlacementMode.Floating or OrganizerPlacementMode.Positioned)) return false;
        foreach (MainWindow target in _windows.Values)
        {
            if (target.OrganizerId == organizer.Id ||
                OrganizerContainment.IsAncestor(State.Organizers, organizer.Id, target.OrganizerId)) continue;
            if (!target.TryGetOrganizerDropIndex(dropPoint, out int insertionIndex, out IconRowTarget? rowTarget)) continue;
            using var receivingDrop = target.HoldIncomingDrop();
            target.ClearIncomingDockGap(refresh: false);
            try { await MoveOrganizerToContainerAsync(organizer, target.OrganizerId, insertionIndex, rowTarget); }
            catch { await target.RefreshContainedOrganizerItemsAsync(); throw; }
            return true;
        }
        return false;
    }

    internal async Task<string?> FinishContainedOrganizerDragAsync(Guid organizerId, NativeMethods.POINT dropPoint)
    {
        OrganizerDefinition organizer = State.Organizers.First(item => item.Id == organizerId);
        _windows.TryGetValue(organizer.Id, out MainWindow? window);
        foreach (MainWindow target in _windows.Values)
        {
            if (target.OrganizerId == organizer.Id ||
                OrganizerContainment.IsAncestor(State.Organizers, organizer.Id, target.OrganizerId)) continue;
            if (!target.TryGetOrganizerDropIndex(dropPoint, out int insertionIndex, out IconRowTarget? rowTarget)) continue;
            using var receivingDrop = target.HoldIncomingDrop();
            target.ClearIncomingDockGap(refresh: false);
            try { await MoveOrganizerToContainerAsync(organizer, target.OrganizerId, insertionIndex, rowTarget); }
            catch { await target.RefreshContainedOrganizerItemsAsync(); throw; }
            return null;
        }

        Guid? previousContainerId = organizer.ContainerOrganizerId;
        if (previousContainerId is null) return null;
        DisplayInfo display = DisplayPlacementService.ForBounds(new NativeMethods.RECT
        {
            Left = dropPoint.X,
            Top = dropPoint.Y,
            Right = dropPoint.X + 1,
            Bottom = dropPoint.Y + 1
        });
        NativeMethods.RECT bounds;
        DesktopGridPlacement? positionedPlacement = null;
        if (organizer.PlacementMode == OrganizerPlacementMode.Positioned)
        {
            positionedPlacement = FindPositionedPlacement(display, dropPoint, organizer.Id, organizer.CompactScale);
            if (positionedPlacement is null) return AppStrings.Get("ContainedOrganizerNoGridError");
            bounds = positionedPlacement.Bounds;
        }
        else
        {
            double nameScale = State.GlobalSettings.ResolveCompactNameScale(organizer.PlacementMode);
            int width = Math.Max(1, (int)Math.Round(
                OrganizerLimits.CalculateCompactWindowWidthDip(organizer.CompactScale, nameScale) * display.Scale));
            int height = Math.Max(1, (int)Math.Round(
                OrganizerLimits.CalculateCompactWindowHeightDip(organizer.CompactScale, nameScale) * display.Scale));
            var desired = new NativeMethods.RECT
            {
                Left = dropPoint.X - width / 2,
                Top = dropPoint.Y - height / 2,
                Right = dropPoint.X - width / 2 + width,
                Bottom = dropPoint.Y - height / 2 + height
            };
            bounds = DisplayPlacementService.CalculateDraggedBounds(desired, dropPoint, dropPoint, display.Work);
        }

        OrganizerDefinition parent = State.Organizers.First(item => item.Id == previousContainerId);
        OrganizerContainmentSnapshot containmentSnapshot = OrganizerContainment.Capture(State.Organizers);
        WidgetPosition? previousPosition = organizer.Position;
        OrganizerContainment.Detach(State.Organizers, organizer.Id);
        organizer.Position = DisplayPlacementService.Capture(bounds);
        try
        {
            await SaveStateAsync();
        }
        catch (Exception ex)
        {
            containmentSnapshot.Restore(State.Organizers);
            organizer.Position = previousPosition;
            return AppStrings.Format("OrganizerContainerDropError", ex.Message);
        }

        if (window is not null)
        {
            try
            {
                if (positionedPlacement is not null) window.MoveToPositionedPlacement(bounds, positionedPlacement.CompactScale);
                else window.MoveToFloatingPlacement(bounds);
            }
            catch (Exception ex)
            {
                AppLogger.Error("收纳窗已拖回桌面，但窗口位置刷新失败。", ex);
            }
            finally
            {
                window.SetContained(false);
            }
        }
        try
        {
            await RefreshContainmentParentsAsync([parent.Id]);
            RefreshLoadedSettings(organizer.Id);
        }
        catch (Exception ex)
        {
            AppLogger.Error("收纳窗已拖回桌面，但界面刷新失败。", ex);
        }
        return null;
    }

    internal Task OpenContainedOrganizerAsync(Guid organizerId, NativeMethods.RECT anchor) =>
        _windows.TryGetValue(organizerId, out MainWindow? window)
            ? window.ExpandContainedAsync(anchor)
            : Task.CompletedTask;

    internal void UpdateContainedOrganizerDragPreview(Guid organizerId, NativeMethods.POINT cursor)
    {
        OrganizerDefinition? organizer = State.Organizers.FirstOrDefault(item => item.Id == organizerId);
        if (organizer?.ContainerOrganizerId is not Guid containerId ||
            !_windows.TryGetValue(containerId, out MainWindow? container) ||
            !_windows.TryGetValue(organizerId, out MainWindow? window)) return;
        window.MoveContainedDragPreview(cursor, container);
    }

    internal void ReconcileContainedOrganizer(Guid organizerId)
    {
        OrganizerDefinition? organizer = State.Organizers.FirstOrDefault(item => item.Id == organizerId);
        if (organizer is not null && _windows.TryGetValue(organizerId, out MainWindow? window))
            window.SetContained(organizer.ContainerOrganizerId is not null);
    }

    private async Task MoveOrganizerToContainerAsync(
        OrganizerDefinition organizer,
        Guid containerId,
        int insertionIndex,
        IconRowTarget? rowTarget)
    {
        OrganizerContainmentSnapshot snapshot = OrganizerContainment.Capture(State.Organizers);
        OrganizerContainmentMoveResult move = OrganizerContainment.TryMove(
            State.Organizers,
            organizer.Id,
            containerId,
            insertionIndex, rowTarget);
        if (!move.Succeeded) throw new InvalidOperationException(GetContainmentFailureMessage(move.Failure));
        try
        {
            await SaveStateAsync();
        }
        catch
        {
            snapshot.Restore(State.Organizers);
            throw;
        }

        if (_windows.TryGetValue(organizer.Id, out MainWindow? sourceWindow)) sourceWindow.SetContained(true);
        try
        {
            await RefreshContainmentParentsAsync([move.PreviousContainerId, containerId]);
            RefreshLoadedSettings(organizer.Id);
        }
        catch (Exception ex)
        {
            AppLogger.Error("收纳窗已移入容器，但界面刷新失败。", ex);
        }
    }

    private static string GetContainmentFailureMessage(OrganizerContainmentFailure failure) => failure switch
    {
        OrganizerContainmentFailure.SameOrganizer => AppStrings.Get("OrganizerContainmentSelfError"),
        OrganizerContainmentFailure.StationCannotBeContained => AppStrings.Get("OrganizerContainmentStationSourceError"),
        OrganizerContainmentFailure.DockCannotBeContained => AppStrings.Get("DockCannotBeContained"),
        OrganizerContainmentFailure.TargetIsDescendant => AppStrings.Get("OrganizerContainmentTargetContainedError"),
        _ => AppStrings.Get("OrganizerContainmentMissingError")
    };

    internal async Task<bool> TryMoveItemToPeerAsync(MainWindow source, string path, NativeMethods.POINT dropPoint)
    {
        MainWindow? target = _windows.Values.FirstOrDefault(window =>
            !ReferenceEquals(window, source) && window.ContainsScreenPoint(dropPoint));
        return target is not null && await target.ImportFromPeerAsync(path);
    }

    public void OpenConsole(Guid? organizerId = null)
    {
        _ = _dispatcher.TryEnqueue(() => ShowSettingsWindow(organizerId));
    }

    public void NotifyTransparencyFallback()
    {
        if (_transparencyNoticeShown) return;
        _transparencyNoticeShown = true;
        LogStatus("TuckPane", AppStrings.Get("TransparencyNotification"));
    }

    private DesktopGridPlacement? FindPositionedPlacement(
        DisplayInfo display,
        NativeMethods.POINT? desiredCenter,
        Guid excludeId,
        double compactScale)
    {
        DesktopGridSnapshot snapshot = ReadGridSnapshot(display);
        NativeMethods.RECT[] occupied = _windows.Values
            .Where(window => window.OrganizerId != excludeId && window.HasInitializedPlacementBounds)
            .Where(window => State.Organizers.First(item => item.Id == window.OrganizerId) is
                { PlacementMode: OrganizerPlacementMode.Positioned, ContainerOrganizerId: null })
            .Select(window => window.CompactBounds)
            .Where(bounds => bounds.Width > 0 && bounds.Height > 0)
            .ToArray();
        return DesktopGridService.Find(snapshot, occupied, desiredCenter, compactScale);
    }

    private bool NormalizePositionedPlacementsOnStartup()
    {
        IReadOnlyList<DisplayInfo> displays = DisplayPlacementService.GetDisplays();
        var occupied = new List<NativeMethods.RECT>();
        bool changed = false;
        foreach (OrganizerDefinition organizer in State.Organizers.Where(item =>
                     item.PlacementMode == OrganizerPlacementMode.Positioned && item.ContainerOrganizerId is null))
        {
            DisplayInfo display = DisplayPlacementService.ResolveDisplay(
                displays,
                organizer.Position?.MonitorId,
                organizer.Position?.MonitorDevice,
                out bool isFallback);
            if (isFallback)
            {
                // Preserve saved monitor position while its physical monitor is offline at startup.
                continue;
            }
            if (DisplayPlacementService.BackfillMonitorIdentity(organizer.Position, display, isFallback: false))
            {
                changed = true;
            }
            DesktopGridSnapshot snapshot = ReadGridSnapshot(display);
            if (!snapshot.HasExplorerIconPositionsReady &&
                DisplayPlacementService.HasSavedLocation(organizer.Position))
            {
                // Early --startup before Explorer populates desktop icons: keep saved position intact.
                continue;
            }
            double scale = Math.Min(
                organizer.CompactScale,
                DesktopGridService.CalculatePositionedCompactScale(snapshot));
            (int width, int height, int tileSize) = DesktopGridService.CalculatePositionedWindowSize(snapshot, scale);
            NativeMethods.RECT desired = DisplayPlacementService.RestoreToDisplay(organizer.Position, display, width, height);
            var center = new NativeMethods.POINT
            {
                X = desired.Left + desired.Width / 2,
                Y = desired.Top + tileSize / 2
            };
            DesktopGridPlacement? placement = DesktopGridService.Find(
                snapshot,
                occupied,
                center,
                organizer.CompactScale);
            if (placement is null)
            {
                occupied.Add(desired);
                continue;
            }
            occupied.Add(placement.Bounds);
            if (!RectsEqual(desired, placement.Bounds))
            {
                changed = true;
                organizer.Position = DisplayPlacementService.Capture(placement.Bounds);
            }
        }
        return changed;
    }

    private bool NormalizeStationPlacementsOnStartup()
    {
        IReadOnlyList<DisplayInfo> displays = DisplayPlacementService.GetDisplays();
        bool changed = false;
        foreach (OrganizerDefinition organizer in State.Organizers.Where(item => item.PlacementMode == OrganizerPlacementMode.Station))
        {
            DisplayInfo display = DisplayPlacementService.ResolveDisplay(
                displays,
                organizer.Position?.MonitorId,
                organizer.Position?.MonitorDevice,
                out bool isFallback);
            if (isFallback)
            {
                // Preserve saved station position while its physical monitor is offline.
                continue;
            }
            if (DisplayPlacementService.BackfillMonitorIdentity(organizer.Position, display, isFallback: false))
            {
                changed = true;
            }
            WidgetPosition normalized = DisplayPlacementService.Capture(
                DisplayPlacementService.CalculateStationAnchor(display, organizer.DockEdge, organizer.Position));
            if (!PositionsEqual(organizer.Position, normalized))
            {
                changed = true;
                organizer.Position = normalized;
            }
        }
        return changed;
    }

    private static bool PositionsEqual(WidgetPosition? first, WidgetPosition second) =>
        first is not null &&
        string.Equals(first.MonitorDevice, second.MonitorDevice, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(first.MonitorId ?? string.Empty, second.MonitorId ?? string.Empty, StringComparison.OrdinalIgnoreCase) &&
        Math.Abs(first.XDip - second.XDip) < .01 && Math.Abs(first.YDip - second.YDip) < .01;

    private DesktopGridSnapshot ReadGridSnapshot(DisplayInfo display)
    {
        DesktopGridSnapshot snapshot = _desktopGrid.ReadSnapshot(display);
        if (!snapshot.ExplorerPositionsAvailable && !_gridFallbackNoticeShown)
        {
            _gridFallbackNoticeShown = true;
            LogStatus("TuckPane", AppStrings.Get("GridFallbackMessage"));
        }
        return snapshot;
    }

    private static bool RectsEqual(NativeMethods.RECT first, NativeMethods.RECT second) =>
        first.Left == second.Left && first.Top == second.Top && first.Right == second.Right && first.Bottom == second.Bottom;

    private static void TryDeleteEmptyCreatedStorage(string path)
    {
        try
        {
            if (Directory.Exists(path) && !Directory.EnumerateFileSystemEntries(path).Any()) Directory.Delete(path);
        }
        catch (Exception ex)
        {
            AppLogger.Error($"无法回滚空的收纳目录：{path}", ex);
        }
    }

    public async Task SetUniformCompactScaleEnabledAsync(OrganizerPlacementMode mode, bool enabled)
    {
        (bool previousEnabled, double previousScale) = GetUniformCompactScaleSetting(mode);
        if (previousEnabled == enabled) return;
        List<(OrganizerDefinition Definition, NativeMethods.RECT Bounds, double RuntimeScale)> snapshots =
            CaptureCompactScaleSnapshots(mode);
        string? error = ApplyUniformCompactScaleSetting(mode, enabled, previousScale, snapshots);
        if (error is not null) throw new InvalidOperationException(error);
        try
        {
            await SaveStateAsync();
        }
        catch
        {
            RestoreUniformCompactScaleSetting(mode, previousEnabled, previousScale, snapshots);
            throw;
        }
    }

    internal string? ApplyUniformCompactScale(OrganizerPlacementMode mode, double scale)
    {
        (bool enabled, _) = GetUniformCompactScaleSetting(mode);
        return ApplyUniformCompactScaleSetting(mode, enabled, scale, CaptureCompactScaleSnapshots(mode));
    }

    internal List<(OrganizerDefinition Definition, NativeMethods.RECT Bounds, double RuntimeScale)> CaptureUniformCompactScaleSnapshots(
        OrganizerPlacementMode mode) =>
        CaptureCompactScaleSnapshots(mode);

    internal void RestoreUniformCompactScale(
        OrganizerPlacementMode mode,
        double scale,
        IReadOnlyList<(OrganizerDefinition Definition, NativeMethods.RECT Bounds, double RuntimeScale)> snapshots)
    {
        (bool enabled, _) = GetUniformCompactScaleSetting(mode);
        RestoreUniformCompactScaleSetting(mode, enabled, scale, snapshots);
    }

    private string? ApplyUniformCompactScaleSetting(
        OrganizerPlacementMode mode,
        bool enabled,
        double scale,
        IReadOnlyList<(OrganizerDefinition Definition, NativeMethods.RECT Bounds, double RuntimeScale)> snapshots)
    {
        (bool previousEnabled, double previousScale) = GetUniformCompactScaleSetting(mode);
        SetUniformCompactScaleSetting(mode, enabled, scale);
        if (!enabled) return null;

        try
        {
            foreach (var snapshot in snapshots)
            {
                OrganizerDefinition current = State.Organizers.First(item => item.Id == snapshot.Definition.Id);
                OrganizerDefinition edited = OrganizerInteractionMath.CopySettings(current, current.Name);
                edited.Id = current.Id;
                edited.CompactScale = State.GlobalSettings.ResolveCompactScale(mode, current.CompactScale);
                string? error = ApplyOrganizerRuntime(edited, OrganizerVisualChange.CompactScale);
                if (error is null) continue;
                RestoreUniformCompactScaleSetting(mode, previousEnabled, previousScale, snapshots);
                return error;
            }
        }
        catch (Exception ex)
        {
            RestoreUniformCompactScaleSetting(mode, previousEnabled, previousScale, snapshots);
            AppLogger.Error("无法批量应用统一入口大小。", ex);
            return ex.Message;
        }
        return null;
    }

    private void RestoreUniformCompactScaleSetting(
        OrganizerPlacementMode mode,
        bool enabled,
        double scale,
        IReadOnlyList<(OrganizerDefinition Definition, NativeMethods.RECT Bounds, double RuntimeScale)> snapshots)
    {
        SetUniformCompactScaleSetting(mode, enabled, scale);
        foreach (var snapshot in snapshots)
        {
            OrganizerDefinition current = State.Organizers.First(item => item.Id == snapshot.Definition.Id);
            current.CompactScale = snapshot.Definition.CompactScale;
            current.Position = snapshot.Definition.Position;
            if (!_windows.TryGetValue(current.Id, out MainWindow? window)) continue;
            try
            {
                if (mode == OrganizerPlacementMode.Positioned)
                {
                    window.MoveToPositionedPlacement(snapshot.Bounds, snapshot.RuntimeScale);
                }
                else
                {
                    window.MoveToFloatingPlacement(snapshot.Bounds);
                }
            }
            catch (Exception ex)
            {
                AppLogger.Error("无法回滚统一入口大小。", ex);
            }
        }
    }

    private (bool Enabled, double Scale) GetUniformCompactScaleSetting(OrganizerPlacementMode mode) => mode switch
    {
        OrganizerPlacementMode.Floating => (
            State.GlobalSettings.UseUniformFloatingCompactScale,
            State.GlobalSettings.UniformFloatingCompactScale),
        OrganizerPlacementMode.Positioned => (
            State.GlobalSettings.UseUniformPositionedCompactScale,
            State.GlobalSettings.UniformPositionedCompactScale),
        _ => throw new ArgumentOutOfRangeException(nameof(mode))
    };

    private void SetUniformCompactScaleSetting(OrganizerPlacementMode mode, bool enabled, double scale)
    {
        scale = GlobalSettings.NormalizeCompactScale(mode, scale);
        switch (mode)
        {
            case OrganizerPlacementMode.Floating:
                State.GlobalSettings.UseUniformFloatingCompactScale = enabled;
                State.GlobalSettings.UniformFloatingCompactScale = scale;
                break;
            case OrganizerPlacementMode.Positioned:
                State.GlobalSettings.UseUniformPositionedCompactScale = enabled;
                State.GlobalSettings.UniformPositionedCompactScale = scale;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(mode));
        }
    }

    internal void ApplyNameScales(double compactScale, double expandedScale)
    {
        compactScale = GlobalSettings.NormalizeCompactNameScale(compactScale);
        expandedScale = GlobalSettings.NormalizeCompactNameScale(expandedScale);
        State.GlobalSettings.UniformFloatingCompactNameScale = compactScale;
        State.GlobalSettings.ExpandedNameScale = expandedScale;
        foreach (OrganizerDefinition organizer in State.Organizers.Where(item =>
                     item.PlacementMode is OrganizerPlacementMode.Floating or OrganizerPlacementMode.Positioned))
            if (_windows.TryGetValue(organizer.Id, out MainWindow? window)) window.ApplyDefinition(OrganizerVisualChange.NameScale);
    }

    private List<(OrganizerDefinition Definition, NativeMethods.RECT Bounds, double RuntimeScale)> CaptureCompactScaleSnapshots(
        OrganizerPlacementMode mode) => State.Organizers
        .Where(item => item.PlacementMode == mode)
        .Select(item =>
        {
            OrganizerDefinition snapshot = OrganizerInteractionMath.CopySettings(item, item.Name);
            snapshot.Id = item.Id;
            snapshot.Position = item.Position is null ? null : new WidgetPosition
            {
                MonitorDevice = item.Position.MonitorDevice,
                MonitorId = item.Position.MonitorId,
                XDip = item.Position.XDip,
                YDip = item.Position.YDip,
                SavedWorkAreaWidthDip = item.Position.SavedWorkAreaWidthDip,
                SavedWorkAreaHeightDip = item.Position.SavedWorkAreaHeightDip
            };
            NativeMethods.RECT bounds = _windows.TryGetValue(item.Id, out MainWindow? window)
                ? window.CompactBounds
                : default;
            return (snapshot, bounds, window?.AppliedCompactScale ?? item.CompactScale);
        })
        .ToList();

    public async Task SetCollapseOnOutsideClickAsync(bool enabled)
    {
        if (State.GlobalSettings.CollapseOnOutsideClick == enabled) return;
        State.GlobalSettings.CollapseOnOutsideClick = enabled;
        try
        {
            await SaveStateAsync();
        }
        catch
        {
            State.GlobalSettings.CollapseOnOutsideClick = !enabled;
            throw;
        }
        foreach (MainWindow window in _windows.Values) window.ApplyOutsideClickSetting();
    }

    public async Task SetNoteAlwaysOnTopAsync(bool enabled)
    {
        if (State.GlobalSettings.NoteAlwaysOnTop == enabled) return;
        State.GlobalSettings.NoteAlwaysOnTop = enabled;
        try
        {
            await SaveStateAsync();
        }
        catch
        {
            State.GlobalSettings.NoteAlwaysOnTop = !enabled;
            throw;
        }
        foreach (NoteWindow window in _noteWindows.Values.Concat(_externalNoteWindows.Values))
            window.ApplyAlwaysOnTopSetting();
        foreach (TodoWindow window in _externalTodoWindows.Values)
            window.ApplyAlwaysOnTopSetting();
    }

    public async Task SetEdgeGlowEnabledAsync(bool enabled)
    {
        if (State.GlobalSettings.EdgeGlowEnabled == enabled) return;
        bool previous = State.GlobalSettings.EdgeGlowEnabled;
        State.GlobalSettings.EdgeGlowEnabled = enabled;
        try
        {
            await SaveStateAsync();
        }
        catch
        {
            State.GlobalSettings.EdgeGlowEnabled = previous;
            throw;
        }
        ThemeChanged?.Invoke(null);
    }

    public async Task SetExclusiveExpansionAsync(bool enabled)
    {
        if (State.GlobalSettings.ExclusiveExpansion == enabled)
        {
            if (enabled) await ReconcileExclusiveExpansionAsync();
            return;
        }
        State.GlobalSettings.ExclusiveExpansion = enabled;
        try
        {
            await SaveStateAsync();
        }
        catch
        {
            State.GlobalSettings.ExclusiveExpansion = !enabled;
            throw;
        }
        if (enabled) await ReconcileExclusiveExpansionAsync();
    }

    public async Task SetExpandOnHoverAsync(bool enabled)
    {
        if (State.GlobalSettings.ExpandOnHover == enabled) return;
        State.GlobalSettings.ExpandOnHover = enabled;
        try
        {
            await SaveStateAsync();
        }
        catch
        {
            State.GlobalSettings.ExpandOnHover = !enabled;
            throw;
        }
        foreach (MainWindow window in _windows.Values) window.RefreshPerformanceSettings();
    }

    public async Task SetCollapseOnPointerLeaveAsync(bool enabled)
    {
        if (State.GlobalSettings.CollapseOnPointerLeave == enabled) return;
        State.GlobalSettings.CollapseOnPointerLeave = enabled;
        try
        {
            await SaveStateAsync();
        }
        catch
        {
            State.GlobalSettings.CollapseOnPointerLeave = !enabled;
            throw;
        }
        foreach (MainWindow window in _windows.Values) window.RefreshPerformanceSettings();
    }

    public async Task SetPerformanceProfileAsync(PerformanceProfile profile)
    {
        if (!Enum.IsDefined(profile)) profile = PerformanceProfile.Balanced;
        if (State.GlobalSettings.PerformanceProfile == profile) return;
        PerformanceProfile previous = State.GlobalSettings.PerformanceProfile;
        State.GlobalSettings.PerformanceProfile = profile;
        try
        {
            await SaveStateAsync();
        }
        catch
        {
            State.GlobalSettings.PerformanceProfile = previous;
            throw;
        }
        foreach (MainWindow window in _windows.Values) window.RefreshPerformanceSettings();
    }

    public async Task SetWindowAlignmentEnabledAsync(bool enabled)
    {
        if (State.GlobalSettings.WindowAlignmentEnabled == enabled) return;
        State.GlobalSettings.WindowAlignmentEnabled = enabled;
        try
        {
            await SaveStateAsync();
        }
        catch
        {
            State.GlobalSettings.WindowAlignmentEnabled = !enabled;
            throw;
        }
        foreach (MainWindow window in _windows.Values) window.RefreshWindowAlignmentSetting();
    }

    public void SetHoverDelays(
        int hoverExpandDelayMs,
        int pointerLeaveCollapseDelayMs,
        int stationPointerLeaveCollapseDelayMs)
    {
        State.GlobalSettings.HoverExpandDelayMs = GlobalSettings.NormalizeHoverDelayMs(hoverExpandDelayMs);
        State.GlobalSettings.PointerLeaveCollapseDelayMs = GlobalSettings.NormalizeHoverDelayMs(pointerLeaveCollapseDelayMs);
        State.GlobalSettings.StationPointerLeaveCollapseDelayMs = GlobalSettings.NormalizeHoverDelayMs(
            stationPointerLeaveCollapseDelayMs);
        foreach (MainWindow window in _windows.Values) window.RefreshHoverDelays();
    }

    public void SetStationActivation(int distanceDip, int hoverExpandDelayMs)
    {
        State.GlobalSettings.StationActivationDistanceDip =
            GlobalSettings.NormalizeStationActivationDistanceDip(distanceDip);
        State.GlobalSettings.StationHoverExpandDelayMs =
            GlobalSettings.NormalizeStationHoverExpandDelayMs(hoverExpandDelayMs);
        foreach (MainWindow window in _windows.Values) window.RefreshHoverDelays();
    }

    private string LifecycleWindowCounts() =>
        $"organizers={_windows.Count} notes={_noteWindows.Count + _externalNoteWindows.Count} " +
        $"todos={_externalTodoWindows.Count} exiting={_exitPreparation.IsActive}";

    private async Task PersistStateBeforeExitAsync(bool forUpdate)
    {
        MainWindow[] pending = _windows.Values.Where(window => window.SuspendInteractionSaveForExit()).ToArray();
        try
        {
            await _stateStore.WaitForPendingSavesAsync().WaitAsync(TimeSpan.FromSeconds(5));
            if (forUpdate || pending.Length > 0)
            {
                await SaveStateAsync();
                await _stateStore.WaitForPendingSavesAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }
        }
        catch
        {
            foreach (MainWindow window in pending) window.RestoreInteractionSaveAfterExitFailure();
            throw;
        }
    }

    public Task ExitAsync(string source = "app") => ExitCoreAsync(source, null);
    internal Task<bool> ExitForUpdateAsync(Func<Task> handoff) => ExitCoreAsync("update", handoff);
    private async Task<bool> ExitCoreAsync(string source, Func<Task>? handoff)
    {
        using ExitPreparation.Attempt? attempt = _exitPreparation.TryBegin(TransferQueue);
        if (attempt is null) return false;
        IsPreparingUpdate = handoff is not null;
        UpdateWindowInput? frozen = null;
        try
        {
        AppLogger.Lifecycle("exit-begin", $"source={source} {LifecycleWindowCounts()}");
        if (TransferQueue.IsActive && !await ConfirmCancelActiveTransferForExitAsync())
        {
            AppLogger.Lifecycle("exit-cancelled", $"source={source} reason=transfer-confirmation");
            return false;
        }
        if (!await attempt.WaitForTransfersAsync(TimeSpan.FromSeconds(5)))
        {
            AppLogger.Record(DiagnosticArea.Lifecycle, DiagnosticStage.Failed, exception: new TimeoutException());
            EnsureSettingsWindow().ShowExitPending();
            return false;
        }
        // Release active resize sessions before any save waits for their final values.
        foreach (MainWindow window in _windows.Values.ToArray()) window.FinishResizeForExit();
        if (handoff is not null)
        {
            IEnumerable<Window> opened = _windows.Values.Cast<Window>().Concat(_noteWindows.Values)
                .Concat(_externalNoteWindows.Values).Concat(_externalTodoWindows.Values);
            if (Console is { } settings) opened = opened.Append(settings);
            frozen = new UpdateWindowInput(opened.Distinct());
            await _externalNoteOpenGate.WaitAsync();
            _externalNoteOpenGate.Release();
        }
        if (Console is { } placementSettings) await placementSettings.FlushPendingPlacementAsync();
        if (Console is { } openSettings && !await openSettings.FlushPendingThemeSaveAsync())
        {
            AppLogger.Lifecycle("exit-cancelled", $"source={source} reason=theme-save");
            return false;
        }
        if (Console is { } managing && !await managing.FlushPendingManageChangesAsync())
        {
            AppLogger.Lifecycle("exit-cancelled", $"source={source} reason=manage-save");
            managing.ShowAndActivate();
            return false;
        }
        if (!await FlushStandaloneDockChangesAsync())
        {
            if (Console is { } activeSettings) activeSettings.ShowExitPending();
            else _ = ShowStandaloneDockWarningAsync(AppStrings.Get("ExitPendingTitle"), AppStrings.Get("ExitPendingMessage"));
            return false;
        }

        NoteWindow[] noteWindows = _noteWindows.Values
            .Concat(_externalNoteWindows.Values)
            .Distinct()
            .ToArray();
        foreach (NoteWindow window in noteWindows)
        {
            if (await window.FlushForExitAsync()) continue;
            AppLogger.Lifecycle("exit-cancelled", $"source={source} reason=note-save");
            window.ShowAndActivate();
            return false;
        }
        TodoWindow[] todoWindows = _externalTodoWindows.Values.Distinct().ToArray();
        foreach (TodoWindow window in todoWindows)
        {
            if (await window.FlushForExitAsync()) continue;
            AppLogger.Lifecycle("exit-cancelled", $"source={source} reason=todo-save");
            window.ShowAndActivate();
            return false;
        }

        await DismissStandaloneDockWarningAsync();
        await PersistStateBeforeExitAsync(handoff is not null);
        if (handoff is not null) await handoff();
        AppLogger.Lifecycle("exit-commit", $"source={source} {LifecycleWindowCounts()}");
        attempt.Commit();
        Updates.Dispose();
        ShellLauncher.Dispose();
        IconCache.Dispose();
        _organizerDragHoverHold?.Dispose();
        _organizerDragHoverHold = null;
        foreach (NoteWindow window in noteWindows) window.ClosePermanentlyWithoutSave();
        foreach (TodoWindow window in todoWindows) window.ClosePermanentlyWithoutSave();
        _noteWindows.Clear();
        _externalNoteWindows.Clear();
        _externalTodoWindows.Clear();
        foreach (MainWindow window in _windows.Values.ToArray()) window.ClosePermanently();
        _windows.Clear();
        _displayChangeDebounceTimer?.Stop();
        DisposePointerPolling();
        DisposeDockRunningState();
        _tray?.Dispose();
        CloseSettingsAndResidentOwner();
        try { await AppLogger.FlushAsync().WaitAsync(TimeSpan.FromSeconds(2)); }
        catch (TimeoutException) { }
        AppLogger.Lifecycle("exit-application", $"source={source}");
        Application.Current.Exit();
        return true;
        }
        catch (Exception ex)
        {
            AppLogger.Error("Exit preparation failed", ex);
            if (attempt.IsCommitted) Application.Current.Exit();
            else if (handoff is not null) throw;
            else
            {
                try { EnsureSettingsWindow().ShowExitPending(); }
                catch (Exception error) { StartupFailure.Show(error); }
            }
            return attempt.IsCommitted;
        }
        finally
        {
            if (!attempt.IsCommitted)
            {
                IsPreparingUpdate = false;
                frozen?.Dispose();
            }
        }
    }

    internal void QueueDisplayTopologyRefresh()
    {
        if (IsPreparingUpdate || _exitPreparation.IsActive) return;
        _ = _dispatcher.TryEnqueue(() =>
        {
            if (IsPreparingUpdate || _exitPreparation.IsActive) return;
            if (_displayChangeDebounceTimer is null)
            {
                _displayChangeDebounceTimer = _dispatcher.CreateTimer();
                _displayChangeDebounceTimer.Interval = TimeSpan.FromMilliseconds(250);
                _displayChangeDebounceTimer.IsRepeating = false;
                _displayChangeDebounceTimer.Tick += (_, _) => HandleDisplayTopologyChanged();
            }
            _displayChangeDebounceTimer.Stop();
            _displayChangeDebounceTimer.Start();
        });
    }

    private void HandleDisplayTopologyChanged()
    {
        if (IsPreparingUpdate || _exitPreparation.IsActive) return;
        DisplayPlacementService.InvalidateDisplayCache();
        _desktopGrid.InvalidateCache();
        _ = DisplayPlacementService.GetDisplays(forceRefresh: true);
        foreach (MainWindow window in _windows.Values.ToArray())
        {
            window.HandleDisplayTopologyChanged();
        }
        Console?.HandleDisplayTopologyChanged();
        QueueUnifiedExpandedDisplayRefresh();
    }

    private void HandleTaskbarRecreated()
    {
        if (IsPreparingUpdate || _exitPreparation.IsActive) return;
        _ = _dispatcher.TryEnqueue(() =>
        {
            if (IsPreparingUpdate || _exitPreparation.IsActive) return;
            _desktopGrid.InvalidateCache();
            foreach (MainWindow window in _windows.Values.ToArray())
            {
                window.HandleTaskbarRecreated();
            }
            QueueDisplayTopologyRefresh();
        });
    }

    private void FlushStateForSystemShutdown()
    {
        try
        {
            AppLogger.Lifecycle("session-end-flush-begin", LifecycleWindowCounts());
            foreach (MainWindow window in _windows.Values.ToArray())
            {
                window.FinishResizeForExit(saveAsync: false);
                window.CommitUnifiedWheelEdit();
                _ = window.SuspendInteractionSaveForExit();
            }
            Console?.FlushPlacementSync();
            _standaloneDockSaveTimer?.Stop();
            foreach (NoteWindow note in _noteWindows.Values.Concat(_externalNoteWindows.Values).Distinct().ToArray())
            {
                note.FlushSyncForSessionEnd();
            }
            foreach (TodoWindow todo in _externalTodoWindows.Values.Distinct().ToArray())
            {
                todo.FlushSyncForSessionEnd();
            }
            _stateStore.SaveImmediateSync(State);
            AppLogger.Lifecycle("session-end-flush-done", LifecycleWindowCounts());
        }
        catch (Exception ex)
        {
            AppLogger.Error("Synchronous session-end state flush failed.", ex);
        }
    }

    private void CreateWindow(OrganizerDefinition organizer)
    {
        if (IsPreparingUpdate) return;
        var window = new MainWindow(this, organizer);
        window.InitializeHostWindow();
        _windows.Add(organizer.Id, window);
        if (organizer.PlacementMode == OrganizerPlacementMode.Station)
        {
            _ = window.InitializeAsync();
            window.SetVisible(true);
        }
        else if (organizer.ContainerOrganizerId is not null)
        {
            window.SetContained(true);
            _ = window.InitializeAsync();
        }
        else
        {
            window.Activate();
        }
    }

    private void HandleTrayCommand(TrayCommand command)
    {
        _ = _dispatcher.TryEnqueue(async () =>
        {
            if (IsPreparingUpdate) return;
            try
            {
                switch (command)
                {
                    case TrayCommand.OpenConsole:
                        OpenConsole();
                        break;
                    case TrayCommand.ShowAll:
                        foreach (MainWindow window in _windows.Values) window.SetVisible(true);
                    foreach (Guid noteId in _trayHiddenNotes.ToArray())
                    {
                        if (_noteWindows.TryGetValue(noteId, out NoteWindow? noteWindow)) noteWindow.RestoreFromTray();
                    }
                    _trayHiddenNotes.Clear();
                    foreach (string path in _trayHiddenExternalNotes.ToArray())
                    {
                        if (_externalNoteWindows.TryGetValue(path, out NoteWindow? noteWindow)) noteWindow.RestoreFromTray();
                    }
                    _trayHiddenExternalNotes.Clear();
                    foreach (string path in _trayHiddenExternalTodos.ToArray())
                    {
                        if (_externalTodoWindows.TryGetValue(path, out TodoWindow? todoWindow)) todoWindow.RestoreFromTray();
                    }
                    _trayHiddenExternalTodos.Clear();
                        break;
                    case TrayCommand.HideAll:
                        foreach (MainWindow window in _windows.Values) window.SetVisible(false);
                    _trayHiddenNotes.Clear();
                    foreach ((Guid noteId, NoteWindow noteWindow) in _noteWindows)
                    {
                        if (!noteWindow.IsVisible) continue;
                        _trayHiddenNotes.Add(noteId);
                        noteWindow.HideForTray();
                    }
                    _trayHiddenExternalNotes.Clear();
                    foreach ((string path, NoteWindow noteWindow) in _externalNoteWindows)
                    {
                        if (!noteWindow.IsVisible) continue;
                        _trayHiddenExternalNotes.Add(path);
                        noteWindow.HideForTray();
                    }
                    _trayHiddenExternalTodos.Clear();
                    foreach ((string path, TodoWindow todoWindow) in _externalTodoWindows)
                    {
                        if (!todoWindow.IsVisible) continue;
                        _trayHiddenExternalTodos.Add(path);
                        todoWindow.HideForTray();
                    }
                        break;
                    case TrayCommand.ToggleStartup:
                        await SetStartupAsync(!State.GlobalSettings.StartWithWindows);
                        RefreshLoadedSettings();
                        break;
                    case TrayCommand.CancelTransfer:
                        TransferQueue.CancelCurrent();
                        break;
                    case TrayCommand.Exit:
                        await ExitAsync("tray");
                        break;
                }
            }
            catch (Exception ex)
            {
                AppLogger.Error($"托盘命令处理失败：{command}", ex);
                if (command == TrayCommand.Exit)
                    AppLogger.Lifecycle("exit-failed", $"source=tray type={ex.GetType().FullName} hresult=0x{ex.HResult:X8}");
            }
        });
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _feedbackDisposed = true;
        AppLogger.Lifecycle("host-dispose", LifecycleWindowCounts());
        _displayChangeDebounceTimer?.Stop();
        _organizerDragHoverHold?.Dispose();
        _organizerDragHoverHold = null;
        DisposePointerPolling();
        DisposeDockRunningState();
        Updates?.Dispose();
        ShellLauncher.Dispose();
        IconCache.Dispose();
        _tray?.Dispose();
        foreach (NoteWindow window in _noteWindows.Values) _ = window.ClosePermanentlyAsync();
        foreach (NoteWindow window in _externalNoteWindows.Values) _ = window.ClosePermanentlyAsync();
        foreach (TodoWindow window in _externalTodoWindows.Values) _ = window.ClosePermanentlyAsync();
        foreach (MainWindow window in _windows.Values) window.ClosePermanently();
        CloseSettingsAndResidentOwner();
    }
}


