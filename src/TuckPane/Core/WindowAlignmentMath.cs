using TuckPane.Services;

namespace TuckPane.Core;

internal enum WindowAlignmentAnchor
{
    Start,
    End
}

internal enum WindowAlignmentTargetKind
{
    Screen,
    Organizer
}

internal readonly record struct WindowAlignmentTarget(Guid Id, NativeMethods.RECT Bounds);

internal readonly record struct WindowAlignmentKey(
    WindowAlignmentTargetKind TargetKind,
    Guid TargetId,
    WindowAlignmentAnchor MovingAnchor,
    WindowAlignmentAnchor TargetAnchor);

internal readonly record struct WindowAlignmentState(WindowAlignmentKey? X, WindowAlignmentKey? Y);

internal readonly record struct WindowAlignmentGuide(bool Vertical, int Coordinate, int Start, int End);

internal readonly record struct WindowAlignmentResult(
    NativeMethods.RECT Bounds,
    WindowAlignmentState State,
    WindowAlignmentGuide? XGuide,
    WindowAlignmentGuide? YGuide);

internal readonly record struct WindowAlignmentInsets(int Left, int Top, int Right, int Bottom)
{
    internal static WindowAlignmentInsets From(NativeMethods.RECT window, NativeMethods.RECT frame) => new(
        frame.Left - window.Left,
        frame.Top - window.Top,
        window.Right - frame.Right,
        window.Bottom - frame.Bottom);

    internal static bool TryFrom(
        NativeMethods.RECT window,
        NativeMethods.RECT frame,
        out WindowAlignmentInsets insets)
    {
        if (window.Width <= 0 || window.Height <= 0 || frame.Width <= 0 || frame.Height <= 0)
        {
            insets = default;
            return false;
        }
        int left = frame.Left - window.Left;
        int top = frame.Top - window.Top;
        int right = window.Right - frame.Right;
        int bottom = window.Bottom - frame.Bottom;
        if (left < 0 || top < 0 || right < 0 || bottom < 0 ||
            left + right >= window.Width || top + bottom >= window.Height)
        {
            insets = default;
            return false;
        }
        insets = new(left, top, right, bottom);
        return true;
    }

    internal NativeMethods.RECT ToFrame(NativeMethods.RECT window) => new()
    {
        Left = window.Left + Left,
        Top = window.Top + Top,
        Right = window.Right - Right,
        Bottom = window.Bottom - Bottom
    };

    internal NativeMethods.RECT ToWindow(NativeMethods.RECT frame) => new()
    {
        Left = frame.Left - Left,
        Top = frame.Top - Top,
        Right = frame.Right + Right,
        Bottom = frame.Bottom + Bottom
    };
}

internal static partial class WindowAlignmentMath
{
    internal const double SnapDistanceDip = 12;
    internal const double ReleaseDistanceDip = 20;

    internal static int DipToPx(double dip, uint dpi) =>
        Math.Max(1, (int)Math.Round(dip * Math.Max(1, dpi) / 96d));

    internal static WindowAlignmentInsets CalculateCompactInsets(
        int compactWidthPx,
        int compactHeightPx,
        int thumbnailSizePx)
    {
        int safeWidth = Math.Max(1, compactWidthPx);
        int safeHeight = Math.Max(1, compactHeightPx);
        int thumbWidth = Math.Clamp(thumbnailSizePx, 1, safeWidth);
        int thumbHeight = Math.Clamp(thumbnailSizePx, 1, safeHeight);
        int left = (safeWidth - thumbWidth) / 2;
        int right = safeWidth - left - thumbWidth;
        int bottom = safeHeight - thumbHeight;
        return new WindowAlignmentInsets(left, 0, right, bottom);
    }

    internal static NativeMethods.RECT ClampFrame(
        NativeMethods.RECT window,
        NativeMethods.RECT work,
        WindowAlignmentInsets insets)
    {
        NativeMethods.RECT frame = insets.ToFrame(window);
        int width = Math.Min(Math.Max(1, frame.Width), work.Width);
        int height = Math.Min(Math.Max(1, frame.Height), work.Height);
        int left = Math.Clamp(frame.Left, work.Left, work.Right - width);
        int top = Math.Clamp(frame.Top, work.Top, work.Bottom - height);
        return insets.ToWindow(new NativeMethods.RECT
        {
            Left = left,
            Top = top,
            Right = left + width,
            Bottom = top + height
        });
    }

    internal static WindowAlignmentResult Align(
        NativeMethods.RECT moving,
        NativeMethods.RECT work,
        IReadOnlyList<WindowAlignmentTarget> targets,
        int snapDistancePx,
        int releaseDistancePx,
        WindowAlignmentState previous)
    {
        int snapDistance = Math.Max(0, snapDistancePx);
        int releaseDistance = Math.Max(snapDistance, releaseDistancePx);

        Candidate? x = Select(EnumerateCandidates(moving, work, targets, vertical: true), previous.X, snapDistance, releaseDistance);
        NativeMethods.RECT aligned = Offset(moving, x?.Delta ?? 0, 0);
        Candidate? y = Select(EnumerateCandidates(aligned, work, targets, vertical: false), previous.Y, snapDistance, releaseDistance);
        aligned = Offset(aligned, 0, y?.Delta ?? 0);

        return new(
            aligned,
            new WindowAlignmentState(x?.Key, y?.Key),
            x is Candidate xCandidate ? CreateGuide(xCandidate, aligned, vertical: true) : null,
            y is Candidate yCandidate ? CreateGuide(yCandidate, aligned, vertical: false) : null);
    }

