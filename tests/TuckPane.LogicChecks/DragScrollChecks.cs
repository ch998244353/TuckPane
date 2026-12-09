using TuckPane.Core;
using Point = Windows.Foundation.Point;

internal static class DragScrollChecks
{
    internal static void Run()
    {
        foreach (bool list in new[] { false, true })
        {
            OrganizerWheelAction Route(bool ctrl, bool shell) =>
                OrganizerInteractionMath.ResolveWheelAction(true, false, false, true, shell, ctrl, list, true);
            if (Route(false, false) != OrganizerWheelAction.ScrollReorder ||
                Route(true, false) != OrganizerWheelAction.Ignore || Route(false, true) != OrganizerWheelAction.Ignore)
                throw new InvalidOperationException("Internal drag wheel routing failed.");
        }

        double top = OrganizerScrollMath.DragEdgeDelta(4, 80, .016);
        double bottom = OrganizerScrollMath.DragEdgeDelta(76, 80, .016);
        if (top >= 0 || bottom != -top || OrganizerScrollMath.DragEdgeDelta(40, 80, .016) != 0)
            throw new InvalidOperationException("Drag edges overlap or scroll in the wrong direction.");

        var state = new SmoothScrollState(24, 24, 0, 0);
        state = OrganizerScrollMath.ConsumeWheelDelta(state, -60, 32, 60);
        state = OrganizerScrollMath.ConsumeWheelDelta(state, -60, 32, 60);
        if (state.TargetOffset != 56 || OrganizerScrollMath.QueueTarget(state, bottom, 60).TargetOffset != 60 ||
            OrganizerScrollMath.QueueTarget(SmoothScrollState.Empty, top, 60).TargetOffset != 0)
            throw new InvalidOperationException("Wheel and edge scrolling failed to share a bounded target.");

        ExternalDropEdgeScroll();
        IdlePreviewAndRaggedGridPath();
        RecycledHostIdentity();
        Console.WriteLine("PASS --drag-scroll");
    }

    private static void ExternalDropEdgeScroll()
    {
        double Delta(double x, double y, double seconds) => OrganizerScrollMath.DropEdgeDelta(x, y, 160, 80, seconds);
        if (Delta(80, 20, .016) != 0 || Delta(80, 40, .016) != 0 || Delta(80, 60, .016) != 0 ||
            Delta(-1, 5, .016) != 0 || Delta(161, 75, .016) != 0 ||
            Delta(80, -1, .016) != 0 || Delta(80, 81, .016) != 0)
            throw new InvalidOperationException("The drop center and points outside the viewport must not scroll.");
        double top = Delta(80, 5, .016);
        if (top >= 0 || Delta(80, 75, .016) != -top || Math.Abs(Delta(80, 75, 1d / 30) * 30 -
                Delta(80, 75, 1d / 144) * 144) > .000001)
            throw new InvalidOperationException("Holding over a drop edge must scroll symmetrically at the same rate across refresh rates.");
    }

    private static void IdlePreviewAndRaggedGridPath()
    {
        const int count = 2048;
        var point = new Point(30, 30);
        var session = new ItemReorderSession("first", 0, point, point);
        session.Activate(point);
        session.UpdateTarget(point, 60, 60, 0, 8, count);
        if (session.TryBeginPreviewTransition(count, out int[] from, out int[] to) || from.Length != 0 || to.Length != 0)
            throw new InvalidOperationException("A stationary drag must not create a full-catalog preview mapping.");

        var path = new GridGapPath(11, 4, 7);
        path.MoveGapTo(8, GridGapPrimaryAxis.Vertical);
        if (!path.CreateVisualIndices().SequenceEqual(new[] { 0, 1, 2, 3, 4, 5, 7, 8, 9, 10, 6 }))
            throw new InvalidOperationException("A partial last row must use the first valid shortest path in the preferred axis.");
    }

    private static void RecycledHostIdentity()
    {
        var registry = new RealizedItemRegistry<EqualHost>();
        var first = new EqualHost();
        var second = new EqualHost();
        registry.Register("a", first);
        registry.Register("b", second);
        registry.Register("A", second);
        registry.Unregister(first);

        if (registry.Count != 1 || registry.TryGet("b", out _) || !registry.TryGet("a", out EqualHost latest) ||
            !ReferenceEquals(latest, second))
            throw new InvalidOperationException("Reusing a host must remove its previous name and preserve the latest owner of a name.");
    }

    private sealed record EqualHost;
}
