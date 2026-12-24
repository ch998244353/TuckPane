using System.Text.Json;
using TuckPane.Core;
using TuckPane.Models;

namespace TuckPane.Services;

public sealed class StateStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly SemaphoreSlim _saveGate = new(1, 1);
    private readonly SemaphoreSlim _diskIoGate = new(1, 1);
    private readonly object _saveRequestsGate = new();
    private TaskCompletionSource? _saveRequestsIdle;
    private CoalescedSaveBatch? _coalescedBatch;
    private int _saveRequests;
    private readonly string _statePath;
    private readonly string _backupPath;
    private bool _preserveRecoveredBackup;

    private sealed class CoalescedSaveBatch(AppStateV2 state)
    {
        public AppStateV2 State = state;
        public TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public StateStore(string? statePath = null)
    {
        _statePath = Path.GetFullPath(statePath ?? AppPaths.StatePath);
        _backupPath = _statePath + ".bak";
    }

    public async Task<AppStateV2> LoadAsync()
    {
        await _saveGate.WaitAsync();
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_statePath)!);
            // First-run defaults apply only when both files are absent.
            bool newUser = !File.Exists(_statePath) && !File.Exists(_backupPath);
            LoadResult? loaded = await TryLoadAsync(_statePath) ?? await TryLoadAsync(_backupPath);
            _preserveRecoveredBackup = string.Equals(loaded?.SourcePath, _backupPath, StringComparison.OrdinalIgnoreCase);
            AppStateV2 state = Normalize(loaded?.State ?? (newUser ? NewUserDefaults.CreateState() : new AppStateV2()));
            if (loaded is { RequiresMigration: true })
            {
                await PersistSnapshotAsync(JsonSerializer.SerializeToUtf8Bytes(state, JsonOptions),
                    _preserveRecoveredBackup ? null : loaded.SourcePath);
                _preserveRecoveredBackup = false;
            }
            return state;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new StateConfigurationUnavailableException(ex);
        }
        finally
        {
            _saveGate.Release();
        }
    }

    public Task SaveAsync(AppStateV2 state) => SaveAsync(state, null);

    internal Task SaveAsync(AppStateV2 state, Action? snapshotCaptured, Func<Task>? beforeSnapshot = null)
    {
        if (snapshotCaptured is null && beforeSnapshot is null)
            return SaveCoalescedAsync(state);
        return SaveDirectAsync(state, snapshotCaptured, beforeSnapshot);
    }

    private Task SaveCoalescedAsync(AppStateV2 state)
    {
        CoalescedSaveBatch batch;
        lock (_saveRequestsGate)
        {
            if (_coalescedBatch is not null)
            {
                _coalescedBatch.State = state;
                return _coalescedBatch.Completion.Task;
            }
            batch = new CoalescedSaveBatch(state);
            _coalescedBatch = batch;
            ++_saveRequests;
        }
        _ = RunCoalescedSaveLeaderAsync(batch);
        return batch.Completion.Task;
    }

    private async Task RunCoalescedSaveLeaderAsync(CoalescedSaveBatch batch)
    {
        bool gateAcquired = false;
        Exception? failure = null;
        try
        {
            await _saveGate.WaitAsync();
            gateAcquired = true;
            AppStateV2 latest;
            lock (_saveRequestsGate)
            {
                if (ReferenceEquals(_coalescedBatch, batch)) _coalescedBatch = null;
                latest = batch.State;
            }
            byte[] snapshot = JsonSerializer.SerializeToUtf8Bytes(Normalize(latest), JsonOptions);
            await PersistSnapshotAsync(snapshot, _preserveRecoveredBackup ? null : _statePath).ConfigureAwait(false);
            _preserveRecoveredBackup = false;
        }
        catch (Exception ex)
        {
            lock (_saveRequestsGate)
            {
                if (ReferenceEquals(_coalescedBatch, batch)) _coalescedBatch = null;
            }
            failure = ex;
        }
        finally
        {
            if (gateAcquired) _saveGate.Release();
            CompleteSaveRequest();
            if (failure is null) batch.Completion.TrySetResult();
            else batch.Completion.TrySetException(failure);
        }
    }

    private async Task SaveDirectAsync(AppStateV2 state, Action? snapshotCaptured, Func<Task>? beforeSnapshot)
    {
        lock (_saveRequestsGate) ++_saveRequests;
        await _saveGate.WaitAsync();
        try
        {
            if (beforeSnapshot is not null) await beforeSnapshot();
            snapshotCaptured?.Invoke();
            // Normalization reads and mutates the live model. Freeze its UTF-8 snapshot before handing off I/O.
            byte[] snapshot = JsonSerializer.SerializeToUtf8Bytes(Normalize(state), JsonOptions);
            // The backup remains the last good copy until the repair of the main file succeeds.
            await PersistSnapshotAsync(snapshot, _preserveRecoveredBackup ? null : _statePath).ConfigureAwait(false);
            _preserveRecoveredBackup = false;
        }
        finally
        {
            _saveGate.Release();
            CompleteSaveRequest();
        }
    }

    private void CompleteSaveRequest()
    {
        lock (_saveRequestsGate)
        {
            if (--_saveRequests == 0)
            {
                _saveRequestsIdle?.TrySetResult();
                _saveRequestsIdle = null;
            }
        }
    }

    internal void SaveImmediateSync(AppStateV2 state, int lockTimeoutMs = 2000)
    {
        byte[] snapshot = JsonSerializer.SerializeToUtf8Bytes(Normalize(state), JsonOptions);
        // Wait only on the background-only _diskIoGate (never on UI-context-bound _saveGate continuations)
        // so WM_QUERYENDSESSION on the UI thread can never deadlock against queued async saves.
        bool acquired = _diskIoGate.Wait(lockTimeoutMs);
        if (!acquired)
        {
            AppLogger.Error("Timed out waiting for state disk lock during immediate sync save; skipping unsynchronized overwrite.");
            return;
        }
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_statePath)!);
            string temporary = $"{_statePath}.{Guid.NewGuid():N}.shutdown.tmp";
            try
            {
                File.WriteAllBytes(temporary, snapshot);
                if (!_preserveRecoveredBackup && File.Exists(_statePath))
                    File.Copy(_statePath, _backupPath, overwrite: true);
                File.Move(temporary, _statePath, overwrite: true);
                _preserveRecoveredBackup = false;
            }
            catch
            {
                try { File.Delete(temporary); }
                catch { /* Best-effort cleanup on shutdown path. */ }
                throw;
            }
        }
        finally
        {
            if (acquired) _diskIoGate.Release();
        }
    }

    internal async Task WaitForPendingSavesAsync()
    {
        while (true)
        {
            Task pending;
            lock (_saveRequestsGate)
            {
                if (_saveRequests == 0) return;
                pending = (_saveRequestsIdle ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
            }
            await pending;
        }
    }

    private Task PersistSnapshotAsync(byte[] snapshot, string? backupSource) => Task.Run(async () =>
    {
        await _diskIoGate.WaitAsync().ConfigureAwait(false);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_statePath)!);
            string temporary = _statePath + ".tmp";
            try
            {
                await File.WriteAllBytesAsync(temporary, snapshot).ConfigureAwait(false);
                if (backupSource is not null && File.Exists(backupSource))
                    File.Copy(backupSource, _backupPath, overwrite: true);
                await MoveIntoPlaceAsync(temporary, _statePath).ConfigureAwait(false);
            }
            catch
            {
                try { File.Delete(temporary); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    AppLogger.Error("Unable to remove temporary state snapshot.", ex);
                }
                throw;
            }
        }
        finally
        {
            _diskIoGate.Release();
        }
    });

    private static async Task MoveIntoPlaceAsync(string temporary, string destination)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                File.Move(temporary, destination, overwrite: true);
                return;
            }
            catch (Exception ex) when (attempt < 9 && ex is IOException or UnauthorizedAccessException)
            {
                await Task.Delay(50);
            }
        }
    }

    private static async Task<LoadResult?> TryLoadAsync(string path)
    {
        string json;
        try { json = await File.ReadAllTextAsync(path); }
        catch (FileNotFoundException) { return null; }

        try
        {
            using JsonDocument document = JsonDocument.Parse(json);
            JsonElement root = document.RootElement;
            bool hasSchemaVersion = root.TryGetProperty(nameof(AppStateV1.SchemaVersion), out JsonElement schema);
            if (!hasSchemaVersion &&
                !root.TryGetProperty(nameof(AppStateV1.WidgetName), out _) &&
                !root.TryGetProperty(nameof(AppStateV1.StartWithWindows), out _) &&
                !root.TryGetProperty(nameof(AppStateV1.Position), out _) &&
                !root.TryGetProperty(nameof(AppStateV1.ItemOrder), out _))
            {
                throw new JsonException("The configuration has no recognized state fields.");
            }

            int schemaVersion = hasSchemaVersion ? schema.GetInt32() : 1;
            if (schemaVersion >= 2)
            {
                AppStateV2? current = root.Deserialize<AppStateV2>(JsonOptions);
                if (current is null) return null;
                current.GlobalSettings ??= new GlobalSettings();
                if (schemaVersion < 3) current.GlobalSettings.Language = AppLanguage.ChineseSimplified;
                if (schemaVersion < 6) current.GlobalSettings.NoteTheme = NoteTheme.SunYellow;
                if (schemaVersion < 7)
                {
                    current.GlobalSettings.ThemeColorArgb = GlobalSettings.DefaultThemeColorArgb;
                    current.GlobalSettings.ThemeTransparency = GlobalSettings.DefaultThemeTransparency;
                }
                if (schemaVersion < 8)
                {
                    ThemeValues organizerTheme = current.GlobalSettings.GetTheme(ThemeTarget.Organizer);
                    current.GlobalSettings.SetTheme(ThemeTarget.Settings, organizerTheme);
                }
                if (schemaVersion < 9)
                {
                    foreach (OrganizerDefinition organizer in current.Organizers ?? [])
                        organizer.StorageOwnedByApp = string.IsNullOrWhiteSpace(organizer.StorageAbsolutePath);
                }
                if (schemaVersion < 10)
                {
                    current.GlobalSettings.ThemeBlurStrength = GlobalSettings.DefaultThemeBlurStrength;
                    current.GlobalSettings.SettingsThemeBlurStrength = GlobalSettings.DefaultThemeBlurStrength;
                }
                if (schemaVersion < 11)
                {
                    current.GlobalSettings.OrganizerTextColor = GlobalSettings.DefaultOrganizerTextColor;
                }
                if (schemaVersion < 12)
                {
                    // Theme transparency was recalibrated in this release.
                    // Reset both legacy theme endpoints once while preserving
                    // each user's color, blur strength and all other
                    // settings. Normalize/Save writes the current schema so subsequent
                    // loads keep any newly selected transparency values.
                    current.GlobalSettings.ThemeTransparency = GlobalSettings.DefaultThemeTransparency;
                    current.GlobalSettings.SettingsThemeTransparency = GlobalSettings.DefaultThemeTransparency;
                }
                // Schema 13 removes the two persisted material fields. Older
                // JSON still deserializes safely because unknown properties
                // are ignored, then this migration rewrites the state without
                // those fields so Glass is the only possible treatment.
                // Schema 14 adds independent solid-colour mode flags. Missing
                // fields deserialize as false. Schema 15 adds separate solid
                // opacity slots. Updated Glass endpoints are normalized without
                // a new migration or resetting either target's saved values.
                if (schemaVersion < 15)
                {
                    current.GlobalSettings.SolidThemeOpacity = 1;
                    current.GlobalSettings.SettingsSolidThemeOpacity = 1;
                }
                if (schemaVersion < 16)
                {
                    ThemeValues previous = current.GlobalSettings.GetTheme(ThemeTarget.Organizer);
                    current.GlobalSettings.SetTheme(ThemeTarget.Station, previous);
                    current.GlobalSettings.SetTheme(ThemeTarget.Dock, previous);
                }
                return new(current, schemaVersion < 16, path);
            }

            AppStateV1 legacy = root.Deserialize<AppStateV1>(JsonOptions) ?? new AppStateV1();
            return new(Migrate(legacy, File.GetCreationTimeUtc(path)), true, path);
        }
        catch (Exception ex)
        {
            AppLogger.Error($"无法读取状态文件：{path}", ex);
            return null;
        }
    }

    private sealed record LoadResult(AppStateV2 State, bool RequiresMigration, string SourcePath);

    internal static AppStateV2 Migrate(AppStateV1 legacy, DateTime createdAtUtc)
    {
        var organizer = new OrganizerDefinition
        {
            Name = string.IsNullOrWhiteSpace(legacy.WidgetName) ? "文件夹" : legacy.WidgetName.Trim(),
            CreatedAtUtc = createdAtUtc == default ? DateTimeOffset.UtcNow : createdAtUtc,
            StorageRelativePath = "Items",
            StorageOwnedByApp = true,
            Position = legacy.Position,
            ItemOrder = legacy.ItemOrder.ToList(),
            Layout = new OrganizerLayout { Mode = OrganizerLayoutMode.Grid, Rows = 3, Columns = 3 }
        };
        return new AppStateV2
        {
            GlobalSettings = new GlobalSettings
            {
                NoteTheme = NoteTheme.SunYellow,
                StartWithWindows = legacy.StartWithWindows
            },
            Organizers = [organizer]
        };
    }

    internal static AppStateV2 Normalize(AppStateV2 state)
    {
        state.SchemaVersion = 16;
        state.GlobalSettings ??= new GlobalSettings();
        state.GlobalSettings.OrganizerMenuVisibility ??= new();
        state.GlobalSettings.CompactHoverMagnificationScale = GlobalSettings.NormalizeHoverMagnificationScale(
            state.GlobalSettings.CompactHoverMagnificationScale);
        state.GlobalSettings.DockHoverMagnificationScale = GlobalSettings.NormalizeHoverMagnificationScale(
            state.GlobalSettings.DockHoverMagnificationScale);
        state.GlobalSettings.OrganizerTextColor = GlobalSettings.NormalizeOrganizerTextColor(
            state.GlobalSettings.OrganizerTextColor);
        if (string.IsNullOrWhiteSpace(state.GlobalSettings.DefaultStorageDirectory))
        {
            state.GlobalSettings.DefaultStorageDirectory = null;
        }
        else
        {
            try
            {
                string path = state.GlobalSettings.DefaultStorageDirectory.Trim();
                if (Path.IsPathFullyQualified(path) && !path.StartsWith(@"\\", StringComparison.Ordinal))
                {
                    string normalized = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                    string root = (Path.GetPathRoot(normalized) ?? string.Empty).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                    state.GlobalSettings.DefaultStorageDirectory =
                        Path.IsPathFullyQualified(normalized) && !normalized.Equals(root, StringComparison.OrdinalIgnoreCase)
                            ? normalized
                            : null;
                }
                else
                {
                    state.GlobalSettings.DefaultStorageDirectory = null;
                }
            }
            catch
            {
                state.GlobalSettings.DefaultStorageDirectory = null;
            }
        }
        state.GlobalSettings.SetTheme(
            ThemeTarget.Organizer,
            GlobalSettings.NormalizeTheme(state.GlobalSettings.GetTheme(ThemeTarget.Organizer)));
        state.GlobalSettings.SetTheme(
            ThemeTarget.Settings,
            GlobalSettings.NormalizeTheme(state.GlobalSettings.GetTheme(ThemeTarget.Settings)));
        foreach (ThemeTarget target in new[] { ThemeTarget.Station, ThemeTarget.Dock })
            state.GlobalSettings.SetTheme(target, GlobalSettings.NormalizeTheme(state.GlobalSettings.GetTheme(target)));
        state.GlobalSettings.ThemeTransparency = GlobalSettings.NormalizeThemeTransparency(state.GlobalSettings.ThemeTransparency);
        state.GlobalSettings.SettingsThemeTransparency = GlobalSettings.NormalizeThemeTransparency(state.GlobalSettings.SettingsThemeTransparency);
        state.GlobalSettings.SolidThemeOpacity = GlobalSettings.NormalizeSolidThemeOpacity(state.GlobalSettings.SolidThemeOpacity);
        state.GlobalSettings.SettingsSolidThemeOpacity = GlobalSettings.NormalizeSolidThemeOpacity(state.GlobalSettings.SettingsSolidThemeOpacity);
        if (!Enum.IsDefined(state.GlobalSettings.NoteTheme)) state.GlobalSettings.NoteTheme = NoteTheme.SunYellow;
        if (!Enum.IsDefined(state.GlobalSettings.Language)) state.GlobalSettings.Language = AppLanguage.ChineseSimplified;
        if (!Enum.IsDefined(state.GlobalSettings.PerformanceProfile))
            state.GlobalSettings.PerformanceProfile = PerformanceProfile.Balanced;
        state.GlobalSettings.HoverExpandDelayMs = GlobalSettings.NormalizeHoverDelayMs(state.GlobalSettings.HoverExpandDelayMs);
        state.GlobalSettings.PointerLeaveCollapseDelayMs = GlobalSettings.NormalizeHoverDelayMs(state.GlobalSettings.PointerLeaveCollapseDelayMs);
        state.GlobalSettings.StationPointerLeaveCollapseDelayMs = GlobalSettings.NormalizeHoverDelayMs(
            state.GlobalSettings.StationPointerLeaveCollapseDelayMs);
        state.GlobalSettings.StationActivationDistanceDip = GlobalSettings.NormalizeStationActivationDistanceDip(
            state.GlobalSettings.StationActivationDistanceDip);
        state.GlobalSettings.StationHoverExpandDelayMs = GlobalSettings.NormalizeStationHoverExpandDelayMs(
            state.GlobalSettings.StationHoverExpandDelayMs);
        state.GlobalSettings.UniformFloatingCompactScale = GlobalSettings.NormalizeCompactScale(
            OrganizerPlacementMode.Floating,
            state.GlobalSettings.UniformFloatingCompactScale);
        foreach (var mode in new[] { OrganizerExpandedContentMode.Icon, OrganizerExpandedContentMode.CompactList })
            UnifiedExpandedSize.Set(state.GlobalSettings, mode, UnifiedExpandedSize.Get(state.GlobalSettings, mode));
        state.GlobalSettings.UniformPositionedCompactScale = GlobalSettings.NormalizeCompactScale(
            OrganizerPlacementMode.Positioned,
            state.GlobalSettings.UniformPositionedCompactScale);
        state.GlobalSettings.UniformFloatingCompactNameScale = GlobalSettings.NormalizeCompactNameScale(
            state.GlobalSettings.UniformFloatingCompactNameScale);
        state.GlobalSettings.UniformPositionedCompactNameScale = GlobalSettings.NormalizeCompactNameScale(
            state.GlobalSettings.UniformPositionedCompactNameScale);
        state.GlobalSettings.ExpandedNameScale = GlobalSettings.NormalizeCompactNameScale(
            state.GlobalSettings.ExpandedNameScale);
        state.Organizers ??= [];
        var normalizedOrganizers = new List<OrganizerDefinition>();
        var stationEdges = new HashSet<OrganizerDockEdge>();
        foreach (OrganizerDefinition organizer in state.Organizers)
        {
            if (!Enum.IsDefined(organizer.PlacementMode)) organizer.PlacementMode = OrganizerPlacementMode.Floating;
            if (!Enum.IsDefined(organizer.DockEdge)) organizer.DockEdge = OrganizerDockEdge.Right;
            if (organizer.PlacementMode == OrganizerPlacementMode.Station && !stationEdges.Add(organizer.DockEdge))
                organizer.PlacementMode = OrganizerPlacementMode.Floating;
            normalizedOrganizers.Add(organizer);
        }
        state.Organizers = normalizedOrganizers;

        var ids = new HashSet<Guid>();
        var noteIds = new HashSet<Guid>();
        foreach (OrganizerDefinition organizer in state.Organizers)
        {
            if (organizer.Id == Guid.Empty || !ids.Add(organizer.Id))
            {
                organizer.Id = Guid.NewGuid();
                ids.Add(organizer.Id);
            }
            organizer.Name = string.IsNullOrWhiteSpace(organizer.Name) ? "收纳窗" : organizer.Name.Trim();
            if (organizer.CreatedAtUtc == default) organizer.CreatedAtUtc = DateTimeOffset.UtcNow;
            if (!Enum.IsDefined(organizer.PlacementMode)) organizer.PlacementMode = OrganizerPlacementMode.Floating;
            if (!Enum.IsDefined(organizer.DockEdge)) organizer.DockEdge = OrganizerDockEdge.Right;
            if (!Enum.IsDefined(organizer.DockOrientation)) organizer.DockOrientation = DockOrientation.Horizontal;
            organizer.DockIconSizeDip = DockLayoutMath.NormalizeIconSize(organizer.DockIconSizeDip);
            organizer.DockSpacingFactor = DockLayoutMath.NormalizeSpacing(organizer.DockSpacingFactor);
            if (organizer.DockCenter is { } center && (!double.IsFinite(center.XDip) || !double.IsFinite(center.YDip)))
                organizer.DockCenter = null;
            organizer.Layout ??= new OrganizerLayout();
            bool station = organizer.PlacementMode == OrganizerPlacementMode.Station;
            if (!Enum.IsDefined(organizer.ExpandedContentMode) || station || organizer.PlacementMode == OrganizerPlacementMode.Dock)
                organizer.ExpandedContentMode = OrganizerExpandedContentMode.Icon;
            organizer.CompactListCanvasWidthDip = double.IsFinite(organizer.CompactListCanvasWidthDip)
                ? Math.Clamp(
                    organizer.CompactListCanvasWidthDip,
                    OrganizerLimits.MinimumCompactListCanvasWidthDip,
                    OrganizerLimits.MaximumCompactListCanvasSizeDip)
                : OrganizerLimits.DefaultCompactListCanvasWidthDip;
            organizer.CompactListCanvasHeightDip = double.IsFinite(organizer.CompactListCanvasHeightDip)
                ? Math.Clamp(
                    organizer.CompactListCanvasHeightDip,
                    OrganizerLimits.MinimumCompactListCanvasHeightDip,
                    OrganizerLimits.MaximumCompactListCanvasSizeDip)
                : OrganizerLimits.DefaultCompactListCanvasHeightDip;
            if (organizer.Layout.Mode != OrganizerLayoutMode.Grid)
            {
                organizer.Layout.Mode = OrganizerLayoutMode.Grid;
                organizer.Layout.Rows = 3;
                organizer.Layout.Columns = 3;
            }
            else
            {
                organizer.Layout.Rows = Math.Clamp(
                    organizer.Layout.Rows,
                    station ? OrganizerLimits.MinimumStationRows : OrganizerLimits.MinimumGridDimension,
                    station ? OrganizerLimits.MaximumStationRows : OrganizerLimits.MaximumLayoutDimension);
                organizer.Layout.Columns = Math.Clamp(
                    organizer.Layout.Columns,
                    station ? OrganizerLimits.MinimumStationColumns : OrganizerLimits.MinimumGridDimension,
                    station ? OrganizerLimits.MaximumStationColumns : OrganizerLimits.MaximumLayoutDimension);
            }
            organizer.CompactScale = state.GlobalSettings.ResolveCompactScale(
                organizer.PlacementMode,
                organizer.CompactScale);
            organizer.IconContentScale = OrganizerContentScale.Normalize(organizer.IconContentScale);
            organizer.CompactListContentScale = OrganizerContentScale.Normalize(organizer.CompactListContentScale);
            organizer.CanvasScale = Math.Clamp(organizer.CanvasScale, .1, 1.2);
            organizer.ItemScale = OrganizerKinds.IsRegular(organizer.PlacementMode)
                ? OrganizerContentScale.StoreIconItemScale(
                    OrganizerContentScale.IconItemScale(organizer.ItemScale, organizer.IconContentScale),
                    organizer.IconContentScale)
                : Math.Clamp(organizer.ItemScale, .5, 1.65);
            organizer.NameScale = GlobalSettings.NormalizeCompactNameScale(organizer.NameScale);
            organizer.CompactListItemScale = double.IsFinite(organizer.CompactListItemScale)
                ? Math.Clamp(organizer.CompactListItemScale, .5, 1.65)
                : 1;
            if (station)
            {
                organizer.ManualCanvasBaseWidthDip = null;
                organizer.ManualCanvasBaseHeightDip = null;
            }
            else if (organizer.ManualCanvasBaseWidthDip is not double baseWidth ||
                organizer.ManualCanvasBaseHeightDip is not double baseHeight ||
                !double.IsFinite(baseWidth) || !double.IsFinite(baseHeight) ||
                baseWidth <= 0 || baseHeight <= 0)
            {
                organizer.ManualCanvasBaseWidthDip = null;
                organizer.ManualCanvasBaseHeightDip = null;
            }
            else
            {
                organizer.ManualCanvasBaseWidthDip = Math.Clamp(baseWidth, 1, 10000);
                organizer.ManualCanvasBaseHeightDip = Math.Clamp(baseHeight, 1, 10000);
            }
            if (!string.IsNullOrWhiteSpace(organizer.StorageAbsolutePath))
            {
                string absolute = organizer.StorageAbsolutePath.Trim();
                organizer.StorageAbsolutePath = Path.IsPathFullyQualified(absolute) ? Path.GetFullPath(absolute) : absolute;
                organizer.StorageRelativePath = string.Empty;
            }
            else
            {
                organizer.StorageAbsolutePath = null;
                organizer.StorageOwnedByApp = true;
                organizer.StorageRelativePath = string.IsNullOrWhiteSpace(organizer.StorageRelativePath)
                    ? AppPaths.CreateStorageRelativePath(organizer.Name, organizer.Id)
                    : organizer.StorageRelativePath;
                try
                {
                    _ = AppPaths.ResolveStoragePath(organizer.StorageRelativePath);
                }
                catch
                {
                    organizer.StorageRelativePath = AppPaths.CreateStorageRelativePath(organizer.Name, organizer.Id);
                }
            }
            organizer.Notes ??= [];
            var noteNames = new HashSet<string>(StringComparer.CurrentCultureIgnoreCase);
            foreach (NoteDefinition note in organizer.Notes)
            {
                if (note.Id == Guid.Empty || !noteIds.Add(note.Id))
                {
                    note.Id = Guid.NewGuid();
                    noteIds.Add(note.Id);
                }
                string name = note.Name?.Trim() ?? string.Empty;
                note.Name = string.IsNullOrWhiteSpace(name) || noteNames.Contains(name)
                    ? OrganizerNoteRules.CreateDefaultName(noteNames)
                    : name;
                noteNames.Add(note.Name);
                note.Theme = state.GlobalSettings.NoteTheme;
                note.FontSize = double.IsFinite(note.FontSize)
                    ? Math.Clamp(note.FontSize, OrganizerNoteRules.MinimumFontSize, OrganizerNoteRules.MaximumFontSize)
                    : 14;
                if (note.Placement is { } placement)
                {
                    if (!double.IsFinite(placement.XDip) || !double.IsFinite(placement.YDip) ||
                        !double.IsFinite(placement.WidthDip) || !double.IsFinite(placement.HeightDip))
                    {
                        note.Placement = null;
                    }
                    else
                    {
                        placement.WidthDip = Math.Clamp(placement.WidthDip, 280, 1600);
                        placement.HeightDip = Math.Clamp(placement.HeightDip, 220, 1200);
                    }
                }
            }
            organizer.ItemOrder = (organizer.ItemOrder ?? [])
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .Select(name => name.StartsWith("note:", StringComparison.OrdinalIgnoreCase) ||
                    OrganizerContainment.TryParseItemKey(name, out _)
                    ? name
                    : Path.GetFileName(name)!)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        var originalOrders = state.Organizers.ToDictionary(
            organizer => organizer.Id,
            organizer => organizer.ItemOrder.ToList());
        var requestedContainers = state.Organizers.ToDictionary(
            organizer => organizer.Id,
            organizer => organizer.ContainerOrganizerId);
        foreach (OrganizerDefinition organizer in state.Organizers)
        {
            organizer.ContainerOrganizerId = null;
        }

        var acceptedParents = new Dictionary<Guid, Guid>();
        var visited = new HashSet<Guid>();
        foreach (OrganizerDefinition organizer in state.Organizers)
        {
            if (requestedContainers[organizer.Id] is not Guid containerId) continue;
            if (organizer.PlacementMode is OrganizerPlacementMode.Station or OrganizerPlacementMode.Dock ||
                !ids.Contains(containerId) ||
                organizer.Id == containerId)
                continue;

            bool cycle = false;
            visited.Clear();
            Guid current = containerId;
            while (visited.Add(current))
            {
                if (current == organizer.Id)
                {
                    cycle = true;
                    break;
                }
                if (!acceptedParents.TryGetValue(current, out Guid parent)) break;
                current = parent;
            }
            if (cycle) continue;
            acceptedParents[organizer.Id] = containerId;
            organizer.ContainerOrganizerId = containerId;
        }

        var childrenByContainer = new Dictionary<Guid, List<OrganizerDefinition>>();
        foreach (OrganizerDefinition candidate in state.Organizers)
        {
            if (candidate.ContainerOrganizerId is not Guid parentId) continue;
            if (!childrenByContainer.TryGetValue(parentId, out List<OrganizerDefinition>? children))
            {
                children = [];
                childrenByContainer[parentId] = children;
            }
            children.Add(candidate);
        }

        foreach (OrganizerDefinition organizer in state.Organizers)
        {
            List<OrganizerDefinition>? children = childrenByContainer.GetValueOrDefault(organizer.Id);
            HashSet<string>? containedKeys = null;
            if (children is { Count: > 0 })
            {
                containedKeys = new HashSet<string>(children.Count, StringComparer.OrdinalIgnoreCase);
                foreach (OrganizerDefinition child in children)
                    containedKeys.Add(OrganizerContainment.ItemKey(child.Id));
            }
            var nextOrder = new List<string>(originalOrders[organizer.Id].Count + (children?.Count ?? 0));
            var seenOrder = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string key in originalOrders[organizer.Id])
            {
                if (OrganizerContainment.TryParseItemKey(key, out _) && (containedKeys is null || !containedKeys.Contains(key)))
                    continue;
                if (seenOrder.Add(key)) nextOrder.Add(key);
            }
            if (children is { Count: > 0 })
            {
                foreach (OrganizerDefinition child in children)
                {
                    string key = OrganizerContainment.ItemKey(child.Id);
                    if (seenOrder.Add(key)) nextOrder.Add(key);
                }
            }
            organizer.IconRowCounts = OrganizerIconRows.Reconcile(organizer, nextOrder);
            organizer.ItemOrder = nextOrder;
            OrganizerExpansion.Normalize(organizer);
        }

        if (state.ConsolePlacement is not null)
        {
            if (!IsValidConsolePlacement(state.ConsolePlacement))
            {
                state.ConsolePlacement = null;
            }
            else
            {
                state.ConsolePlacement.WidthDip = Math.Max(860, state.ConsolePlacement.WidthDip);
                state.ConsolePlacement.HeightDip = Math.Max(600, state.ConsolePlacement.HeightDip);
            }
        }
        return state;
    }

    internal static bool IsValidConsolePlacement(ConsolePlacement placement) =>
        double.IsFinite(placement.XDip) && double.IsFinite(placement.YDip) &&
        double.IsFinite(placement.WidthDip) && double.IsFinite(placement.HeightDip) &&
        placement.XDip is > -10000 and < 30000 &&
        placement.YDip is > -10000 and < 30000 &&
        placement.WidthDip is > 0 and <= 10000 &&
        placement.HeightDip is > 0 and <= 10000;
}

internal sealed class StateConfigurationUnavailableException : IOException
{
    internal StateConfigurationUnavailableException(Exception cause)
        : base("The saved configuration is temporarily unavailable.", cause) => HResult = cause.HResult;
}