    private static IEnumerable<Candidate> EnumerateCandidates(
        NativeMethods.RECT moving,
        NativeMethods.RECT work,
        IReadOnlyList<WindowAlignmentTarget> targets,
        bool vertical)
    {
        yield return Create(work, WindowAlignmentTargetKind.Screen, Guid.Empty,
            WindowAlignmentAnchor.Start, WindowAlignmentAnchor.Start);
        yield return Create(work, WindowAlignmentTargetKind.Screen, Guid.Empty,
            WindowAlignmentAnchor.End, WindowAlignmentAnchor.End);

        for (int i = 0; i < targets.Count; i++)
        {
            WindowAlignmentTarget target = targets[i];
            yield return Create(target.Bounds, WindowAlignmentTargetKind.Organizer, target.Id,
                WindowAlignmentAnchor.Start, WindowAlignmentAnchor.Start);
            yield return Create(target.Bounds, WindowAlignmentTargetKind.Organizer, target.Id,
                WindowAlignmentAnchor.End, WindowAlignmentAnchor.End);
            yield return Create(target.Bounds, WindowAlignmentTargetKind.Organizer, target.Id,
                WindowAlignmentAnchor.Start, WindowAlignmentAnchor.End);
            yield return Create(target.Bounds, WindowAlignmentTargetKind.Organizer, target.Id,
                WindowAlignmentAnchor.End, WindowAlignmentAnchor.Start);
        }

        Candidate Create(
            NativeMethods.RECT target, WindowAlignmentTargetKind kind, Guid id,
            WindowAlignmentAnchor movingAnchor, WindowAlignmentAnchor targetAnchor) => new(
            new WindowAlignmentKey(kind, id, movingAnchor, targetAnchor),
            Coordinate(target, vertical, targetAnchor) - Coordinate(moving, vertical, movingAnchor),
            target);
    }

    private static Candidate? Select(
        IEnumerable<Candidate> candidates,
        WindowAlignmentKey? previous,
        int snapDistance,
        int releaseDistance)
    {
        Candidate? nearest = null;
        long nearestDistance = snapDistance;
        foreach (Candidate candidate in candidates)
        {
            long distance = Math.Abs((long)candidate.Delta);
            if (candidate.Key == previous && distance <= releaseDistance) return candidate;
            if (distance > nearestDistance) continue;
            if (distance == nearestDistance && nearest is Candidate current && !ComesBefore(candidate.Key, current.Key)) continue;
            nearest = candidate;
            nearestDistance = distance;
        }
        return nearest;
    }

    private static bool ComesBefore(WindowAlignmentKey candidate, WindowAlignmentKey current)
    {
        if (candidate.TargetKind != current.TargetKind) return candidate.TargetKind < current.TargetKind;
        int target = candidate.TargetId.CompareTo(current.TargetId);
        if (target != 0) return target < 0;
        if (candidate.MovingAnchor != current.MovingAnchor) return candidate.MovingAnchor < current.MovingAnchor;
        return candidate.TargetAnchor < current.TargetAnchor;
    }

    private static WindowAlignmentGuide CreateGuide(Candidate candidate, NativeMethods.RECT moving, bool vertical)
    {
        int coordinate = Coordinate(candidate.TargetBounds, vertical, candidate.Key.TargetAnchor);
        if (candidate.Key.TargetKind == WindowAlignmentTargetKind.Screen)
        {
            return vertical
                ? new(true, coordinate, moving.Top, moving.Bottom)
                : new(false, coordinate, moving.Left, moving.Right);
        }

        if (vertical)
        {
            return new(
                true,
                coordinate,
                Math.Min(moving.Top, candidate.TargetBounds.Top),
                Math.Max(moving.Bottom, candidate.TargetBounds.Bottom));
        }

        return new(
            false,
            coordinate,
            Math.Min(moving.Left, candidate.TargetBounds.Left),
            Math.Max(moving.Right, candidate.TargetBounds.Right));
    }

    private static int Coordinate(NativeMethods.RECT bounds, bool vertical, WindowAlignmentAnchor anchor)
    {
        int start = vertical ? bounds.Left : bounds.Top;
        int end = vertical ? bounds.Right : bounds.Bottom;
        return anchor switch
        {
            WindowAlignmentAnchor.Start => start,
            _ => end
        };
    }

    private static NativeMethods.RECT Offset(NativeMethods.RECT bounds, int x, int y) => new()
    {
        Left = bounds.Left + x,
        Top = bounds.Top + y,
        Right = bounds.Right + x,
        Bottom = bounds.Bottom + y
    };

    private readonly record struct Candidate(WindowAlignmentKey Key, int Delta, NativeMethods.RECT TargetBounds);
}
