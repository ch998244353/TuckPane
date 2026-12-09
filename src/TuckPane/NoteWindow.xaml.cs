using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Diagnostics;
using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using TuckPane.Core;
using TuckPane.Models;
using TuckPane.Services;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics;
using Windows.Foundation;
using Windows.UI;
using Windows.UI.ViewManagement;
using WinUIEx;
using WinRT.Interop;

namespace TuckPane;

public sealed partial class NoteWindow : Window
{
    private readonly AppHost _host;
    private readonly WindowThemeBrushes _themeBrushes = new();
    private readonly NoteDefinition _definition;
    private readonly NoteStore _store;
    private readonly Guid? _organizerId;
    private string? _externalPath;
    private PortableNoteSnapshotDigest? _lastPortableSave;
    private bool _skipInitialThemeWrite;
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _saveTimer;
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _idleReclaimTimer;
    private readonly SecondaryWindowIdleTracker _idleTracker = new();
    private long _idleReclaimGeneration;
    private int _activeSaveCount;
    private readonly NoteSaveSequence _saveSequence;
    private readonly NotePlacementRecovery _placementRecovery;
    private readonly AccessibilitySettings _accessibility = new();
    private AppWindow _appWindow = null!;
    private InputNonClientPointerSource? _titleInput;
    private NativeWindowChromeController? _chrome;
    private Microsoft.Web.WebView2.Core.CoreWebView2? _coreWebView2;
    private IntPtr _hwnd;
    private bool _initialized;
    private bool _editorReady;
    private bool _editorInitializing;
    private bool _permanentClose;
    private long _showRequestVersion;
    private bool _visibleValue;
    private bool _visible
    {
        get => _visibleValue;
        set
        {
            if (value) ++_showRequestVersion;
            if (_visibleValue == value) return;
            _visibleValue = value;
            _host.NotifyDockOpenStateChanged();
        }
    }
    private bool _restoringPlacement;
    private NoteDocument _document = new();
    private Task<NoteDocument>? _documentLoadTask;
    private Uri? _editorUri;
    private bool _renaming;
    private bool _renameCommitInProgress;
    private bool _saveErrorVisible;

    internal NoteWindow(
        AppHost host,
        NoteDefinition definition,
        NoteStore store,
        string? externalPath = null,
        PortableNoteDocument? portableDocument = null,
        Guid? organizerId = null)
    {
        _host = host;
        _definition = definition;
        _placementRecovery = new NotePlacementRecovery(definition.Placement);
        _definition.Placement = _placementRecovery.CaptureForSave(definition.Placement);
        _store = store;
        _organizerId = organizerId;
        _externalPath = externalPath is null ? null : Path.GetFullPath(externalPath);
        _saveSequence = new NoteSaveSequence(async readEditor =>
        {
            await EnsureDocumentLoadedAsync();
            if (readEditor) await ReadEditorStateAsync();
        }, CaptureWrite);
        if (_externalPath is not null)
        {
            ArgumentNullException.ThrowIfNull(portableDocument);
            _document = new NoteDocument { Html = portableDocument.Html };
            _documentLoadTask = Task.FromResult(_document);
            PortableNoteDocument initialSnapshot = CapturePortableSnapshot(_definition.Placement);
            initialSnapshot.Theme = portableDocument.Theme;
            _lastPortableSave = PortableNoteSnapshotDigest.From(initialSnapshot);
            // Showing the preferred palette does not by itself change the file.
            _skipInitialThemeWrite = _definition.Theme != portableDocument.Theme;
        }
        InitializeComponent();
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(TitleDragSurface);
        Title = definition.Name;
        NoteTitleText.Text = definition.Name;
        RuledLinesButton.IsChecked = definition.ShowRuledLines;
        SystemBackdrop = new TransparentTintBackdrop(Colors.Transparent);

        _saveTimer = DispatcherQueue.CreateTimer();
        _saveTimer.Interval = TimeSpan.FromMilliseconds(350);
        _saveTimer.IsRepeating = false;
        _saveTimer.Tick += SaveTimer_Tick;

        _idleReclaimTimer = DispatcherQueue.CreateTimer();
        _idleReclaimTimer.Interval = SecondaryWindowIdleTracker.DefaultIdleTimeout;
        _idleReclaimTimer.IsRepeating = false;
        _idleReclaimTimer.Tick += IdleReclaimTimer_Tick;

        Activated += NoteWindow_Activated;
        Closed += NoteWindow_Closed;
        WindowRoot.ActualThemeChanged += WindowRoot_ActualThemeChanged;
        ApplyLanguage();
        ApplyTheme();
    }

    internal Guid Id => _definition.Id;
    internal bool IsVisible => _visible;
    internal string? ExternalPath => _externalPath;

    internal async Task ApplyGlobalThemeAsync(NoteTheme theme)
    {
        _definition.Theme = theme;
        _skipInitialThemeWrite = false;
        try { ApplyTheme(); }
        catch (Exception ex)
        {
            AppLogger.Error("便签主题外观应用失败", ex);
            throw;
        }
        Exception? editorFailure = null;
        if (_editorReady && Editor.CoreWebView2 is { } core)
        {
            try
            {
                if (core.IsSuspended) core.Resume();
                await core.ExecuteScriptAsync(
                    $"window.__tuckpane?.setTheme({JsonSerializer.Serialize(GetCssPalette())})");
            }
            catch (Exception ex)
            {
                AppLogger.Error($"无法同步便签主题：{Id}", ex);
                ShowError(AppStrings.Format("NoteEditorErrorFormat", ex.Message));
                editorFailure = ex;
            }
        }
        if (_externalPath is not null && !await FlushAsync(readEditor: true))
            throw new IOException(AppStrings.Get("NoteThemeDocumentSaveFailed"));
        if (!_visible && !_permanentClose && _idleTracker.IsScheduled)
            await SuspendWebViewAsync(_showRequestVersion);
        if (editorFailure is not null) throw new InvalidOperationException("Note editor theme synchronization failed.", editorFailure);
    }

    internal void RebindExternalPath(string path)
    {
        if (_externalPath is null) throw new InvalidOperationException("Only portable notes can be rebound.");
        _externalPath = Path.GetFullPath(path);
        _definition.Name = Path.GetFileNameWithoutExtension(_externalPath);
        UpdateTitle();
    }

