using TuckPane.Core;

namespace TuckPane.Services;

public enum TrayCommand
{
    OpenConsole = 1,
    ShowAll = 2,
    HideAll = 3,
    ToggleStartup = 4,
    CancelTransfer = 5,
    Exit = 6
}

public sealed class TrayIconService : IDisposable
{
    private const uint CallbackMessage = NativeMethods.WM_APP + 73;
    private const uint IconId = 1;
    private static readonly UIntPtr SubclassId = new(0x47464F4CUL);
    private static readonly uint TaskbarCreatedMessage = NativeMethods.RegisterWindowMessage("TaskbarCreated");
    private readonly IntPtr _window;
    private readonly Func<bool> _isStartupEnabled;
    private readonly Func<bool> _isTransferActive;
    private readonly Action<TrayCommand> _command;
    private readonly NativeMethods.SubclassProc _subclass;
    private readonly Func<string>? _lifecycleContext;
    private readonly Action? _onSessionEnding;
    private readonly Action? _onDisplayChanged;
    private readonly Action? _onTaskbarRecreated;
    private NativeMethods.NOTIFYICONDATA _data;
    private IntPtr _icon;
    private bool _disposed;
    private bool _sessionEndFlushed;

    public TrayIconService(
        IntPtr window,
        Func<bool> isStartupEnabled,
        Func<bool> isTransferActive,
        Action<TrayCommand> command,
        Func<string>? lifecycleContext = null,
        Action? onSessionEnding = null,
        Action? onDisplayChanged = null,
        Action? onTaskbarRecreated = null)
    {
        _window = window;
        _isStartupEnabled = isStartupEnabled;
        _isTransferActive = isTransferActive;
        _command = command;
        _subclass = WindowProc;
        _lifecycleContext = lifecycleContext;
        _onSessionEnding = onSessionEnding;
        _onDisplayChanged = onDisplayChanged;
        _onTaskbarRecreated = onTaskbarRecreated;

        string iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "TuckPane.ico");
        _icon = NativeMethods.LoadImage(IntPtr.Zero, iconPath, NativeMethods.IMAGE_ICON, 0, 0, NativeMethods.LR_LOADFROMFILE | NativeMethods.LR_DEFAULTSIZE);
        _data = CreateData();
        bool subclassAdded = NativeMethods.SetWindowSubclass(_window, _subclass, SubclassId, IntPtr.Zero);
        (bool iconAdded, bool versionSet) = AddIcon();
        AppLogger.Lifecycle("tray-created", $"hwnd=0x{_window:X} subclass={subclassAdded} icon={iconAdded} version={versionSet}");
    }

    private (bool Added, bool VersionSet) AddIcon()
    {
        bool added = NativeMethods.Shell_NotifyIcon(NativeMethods.NIM_ADD, ref _data);
        _data.uTimeoutOrVersion = NativeMethods.NOTIFYICON_VERSION_4;
        bool versionSet = NativeMethods.Shell_NotifyIcon(NativeMethods.NIM_SETVERSION, ref _data);
        return (added, versionSet);
    }

    public void ApplyLanguage()
    {
        _data.szTip = AppStrings.Get("AppTitle");
        _data.uFlags = NativeMethods.NIF_TIP | NativeMethods.NIF_MESSAGE | NativeMethods.NIF_ICON;
        _ = NativeMethods.Shell_NotifyIcon(NativeMethods.NIM_MODIFY, ref _data);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        AppLogger.Lifecycle("tray-dispose", $"hwnd=0x{_window:X}");
        _ = NativeMethods.Shell_NotifyIcon(NativeMethods.NIM_DELETE, ref _data);
        _ = NativeMethods.RemoveWindowSubclass(_window, _subclass, SubclassId);
        if (_icon != IntPtr.Zero)
        {
            _ = NativeMethods.DestroyIcon(_icon);
            _icon = IntPtr.Zero;
        }
    }

    private IntPtr WindowProc(IntPtr hWnd, uint message, UIntPtr wParam, IntPtr lParam, UIntPtr subclassId, IntPtr referenceData)
    {
        string? lifecycle = LifecycleDiagnostics.DescribeWindowMessage(message, wParam.ToUInt64(), lParam.ToInt64());
        if (lifecycle is not null)
        {
            try
            {
                AppLogger.Lifecycle(lifecycle, $"source=host-message hwnd=0x{hWnd:X} message=0x{message:X} " +
                    $"wParam=0x{wParam.ToUInt64():X} lParam=0x{lParam.ToInt64():X} {_lifecycleContext?.Invoke()}");
            }
            catch { /* A diagnostic callback must never interrupt the native message chain. */ }
        }
        if (!_disposed && message is NativeMethods.WM_QUERYENDSESSION or NativeMethods.WM_ENDSESSION)
        {
            if (message == NativeMethods.WM_ENDSESSION && wParam == UIntPtr.Zero)
            {
                _sessionEndFlushed = false;
            }
            else if (!_sessionEndFlushed)
            {
                _sessionEndFlushed = true;
                try { _onSessionEnding?.Invoke(); }
                catch (Exception ex) { AppLogger.Error("Failed to flush state during Windows session end.", ex); }
            }
        }
        if (!_disposed && message is NativeMethods.WM_DISPLAYCHANGE or NativeMethods.WM_SETTINGCHANGE)
        {
            DisplayPlacementService.InvalidateDisplayCache();
            if (message == NativeMethods.WM_SETTINGCHANGE)
            {
                StorageService.InvalidateExplorerPreferencesCache();
            }
            if (message == NativeMethods.WM_DISPLAYCHANGE ||
                (message == NativeMethods.WM_SETTINGCHANGE && wParam == (UIntPtr)NativeMethods.SPI_SETWORKAREA))
            {
                try { _onDisplayChanged?.Invoke(); }
                catch (Exception ex) { AppLogger.Error("Failed to dispatch display change notification.", ex); }
            }
        }
        if (!_disposed && TaskbarCreatedMessage != 0 && message == TaskbarCreatedMessage)
        {
            (bool added, bool versionSet) = AddIcon();
            AppLogger.Lifecycle("tray-reconnect", $"hwnd=0x{hWnd:X} icon={added} version={versionSet}");
            try { _onTaskbarRecreated?.Invoke(); }
            catch (Exception ex) { AppLogger.Error("Failed to dispatch taskbar recreation notification.", ex); }
        }
        if (message == CallbackMessage)
        {
            int notification = unchecked((int)((long)lParam & 0xFFFF));
            if (notification is NativeMethods.WM_LBUTTONUP or (int)NativeMethods.WM_LBUTTONDBLCLK or
                NativeMethods.NIN_SELECT or NativeMethods.NIN_KEYSELECT)
            {
                _command(TrayCommand.OpenConsole);
            }
            else if (notification is NativeMethods.WM_RBUTTONUP or (int)NativeMethods.WM_CONTEXTMENU)
            {
                ShowMenu();
            }
            return IntPtr.Zero;
        }
        return NativeMethods.DefSubclassProc(hWnd, message, wParam, lParam);
    }

    private void ShowMenu()
    {
        IntPtr menu = NativeMethods.CreatePopupMenu();
        try
        {
            _ = NativeMethods.AppendMenu(menu, NativeMethods.MF_STRING, (UIntPtr)TrayCommand.OpenConsole, AppStrings.Get("TrayOpenConsole"));
            _ = NativeMethods.AppendMenu(menu, NativeMethods.MF_STRING, (UIntPtr)TrayCommand.ShowAll, AppStrings.Get("TrayShowAll"));
            _ = NativeMethods.AppendMenu(menu, NativeMethods.MF_STRING, (UIntPtr)TrayCommand.HideAll, AppStrings.Get("TrayHideAll"));
            _ = NativeMethods.AppendMenu(menu, NativeMethods.MF_SEPARATOR, UIntPtr.Zero, null);
            uint startupFlags = NativeMethods.MF_STRING | (_isStartupEnabled() ? NativeMethods.MF_CHECKED : 0);
            _ = NativeMethods.AppendMenu(menu, startupFlags, (UIntPtr)TrayCommand.ToggleStartup, AppStrings.Get("TrayStartup"));
            if (_isTransferActive())
            {
                _ = NativeMethods.AppendMenu(menu, NativeMethods.MF_STRING, (UIntPtr)TrayCommand.CancelTransfer, AppStrings.Get("TrayCancelTransfer"));
            }
            _ = NativeMethods.AppendMenu(menu, NativeMethods.MF_SEPARATOR, UIntPtr.Zero, null);
            _ = NativeMethods.AppendMenu(menu, NativeMethods.MF_STRING, (UIntPtr)TrayCommand.Exit, AppStrings.Get("TrayExit"));

            _ = NativeMethods.GetCursorPos(out NativeMethods.POINT point);
            _ = NativeMethods.SetForegroundWindow(_window);
            uint selected = NativeMethods.TrackPopupMenu(menu, NativeMethods.TPM_RETURNCMD | NativeMethods.TPM_RIGHTBUTTON, point.X, point.Y, 0, _window, IntPtr.Zero);
            _ = NativeMethods.PostMessage(_window, NativeMethods.WM_NULL, UIntPtr.Zero, IntPtr.Zero);
            if (selected != 0)
            {
                _command((TrayCommand)selected);
            }
        }
        finally
        {
            _ = NativeMethods.DestroyMenu(menu);
        }
    }

    private NativeMethods.NOTIFYICONDATA CreateData() => new()
    {
        cbSize = (uint)System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.NOTIFYICONDATA>(),
        hWnd = _window,
        uID = IconId,
        uFlags = NativeMethods.NIF_MESSAGE | NativeMethods.NIF_ICON | NativeMethods.NIF_TIP,
        uCallbackMessage = CallbackMessage,
        hIcon = _icon,
        szTip = AppStrings.Get("AppTitle"),
        szInfo = string.Empty,
        szInfoTitle = string.Empty
    };
}
