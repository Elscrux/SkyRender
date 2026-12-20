using OpenTK.Mathematics;
using SkyRender.Viewport.Editing;
using SkyRender.Viewport.Scene;
using SkyRender.Viewport.Selection;
using SkyRender.Viewport.Session;

namespace SkyRender.CellDemo;

/// <summary>Draws CPU-only box handles (editor-only boxes the renderer never draws) as
/// wireframe outlines: the twelve edges of the box in a thin line, with the corners in a
/// thicker one, so a handle reads without filling the box's faces (a room- or cloud-sized
/// filled box would tint the whole view). Drawn depth-tested against the scene by default,
/// so the outline is hidden behind geometry in front of it and takes part in the scene's
/// natural visibility order rather than drawing over everything — the host must register a
/// depth-tested overlay before any overlay that clears the depth buffer (the session's debug
/// overlay does, for the gizmo). A subclass may opt out (<see cref="DepthTested"/>) for an
/// editor volume whose box sits inside walls and would otherwise never show. Subclasses
/// choose which shapes are their handles, whether a handle shows now, and its colour.</summary>
internal abstract class BoundsWireframeOverlay : IRenderOverlay
{
    private const float EdgeWidth = 2f;
    private const float CornerWidth = 4f;
    /// <summary>How far each corner bracket reaches along its edge — enough to read as an
    /// L at the corner, never past the edge's midpoint.</summary>
    private const float BracketFraction = 0.18f;

    /// <summary>The colour a handle draws in while the pointer hovers its node.</summary>
    protected static readonly Vector3 HoverColor = new(0.75f, 0.95f, 1f);
    /// <summary>The colour a handle draws in while its node is selected.</summary>
    protected static readonly Vector3 SelectedColor = new(1f, 0.6f, 0.1f);

    private readonly ViewportSession _session;
    private readonly List<OverlayLineSegment> _edges = [];
    private readonly List<OverlayLineSegment> _corners = [];
    private readonly List<(System.Numerics.Vector3 A, System.Numerics.Vector3 B)> _brackets = [];

    protected BoundsWireframeOverlay(ViewportSession session) => _session = session;

    /// <summary>Whether the mesh is one of this overlay's box handles that shows under the
    /// current view options, and the colour its outline draws in (hover and selection
    /// colours are the overlay's own, decided from the node).</summary>
    protected abstract bool TryGetColor(ViewOptions options, SelectionSet? selection, SceneNode node, GlMesh mesh, out Vector3 color);

    /// <summary>Whether the outline is depth-tested against the scene (hidden behind geometry
    /// in front of it) or always visible over it. Default true — natural visibility order.</summary>
    protected virtual bool DepthTested => true;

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
                if (!TryGetColor(options, selection, node, mesh, out var color)) continue;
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

                foreach (var (a, b) in BoxWireframe.Edges)
                    _edges.Add(new OverlayLineSegment { A = World(corners[a]), B = World(corners[b]), Color = color });
                _brackets.Clear();
                BoxWireframe.CornerBrackets(corners, BracketFraction, _brackets);
                foreach (var (a, b) in _brackets)
                    _corners.Add(new OverlayLineSegment { A = World(a), B = World(b), Color = color });
            }
        }
        if (DepthTested)
        {
            renderer.DrawOverlayLinesDepthTested(_edges, EdgeWidth, context);
            renderer.DrawOverlayLinesDepthTested(_corners, CornerWidth, context);
        }
        else
        {
            renderer.DrawOverlayLines(_edges, EdgeWidth, context);
            renderer.DrawOverlayLines(_corners, CornerWidth, context);
        }
    }
}
