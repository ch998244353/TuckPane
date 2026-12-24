using TuckPane.Core;

namespace TuckPane.Services;

public sealed class DesktopLayerService : IDisposable
{
    private const uint SpawnWorkerMessage = 0x052C;
    private readonly IntPtr _window;
    private readonly IntPtr _expandedOwner;
    private readonly NativeMethods.SubclassProc _activationGuard;
    private static readonly UIntPtr ActivationSubclassId = new(0x47464C59UL);
    private static IntPtr _lastKnownDesktopIconView;
    private IntPtr _desktopIconView;
    private bool _allowActivation;
    private bool _expanded;
    private bool _stayTopmost;

    public DesktopLayerService(IntPtr window, IntPtr expandedOwner)
    {
        _window = window;
        _expandedOwner = expandedOwner;
        _activationGuard = ActivationGuard;
        ApplyToolWindowStyle();
        _ = NativeMethods.SetWindowSubclass(_window, _activationGuard, ActivationSubclassId, IntPtr.Zero);
        ApplyTransparentChrome();
        Reattach(showWindow: false);
    }

    public void Reattach(bool showWindow = false)
    {
        if (_expanded)
        {
            if (NativeMethods.GetWindowLongPtr(_window, NativeMethods.GWLP_HWNDPARENT) != _expandedOwner)
            {
                _ = NativeMethods.SetWindowLongPtr(_window, NativeMethods.GWLP_HWNDPARENT, _expandedOwner);
            }

            _ = NativeMethods.SetWindowPos(
                _window,
                _stayTopmost ? NativeMethods.HWND_TOPMOST : NativeMethods.HWND_TOP,
                0,
                0,
                0,
                0,
                NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE |
                (showWindow ? NativeMethods.SWP_SHOWWINDOW : 0) | NativeMethods.SWP_NOOWNERZORDER);
            return;
        }

        if (_desktopIconView == IntPtr.Zero || !NativeMethods.IsWindow(_desktopIconView))
        {
            _desktopIconView = GetCachedDesktopIconView();
            if (_desktopIconView == IntPtr.Zero) _desktopIconView = FindDesktopIconView();
        }

        bool ownerChanged = _desktopIconView != IntPtr.Zero &&
            NativeMethods.GetWindowLongPtr(_window, NativeMethods.GWLP_HWNDPARENT) != _desktopIconView;
        if (ownerChanged)
        {
            _ = NativeMethods.SetWindowLongPtr(_window, NativeMethods.GWLP_HWNDPARENT, _desktopIconView);
        }

        uint flags = NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE |
            NativeMethods.SWP_NOOWNERZORDER;
        if (showWindow) flags |= NativeMethods.SWP_SHOWWINDOW;
        PlaceCompactAboveDesktopHost(showWindow, flags);
    }

    private void PlaceCompactAboveDesktopHost(bool showWindow, uint flags)
    {
        bool isTopmost = IsTopmostWindow(_window);
        IntPtr desktopHost = ResolveDesktopHostWindow(_desktopIconView);
        if (desktopHost == IntPtr.Zero || !NativeMethods.IsWindow(desktopHost))
        {
            if (isTopmost)
            {
                _ = NativeMethods.SetWindowPos(
                    _window,
                    NativeMethods.HWND_NOTOPMOST,
                    0,
                    0,
                    0,
                    0,
                    NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE |
                    NativeMethods.SWP_NOOWNERZORDER);
            }
            _ = NativeMethods.SetWindowPos(
                _window,
                NativeMethods.HWND_BOTTOM,
                0,
                0,
                0,
                0,
                flags);
            return;
        }

        List<DesktopZOrderPeer> aboveDesktopHost = CollectWindowsAboveDesktopHost(desktopHost, _desktopIconView);
        DesktopLayerRepairPlan plan = DesktopLayerZOrder.PlanCompactReattach(
            _window,
            isTopmost,
            aboveDesktopHost,
            showWindow);
        ApplyCompactZOrderPlan(plan, flags);
    }

