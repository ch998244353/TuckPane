using TuckPane.Services;

internal static class DesktopGridChecks
{
    internal static void Run()
    {
        var workArea = new NativeMethods.RECT { Left = 0, Top = 0, Right = 960, Bottom = 960 };
        var display = new DisplayInfo("test-grid", workArea, workArea, 1);
        var grid = new DesktopGridSnapshot(display, 96, 96, [], true);
        DesktopGridPlacement small = DesktopGridService.Find(grid, [], null, 1.2)!;
        DesktopGridPlacement normal = DesktopGridService.Find(grid, [], null, 1.56)!;
        DesktopGridPlacement large = DesktopGridService.Find(grid, [], null, 1.8)!;

        Check(small.CompactScale == 1.2 && normal.CompactScale == 1.56 && large.CompactScale == 1.8,
            "定位网格没有使用请求的入口比例。");
        Check(small.Bounds.Width < normal.Bounds.Width && normal.Bounds.Width < large.Bounds.Width &&
              small.Bounds.Height < normal.Bounds.Height && normal.Bounds.Height < large.Bounds.Height,
            "定位入口尺寸没有随比例递增。");
        Check(large.Bounds.Width <= grid.CellWidthPx && large.Bounds.Height <= grid.CellHeightPx,
            "定位入口超过了一个桌面网格。");

        NativeMethods.RECT first = small.Bounds;
        int tileSize = DesktopGridService.CalculatePositionedWindowSize(grid, 1.2).TileSize;
        var betweenFourGridCells = new NativeMethods.POINT
        {
            X = first.Left + first.Width / 2 + grid.CellWidthPx / 2,
            Y = first.Top + tileSize / 2 + grid.CellHeightPx / 2
        };
        DesktopGridPlacement? tiedNearest = DesktopGridService.Find(grid, [], betweenFourGridCells, 1.2);
        DesktopGridPlacement? occupiedFirst = DesktopGridService.Find(grid, [first], betweenFourGridCells, 1.2);
        Check(tiedNearest?.Bounds.Left == first.Left && tiedNearest?.Bounds.Top == first.Top &&
              occupiedFirst?.Bounds.Left == first.Left + grid.CellWidthPx && occupiedFirst?.Bounds.Top == first.Top,
            "最近的格子等距时应先选上方，再选左方，并跳过已占用的格子。");

        var tightGrid = new DesktopGridSnapshot(display, 64, 64, [], true);
        DesktopGridPlacement tight = DesktopGridService.Find(tightGrid, [], null, 1.2)!;
        Check(tight.CompactScale < 1.2 &&
              tight.Bounds.Width <= tightGrid.CellWidthPx && tight.Bounds.Height <= tightGrid.CellHeightPx,
            "极端桌面网格没有优先保持单格占用。");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
