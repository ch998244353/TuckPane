using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Hosting;
using TuckPane.Core;
using TuckPane.Models;
using Windows.UI;

namespace TuckPane.Services;

/// <summary>
/// Dedicated glass edge layer. The overlay host is separate from the
/// backdrop host so later XAML content cannot cover the edge visual.
/// </summary>
internal sealed class ThemeEdgeSurface : IDisposable
{
    private readonly FrameworkElement _host;
    private readonly FrameworkElement _geometryHost;
    private readonly ShapeVisual _visual;
    private readonly CompositionRoundedRectangleGeometry _outerGeometry;
    private readonly CompositionRoundedRectangleGeometry _innerGeometry;
    private readonly CompositionSpriteShape _outerShape;
    private readonly CompositionSpriteShape _innerShape;
    private readonly CompositionLinearGradientBrush _outerBrush;
    private readonly CompositionLinearGradientBrush _innerBrush;
    private GlassRimFinish? _lastFinish;
    private RoundedSurfaceGeometry? _lastGeometry;
    private XamlRoot? _xamlRoot;
    private double _cornerRadius;
    private bool _disposed;

    internal ThemeEdgeSurface(FrameworkElement host, FrameworkElement? geometryHost = null)
    {
        _host = host;
        _geometryHost = geometryHost ?? host;
        Visual hostVisual = ElementCompositionPreview.GetElementVisual(host);
        Compositor compositor = hostVisual.Compositor;
        _visual = compositor.CreateShapeVisual();
        _visual.BorderMode = CompositionBorderMode.Soft;

        _outerGeometry = compositor.CreateRoundedRectangleGeometry();
        _innerGeometry = compositor.CreateRoundedRectangleGeometry();
        _outerShape = compositor.CreateSpriteShape(_outerGeometry);
        _innerShape = compositor.CreateSpriteShape(_innerGeometry);
        _outerBrush = compositor.CreateLinearGradientBrush();
        _innerBrush = compositor.CreateLinearGradientBrush();

        _outerShape.StrokeBrush = _outerBrush;
        _innerShape.StrokeBrush = _innerBrush;
        _outerShape.StrokeThickness = ThemePalette.OrganizerGlassOuterEdgeThicknessDip;
        _innerShape.StrokeThickness = ThemePalette.OrganizerGlassInnerEdgeThicknessDip;
        _outerShape.StrokeLineJoin = CompositionStrokeLineJoin.Round;
        _innerShape.StrokeLineJoin = CompositionStrokeLineJoin.Round;
        _visual.Shapes.Add(_outerShape);
        _visual.Shapes.Add(_innerShape);
        _visual.Opacity = 0;

        ElementCompositionPreview.SetElementChildVisual(host, _visual);
        _geometryHost.Loaded += Host_Loaded;
        _geometryHost.SizeChanged += Host_SizeChanged;
        AttachXamlRoot(_geometryHost.XamlRoot);
        RefreshGeometry();
    }

    internal void SetTheme(ThemeValues theme, bool useEffects)
    {
        if (_disposed) return;
        var finish = GlassMaterialOptics.ResolveRim(theme, useEffects);
        if (_lastFinish == finish) return;
        if (_lastFinish is not { } previous || previous.LightOrigin != finish.LightOrigin ||
            previous.HasDepth != finish.HasDepth)
        {
            Vector2 source = finish.LightOrigin;
            Vector2 opposite = Vector2.One - source;
            _outerBrush.StartPoint = source;
            _outerBrush.EndPoint = opposite;
            _innerBrush.StartPoint = finish.HasDepth ? source : new Vector2(opposite.X, source.Y);
            _innerBrush.EndPoint = finish.HasDepth ? opposite : new Vector2(source.X, opposite.Y);
        }
        if (_lastFinish?.HasDepth != finish.HasDepth)
        {
            SetStops(_outerBrush, finish.HasDepth ? OuterDepthStops : ThemePalette.OrganizerGlassOuterEdgeStops);
            SetStops(_innerBrush, finish.HasDepth ? InnerDepthStops : ThemePalette.OrganizerGlassInnerEdgeStops);
        }
        if (finish.HasDepth)
        {
            if (_lastFinish?.LeadingColor != finish.LeadingColor)
                _outerBrush.ColorStops[1].Color = finish.LeadingColor;
            if (_lastFinish?.ShoulderColor != finish.ShoulderColor)
                _outerBrush.ColorStops[2].Color = finish.ShoulderColor;
        }
        _visual.Opacity = finish.Opacity;
        _lastFinish = finish;
    }