    private void ApplyCompactZOrderPlan(DesktopLayerRepairPlan plan, uint flags)
    {
        if (plan.Kind == DesktopLayerRepairKind.NoOp) return;
        if (plan.Kind == DesktopLayerRepairKind.ShowOnly)
        {
            _ = NativeMethods.SetWindowPos(
                _window,
                IntPtr.Zero,
                0,
                0,
                0,
                0,
                flags | NativeMethods.SWP_NOZORDER);
            return;
        }

        if (plan.ClearTopmostFirst && !plan.UseNotopmostAnchor)
        {
            _ = NativeMethods.SetWindowPos(
                _window,
                NativeMethods.HWND_NOTOPMOST,
                0,
                0,
                0,
                0,
                NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE |
                NativeMethods.SWP_NOOWNERZORDER);
        }

        IntPtr insertAfter = plan.UseNotopmostAnchor ? NativeMethods.HWND_NOTOPMOST : plan.InsertAfter;
        _ = NativeMethods.SetWindowPos(
            _window,
            insertAfter,
            0,
            0,
            0,
            0,
            flags);
    }

    private static IntPtr ResolveDesktopHostWindow(IntPtr desktopIconView)
    {
        if (desktopIconView == IntPtr.Zero || !NativeMethods.IsWindow(desktopIconView)) return IntPtr.Zero;
        IntPtr root = NativeMethods.GetAncestor(desktopIconView, NativeMethods.GA_ROOT);
        if (root != IntPtr.Zero && NativeMethods.IsWindow(root)) return root;
        IntPtr host = desktopIconView;
        for (int depth = 0; depth < 4 && host != IntPtr.Zero; depth++)
        {
            IntPtr parent = NativeMethods.GetParent(host);
            if (parent == IntPtr.Zero) break;
            host = parent;
        }
        return host;
    }

    private static List<DesktopZOrderPeer> CollectWindowsAboveDesktopHost(IntPtr desktopHost, IntPtr desktopIconView)
    {
        var peers = new List<DesktopZOrderPeer>(32);
        IntPtr current = NativeMethods.GetWindow(desktopHost, NativeMethods.GW_HWNDPREV);
        for (int steps = 0; current != IntPtr.Zero && steps < 512; steps++)
        {
            IntPtr owner = NativeMethods.GetWindowLongPtr(current, NativeMethods.GWLP_HWNDPARENT);
            bool isDesktopPeer = owner != IntPtr.Zero && (owner == desktopIconView || owner == desktopHost);
            bool isVisible = NativeMethods.IsWindowVisible(current);
            bool isCloaked = isVisible &&
                NativeMethods.DwmGetWindowAttribute(current, NativeMethods.DWMWA_CLOAKED, out int cloaked, sizeof(int)) >= 0 &&
                cloaked != 0;
            bool isTopmost = IsTopmostWindow(current);
            peers.Add(new DesktopZOrderPeer(current, isVisible, isCloaked, isTopmost, isDesktopPeer));
            if (isVisible && !isCloaked && !isDesktopPeer)
            {
                // First visible normal/topmost application window above the desktop band.
                break;
            }
            current = NativeMethods.GetWindow(current, NativeMethods.GW_HWNDPREV);
        }
        return peers;
    }

    private static bool IsTopmostWindow(IntPtr window) =>
        (NativeMethods.GetWindowLongPtr(window, NativeMethods.GWL_EXSTYLE).ToInt64() & NativeMethods.WS_EX_TOPMOST) != 0;

    public void SetExpanded(bool expanded, bool stayTopmost = false, bool showWindow = false)
    {
        if (!expanded && _stayTopmost)
        {
            _ = NativeMethods.SetWindowPos(
                _window,
                NativeMethods.HWND_NOTOPMOST,
                0,
                0,
                0,
                0,
                NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE |
                NativeMethods.SWP_NOOWNERZORDER);
        }

        _expanded = expanded;
        _stayTopmost = expanded && stayTopmost;
        Reattach(showWindow);
        if (expanded && !stayTopmost) RaiseAboveNormalWindows();
    }

    public void BringAboveDesktopPeers()
    {
        Reattach(showWindow: true);
        if (_expanded)
        {
            _ = NativeMethods.SetWindowPos(
                _window,
                _stayTopmost ? NativeMethods.HWND_TOPMOST : NativeMethods.HWND_TOP,
                0,
                0,
                0,
                0,
                NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_SHOWWINDOW);
            return;
        }

        IntPtr desktopHost = ResolveDesktopHostWindow(_desktopIconView);
        if (desktopHost == IntPtr.Zero || !NativeMethods.IsWindow(desktopHost)) return;
        List<DesktopZOrderPeer> aboveDesktopHost = CollectWindowsAboveDesktopHost(desktopHost, _desktopIconView);
        DesktopLayerRepairPlan plan = DesktopLayerZOrder.PlanBringAboveDesktopPeers(
            _window,
            IsTopmostWindow(_window),
            aboveDesktopHost);
        uint flags = NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE |
            NativeMethods.SWP_SHOWWINDOW | NativeMethods.SWP_NOOWNERZORDER;
        ApplyCompactZOrderPlan(plan, flags);
    }