    internal void InitializeHostWindow()
    {
        if (_initialized) return;
        _initialized = true;
        _hwnd = WindowNative.GetWindowHandle(this);
        _appWindow = AppWindow.GetFromWindowId(Win32Interop.GetWindowIdFromWindow(_hwnd));
        _titleInput = InputNonClientPointerSource.GetForWindowId(_appWindow.Id);
        _appWindow.IsShownInSwitchers = true;
        if (_appWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.SetBorderAndTitleBar(true, false);
            presenter.IsAlwaysOnTop = _host.State.GlobalSettings.NoteAlwaysOnTop;
            presenter.IsResizable = true;
            presenter.IsMaximizable = false;
            presenter.IsMinimizable = true;
        }
        long extendedStyle = NativeMethods.GetWindowLongPtr(_hwnd, NativeMethods.GWL_EXSTYLE).ToInt64();
        extendedStyle = (extendedStyle | NativeMethods.WS_EX_APPWINDOW) & ~NativeMethods.WS_EX_TOOLWINDOW;
        _ = NativeMethods.SetWindowLongPtr(_hwnd, NativeMethods.GWL_EXSTYLE, new IntPtr(extendedStyle));
        _ = NativeMethods.SetWindowPos(_hwnd, IntPtr.Zero, 0, 0, 0, 0,
            NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOZORDER |
            NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_FRAMECHANGED);
        _chrome = new NativeWindowChromeController(_hwnd, DispatcherQueue);
        RestorePlacement();
        _appWindow.Changed += AppWindow_Changed;
        _appWindow.Closing += AppWindow_Closing;
    }

    internal void ApplyAlwaysOnTopSetting()
    {
        if (_appWindow.Presenter is OverlappedPresenter presenter)
            presenter.IsAlwaysOnTop = _host.State.GlobalSettings.NoteAlwaysOnTop;
    }

