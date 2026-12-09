namespace TuckPane.Core;

internal enum GridGapPrimaryAxis
{
    Horizontal,
    Vertical
}

internal sealed class GridGapPath
{
    private readonly int _count;
    private readonly int _columns;
    private readonly int _source;
    private readonly List<int> _slots;

    internal GridGapPath(int count, int columns, int source)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(count);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(columns);
        ArgumentOutOfRangeException.ThrowIfNegative(source);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(source, count);
        _count = count;
        _columns = columns;
        _source = source;
        _slots = [source];
    }

    internal int Count => _count;
    internal int Columns => _columns;
    internal int GapIndex => _slots[^1];
    internal int Revision { get; private set; }

    internal bool MoveGapTo(int target, GridGapPrimaryAxis primaryAxis)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(target);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(target, _count);
        if (target == GapIndex) return false;

        int existing = _slots.IndexOf(target);
        if (existing >= 0)
        {
            _slots.RemoveRange(existing + 1, _slots.Count - existing - 1);
            Revision++;
            return true;
        }

        // Every occupied row is full except possibly the last. At each step at
        // least one move toward the target is valid, so the preferred axis can
        // choose a shortest route without visiting neighboring rows.
        int row = GapIndex / _columns;
        int column = GapIndex % _columns;
        int targetRow = target / _columns;
        int targetColumn = target % _columns;
        while (row != targetRow || column != targetColumn)
        {
            int nextRow = row + Math.Sign(targetRow - row);
            int nextColumn = column + Math.Sign(targetColumn - column);
            bool canMoveAcross = nextColumn != column && (long)row * _columns + nextColumn < _count;
            bool canMoveVertically = nextRow != row && (long)nextRow * _columns + column < _count;

            if (canMoveAcross && (primaryAxis == GridGapPrimaryAxis.Horizontal || !canMoveVertically))
                column = nextColumn;
            else
                row = nextRow;

            int slot = row * _columns + column;
            existing = _slots.IndexOf(slot);
            if (existing >= 0) _slots.RemoveRange(existing + 1, _slots.Count - existing - 1);
            else _slots.Add(slot);
        }
        Revision++;
        return true;
    }

    internal bool Reset()
    {
        if (_slots.Count == 1) return false;
        _slots.RemoveRange(1, _slots.Count - 1);
        Revision++;
        return true;
    }

    internal int GetVisualSlot(int originalSlot)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(originalSlot);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(originalSlot, _count);
        if (originalSlot == _source) return GapIndex;
        int pathIndex = _slots.IndexOf(originalSlot);
        return pathIndex > 0 ? _slots[pathIndex - 1] : originalSlot;
    }

    internal int[] CreateVisualIndices()
    {
        var result = new int[_count];
        for (int index = 0; index < result.Length; index++) result[index] = index;
        result[_source] = GapIndex;
        for (int step = 1; step < _slots.Count; step++) result[_slots[step]] = _slots[step - 1];
        return result;
    }
}
