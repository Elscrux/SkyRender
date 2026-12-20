using OpenTK.Mathematics;
using SkyRender.World;
using SkyRender.Viewport.Host;
using SkyRender.Viewport.Session;
using NVec3 = System.Numerics.Vector3;

namespace SkyRender.Viewport.Navmesh;

/// <summary>Draws the loaded navmeshes over the scene, depth-tested against the scene's
/// depth buffer so the overlay participates in the scene's natural visibility order (the
/// session registers it ahead of the debug overlay, whose surface pass clears depth).
/// Triangles are tinted by state (normal, preferred, water, overlapping, selected,
/// hovered); edges and vertex crosses are drawn as depth-tested lines.</summary>
public sealed class NavmeshOverlay : IRenderOverlay
{
    private readonly ViewportSession _session;

    private static readonly Vector3 NormalColor = new(0.20f, 0.65f, 0.95f);
    private static readonly Vector3 PreferredColor = new(0.25f, 0.90f, 0.35f);
    private static readonly Vector3 WaterColor = new(0.12f, 0.45f, 1.00f);
    private static readonly Vector3 OverlappingColor = new(0.95f, 0.25f, 0.20f);
    private static readonly Vector3 SelectedColor = new(1.00f, 0.55f, 0.10f);
    private static readonly Vector3 HoverColor = new(1.00f, 0.90f, 0.35f);
    private static readonly Vector3 EdgeColor = new(0.85f, 0.90f, 0.95f);
    private static readonly Vector3 VertexColor = new(0.90f, 0.95f, 1.00f);

    internal NavmeshOverlay(ViewportSession session) => _session = session;

