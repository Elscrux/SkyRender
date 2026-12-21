using OpenTK.Mathematics;
using SkyRender.World;
using SkyRender.Viewport.Host;
using SkyRender.Viewport.Selection;
using NVec2 = System.Numerics.Vector2;
using NVec3 = System.Numerics.Vector3;
using TK = OpenTK.Mathematics.Vector3;
using TKV2 = OpenTK.Mathematics.Vector2;

namespace SkyRender.Viewport.Navmesh;

public enum NavmeshElementKind
{
    None,
    Triangle,
    Edge,
    Vertex,
}

/// <summary>One navmesh element under the pointer. <see cref="Triangle"/> is the picked or
/// owning triangle index; <see cref="Edge"/> is the edge slot 0..2 for an edge pick;
/// <see cref="Vertex"/> is the vertex index for a vertex pick. <see cref="WorldPoint"/> is in
/// Skyrim Z-up world units.</summary>
public readonly record struct NavmeshPick(
    RecordKey Navmesh,
    NavmeshElementKind Kind,
    int Triangle,
    int Edge,
    int Vertex,
    float Distance,
    NVec3 WorldPoint);

/// <summary>Ray and screen-space picking over registered navmesh documents. Vertices and
/// edges are picked within a pixel tolerance (vertex priority, then edge, then the nearest
/// ray-triangle hit), matching the editor's visual handles.</summary>
public static class NavmeshPicker
{
    public const float DefaultVertexTolerancePx = 10f;
    public const float DefaultEdgeTolerancePx = 8f;

    /// <summary>Picks the navmesh element at the screen point. Vertices within
    /// <paramref name="vertexTolerancePx"/> win over edges within
    /// <paramref name="edgeTolerancePx"/>; otherwise the nearest live triangle hit along the
    /// ray is returned. Element kinds whose <c>include*</c> flag is off are skipped, matching
    /// the editor's per-kind selection toggles. Null when nothing is picked.</summary>
    public static NavmeshPick? Pick(NavmeshRegistry registry, OrbitCamera camera,
        float mouseX, float mouseY, int viewportWidth, int viewportHeight,
        float vertexTolerancePx = DefaultVertexTolerancePx,
        float edgeTolerancePx = DefaultEdgeTolerancePx,
        RecordKey? onlyNavmesh = null,
        bool includeVertices = true,
        bool includeEdges = true,
        bool includeTriangles = true)
    {
        if (registry.Count == 0 || (!includeVertices && !includeEdges && !includeTriangles)) return null;
        var ray = ViewportPicker.RayFromScreen(camera, mouseX, mouseY, viewportWidth, viewportHeight);
        var origin = ReferencePlacement.ToWorldSpace(new TK(ray.Origin.X, ray.Origin.Y, ray.Origin.Z));
        var dir = ReferencePlacement.ToWorldSpace(new TK(ray.Direction.X, ray.Direction.Y, ray.Direction.Z));
        float dirLen = dir.Length();
        if (dirLen < 1e-8f) return null;
        dir /= dirLen;

        var viewProj = camera.GetViewMatrix() * camera.GetProjectionMatrix(viewportWidth / (float)viewportHeight);
        var pointer = new TKV2(mouseX, mouseY);

        NavmeshPick? bestVertex = null;
        float bestVertexPx = vertexTolerancePx;
        NavmeshPick? bestEdge = null;
        float bestEdgePx = edgeTolerancePx;
        NavmeshPick? bestTriangle = null;
        float bestTriangleT = float.MaxValue;

        foreach (var doc in registry.Documents)
        {
            if (onlyNavmesh is { } filter && doc.Key != filter) continue;
            var vertices = doc.Vertices;
            var triangles = doc.Triangles;

            // Vertices: projected screen distance within tolerance. Every vertex takes part,
            // including free vertices not referenced by any triangle yet.
            if (includeVertices)
                for (int vi = 0; vi < vertices.Count; vi++)
                {
                    var world = vertices[vi];
                    if (!TryProject(viewProj, ReferencePlacement.ToMeshSpace(world), viewportWidth, viewportHeight, out var screen, out float depth))
                        continue;
                    float px = TKV2.Distance(pointer, screen);
                    if (px > bestVertexPx) continue;
                    if (bestVertex is { } existing && MathF.Abs(px - bestVertexPx) < 1e-4f && existing.Distance <= depth) continue;
                    bestVertexPx = px;
                    bestVertex = new NavmeshPick(doc.Key, NavmeshElementKind.Vertex, -1, -1, vi, depth, world);
                }

            for (int ti = 0; ti < triangles.Count; ti++)
            {
                var tri = triangles[ti];
                if (!tri.IsLive) continue;
                if (tri.Vertex0 < 0 || tri.Vertex0 >= vertices.Count ||
                    tri.Vertex1 < 0 || tri.Vertex1 >= vertices.Count ||
                    tri.Vertex2 < 0 || tri.Vertex2 >= vertices.Count)
                    continue;
                var p0 = vertices[tri.Vertex0];
                var p1 = vertices[tri.Vertex1];
                var p2 = vertices[tri.Vertex2];

                // Triangles: nearest ray hit.
                if (includeTriangles && RayTriangle(origin, dir, p0, p1, p2, out float t) && t > 0f && t < bestTriangleT)
                {
                    bestTriangleT = t;
                    bestTriangle = new NavmeshPick(doc.Key, NavmeshElementKind.Triangle, ti, -1, -1, t, origin + dir * t);
                }

                // Edges: projected screen distance to the segment within tolerance.
                if (includeEdges)
                    for (int e = 0; e < NavmeshTopology.EdgeCount; e++)
                    {
                        var (va, vb) = NavmeshTopology.EdgeVertices(tri, e);
                        if (va < 0 || va >= vertices.Count || vb < 0 || vb >= vertices.Count) continue;
                        var wa = vertices[va];
                        var wb = vertices[vb];
                        if (!TryProject(viewProj, ReferencePlacement.ToMeshSpace(wa), viewportWidth, viewportHeight, out var sa, out float da))
                            continue;
                        if (!TryProject(viewProj, ReferencePlacement.ToMeshSpace(wb), viewportWidth, viewportHeight, out var sb, out float db))
                            continue;
                        float segLen2 = (sb - sa).LengthSquared;
                        float u = segLen2 < 1e-6f ? 0f : Math.Clamp(TKV2.Dot(pointer - sa, sb - sa) / segLen2, 0f, 1f);
                        var closest = sa + (sb - sa) * u;
                        float px = TKV2.Distance(pointer, closest);
                        if (px > bestEdgePx) continue;
                        float depth = da + (db - da) * u;
                        if (bestEdge is { } existing && MathF.Abs(px - bestEdgePx) < 1e-4f && existing.Distance <= depth) continue;
                        bestEdgePx = px;
                        bestEdge = new NavmeshPick(doc.Key, NavmeshElementKind.Edge, ti, e, -1, depth, wa + (wb - wa) * u);
                    }
            }
        }

        if (bestVertex is not null) return bestVertex;
        if (bestEdge is not null) return bestEdge;
        return bestTriangle;
    }

