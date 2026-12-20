using Avalonia.Media;
using SkyRender.Viewport.Landscape;

namespace SkyRender.CellDemo.Avalonia;

/// <summary>One entry in the landscape brush picker: a brush (<see cref="Kind"/> set, with
/// its icon and label) or a section heading (<see cref="Kind"/> null — the picker snaps
/// the selection back when one is clicked). The flow brush has one entry per
/// <see cref="FlowMode"/> (direction, speed, scale) — <see cref="FlowMode"/> is set only
/// on those entries.</summary>
public sealed class LandscapeBrushItem
{
    private LandscapeBrushItem(string label, LandscapeToolKind? kind, WaterFlowBrushMode? flowMode, IImage? icon)
    {
        Label = label;
        Kind = kind;
        FlowMode = flowMode;
        Icon = icon;
    }

    public string Label { get; }
    public LandscapeToolKind? Kind { get; }
    public WaterFlowBrushMode? FlowMode { get; }
    public IImage? Icon { get; }

    /// <summary>True for a section heading (not a brush).</summary>
    public bool IsGroup => Kind is null;

    public static LandscapeBrushItem Brush(LandscapeToolKind kind, string label, string iconData, bool filled = false,
        WaterFlowBrushMode? flowMode = null) =>
        new(label, kind, flowMode, LandscapeBrushIcons.Draw(iconData, filled));

    public static LandscapeBrushItem Group(string title) => new(title, null, null, null);
}

/// <summary>The picker's icons: 16x16 line glyphs drawn from geometry as DrawingImages, so
/// the toolbar carries no image assets.</summary>
internal static class LandscapeBrushIcons
{
    private static readonly IBrush Stroke = new SolidColorBrush(Color.Parse("#D6D6E2"));

    public static IImage Draw(string data, bool filled = false)
    {
        var geometry = Geometry.Parse(data);
        var drawing = new GeometryDrawing
        {
            Geometry = geometry,
            Brush = filled ? Stroke : null,
            Pen = new Pen(Stroke, 1.4) { LineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round },
        };
        return new DrawingImage { Drawing = drawing };
    }
}