    public void SetTransientOwner(IntPtr owner)
    {
        if (owner == IntPtr.Zero || !NativeMethods.IsWindow(owner)) return;
        if (NativeMethods.GetWindowLongPtr(_window, NativeMethods.GWLP_HWNDPARENT) != owner)
            _ = NativeMethods.SetWindowLongPtr(_window, NativeMethods.GWLP_HWNDPARENT, owner);
        _ = NativeMethods.SetWindowPos(
            _window,
            NativeMethods.HWND_TOP,
            0,
            0,
            0,
            0,
            NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE |
            NativeMethods.SWP_SHOWWINDOW | NativeMethods.SWP_NOOWNERZORDER);
    }

    public void SetInputActivation(bool enabled)
    {
        _allowActivation = enabled;
        if (enabled && _stayTopmost)
        {
            _ = NativeMethods.SetWindowPos(
                _window,
                NativeMethods.HWND_NOTOPMOST,
                0,
                0,
                0,
                0,
                NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE |
                NativeMethods.SWP_NOOWNERZORDER);
        }
        long style = NativeMethods.GetWindowLongPtr(_window, NativeMethods.GWL_EXSTYLE).ToInt64();
        style = enabled ? style & ~NativeMethods.WS_EX_NOACTIVATE : style | NativeMethods.WS_EX_NOACTIVATE;
        _ = NativeMethods.SetWindowLongPtr(_window, NativeMethods.GWL_EXSTYLE, new IntPtr(style));
        _ = NativeMethods.SetWindowPos(
            _window,
            NativeMethods.HWND_TOP,
            0,
            0,
            0,
            0,
            NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_FRAMECHANGED |
            NativeMethods.SWP_SHOWWINDOW | NativeMethods.SWP_NOOWNERZORDER);

        if (enabled)
        {
            _ = NativeMethods.SetWindowLongPtr(_window, NativeMethods.GWLP_HWNDPARENT, _expandedOwner);
            _ = NativeMethods.SetWindowPos(
                _window,
                NativeMethods.HWND_TOP,
                0,
                0,
                0,
                0,
                NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_SHOWWINDOW |
                NativeMethods.SWP_NOOWNERZORDER);
            _ = NativeMethods.SetForegroundWindow(_window);
        }
        else
        {
            Reattach();
        }
    }

    public void Dispose()
    {
        if (NativeMethods.IsWindow(_window))
        {
            _ = NativeMethods.RemoveWindowSubclass(_window, _activationGuard, ActivationSubclassId);
            _ = NativeMethods.SetWindowLongPtr(_window, NativeMethods.GWLP_HWNDPARENT, _expandedOwner);
        }
    }

    private void ApplyToolWindowStyle()
    {
        long windowStyle = NativeMethods.GetWindowLongPtr(_window, NativeMethods.GWL_STYLE).ToInt64();
        windowStyle &= ~(
            NativeMethods.WS_CAPTION |
            NativeMethods.WS_THICKFRAME |
            NativeMethods.WS_SYSMENU |
            NativeMethods.WS_MINIMIZEBOX |
            NativeMethods.WS_MAXIMIZEBOX);
        windowStyle |= NativeMethods.WS_POPUP;
        _ = NativeMethods.SetWindowLongPtr(_window, NativeMethods.GWL_STYLE, new IntPtr(windowStyle));

        long style = NativeMethods.GetWindowLongPtr(_window, NativeMethods.GWL_EXSTYLE).ToInt64();
        style |= NativeMethods.WS_EX_TOOLWINDOW | NativeMethods.WS_EX_NOACTIVATE;
        style &= ~NativeMethods.WS_EX_APPWINDOW;
        _ = NativeMethods.SetWindowLongPtr(_window, NativeMethods.GWL_EXSTYLE, new IntPtr(style));
        _ = NativeMethods.SetWindowPos(
            _window,
            IntPtr.Zero,
            0,
            0,
            0,
            0,
            NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_FRAMECHANGED);
    }

    private void RaiseAboveNormalWindows()
    {
        // HWND_TOP cannot reliably cross the foreground boundary for a no-activate window.
        const uint flags = NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE |
            NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_SHOWWINDOW;
        _ = NativeMethods.SetWindowPos(_window, NativeMethods.HWND_TOPMOST, 0, 0, 0, 0, flags);
        _ = NativeMethods.SetWindowPos(_window, NativeMethods.HWND_NOTOPMOST, 0, 0, 0, 0, flags);
    }