    /// <summary>The enabled elements one rubber-band rectangle fully contains on a single
    /// navmesh: ordered vertices, live triangles and deduplicated edges.</summary>
    public sealed record NavmeshAreaSelection(
        RecordKey Navmesh,
        IReadOnlyList<int> Vertices,
        IReadOnlyList<int> Triangles,
        IReadOnlyList<NavmeshPick> Edges)
    {
        public int Count => Vertices.Count + Triangles.Count + Edges.Count;
    }

    /// <summary>Collects every enabled element whose projected shape is fully covered by the
    /// screen rectangle. Vertices must lie inside the rectangle, edges must have both
    /// endpoints inside, and live triangles must have all three projected vertices inside.
    /// Returns the first navmesh (optionally restricted by <paramref name="onlyNavmesh"/>)
    /// with at least one hit, or null when the rectangle contains nothing.</summary>
    public static NavmeshAreaSelection? PickArea(NavmeshRegistry registry, OrbitCamera camera,
        float fromX, float fromY, float toX, float toY, int viewportWidth, int viewportHeight,
        bool includeVertices = true, bool includeEdges = true, bool includeTriangles = true,
        RecordKey? onlyNavmesh = null)
    {
        if (registry.Count == 0 || (!includeVertices && !includeEdges && !includeTriangles)) return null;
        float x0 = MathF.Min(fromX, toX), x1 = MathF.Max(fromX, toX);
        float y0 = MathF.Min(fromY, toY), y1 = MathF.Max(fromY, toY);
        var viewProj = camera.GetViewMatrix() * camera.GetProjectionMatrix(viewportWidth / (float)viewportHeight);

        foreach (var doc in registry.Documents)
        {
            if (onlyNavmesh is { } filter && doc.Key != filter) continue;
            var vertices = doc.Vertices;
            var triangles = doc.Triangles;
            var hitVertices = new HashSet<int>();
            var hitTriangles = new HashSet<int>();
            var hitEdges = new Dictionary<(int Low, int High), NavmeshPick>();

            Span<TKV2> pts = stackalloc TKV2[3];
            Span<bool> projected = stackalloc bool[3];
            for (int ti = 0; ti < triangles.Count; ti++)
            {
                var tri = triangles[ti];
                if (!tri.IsLive) continue;
                if (tri.Vertex0 < 0 || tri.Vertex0 >= vertices.Count ||
                    tri.Vertex1 < 0 || tri.Vertex1 >= vertices.Count ||
                    tri.Vertex2 < 0 || tri.Vertex2 >= vertices.Count)
                    continue;
                for (int slot = 0; slot < 3; slot++)
                {
                    int vi = tri.Vertex(slot);
                    projected[slot] = TryProject(viewProj,
                        ReferencePlacement.ToMeshSpace(vertices[vi]), viewportWidth, viewportHeight,
                        out pts[slot], out _);
                    if (includeVertices && projected[slot] && InRect(pts[slot], x0, y0, x1, y1))
                        hitVertices.Add(vi);
                }

                if (includeEdges)
                    for (int e = 0; e < NavmeshTopology.EdgeCount; e++)
                    {
                        var (va, vb) = NavmeshTopology.EdgeVertices(tri, e);
                        if (va == vb) continue;
                        var key = va < vb ? (va, vb) : (vb, va);
                        if (hitEdges.ContainsKey(key)) continue;
                        int sa = e, sb = (e + 1) % 3;
                        if (!projected[sa] || !projected[sb]) continue;
                        if (!InRect(pts[sa], x0, y0, x1, y1) || !InRect(pts[sb], x0, y0, x1, y1))
                            continue;
                        var world = vertices[va] + (vertices[vb] - vertices[va]) * 0.5f;
                        hitEdges[key] = new NavmeshPick(doc.Key, NavmeshElementKind.Edge, ti, e, -1, 0f, world);
                    }

                if (includeTriangles && projected[0] && projected[1] && projected[2] &&
                    InRect(pts[0], x0, y0, x1, y1) &&
                    InRect(pts[1], x0, y0, x1, y1) &&
                    InRect(pts[2], x0, y0, x1, y1))
                    hitTriangles.Add(ti);
            }

            if (includeVertices)
                for (int vi = 0; vi < vertices.Count; vi++)
                {
                    if (hitVertices.Contains(vi)) continue;
                    if (TryProject(viewProj, ReferencePlacement.ToMeshSpace(vertices[vi]),
                            viewportWidth, viewportHeight, out var screen, out _) &&
                        InRect(screen, x0, y0, x1, y1))
                        hitVertices.Add(vi);
                }

            if (hitVertices.Count == 0 && hitTriangles.Count == 0 && hitEdges.Count == 0) continue;
            return new NavmeshAreaSelection(doc.Key,
                includeVertices ? hitVertices.OrderBy(i => i).ToList() : [],
                includeTriangles ? hitTriangles.OrderBy(i => i).ToList() : [],
                includeEdges ? hitEdges.OrderBy(kv => kv.Key.Low).ThenBy(kv => kv.Key.High).Select(kv => kv.Value).ToList() : []);
        }
        return null;
    }