    private static Color Light(byte alpha) => Color.FromArgb(alpha, 249, 253, 255);
    private static Color Shade(byte alpha) => Color.FromArgb(alpha, 13, 22, 29);

    // The exposed bevel picks up the incident light, then turns into a darker
    // edge. The inset bevel catches a weaker reflection on the opposite side.
    private static readonly (float, Color)[] OuterDepthStops =
    [
        (0, Light(233)), (.12f, default), (.35f, default), (.57f, Light(12)),
        (.67f, Shade(0)), (.85f, Shade(43)), (1, Shade(93))
    ];
    private static readonly (float, Color)[] InnerDepthStops =
    [
        (0, Shade(66)), (.25f, Shade(31)), (.51f, Shade(0)), (.62f, Light(0)),
        (.86f, Light(50)), (1, Light(89))
    ];

    internal void SetEnabled(bool enabled)
    {
        if (!_disposed) _visual.IsVisible = enabled;
    }

    internal void SetCornerRadius(double radius)
    {
        _cornerRadius = Math.Max(0, radius);
        RefreshGeometry();
    }

    internal void SetRoundedGeometry(RoundedSurfaceGeometry geometry)
    {
        _cornerRadius = geometry.Radius;
        ApplyGeometry(geometry);
    }

    internal void RefreshGeometry()
    {
        if (_disposed) return;
        RoundedSurfaceGeometry surface = RoundedSurfaceGeometry.Create(
            _geometryHost.ActualWidth, _geometryHost.ActualHeight, _cornerRadius, _geometryHost.XamlRoot?.RasterizationScale ?? 1);
        ApplyGeometry(surface);
    }

    private void ApplyGeometry(RoundedSurfaceGeometry surface)
    {
        if (_disposed || _lastGeometry == surface) return;
        if (surface.Width <= 0 || surface.Height <= 0)
        {
            _visual.Size = Vector2.Zero;
            _lastGeometry = surface;
            return;
        }
        _visual.Size = new Vector2(surface.Width, surface.Height);
        ConfigureGeometry(_outerGeometry, surface.InsetStroke(ThemePalette.OrganizerGlassOuterEdgeThicknessDip));
        ConfigureGeometry(_innerGeometry, surface.InsetStroke(
            ThemePalette.OrganizerGlassInnerEdgeThicknessDip, ThemePalette.OrganizerGlassInnerEdgeInsetDip));
        _lastGeometry = surface;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _geometryHost.Loaded -= Host_Loaded;
        _geometryHost.SizeChanged -= Host_SizeChanged;
        AttachXamlRoot(null);
        ElementCompositionPreview.SetElementChildVisual(_host, null);
        _outerBrush.Dispose();
        _innerBrush.Dispose();
        _outerShape.Dispose();
        _innerShape.Dispose();
        _outerGeometry.Dispose();
        _innerGeometry.Dispose();
        _visual.Dispose();
    }

    private void SetStops(CompositionLinearGradientBrush brush, IReadOnlyList<(float Offset, Color Color)> stops)
    {
        brush.ColorStops.Clear();
        foreach ((float offset, Color color) in stops)
            brush.ColorStops.Add(_visual.Compositor.CreateColorGradientStop(offset, color));
    }

    private void Host_Loaded(object sender, RoutedEventArgs e)
    {
        AttachXamlRoot(_geometryHost.XamlRoot);
        RefreshGeometry();
    }

    private void Host_SizeChanged(object sender, SizeChangedEventArgs e) => RefreshGeometry();

    private void AttachXamlRoot(XamlRoot? next)
    {
        if (ReferenceEquals(_xamlRoot, next)) return;
        if (_xamlRoot is not null) _xamlRoot.Changed -= XamlRoot_Changed;
        _xamlRoot = next;
        if (_xamlRoot is not null) _xamlRoot.Changed += XamlRoot_Changed;
    }

    private void XamlRoot_Changed(XamlRoot sender, XamlRootChangedEventArgs args) => RefreshGeometry();

    private static void ConfigureGeometry(
        CompositionRoundedRectangleGeometry geometry,
        RoundedStrokeGeometry stroke)
    {
        geometry.Offset = new Vector2(stroke.Offset);
        geometry.Size = new Vector2(stroke.Width, stroke.Height);
        geometry.CornerRadius = new Vector2(stroke.Radius);
    }
}
