using OpenTK.Mathematics;
using SkyRender.Viewport.Editing;
using SkyRender.Viewport.Session;

namespace SkyRender.CellDemo;

/// <summary>Draws the bounds boxes — the pick handles of references whose models draw
/// nothing but effect-shader shapes — as wireframe outlines: the twelve edges of the box
/// in a thin line, with the corners in a thicker one, so the handle reads without filling
/// the box's faces (a cloud-sized filled box would tint the whole view). Drawn
/// depth-tested against the scene, so the outline is hidden behind geometry in front of it
/// and takes part in the scene's natural visibility order rather than drawing over
/// everything — the host must register this overlay before any overlay that clears the
/// depth buffer (the session's debug overlay does, for the gizmo). Visibility follows the
/// picker's own gates: the box shows while the editor-marker toggle is on, and a disabled
/// reference's box only while disabled references are shown.</summary>
internal sealed class EffectBoundsOverlay : IRenderOverlay
{
    private const float EdgeWidth = 2f;
    private const float CornerWidth = 4f;
    /// <summary>How far each corner bracket reaches along its edge — enough to read as an
    /// L at the corner, never past the edge's midpoint.</summary>
    private const float BracketFraction = 0.18f;

    /// <summary>Tags the bounds pick mesh the overlay draws (<see cref="GlMesh.HostData"/>):
    /// the installer sets it on the box it builds around an effect-only model.</summary>
    internal static readonly object BoundsTag = new();

    private static readonly Vector3 HandleColor = new(0.3f, 0.9f, 1f);
    private static readonly Vector3 HoverColor = new(0.75f, 0.95f, 1f);
    private static readonly Vector3 SelectedColor = new(1f, 0.6f, 0.1f);

    private readonly ViewportSession _session;
    private readonly List<OverlayLineSegment> _edges = [];
    private readonly List<OverlayLineSegment> _corners = [];
    private readonly List<(System.Numerics.Vector3 A, System.Numerics.Vector3 B)> _brackets = [];

    public EffectBoundsOverlay(ViewportSession session) => _session = session;

    public void Draw(GlRenderer renderer, in OverlayContext context)
    {
        if (_session.Scene is not { } scene) return;
        var options = _session.Options;
        var selection = _session.Selection;
        _edges.Clear();
        _corners.Clear();
        foreach (var node in scene.Nodes)
        {
            if (!node.Visible) continue;
            foreach (var shape in node.Shapes)
            {
                var mesh = shape.Mesh;
                if (!ReferenceEquals(mesh.HostData, BoundsTag)) continue;
                if (mesh.IsHiddenByHost) continue;
                if (mesh.IsEditorMarker && !options.ShowEditorMarkers) continue;
                if (mesh.IsInitiallyDisabled && !options.ShowDisabledRefs) continue;
                if (mesh.CpuPositions is not { Length: > 0 } positions) continue;

                var min = new System.Numerics.Vector3(float.MaxValue);
                var max = new System.Numerics.Vector3(float.MinValue);
                foreach (var p in positions)
                {
                    min = System.Numerics.Vector3.Min(min, p);
                    max = System.Numerics.Vector3.Max(max, p);
                }
                var corners = BoxWireframe.Corners(min, max);
                var model = mesh.ModelTransform ?? Matrix4.Identity;
                Vector3 World(System.Numerics.Vector3 p) =>
                    Vector3.TransformPosition(new Vector3(p.X, p.Y, p.Z), model);

                var color = selection is not null && selection.IsSelected(node.Id) ? SelectedColor
                    : selection is not null && selection.Hovered == node.Id ? HoverColor
                    : HandleColor;
                foreach (var (a, b) in BoxWireframe.Edges)
                    _edges.Add(new OverlayLineSegment { A = World(corners[a]), B = World(corners[b]), Color = color });
                _brackets.Clear();
                BoxWireframe.CornerBrackets(corners, BracketFraction, _brackets);
                foreach (var (a, b) in _brackets)
                    _corners.Add(new OverlayLineSegment { A = World(a), B = World(b), Color = color });
            }
        }
        renderer.DrawOverlayLinesDepthTested(_edges, EdgeWidth, context);
        renderer.DrawOverlayLinesDepthTested(_corners, CornerWidth, context);
    }
}