    public void Draw(GlRenderer renderer, in OverlayContext context)
    {
        if (!_session.Options.ShowNavmesh || _session.Navmesh.Count == 0) return;

        var view = context.View;
        var eye = Matrix4.Invert(view).ExtractTranslation();
        var backward = view.Column2.Xyz;
        var right = Vector3.Normalize(view.Column0.Xyz);
        var up = Vector3.Normalize(view.Column1.Xyz);
        int viewportHeight = Math.Max(context.ViewportHeight, 1);
        float tanHalfFov = MathF.Abs(1f / context.Projection.M22);

        Vector3 Bias(Vector3 p)
        {
            var toEye = eye - p;
            float dist = toEye.Length;
            if (dist < 1e-4f) return p;
            float bias = Math.Clamp(dist * 0.0006f, 0.2f, 4f);
            return p + toEye / dist * bias;
        }

        float UnitsPerPixel(Vector3 p)
        {
            float depth = MathF.Max(-Vector3.Dot(p - eye, backward), 1e-3f);
            return 2f * depth * tanHalfFov / viewportHeight;
        }

        var editor = _session.NavmeshEditor;
        var hover = editor.Hovered;
        var selectedEdge = editor.SelectedEdge;
        var selectedKey = editor.SelectedNavmesh;

        var fillTriangles = new List<float>(256);
        var colorRanges = new List<(int FirstVertex, int VertexCount, Vector3 Color)>();
        var edges = new List<OverlayLineSegment>(384);
        var selectedEdges = new List<OverlayLineSegment>(64);
        var hoverEdges = new List<OverlayLineSegment>(16);
        var vertexLines = new List<OverlayLineSegment>(256);
        var hotVertexLines = new List<OverlayLineSegment>(64);

        foreach (var doc in _session.Navmesh.Documents)
        {
            var vertices = doc.Vertices;
            var triangles = doc.Triangles;
            bool isSelectedDoc = selectedKey == doc.Key;
            var seenEdges = new HashSet<long>();
            var seenVertices = new HashSet<int>();

            for (int ti = 0; ti < triangles.Count; ti++)
            {
                var tri = triangles[ti];
                if (!tri.IsLive) continue;
                if (tri.Vertex0 < 0 || tri.Vertex0 >= vertices.Count ||
                    tri.Vertex1 < 0 || tri.Vertex1 >= vertices.Count ||
                    tri.Vertex2 < 0 || tri.Vertex2 >= vertices.Count)
                    continue;

                var w0 = vertices[tri.Vertex0];
                var w1 = vertices[tri.Vertex1];
                var w2 = vertices[tri.Vertex2];
                var p0 = ReferencePlacement.ToMeshSpace(w0);
                var p1 = ReferencePlacement.ToMeshSpace(w1);
                var p2 = ReferencePlacement.ToMeshSpace(w2);

                bool selected = isSelectedDoc && editor.SelectedTriangles.Contains(ti);
                bool hovered = hover is { Kind: NavmeshElementKind.Triangle } h &&
                               h.Navmesh == doc.Key && h.Triangle == ti;
                var color = selected ? SelectedColor
                    : hovered ? HoverColor
                    : (tri.Flags & NavmeshTriangleFlags.Overlapping) != 0 ? OverlappingColor
                    : (tri.Flags & NavmeshTriangleFlags.Water) != 0 ? WaterColor
                    : (tri.Flags & NavmeshTriangleFlags.Preferred) != 0 ? PreferredColor
                    : NormalColor;

                var normal = Vector3.Cross(p1 - p0, p2 - p0);
                normal = normal.LengthSquared > 1e-10f ? Vector3.Normalize(normal) : Vector3.UnitY;
                colorRanges.Add((fillTriangles.Count / 6, 3, color));
                AppendVertex(fillTriangles, p0, normal);
                AppendVertex(fillTriangles, p1, normal);
                AppendVertex(fillTriangles, p2, normal);

                for (int edge = 0; edge < NavmeshTopology.EdgeCount; edge++)
                {
                    var (va, vb) = NavmeshTopology.EdgeVertices(tri, edge);
                    if (va < 0 || va >= vertices.Count || vb < 0 || vb >= vertices.Count) continue;
                    var a = ReferencePlacement.ToMeshSpace(vertices[va]);
                    var b = ReferencePlacement.ToMeshSpace(vertices[vb]);
                    long edgeKey = ((long)Math.Min(va, vb) << 32) | (uint)Math.Max(va, vb);
                    if (seenEdges.Add(edgeKey))
                    {
                        edges.Add(new OverlayLineSegment { A = Bias(a), B = Bias(b), Color = EdgeColor });
                    }
                    if (selected)
                        selectedEdges.Add(new OverlayLineSegment { A = Bias(a), B = Bias(b), Color = SelectedColor });
                    if (hovered)
                        hoverEdges.Add(new OverlayLineSegment { A = Bias(a), B = Bias(b), Color = HoverColor });
                }

                if (seenVertices.Add(tri.Vertex0)) AddVertexHandle(vertexLines, hotVertexLines, doc.Key, tri.Vertex0, p0);
                if (seenVertices.Add(tri.Vertex1)) AddVertexHandle(vertexLines, hotVertexLines, doc.Key, tri.Vertex1, p1);
                if (seenVertices.Add(tri.Vertex2)) AddVertexHandle(vertexLines, hotVertexLines, doc.Key, tri.Vertex2, p2);
            }

            if (isSelectedDoc && selectedEdge is { Kind: NavmeshElementKind.Edge } se &&
                se.Triangle >= 0 && se.Triangle < triangles.Count)
            {
                AddEdgeHighlight(selectedEdges, vertices, triangles[se.Triangle], se.Edge, SelectedColor, Bias);
            }
            if (hover is { Kind: NavmeshElementKind.Edge } he && he.Navmesh == doc.Key &&
                he.Triangle >= 0 && he.Triangle < triangles.Count)
            {
                AddEdgeHighlight(hoverEdges, vertices, triangles[he.Triangle], he.Edge, HoverColor, Bias);
            }

            void AddVertexHandle(List<OverlayLineSegment> normalList, List<OverlayLineSegment> hotList,
                RecordKey docKey, int vertex, Vector3 point)
            {
                bool selected = selectedKey == docKey && editor.SelectedVertices.Contains(vertex);
                bool hoveredVertex = hover is { Kind: NavmeshElementKind.Vertex } hv &&
                                     hv.Navmesh == docKey && hv.Vertex == vertex;
                var color = selected ? SelectedColor : hoveredVertex ? HoverColor : VertexColor;
                float size = UnitsPerPixel(point) * (selected || hoveredVertex ? 5.5f : 3.5f);
                var centre = Bias(point);
                var target = selected || hoveredVertex ? hotList : normalList;
                target.Add(new OverlayLineSegment { A = centre - right * size, B = centre + right * size, Color = color });
                target.Add(new OverlayLineSegment { A = centre - up * size, B = centre + up * size, Color = color });
            }
        }

        if (!renderer.BeginOverlaySurfacePass(in context, out var passState, clearDepth: false)) return;
        if (fillTriangles.Count > 0)
            renderer.DrawOverlayTranslucentTint(fillTriangles, Vector3.One, 0.30f, colorRanges);
        renderer.EndOverlaySurfacePass(in passState);

        renderer.DrawOverlayLinesDepthTested(edges, 1.6f, in context);
        renderer.DrawOverlayLinesDepthTested(vertexLines, 2.0f, in context);
        renderer.DrawOverlayLinesDepthTested(hoverEdges, 2.4f, in context);
        renderer.DrawOverlayLinesDepthTested(selectedEdges, 3.2f, in context);
        renderer.DrawOverlayLinesDepthTested(hotVertexLines, 3.5f, in context);
    }

    private static void AddEdgeHighlight(List<OverlayLineSegment> lines, IReadOnlyList<NVec3> vertices,
        NavmeshTriangleState triangle, int edge, Vector3 color, Func<Vector3, Vector3> bias)
    {
        if (edge < 0 || edge >= NavmeshTopology.EdgeCount) return;
        var (va, vb) = NavmeshTopology.EdgeVertices(triangle, edge);
        if (va < 0 || va >= vertices.Count || vb < 0 || vb >= vertices.Count) return;
        var a = ReferencePlacement.ToMeshSpace(vertices[va]);
        var b = ReferencePlacement.ToMeshSpace(vertices[vb]);
        lines.Add(new OverlayLineSegment { A = bias(a), B = bias(b), Color = color });
    }

    private static void AppendVertex(List<float> into, Vector3 position, Vector3 normal)
    {
        into.Add(position.X);
        into.Add(position.Y);
        into.Add(position.Z);
        into.Add(normal.X);
        into.Add(normal.Y);
        into.Add(normal.Z);
    }
}
