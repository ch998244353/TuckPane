namespace TuckPane.Controls;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using TuckPane.Core;
using TuckPane.Services;
using Windows.Foundation;
using Windows.UI;

// Lightweight translucent rounded miniature tile (replaces per-thumbnail HostBackdropBrush,
// GaussianBlurEffect, RoundedBackdropMask, UISettings, and Win32 WindowMessageMonitor subclasses).
public sealed partial class OrganizerPreviewControl : UserControl
{
    private static readonly SolidColorBrush LightSurfaceBrush = new(Color.FromArgb(62, 255, 255, 255));
    private static readonly SolidColorBrush DarkSurfaceBrush = new(Color.FromArgb(46, 36, 40, 48));
    private static readonly LinearGradientBrush SharedEdgeBrush = CreateSharedEdgeBrush();
    private OrganizerPreviewEdgeState _edgeState;

    public OrganizerPreviewControl()
    {
        InitializeComponent();
        Images = [Preview0, Preview1, Preview2, Preview3];
        PreviewEdge.BorderBrush = SharedEdgeBrush;
        PreviewEdge.BorderThickness = new Thickness(OrganizerPreviewMaterial.EdgeThickness);
        ApplyThemeSurface();
        ActualThemeChanged += (_, _) => ApplyThemeSurface();
    }

    private void ApplyThemeSurface() =>
        SurfaceBorder.Background = ActualTheme == ElementTheme.Dark ? DarkSurfaceBrush : LightSurfaceBrush;

    internal IReadOnlyList<Image> Images { get; }
    internal FontIcon EmptyStateIcon => EmptyIcon;
    internal object? RequestToken { get; set; }
    internal bool IsCompactVisual { get; private set; }

    internal void SetEdgeGlow(bool enabled, bool isDock, bool isIconPreview)
    {
        _edgeState = _edgeState with { Enabled = enabled, IsDock = isDock, IsIconPreview = isIconPreview };
        ApplyEdgeGlow();
    }

    private void ApplyEdgeGlow() =>
        PreviewReflectionLayer.Visibility = _edgeState.IsVisible ? Visibility.Visible : Visibility.Collapsed;

    internal void SetCompactVisual(bool compact)
    {
        IsCompactVisual = compact;
        _edgeState = _edgeState with { IsCompact = compact };
        ApplyEdgeGlow();
        SurfaceBorder.Margin = compact ? new Thickness(0, 0, .5, 1) : new Thickness(0, 0, 1, 2);
        SurfaceBorder.Padding = new Thickness(compact ? 1 : 4);
        SurfaceBorder.CornerRadius = new CornerRadius(compact ? 3 : 10);
        PreviewEdge.Margin = SurfaceBorder.Margin;
        PreviewEdge.CornerRadius = SurfaceBorder.CornerRadius;
        PreviewReflectionLayer.Margin = SurfaceBorder.Margin;
        foreach (Image image in Images) image.Margin = new Thickness(compact ? .5 : 2);
        EmptyIcon.FontSize = compact ? 7 : 20;
    }

    private static LinearGradientBrush CreateSharedEdgeBrush()
    {
        var edge = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 1) };
        foreach (var (offset, color) in OrganizerPreviewMaterial.EdgeStops)
            edge.GradientStops.Add(new GradientStop { Offset = offset, Color = color });
        return edge;
    }
}