    internal void ApplyTransparentChrome()
    {
        if (!NativeMethods.SupportsWindows11DwmAttributes ||
            _window == IntPtr.Zero ||
            !NativeMethods.IsWindow(_window))
            return;

        int corner = NativeMethods.DWMWCP_DONOTROUND;
        _ = NativeMethods.DwmSetWindowAttribute(
            _window,
            NativeMethods.DWMWA_WINDOW_CORNER_PREFERENCE,
            ref corner,
            sizeof(int));
        int border = NativeMethods.DWMWA_COLOR_NONE;
        _ = NativeMethods.DwmSetWindowAttribute(
            _window,
            NativeMethods.DWMWA_BORDER_COLOR,
            ref border,
            sizeof(int));
    }

    private static readonly int MinTrackSizeXOffset =
        System.Runtime.InteropServices.Marshal.OffsetOf<NativeMethods.MINMAXINFO>(nameof(NativeMethods.MINMAXINFO.MinTrackSize)).ToInt32();
    private static readonly int MinTrackSizeYOffset =
        MinTrackSizeXOffset + System.Runtime.InteropServices.Marshal.OffsetOf<NativeMethods.POINT>(nameof(NativeMethods.POINT.Y)).ToInt32();

    private IntPtr ActivationGuard(IntPtr hWnd, uint message, UIntPtr wParam, IntPtr lParam, UIntPtr subclassId, IntPtr referenceData)
    {
        if (message == NativeMethods.WM_MOUSEACTIVATE && !_allowActivation)
        {
            return new IntPtr(NativeMethods.MA_NOACTIVATE);
        }
        if (message == NativeMethods.WM_GETMINMAXINFO && lParam != IntPtr.Zero)
        {
            System.Runtime.InteropServices.Marshal.WriteInt32(lParam, MinTrackSizeXOffset, 1);
            System.Runtime.InteropServices.Marshal.WriteInt32(lParam, MinTrackSizeYOffset, 1);
            return IntPtr.Zero;
        }
        IntPtr result = NativeMethods.DefSubclassProc(hWnd, message, wParam, lParam);
        if (message is NativeMethods.WM_NCACTIVATE or
            NativeMethods.WM_THEMECHANGED or
            NativeMethods.WM_DWMCOMPOSITIONCHANGED or
            NativeMethods.WM_SETTINGCHANGE)
        {
            ApplyTransparentChrome();
        }
        return result;
    }

    internal static IntPtr FindDesktopIconView(bool allowWorkerSpawn = true)
    {
        IntPtr found = IntPtr.Zero;
        NativeMethods.EnumWindows((window, _) =>
        {
            if (!IsDesktopHostWindow(window)) return true;
            IntPtr child = NativeMethods.FindWindowEx(window, IntPtr.Zero, "SHELLDLL_DefView", null);
            if (child == IntPtr.Zero)
            {
                return true;
            }
            found = child;
            return false;
        }, IntPtr.Zero);

        if (found != IntPtr.Zero)
        {
            Volatile.Write(ref _lastKnownDesktopIconView, found);
            return found;
        }

        if (!allowWorkerSpawn) return IntPtr.Zero;

        IntPtr progman = NativeMethods.FindWindow("Progman", null);
        if (progman != IntPtr.Zero)
        {
            _ = NativeMethods.SendMessageTimeout(progman, SpawnWorkerMessage, UIntPtr.Zero, IntPtr.Zero, 0, 1000, out _);
            found = NativeMethods.FindWindowEx(progman, IntPtr.Zero, "SHELLDLL_DefView", null);
        }
        if (found != IntPtr.Zero) Volatile.Write(ref _lastKnownDesktopIconView, found);
        return found;
    }

    internal static IntPtr GetCachedDesktopIconView()
    {
        IntPtr cached = Volatile.Read(ref _lastKnownDesktopIconView);
        return cached != IntPtr.Zero && NativeMethods.IsWindow(cached) ? cached : IntPtr.Zero;
    }

    internal static bool IsDesktopHostClassName(string? className) =>
        className is "Progman" or "WorkerW";

    [ThreadStatic]
    private static System.Text.StringBuilder? _classNameBuffer;

    private static bool IsDesktopHostWindow(IntPtr window)
    {
        System.Text.StringBuilder className = _classNameBuffer ??= new System.Text.StringBuilder(32);
        className.Clear();
        return NativeMethods.GetClassName(window, className, className.Capacity) > 0 &&
            IsDesktopHostClassName(className.ToString());
    }
}