    private static bool InRect(in TKV2 p, float x0, float y0, float x1, float y1) =>
        p.X >= x0 - 1e-4f && p.X <= x1 + 1e-4f && p.Y >= y0 - 1e-4f && p.Y <= y1 + 1e-4f;

    private static bool TryProject(in Matrix4 viewProj, TK meshPoint, int width, int height,
        out TKV2 screen, out float depth)
    {
        screen = default;
        depth = 0f;
        var clip = Vector4.TransformRow(new Vector4(meshPoint.X, meshPoint.Y, meshPoint.Z, 1f), viewProj);
        if (clip.W <= 1e-6f) return false;
        float ndcX = clip.X / clip.W;
        float ndcY = clip.Y / clip.W;
        screen = new TKV2((ndcX + 1f) * 0.5f * width, (1f - ndcY) * 0.5f * height);
        depth = clip.W;
        return true;
    }

    private static bool RayTriangle(NVec3 origin, NVec3 direction,
        NVec3 a, NVec3 b, NVec3 c, out float t)
    {
        t = 0f;
        var e1 = b - a;
        var e2 = c - a;
        var p = NVec3.Cross(direction, e2);
        float det = NVec3.Dot(e1, p);
        if (MathF.Abs(det) < 1e-7f) return false;
        float invDet = 1f / det;
        var tv = origin - a;
        float u = NVec3.Dot(tv, p) * invDet;
        if (u < -1e-6f || u > 1f + 1e-6f) return false;
        var q = NVec3.Cross(tv, e1);
        float v = NVec3.Dot(direction, q) * invDet;
        if (v < -1e-6f || u + v > 1f + 1e-6f) return false;
        t = NVec3.Dot(e2, q) * invDet;
        return t > 1e-5f;
    }
}

