namespace TuckPane.Core;

internal readonly record struct DesktopZOrderPeer(
    IntPtr Handle,
    bool IsVisible,
    bool IsCloaked,
    bool IsTopmost,
    bool IsDesktopPeer);

internal enum DesktopLayerRepairKind
{
    NoOp,
    ShowOnly,
    Reposition
}

internal readonly record struct DesktopLayerRepairPlan(
    DesktopLayerRepairKind Kind,
    IntPtr InsertAfter,
    bool ClearTopmostFirst,
    bool UseNotopmostAnchor);

internal static class DesktopLayerZOrder
{
    /// <summary>
    /// Decides whether a compact organizer is already safely in the contiguous desktop-peer
    /// band immediately above its desktop host (Progman/WorkerW) and below every visible
    /// normal application window, or whether it must be repositioned.
    /// <paramref name="aboveDesktopHost"/> must be ordered from bottom to top starting at
    /// GetWindow(desktopHost, GW_HWNDPREV).
    /// </summary>
    internal static DesktopLayerRepairPlan PlanCompactReattach(
        IntPtr windowHandle,
        bool windowIsTopmost,
        IReadOnlyList<DesktopZOrderPeer> aboveDesktopHost,
        bool showWindow)
    {
        if (!windowIsTopmost && IsInDesktopPeerBand(windowHandle, aboveDesktopHost))
        {
            return showWindow
                ? new(DesktopLayerRepairKind.ShowOnly, IntPtr.Zero, ClearTopmostFirst: false, UseNotopmostAnchor: false)
                : new(DesktopLayerRepairKind.NoOp, IntPtr.Zero, ClearTopmostFirst: false, UseNotopmostAnchor: false);
        }

        if (aboveDesktopHost.Count == 0)
        {
            return new(DesktopLayerRepairKind.Reposition, IntPtr.Zero, ClearTopmostFirst: windowIsTopmost, UseNotopmostAnchor: true);
        }

        DesktopZOrderPeer immediate = aboveDesktopHost[0];
        if (immediate.Handle == windowHandle && !windowIsTopmost)
        {
            return showWindow
                ? new(DesktopLayerRepairKind.ShowOnly, IntPtr.Zero, ClearTopmostFirst: false, UseNotopmostAnchor: false)
                : new(DesktopLayerRepairKind.NoOp, IntPtr.Zero, ClearTopmostFirst: false, UseNotopmostAnchor: false);
        }

        if (immediate.IsTopmost)
        {
            return new(DesktopLayerRepairKind.Reposition, IntPtr.Zero, ClearTopmostFirst: windowIsTopmost, UseNotopmostAnchor: true);
        }

        return new(DesktopLayerRepairKind.Reposition, immediate.Handle, ClearTopmostFirst: windowIsTopmost, UseNotopmostAnchor: false);
    }

    /// <summary>
    /// Places a compact organizer above its desktop-layer peers while keeping every visible
    /// normal application window above it.
    /// </summary>
    internal static DesktopLayerRepairPlan PlanBringAboveDesktopPeers(
        IntPtr windowHandle,
        bool windowIsTopmost,
        IReadOnlyList<DesktopZOrderPeer> aboveDesktopHost)
    {
        for (int index = 0; index < aboveDesktopHost.Count; index++)
        {
            DesktopZOrderPeer peer = aboveDesktopHost[index];
            if (peer.Handle == windowHandle || peer.IsDesktopPeer || !peer.IsVisible || peer.IsCloaked)
                continue;

            if (peer.IsTopmost)
            {
                return new(DesktopLayerRepairKind.Reposition, IntPtr.Zero, ClearTopmostFirst: windowIsTopmost, UseNotopmostAnchor: true);
            }

            return new(DesktopLayerRepairKind.Reposition, peer.Handle, ClearTopmostFirst: windowIsTopmost, UseNotopmostAnchor: false);
        }

        return new(DesktopLayerRepairKind.Reposition, IntPtr.Zero, ClearTopmostFirst: windowIsTopmost, UseNotopmostAnchor: true);
    }

    private static bool IsInDesktopPeerBand(IntPtr windowHandle, IReadOnlyList<DesktopZOrderPeer> aboveDesktopHost)
    {
        for (int index = 0; index < aboveDesktopHost.Count; index++)
        {
            DesktopZOrderPeer peer = aboveDesktopHost[index];
            if (peer.Handle == windowHandle) return true;
            if (!peer.IsVisible || peer.IsCloaked || peer.IsDesktopPeer) continue;
            // Hit a visible, uncloaked normal/topmost application window before reaching our window.
            return false;
        }
        return false;
    }
}