    internal void ShowAndActivate()
    {
        InitializeHostWindow();
        CancelIdleReclaim();
        ResumeWebView();
        _visible = true;
        if (_appWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } presenter)
            presenter.Restore(activateWindow: true);
        _appWindow.Show(activateWindow: true);
        Activate();
        _ = NativeMethods.SetWindowPos(
            _hwnd,
            _host.State.GlobalSettings.NoteAlwaysOnTop ? NativeMethods.HWND_TOPMOST : NativeMethods.HWND_TOP,
            0,
            0,
            0,
            0,
            NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_SHOWWINDOW |
            NativeMethods.SWP_NOOWNERZORDER);
        _ = NativeMethods.SetForegroundWindow(_hwnd);
        _ = DispatcherQueue.TryEnqueue(() =>
        {
            if (_permanentClose) return;
            UpdateTitlePassthrough();
            _ = FocusEditorAsync();
        });
    }

    internal void HideForTray()
    {
        CancelIdleReclaim();
        if (!_visible) return;
        _visible = false;
        _appWindow.Hide();
    }

    internal void RestoreFromTray()
    {
        if (_permanentClose) return;
        CancelIdleReclaim();
        ResumeWebView();
        _visible = true;
        _appWindow.Show(activateWindow: false);
    }

    internal async Task HideAsync()
    {
        long showRequestVersion = _showRequestVersion;
        if (_permanentClose || !await FlushAsync(readEditor: true) || _permanentClose ||
            showRequestVersion != _showRequestVersion) return;
        _visible = false;
        _appWindow.Hide();
        ScheduleIdleReclaim();
        await SuspendWebViewAsync(showRequestVersion);
    }

    internal async Task<bool> FlushAndHideForDragAsync()
    {
        CancelIdleReclaim();
        bool wasVisible = _visible;
        if (!await FlushAsync(readEditor: true))
            throw new IOException(AppStrings.Get("NoteDragSaveFailed"));
        if (wasVisible)
        {
            _visible = false;
            _appWindow.Hide();
        }
        return wasVisible;
    }

    internal void RestoreAfterDrag()
    {
        if (_permanentClose) return;
        CancelIdleReclaim();
        ResumeWebView();
        _visible = true;
        _appWindow.Show(activateWindow: false);
    }

    internal async Task ClosePermanentlyAsync()
    {
        if (_permanentClose) return;
        CancelIdleReclaim();
        await FlushAsync(readEditor: true);
        _permanentClose = true;
        Close();
    }

    internal Task<bool> FlushForExitAsync() =>
        _permanentClose ? Task.FromResult(true) : FlushAsync(readEditor: true);

    internal void ClosePermanentlyWithoutSave()
    {
        if (_permanentClose) return;
        CancelIdleReclaim();
        _saveTimer.Stop();
        _permanentClose = true;
        Close();
    }

    private void ScheduleIdleReclaim()
    {
        if (_permanentClose || _visible) return;
        _idleReclaimGeneration = _idleTracker.MarkHiddenEligible(Environment.TickCount64);
        _idleReclaimTimer.Stop();
        _idleReclaimTimer.Interval = SecondaryWindowIdleTracker.DefaultIdleTimeout;
        _idleReclaimTimer.Start();
    }

    private void CancelIdleReclaim()
    {
        _idleTracker.Cancel();
        _idleReclaimTimer.Stop();
    }

    private void IdleReclaimTimer_Tick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
    {
        if (_permanentClose || _visible) return;
        if (_saveTimer.IsRunning || _activeSaveCount > 0 || _renaming)
        {
            ScheduleIdleReclaim();
            return;
        }
        if (!_idleTracker.ShouldReclaim(_idleReclaimGeneration, Environment.TickCount64, SecondaryWindowIdleTracker.DefaultIdleTimeout))
        {
            return;
        }
        _host.ReclaimNoteWindow(this);
    }

    private void ResumeWebView()
    {
        if (_permanentClose) return;
        if (Editor.Visibility != Visibility.Visible) Editor.Visibility = Visibility.Visible;
        if (_coreWebView2 is not { } core) return;
        try
        {
            core.MemoryUsageTargetLevel = Microsoft.Web.WebView2.Core.CoreWebView2MemoryUsageTargetLevel.Normal;
            if (core.IsSuspended) core.Resume();
        }
        catch (Exception ex)
        {
            AppLogger.Error($"恢复便签 WebView2 失败：{Id}", ex);
        }
    }

    private async Task SuspendWebViewAsync(long showRequestVersion)
    {
        if (_permanentClose || _visible || showRequestVersion != _showRequestVersion ||
            !_editorReady || _coreWebView2 is not { } core)
        {
            return;
        }
        try
        {
            // WebView2 requires the controller to be non-visible before TrySuspendAsync can succeed.
            Editor.Visibility = Visibility.Collapsed;
            core.MemoryUsageTargetLevel = Microsoft.Web.WebView2.Core.CoreWebView2MemoryUsageTargetLevel.Low;
            await core.TrySuspendAsync();
            if (!_permanentClose && (_visible || showRequestVersion != _showRequestVersion))
            {
                ResumeWebView();
            }
        }
        catch (Exception ex)
        {
            if (!_permanentClose && (_visible || showRequestVersion != _showRequestVersion))
                ResumeWebView();
            AppLogger.Error($"挂起隐藏便签 WebView2 失败：{Id}", ex);
        }
    }

    private async void SaveTimer_Tick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
    {
        if (_permanentClose) return;
        try { await FlushAsync(readEditor: false); }
        catch (Exception ex) { AppLogger.Error($"便签定时保存失败：{Id}", ex); }
    }

    internal void UpdateTitle()
    {
        Title = _definition.Name;
        NoteTitleText.Text = _definition.Name;
        AutomationProperties.SetName(NoteTitleText, _definition.Name);
        AutomationProperties.SetAutomationId(NoteTitleText, $"NoteTitle-{Id:N}");
        AutomationProperties.SetHelpText(NoteTitleText, AppStrings.Get("NoteRenameHint"));
        AutomationProperties.SetName(NoteTitleEditor, AppStrings.Get("ContextRename"));
        AutomationProperties.SetAutomationId(NoteTitleEditor, $"NoteTitleEditor-{Id:N}");
    }

    internal void ApplyLanguage()
    {
        UpdateTitle();
        AutomationProperties.SetName(ColorButton, AppStrings.Get("NoteColor"));
        AutomationProperties.SetAutomationId(ColorButton, $"NoteColor-{Id:N}");
        ToolTipService.SetToolTip(ColorButton, AppStrings.Get("NoteColor"));
        string ruledLinesLabel = AppStrings.Get("NoteRuledLines");
        AutomationProperties.SetName(RuledLinesButton, ruledLinesLabel);
        AutomationProperties.SetAutomationId(RuledLinesButton, $"NoteRuledLines-{Id:N}");
        ToolTipService.SetToolTip(RuledLinesButton, ruledLinesLabel);
        AutomationProperties.SetName(MinimizeButton, AppStrings.Get("WindowMinimize"));
        AutomationProperties.SetAutomationId(MinimizeButton, $"MinimizeNote-{Id:N}");
        ToolTipService.SetToolTip(MinimizeButton, AppStrings.Get("WindowMinimize"));
        AutomationProperties.SetName(CloseButton, AppStrings.Get("CloseNote"));
        AutomationProperties.SetAutomationId(CloseButton, $"CloseNote-{Id:N}");
        ToolTipService.SetToolTip(CloseButton, AppStrings.Get("CloseNote"));
        if (_editorReady) _ = SendEditorLanguageAsync();
    }

    private async void NoteWindow_Activated(object sender, WindowActivatedEventArgs args)
    {
        if (_permanentClose || _editorReady || _editorInitializing) return;
        _editorInitializing = true;
        try
        {
            await EnsureDocumentLoadedAsync();
            if (_permanentClose) return;
            await Editor.EnsureCoreWebView2Async();
            if (_permanentClose) return;
            if (Editor.CoreWebView2 is not { } core) throw new InvalidOperationException("WebView2 did not initialize.");
            _coreWebView2 = core;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.NewWindowRequested += CoreWebView2_NewWindowRequested;
            core.NavigationStarting += CoreWebView2_NavigationStarting;
            core.WebMessageReceived += CoreWebView2_WebMessageReceived;
            string htmlPath = Path.Combine(AppContext.BaseDirectory, "Assets", "NoteEditor.html");
            _editorUri = new Uri(htmlPath);
            Editor.Source = _editorUri;
            _editorReady = true;
        }
        catch (Exception ex)
        {
            AppLogger.Error($"无法初始化便签编辑器：{Id}", ex);
            if (!_permanentClose) ShowError(AppStrings.Format("NoteEditorErrorFormat", ex.Message));
        }
        finally
        {
            _editorInitializing = false;
        }
    }

    private void CoreWebView2_NewWindowRequested(
        Microsoft.Web.WebView2.Core.CoreWebView2 sender,
        Microsoft.Web.WebView2.Core.CoreWebView2NewWindowRequestedEventArgs eventArgs) =>
        eventArgs.Handled = true;

    private void CoreWebView2_NavigationStarting(
        Microsoft.Web.WebView2.Core.CoreWebView2 sender,
        Microsoft.Web.WebView2.Core.CoreWebView2NavigationStartingEventArgs eventArgs)
    {
        if (_editorUri is null || !Uri.TryCreate(eventArgs.Uri, UriKind.Absolute, out Uri? target) ||
            !target.IsFile || !Path.GetFullPath(target.LocalPath)
                .Equals(Path.GetFullPath(_editorUri.LocalPath), StringComparison.OrdinalIgnoreCase))
            eventArgs.Cancel = true;
    }

    private async void CoreWebView2_WebMessageReceived(
        Microsoft.Web.WebView2.Core.CoreWebView2 sender,
        Microsoft.Web.WebView2.Core.CoreWebView2WebMessageReceivedEventArgs args)
    {
        try
        {
            if (_editorUri is null || !Uri.TryCreate(args.Source, UriKind.Absolute, out Uri? source) ||
                !source.IsFile || !Path.GetFullPath(source.LocalPath)
                    .Equals(Path.GetFullPath(_editorUri.LocalPath), StringComparison.OrdinalIgnoreCase)) return;
            using JsonDocument message = JsonDocument.Parse(args.WebMessageAsJson);
            string type = message.RootElement.GetProperty("type").GetString() ?? string.Empty;
            if (await HandleImageMessageAsync(type, message.RootElement)) return;
            if (type == "shellReady")
            {
                await SendEditorLoadAsync();
                return;
            }
            if (type == "editorTiming" && AppLogger.PerformanceTraceEnabled)
            {
                JsonElement metrics = message.RootElement;
                AppLogger.Performance($"note-input id={Id} eventMs={metrics.GetProperty("eventMs").GetDouble():F2} frameOpportunityMs={metrics.GetProperty("frameMs").GetDouble():F2} utcMs={metrics.GetProperty("utcMs").GetDouble():F0}");
                return;
            }
            if (type == "copyText")
            {
                if (!message.RootElement.TryGetProperty("text", out JsonElement textElement) ||
                    textElement.GetString() is not { Length: > 0 } text ||
                    text.Length > NoteStore.MaximumHtmlLength) return;
                var content = new DataPackage();
                content.SetText(text);
                bool copied = false;
                int[] retryDelaysMs = [0, 50, 100, 200, 400];
                foreach (int delayMs in retryDelaysMs)
                {
                    if (delayMs > 0) await Task.Delay(delayMs);
                    copied = Clipboard.SetContentWithOptions(
                        content,
                        new ClipboardContentOptions { IsAllowedInHistory = true });
                    if (copied) break;
                }
                if (!copied)
                {
                    AppLogger.Error($"便签文字在 {retryDelaysMs.Length} 次尝试后仍无法写入剪贴板。");
                    ShowError(AppStrings.Get("NoteClipboardWriteError"));
                }
                return;
            }
            if (type is not ("changed" or "fontSize")) return;
            if (message.RootElement.TryGetProperty("fontSize", out JsonElement size) && size.TryGetDouble(out double fontSize))
                _definition.FontSize = Math.Clamp(fontSize, OrganizerNoteRules.MinimumFontSize, OrganizerNoteRules.MaximumFontSize);
            if (type == "changed" && message.RootElement.TryGetProperty("html", out JsonElement html))
            {
                string value = html.GetString() ?? string.Empty;
                if (value.Length <= NoteStore.MaximumHtmlLength) _document.Html = value;
                else ShowError(AppStrings.Get("NoteTooLarge"));
            }
            _saveTimer.Stop();
            _saveTimer.Start();
        }
        catch (Exception ex)
        {
            AppLogger.Error($"无法处理便签编辑消息：{Id}", ex);
        }
    }

    private async Task SendEditorLoadAsync()
    {
        if (!_editorReady || Editor.CoreWebView2 is null) return;
        _ = Editor.Focus(FocusState.Programmatic);
        string script = $"window.__tuckpane?.load({JsonSerializer.Serialize(_document.Html)}," +
            $"{_definition.FontSize.ToString(System.Globalization.CultureInfo.InvariantCulture)}," +
            $"{JsonSerializer.Serialize(GetCssPalette())},{JsonSerializer.Serialize(_definition.ShowRuledLines)}," +
            $"{EditorLanguageArguments()}," +
            $"{JsonSerializer.Serialize(AppLogger.PerformanceTraceEnabled)})";
        await Editor.CoreWebView2.ExecuteScriptAsync(script);
    }

    private async Task SendEditorLanguageAsync()
    {
        if (Editor.CoreWebView2 is not { } core) return;
        try { await core.ExecuteScriptAsync($"window.__tuckpane?.setLanguage({EditorLanguageArguments()})"); }
        catch (Exception ex) { AppLogger.Error($"无法更新便签编辑器语言：{Id}", ex); }
    }

    private static string EditorLanguageArguments() => string.Join(',',
        JsonSerializer.Serialize(AppStrings.Get("NotePlaceholder")),
        JsonSerializer.Serialize(AppStrings.GetLanguageTag(AppStrings.Language)),
        JsonSerializer.Serialize(AppStrings.Get("NotePastedImage")),
        JsonSerializer.Serialize(AppStrings.Get("NoteResizeImage")));

    private async Task FocusEditorAsync()
    {
        if (!_editorReady || Editor.CoreWebView2 is not { } core) return;
        _ = Editor.Focus(FocusState.Programmatic);
        await core.ExecuteScriptAsync("document.getElementById('editor')?.focus()");
    }

    private async Task ReadEditorStateAsync()
    {
        if (!_editorReady || Editor.CoreWebView2 is not { } core) return;
        if (core.IsSuspended) core.Resume();
        string script = _externalPath is null ? "window.__tuckpane?.getState()" : "window.__tuckpane?.getState(false)";
        string json = await core.ExecuteScriptAsync(script);
        if (string.IsNullOrWhiteSpace(json) || json == "null") return;
        using JsonDocument state = JsonDocument.Parse(json);
        if (state.RootElement.TryGetProperty("html", out JsonElement html))
        {
            string value = html.GetString() ?? string.Empty;
            if (value.Length <= NoteStore.MaximumHtmlLength) _document.Html = value;
        }
        if (state.RootElement.TryGetProperty("fontSize", out JsonElement size) && size.TryGetDouble(out double fontSize))
            _definition.FontSize = Math.Clamp(fontSize, OrganizerNoteRules.MinimumFontSize, OrganizerNoteRules.MaximumFontSize);
    }

    private async Task<bool> FlushAsync(bool readEditor)
    {
        _saveTimer.Stop();
        return await FlushCoreAsync(readEditor);
    }

    internal async Task BeginDirectoryRenameAsync()
    {
        CancelIdleReclaim();
        _saveTimer.Stop();
        if (await FlushCoreAsync(readEditor: true, holdForDirectoryRename: true))
        {
            WindowRoot.IsHitTestVisible = false;
            return;
        }
        throw new IOException(AppStrings.Get("NoteDragSaveFailed"));
    }

    internal void EndDirectoryRename()
    {
        WindowRoot.IsHitTestVisible = true;
        _saveSequence.EndDirectoryRename();
    }

    private async Task<bool> FlushCoreAsync(bool readEditor, bool holdForDirectoryRename = false)
    {
        long traceStart = AppLogger.PerformanceTraceEnabled ? Stopwatch.GetTimestamp() : 0;
        _activeSaveCount++;
        try
        {
            await _saveSequence.SaveAsync(readEditor, holdForDirectoryRename);
            if (!_permanentClose && _saveErrorVisible)
            {
                ErrorBar.IsOpen = false;
                _saveErrorVisible = false;
            }
            return true;
        }
        catch (Exception ex)
        {
            AppLogger.Error($"无法保存便签：{Id}", ex);
            if (!_permanentClose) ShowError(AppStrings.Format("NoteSaveErrorFormat", ex.Message), isSaveError: true);
            return false;
        }
        finally
        {
            _activeSaveCount--;
            if (traceStart != 0) AppLogger.Performance($"note-save id={Id} totalMs={Stopwatch.GetElapsedTime(traceStart).TotalMilliseconds:F2}");
        }
    }

    private Func<Task> CaptureWrite()
    {
        _definition.Placement = _placementRecovery.CaptureForSave(_definition.Placement);
        if (_externalPath is null)
        {
            var snapshot = new NoteDocument { Html = _document.Html };
            return async () =>
            {
                await _store.SaveAsync(Id, snapshot);
                await _host.SaveStateAsync();
            };
        }
        // Capture on the UI thread; this snapshot cannot change while the atomic write waits.
        var portable = CapturePortableSnapshot(_definition.Placement);
        PortableNoteSnapshotDigest digest = PortableNoteSnapshotDigest.From(portable);
        if (_lastPortableSave is { } previous && previous.Matches(digest, _skipInitialThemeWrite))
            return () => Task.CompletedTask;
        string path = _externalPath;
        // File opening/replacement also have synchronous phases; keep them off the input dispatcher.
        return async () =>
        {
            await Task.Run(() => _store.SavePortableAsync(path, portable));
            _lastPortableSave = digest;
            _skipInitialThemeWrite = false;
        };
    }

    private PortableNoteDocument CapturePortableSnapshot(NoteWindowPlacement placement) => new()
    {
        Theme = _definition.Theme,
        FontSize = _definition.FontSize,
        ShowRuledLines = _definition.ShowRuledLines,
        Placement = NotePlacementRecovery.ToPortable(placement),
        Html = _document.Html
    };

    private sealed class PortableNoteSnapshotDigest
    {
        private readonly NoteTheme _theme;
        private readonly double _fontSize;
        private readonly bool _showRuledLines;
        private readonly PortableNotePlacement? _placement;
        private readonly int _htmlLength;
        private readonly byte[] _htmlSha256;

        private PortableNoteSnapshotDigest(
            NoteTheme theme,
            double fontSize,
            bool showRuledLines,
            PortableNotePlacement? placement,
            int htmlLength,
            byte[] htmlSha256)
        {
            _theme = theme;
            _fontSize = fontSize;
            _showRuledLines = showRuledLines;
            _placement = placement;
            _htmlLength = htmlLength;
            _htmlSha256 = htmlSha256;
        }

        internal static PortableNoteSnapshotDigest From(PortableNoteDocument document)
        {
            string html = document.Html ?? string.Empty;
            // Hash UTF-16 char span directly to avoid allocating a multi-MB UTF-8 byte[] on the LOH.
            byte[] hash = SHA256.HashData(MemoryMarshal.AsBytes(html.AsSpan()));
            return new PortableNoteSnapshotDigest(
                document.Theme,
                document.FontSize,
                document.ShowRuledLines,
                document.Placement is null ? null : new PortableNotePlacement
                {
                    MonitorDevice = document.Placement.MonitorDevice,
                    MonitorId = document.Placement.MonitorId,
                    XDip = document.Placement.XDip,
                    YDip = document.Placement.YDip,
                    WidthDip = document.Placement.WidthDip,
                    HeightDip = document.Placement.HeightDip
                },
                html.Length,
                hash);
        }

        internal bool Matches(PortableNoteSnapshotDigest other, bool ignoreTheme) =>
            (ignoreTheme || _theme == other._theme) &&
            _fontSize == other._fontSize &&
            _showRuledLines == other._showRuledLines &&
            _htmlLength == other._htmlLength &&
            _htmlSha256.AsSpan().SequenceEqual(other._htmlSha256) &&
            ((_placement, other._placement) switch
            {
                (null, null) => true,
                ({ } first, { } second) => first.XDip == second.XDip && first.YDip == second.YDip &&
                    first.WidthDip == second.WidthDip && first.HeightDip == second.HeightDip &&
                    string.Equals(first.MonitorDevice, second.MonitorDevice, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(first.MonitorId ?? string.Empty, second.MonitorId ?? string.Empty, StringComparison.OrdinalIgnoreCase),
                _ => false
            });
    }

    internal static bool PortableSnapshotsMatch(PortableNoteDocument previous, PortableNoteDocument current, bool ignoreTheme) =>
        (ignoreTheme || previous.Theme == current.Theme) && previous.FontSize == current.FontSize &&
        previous.ShowRuledLines == current.ShowRuledLines && previous.Html == current.Html &&
        ((previous.Placement, current.Placement) switch
        {
            (null, null) => true,
            ({ } first, { } second) => first.XDip == second.XDip && first.YDip == second.YDip &&
                first.WidthDip == second.WidthDip && first.HeightDip == second.HeightDip &&
                string.Equals(first.MonitorDevice, second.MonitorDevice, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(first.MonitorId ?? string.Empty, second.MonitorId ?? string.Empty, StringComparison.OrdinalIgnoreCase),
            _ => false
        });

    private async Task EnsureDocumentLoadedAsync()
    {
        _documentLoadTask ??= _store.LoadAsync(Id);
        _document = await _documentLoadTask;
    }

    private void ColorButton_Click(object sender, RoutedEventArgs e)
    {
        var flyout = new MenuFlyout();
        foreach (NoteThemeColors colors in NoteThemePalette.All)
        {
            var item = new ToggleMenuFlyoutItem
            {
                Text = AppStrings.Get(colors.NameKey),
                Tag = colors.Theme,
                IsChecked = colors.Theme == _definition.Theme
            };
            AutomationProperties.SetAutomationId(item, $"NoteTheme-{colors.Theme}");
            item.Click += ThemeItem_Click;
            flyout.Items.Add(item);
        }
        flyout.ShowAt(ColorButton);
    }

    private async void ThemeItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleMenuFlyoutItem { Tag: NoteTheme theme }) return;
        try
        {
            await _host.SetNoteThemeAsync(theme);
        }
        catch (Exception ex)
        {
            AppLogger.Error($"无法保存全局便签主题：{theme}", ex);
            ShowError(AppStrings.Format("NoteThemeChangeErrorFormat", ex.Message));
        }
    }

    private async void RuledLinesButton_Click(object sender, RoutedEventArgs e)
    {
        if (_permanentClose) return;
        try
        {
            _definition.ShowRuledLines = RuledLinesButton.IsChecked == true;
            if (_editorReady && Editor.CoreWebView2 is { } core)
                await core.ExecuteScriptAsync(
                    $"window.__tuckpane?.setRuledLines({JsonSerializer.Serialize(_definition.ShowRuledLines)})");
            if (_permanentClose) return;
            await PersistMetadataAsync();
            if (!_permanentClose) await FocusEditorAsync();
        }
        catch (Exception ex)
        {
            AppLogger.Error($"切换便签横线失败：{Id}", ex);
            if (!_permanentClose) ShowError(AppStrings.Format("NoteEditorErrorFormat", ex.Message));
        }
    }

    private async Task PersistMetadataAsync()
    {
        if (_externalPath is null) await _host.SaveStateAsync();
        else await FlushAsync(readEditor: false);
    }

    private void ApplyTheme()
    {
        IReadOnlyDictionary<string, string> css = GetCssPalette();
        Color surface = ParseColor(css["surface"]);
        Color editor = ParseColor(css["editor"]);
        Color accent = ParseColor(css["accent"]);
        Color text = ParseColor(css["text"]);
        WindowFrame.Background = new SolidColorBrush(editor);
        DragTitleBar.Background = new SolidColorBrush(surface);
        NoteTitleText.Foreground = new SolidColorBrush(text);
        NoteTitleEditor.Foreground = new SolidColorBrush(text);
        ColorButton.Foreground = new SolidColorBrush(accent);
        _themeBrushes.Set(ColorButton.Resources, "ButtonBackgroundPointerOver",
            ColorHelper.FromArgb(30, accent.R, accent.G, accent.B));
        _themeBrushes.Set(ColorButton.Resources, "ButtonBackgroundPressed",
            ColorHelper.FromArgb(52, accent.R, accent.G, accent.B));
        _themeBrushes.Set(ColorButton.Resources, "ButtonForegroundPointerOver", accent);
        _themeBrushes.Set(ColorButton.Resources, "ButtonForegroundPressed", accent);
        RuledLinesButton.Foreground = new SolidColorBrush(text);
        _themeBrushes.Set(RuledLinesButton.Resources, "ToggleButtonBackgroundPointerOver",
            ColorHelper.FromArgb(24, accent.R, accent.G, accent.B));
        _themeBrushes.Set(RuledLinesButton.Resources, "ToggleButtonBackgroundPressed",
            ColorHelper.FromArgb(42, accent.R, accent.G, accent.B));
        _themeBrushes.Set(RuledLinesButton.Resources, "ToggleButtonBackgroundChecked",
            ColorHelper.FromArgb(68, accent.R, accent.G, accent.B));
        _themeBrushes.Set(RuledLinesButton.Resources, "ToggleButtonBackgroundCheckedPointerOver",
            ColorHelper.FromArgb(88, accent.R, accent.G, accent.B));
        _themeBrushes.Set(RuledLinesButton.Resources, "ToggleButtonBackgroundCheckedPressed",
            ColorHelper.FromArgb(108, accent.R, accent.G, accent.B));
        _themeBrushes.Set(RuledLinesButton.Resources, "ToggleButtonBackgroundCheckedDisabled",
            ColorHelper.FromArgb(34, accent.R, accent.G, accent.B));
        _themeBrushes.Set(RuledLinesButton.Resources, "ToggleButtonForegroundChecked", text);
        _themeBrushes.Set(RuledLinesButton.Resources, "ToggleButtonForegroundCheckedPointerOver", text);
        _themeBrushes.Set(RuledLinesButton.Resources, "ToggleButtonForegroundCheckedPressed", text);
        _themeBrushes.Set(RuledLinesButton.Resources, "ToggleButtonForegroundCheckedDisabled", text);
        MinimizeButton.Foreground = new SolidColorBrush(text);
        _themeBrushes.Set(MinimizeButton.Resources, "ButtonBackgroundPointerOver", ColorHelper.FromArgb(24, text.R, text.G, text.B));
        _themeBrushes.Set(MinimizeButton.Resources, "ButtonBackgroundPressed", ColorHelper.FromArgb(42, text.R, text.G, text.B));
        _themeBrushes.Set(MinimizeButton.Resources, "ButtonForegroundPointerOver", text);
        _themeBrushes.Set(MinimizeButton.Resources, "ButtonForegroundPressed", text);
        CloseButton.Foreground = new SolidColorBrush(text);
        Color closeHover = _accessibility.HighContrast ? accent : ColorHelper.FromArgb(255, 196, 43, 28);
        Color closePressed = _accessibility.HighContrast ? accent : ColorHelper.FromArgb(255, 164, 38, 25);
        Color closeForeground = _accessibility.HighContrast ? surface : Colors.White;
        _themeBrushes.Set(CloseButton.Resources, "ButtonBackgroundPointerOver", closeHover);
        _themeBrushes.Set(CloseButton.Resources, "ButtonBackgroundPressed", closePressed);
        _themeBrushes.Set(CloseButton.Resources, "ButtonForegroundPointerOver", closeForeground);
        _themeBrushes.Set(CloseButton.Resources, "ButtonForegroundPressed", closeForeground);
    }

    private IReadOnlyDictionary<string, string> GetCssPalette()
    {
        if (!_accessibility.HighContrast)
        {
            IReadOnlyDictionary<string, string> theme = NoteThemePalette.Get(_definition.Theme).Css;
            Color editor = ParseColor(theme["editor"]);
            Color rule = ParseColor(theme["border"]);
            return new Dictionary<string, string>(theme)
            {
                ["rule"] = $"rgba({rule.R}, {rule.G}, {rule.B}, 0.5)",
                ["caret"] = IsDark(editor) ? "#FFFFFF" : "#000000",
                ["scroll-thumb"] = Darken(editor, .22),
                ["scroll-thumb-hover"] = Darken(editor, .30)
            };
        }
        var settings = new UISettings();
        string foreground = ToHex(settings.GetColorValue(UIColorType.Foreground));
        return new Dictionary<string, string>
        {
            ["surface"] = ToHex(settings.GetColorValue(UIColorType.Background)),
            ["editor"] = ToHex(settings.GetColorValue(UIColorType.Background)),
            ["accent"] = ToHex(settings.GetColorValue(UIColorType.Accent)),
            ["border"] = foreground,
            ["text"] = foreground,
            ["muted"] = foreground,
            ["rule"] = foreground,
            ["caret"] = foreground,
            ["scroll-thumb"] = foreground,
            ["scroll-thumb-hover"] = foreground
        };
    }

    private static string ToHex(Color color) => $"#{color.R:X2}{color.G:X2}{color.B:X2}";
    private static bool IsDark(Color color) => color.R * 299 + color.G * 587 + color.B * 114 < 128000;
    private static string Darken(Color color, double amount) => ToHex(ColorHelper.FromArgb(255,
        (byte)Math.Round(color.R * (1 - amount)),
        (byte)Math.Round(color.G * (1 - amount)),
        (byte)Math.Round(color.B * (1 - amount))));
    private static Color ParseColor(string value) => ColorHelper.FromArgb(255,
        Convert.ToByte(value.Substring(1, 2), 16),
        Convert.ToByte(value.Substring(3, 2), 16),
        Convert.ToByte(value.Substring(5, 2), 16));

    private async void WindowRoot_ActualThemeChanged(FrameworkElement sender, object args)
    {
        if (_permanentClose) return;
        try
        {
            ApplyTheme();
            if (_editorReady && Editor.CoreWebView2 is { } core && !core.IsSuspended)
                await core.ExecuteScriptAsync($"window.__tuckpane?.setTheme({JsonSerializer.Serialize(GetCssPalette())})");
        }
        catch (Exception ex)
        {
            AppLogger.Error($"同步便签系统主题失败：{Id}", ex);
        }
    }

    private void MinimizeButton_Click(object sender, RoutedEventArgs e)
    {
        if (_appWindow.Presenter is OverlappedPresenter presenter) presenter.Minimize();
    }

    private async void CloseButton_Click(object sender, RoutedEventArgs e)
    {
        try { await HideAsync(); }
        catch (Exception ex) { AppLogger.Error($"隐藏便签失败：{Id}", ex); }
    }

    private void TitleDragSurface_SizeChanged(object sender, SizeChangedEventArgs e)
        => UpdateTitlePassthrough();

    private void UpdateTitlePassthrough()
    {
        FrameworkElement target = _renaming ? TitleDragSurface : NoteTitleText;
        if (_titleInput is null || target.ActualWidth <= 0 || target.ActualHeight <= 0) return;
        Rect bounds = target.TransformToVisual(WindowRoot)
            .TransformBounds(new Rect(0, 0, target.ActualWidth, target.ActualHeight));
        double scale = Math.Max(1, NativeMethods.GetDpiForWindow(_hwnd) / 96d);
        _titleInput.SetRegionRects(
            NonClientRegionKind.Passthrough,
            [new RectInt32(
                (int)Math.Floor(bounds.X * scale),
                (int)Math.Floor(bounds.Y * scale),
                Math.Max(1, (int)Math.Ceiling(bounds.Width * scale)),
                Math.Max(1, (int)Math.Ceiling(bounds.Height * scale))) ]);
    }

    private void NoteTitleText_Tapped(object sender, TappedRoutedEventArgs e)
    {
        BeginRename();
        e.Handled = true;
    }

    private void BeginRename()
    {
        if (_renaming) return;
        _renaming = true;
        ErrorBar.IsOpen = false;
        NoteTitleEditor.Text = _definition.Name;
        NoteTitleText.Visibility = Visibility.Collapsed;
        NoteTitleEditor.Visibility = Visibility.Visible;
        UpdateTitlePassthrough();
        NoteTitleEditor.Focus(FocusState.Programmatic);
        NoteTitleEditor.SelectAll();
    }

    private async void NoteTitleEditor_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Escape)
        {
            CancelRename();
            e.Handled = true;
        }
        else if (e.Key == Windows.System.VirtualKey.Enter)
        {
            e.Handled = true;
            await CommitRenameAsync();
        }
    }

    private async void NoteTitleEditor_LostFocus(object sender, RoutedEventArgs e) => await CommitRenameAsync();

    private async Task CommitRenameAsync()
    {
        if (!_renaming || _renameCommitInProgress) return;
        _renameCommitInProgress = true;
        try
        {
            string candidate = NoteTitleEditor.Text;
            if (_externalPath is null)
            {
                if (_organizerId is not Guid organizerId) throw new InvalidOperationException(AppStrings.Get("NoteSaveErrorFormat"));
                await _host.RenameNoteAsync(organizerId, Id, candidate);
            }
            else
            {
                await _host.RenameExternalNoteAsync(_externalPath, candidate);
            }
            EndRename();
        }
        catch (Exception ex)
        {
            AppLogger.Error($"无法重命名便签：{Id}", ex);
            ShowError(ex.Message);
        }
        finally
        {
            _renameCommitInProgress = false;
            if (_renaming)
            {
                NoteTitleEditor.Focus(FocusState.Programmatic);
                NoteTitleEditor.SelectAll();
            }
        }
    }

    private void CancelRename()
    {
        if (!_renaming) return;
        NoteTitleEditor.Text = _definition.Name;
        EndRename();
    }

    private void EndRename()
    {
        _renaming = false;
        NoteTitleEditor.Visibility = Visibility.Collapsed;
        NoteTitleText.Visibility = Visibility.Visible;
        UpdateTitlePassthrough();
    }

    private const double MinimumWidthDip = 280;
    private const double MinimumHeightDip = 220;
    private const double MaximumWidthDip = 1600;
    private const double MaximumHeightDip = 1200;
    private long _restorePlacementVersion;

    internal void FlushSyncForSessionEnd()
    {
        if (_permanentClose) return;
        _saveTimer.Stop();
        _definition.Placement = _placementRecovery.CaptureForSave(_definition.Placement);
        if (_externalPath is null) return;
        try
        {
            PortableNoteDocument portable = CapturePortableSnapshot(_definition.Placement);
            PortableNoteSnapshotDigest digest = PortableNoteSnapshotDigest.From(portable);
            if (_lastPortableSave is { } previous && previous.Matches(digest, _skipInitialThemeWrite))
            {
                return;
            }
            _store.SavePortableSync(_externalPath, portable);
            _lastPortableSave = digest;
            _skipInitialThemeWrite = false;
        }
        catch (Exception ex)
        {
            AppLogger.Error("Synchronous note flush during Windows session end failed.", ex);
        }
    }

    private void RestorePlacement()
    {
        NoteWindowPlacement placement = _placementRecovery.CaptureForSave(_definition.Placement);
        DisplayInfo display = DisplayPlacementService.ResolveDisplay(placement.MonitorId, placement.MonitorDevice, out bool isFallback);
        if (DisplayPlacementService.BackfillMonitorIdentity(placement, display, isFallback))
        {
            _definition.Placement = placement;
        }
        int width = Math.Max(1, (int)Math.Round(placement.WidthDip * display.Scale));
        int height = Math.Max(1, (int)Math.Round(placement.HeightDip * display.Scale));
        bool hasSavedLocation = !string.IsNullOrWhiteSpace(placement.MonitorId) || !string.IsNullOrWhiteSpace(placement.MonitorDevice);
        int left = !hasSavedLocation
            ? display.Work.Left + (display.Work.Width - width) / 2
            : display.Work.Left + (int)Math.Round(placement.XDip * display.Scale);
        int top = !hasSavedLocation
            ? display.Work.Top + (display.Work.Height - height) / 2
            : display.Work.Top + (int)Math.Round(placement.YDip * display.Scale);
        NativeMethods.RECT bounds = DisplayPlacementService.ClampOverlappedWindow(new NativeMethods.RECT
        {
            Left = left,
            Top = top,
            Right = left + width,
            Bottom = top + height
        }, display.Work, DisplayPlacementService.TryGetOverlappedFrameInsets(_hwnd, display.Scale));
        _restoringPlacement = true;
        long restoreVersion = ++_restorePlacementVersion;
        _appWindow.MoveAndResize(new RectInt32(bounds.Left, bounds.Top, bounds.Width, bounds.Height));
        if (!DispatcherQueue.TryEnqueue(() =>
            {
                if (_restorePlacementVersion == restoreVersion) _restoringPlacement = false;
            }))
        {
            _restoringPlacement = false;
        }
    }

    private void AppWindow_Changed(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (_restoringPlacement || !_visible || (!args.DidPositionChange && !args.DidSizeChange) ||
            sender.Presenter is not OverlappedPresenter { State: OverlappedPresenterState.Restored }) return;
        if (args.DidSizeChange)
        {
            DisplayInfo currentDisplay = DisplayPlacementService.ForBounds(new NativeMethods.RECT
            {
                Left = sender.Position.X,
                Top = sender.Position.Y,
                Right = sender.Position.X + sender.Size.Width,
                Bottom = sender.Position.Y + sender.Size.Height
            });
            int clampedWidth = Math.Clamp(sender.Size.Width,
                (int)Math.Round(MinimumWidthDip * currentDisplay.Scale),
                (int)Math.Round(MaximumWidthDip * currentDisplay.Scale));
            int clampedHeight = Math.Clamp(sender.Size.Height,
                (int)Math.Round(MinimumHeightDip * currentDisplay.Scale),
                (int)Math.Round(MaximumHeightDip * currentDisplay.Scale));
            if (clampedWidth != sender.Size.Width || clampedHeight != sender.Size.Height)
            {
                _restoringPlacement = true;
                sender.Resize(new SizeInt32(clampedWidth, clampedHeight));
                _restoringPlacement = false;
            }
        }
        if (!NativeMethods.GetWindowRect(_hwnd, out NativeMethods.RECT bounds)) return;
        DisplayInfo display = DisplayPlacementService.ForBounds(bounds);
        double widthDip = Math.Clamp(bounds.Width / display.Scale, MinimumWidthDip, MaximumWidthDip);
        double heightDip = Math.Clamp(bounds.Height / display.Scale, MinimumHeightDip, MaximumHeightDip);
        NoteWindowPlacement? placement = _placementRecovery.CaptureWindowChange(new NoteWindowPlacement
        {
            MonitorDevice = display.Device,
            MonitorId = string.IsNullOrWhiteSpace(display.MonitorId) ? null : display.MonitorId,
            XDip = (bounds.Left - display.Work.Left) / display.Scale,
            YDip = (bounds.Top - display.Work.Top) / display.Scale,
            WidthDip = widthDip,
            HeightDip = heightDip
        }, sender.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Restored });
        if (placement is null) return;
        _definition.Placement = placement;
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    private void AppWindow_Closing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_permanentClose) return;
        args.Cancel = true;
        _ = HideAsync();
    }

    private void NoteWindow_Closed(object sender, WindowEventArgs args)
    {
        CancelIdleReclaim();
        _saveTimer.Stop();
        _saveTimer.Tick -= SaveTimer_Tick;
        _idleReclaimTimer.Tick -= IdleReclaimTimer_Tick;
        Activated -= NoteWindow_Activated;
        Closed -= NoteWindow_Closed;
        WindowRoot.ActualThemeChanged -= WindowRoot_ActualThemeChanged;
        if (_appWindow is not null)
        {
            _appWindow.Changed -= AppWindow_Changed;
            _appWindow.Closing -= AppWindow_Closing;
        }
        if (_coreWebView2 is { } core)
        {
            core.NewWindowRequested -= CoreWebView2_NewWindowRequested;
            core.NavigationStarting -= CoreWebView2_NavigationStarting;
            core.WebMessageReceived -= CoreWebView2_WebMessageReceived;
            _coreWebView2 = null;
        }
        _chrome?.Dispose();
        _chrome = null;
        Editor.Close();
    }

    private void ShowError(string message, bool isSaveError = false)
    {
        _saveErrorVisible = isSaveError;
        ErrorBar.Message = message;
        ErrorBar.IsOpen = true;
    }
}
