using System.Numerics;
using SkyRender.Viewport.Host;

namespace SkyRender.Viewport.Navmesh;

/// <summary>Pure navmesh topology and geometry operations, shared by the editor, the undo
/// snapshots and the host writer. Every operation works on a live <see cref="NavmeshDocument"/>
/// in place and keeps the automatic fields (edge links, <see cref="NavmeshTriangleFlags.Deleted"/>,
/// <see cref="NavmeshTriangleFlags.Overlapping"/>) in sync. Vertex positions are Z-up world
/// units.</summary>
public static class NavmeshTopology
{
    public const int EdgeCount = 3;

    /// <summary>Near-zero volume tolerance for degenerate triangles.</summary>
    public const float DegenerateEpsilon = 1e-5f;

    /// <summary>How far apart two parallel triangles may sit and still count as coplanar
    /// for overlap detection (world units).</summary>
    public const float CoplanarTolerance = 1.0f;

    /// <summary>Minimum positive overlap area dimension for the 2D separating-axis test
    /// (world units); touching edges do not count.</summary>
    public const float OverlapEpsilon = 0.01f;

    public static (int A, int B) EdgeVertices(NavmeshTriangleState triangle, int edge) => edge switch
    {
        0 => (triangle.Vertex0, triangle.Vertex1),
        1 => (triangle.Vertex1, triangle.Vertex2),
        _ => (triangle.Vertex2, triangle.Vertex0),
    };

    public static int OppositeVertexSlot(int edge) => edge switch
    {
        0 => 2,
        1 => 0,
        _ => 1,
    };

    public static Vector3 TriangleNormal(Vector3 a, Vector3 b, Vector3 c) => Vector3.Cross(b - a, c - a);

    public static bool IsDegenerate(Vector3 a, Vector3 b, Vector3 c) =>
        TriangleNormal(a, b, c).LengthSquared() <= DegenerateEpsilon;

    private static bool ValidVertex(int index, int count) => index >= 0 && index < count;

    // ---- automatic fields ----

    /// <summary>Recomputes every edge link from shared vertex edges across live triangles.
    /// Deleted triangles have their links cleared; boundary edges get -1; the edge-link flag
    /// bits follow the link indices. Ties are paired opposite-direction first (consistent
    /// winding), then any remaining unused partner.</summary>
    public static void RecomputeEdgeLinks(NavmeshDocument document)
    {
        var triangles = document.MutableTriangles;
        int count = triangles.Count;
        int vertexCount = document.Vertices.Count;
        var links = new int[count][];
        for (int i = 0; i < count; i++) links[i] = [-1, -1, -1];
        var buckets = new Dictionary<(int Low, int High), List<(int Tri, int Edge, int From, int To)>>();

        for (int i = 0; i < count; i++)
        {
            var t = triangles[i];
            if (!t.IsLive) continue;
            if (!ValidVertex(t.Vertex0, vertexCount) || !ValidVertex(t.Vertex1, vertexCount) || !ValidVertex(t.Vertex2, vertexCount))
                continue;
            for (int e = 0; e < EdgeCount; e++)
            {
                int a = t.Vertex(e), b = t.Vertex((e + 1) % 3);
                if (a == b) continue;
                var key = a < b ? (a, b) : (b, a);
                if (!buckets.TryGetValue(key, out var list)) buckets[key] = list = [];
                list.Add((i, e, a, b));
            }
        }

        foreach (var list in buckets.Values)
        {
            if (list.Count < 2) continue;
            var used = new bool[list.Count];
            for (int i = 0; i < list.Count; i++)
            {
                if (used[i]) continue;
                int partner = -1;
                for (int j = i + 1; j < list.Count; j++)
                {
                    if (used[j]) continue;
                    if (list[j].From == list[i].To && list[j].To == list[i].From) { partner = j; break; }
                }
                if (partner < 0)
                    for (int j = i + 1; j < list.Count; j++)
                        if (!used[j]) { partner = j; break; }
                if (partner < 0) break;
                used[i] = used[partner] = true;
                var a = list[i];
                var b = list[partner];
                if (a.Tri != b.Tri)
                {
                    links[a.Tri][a.Edge] = b.Tri;
                    links[b.Tri][b.Edge] = a.Tri;
                }
            }
        }

        for (int i = 0; i < count; i++)
        {
            var t = triangles[i];
            if (!t.IsLive)
            {
                var cleared = t.WithoutEdgeLinks();
                if (cleared != t) triangles[i] = cleared;
                continue;
            }
            var l = links[i];
            triangles[i] = t.WithEdgeLink(0, l[0]).WithEdgeLink(1, l[1]).WithEdgeLink(2, l[2]);
        }
    }

    private readonly record struct OverlapGeom(
        int Index, Vector3 P0, Vector3 P1, Vector3 P2, Vector3 Normal, float PlaneD,
        float MinX, float MaxX, float MinY, float MaxY, float MinZ, float MaxZ, int DropAxis);

    /// <summary>Recomputes the <see cref="NavmeshTriangleFlags.Overlapping"/> flag across all
    /// live triangles: two triangles are overlapping when they are coplanar (same plane within
    /// <see cref="CoplanarTolerance"/>) and their projections overlap with positive area,
    /// excluding simple shared-edge neighbours (which share exactly two vertices).</summary>
    public static void RecomputeOverlaps(NavmeshDocument document)
    {
        var triangles = document.MutableTriangles;
        var vertices = document.Vertices;
        int count = triangles.Count;
        var geoms = new List<OverlapGeom>(count);

        for (int i = 0; i < count; i++)
        {
            var t = triangles[i];
            if (!t.IsLive) continue;
            if (!ValidVertex(t.Vertex0, vertices.Count) || !ValidVertex(t.Vertex1, vertices.Count) || !ValidVertex(t.Vertex2, vertices.Count))
                continue;
            var p0 = vertices[t.Vertex0];
            var p1 = vertices[t.Vertex1];
            var p2 = vertices[t.Vertex2];
            var n = TriangleNormal(p0, p1, p2);
            float nLen = n.Length();
            if (nLen <= DegenerateEpsilon) continue;
            n /= nLen;
            float drop = MathF.Abs(n.X);
            int dropAxis = 0;
            if (MathF.Abs(n.Y) > drop) { drop = MathF.Abs(n.Y); dropAxis = 1; }
            if (MathF.Abs(n.Z) > drop) { dropAxis = 2; }
            var min = Vector3.Min(p0, Vector3.Min(p1, p2));
            var max = Vector3.Max(p0, Vector3.Max(p1, p2));
            geoms.Add(new OverlapGeom(i, p0, p1, p2, n, Vector3.Dot(n, p0),
                min.X, max.X, min.Y, max.Y, min.Z, max.Z, dropAxis));
        }

        var overlapping = new bool[count];
        geoms.Sort(static (a, b) => a.MinX.CompareTo(b.MinX));
        for (int i = 0; i < geoms.Count; i++)
        {
            var a = geoms[i];
            for (int j = i + 1; j < geoms.Count; j++)
            {
                var b = geoms[j];
                if (b.MinX > a.MaxX + OverlapEpsilon) break;
                if (b.MinY > a.MaxY + OverlapEpsilon || b.MaxY < a.MinY - OverlapEpsilon ||
                    b.MinZ > a.MaxZ + CoplanarTolerance || b.MaxZ < a.MinZ - CoplanarTolerance)
                    continue;
                if (!AreCoplanarAndOverlapping(a, b, triangles, out bool overlap)) continue;
                if (!overlap) continue;
                overlapping[a.Index] = true;
                overlapping[b.Index] = true;
            }
        }

        for (int i = 0; i < count; i++)
        {
            var t = triangles[i];
            if (!t.IsLive)
            {
                if ((t.Flags & NavmeshTriangleFlags.Overlapping) != 0)
                    triangles[i] = t with { Flags = t.Flags & ~NavmeshTriangleFlags.Overlapping };
                continue;
            }
            var flags = overlapping[i] ? t.Flags | NavmeshTriangleFlags.Overlapping
                                       : t.Flags & ~NavmeshTriangleFlags.Overlapping;
            if (flags != t.Flags) triangles[i] = t with { Flags = flags };
        }
    }

    private static bool AreCoplanarAndOverlapping(in OverlapGeom a, in OverlapGeom b,
        List<NavmeshTriangleState> triangles, out bool overlaps)
    {
        overlaps = false;
        var ta = triangles[a.Index];
        var tb = triangles[b.Index];
        int shared = SharedVertexCount(ta, tb);
        if (shared == 2) return false;   // simple shared-edge neighbour

        float dot = MathF.Abs(Vector3.Dot(a.Normal, b.Normal));
        if (dot < 0.999f) return false;
        if (MathF.Abs(Vector3.Dot(a.Normal, b.P0 - a.P0)) > CoplanarTolerance) return false;

        Vector2[] pa = ProjectTriangle(a, a.DropAxis);
        Vector2[] pb = ProjectTriangle(b, a.DropAxis);
        bool positiveOverlap = !HasSeparatingAxis(pa, pb) && !HasSeparatingAxis(pb, pa);
        if (positiveOverlap) overlaps = true;
        return true;
    }

    private static int SharedVertexCount(NavmeshTriangleState a, NavmeshTriangleState b)
    {
        int count = 0;
        Span<int> av = [a.Vertex0, a.Vertex1, a.Vertex2];
        Span<int> bv = [b.Vertex0, b.Vertex1, b.Vertex2];
        for (int i = 0; i < 3; i++)
            for (int j = 0; j < 3; j++)
                if (av[i] == bv[j]) { count++; break; }
        return count;
    }

    private static Vector2[] ProjectTriangle(in OverlapGeom g, int dropAxis)
    {
        static Vector2 Project(Vector3 p, int drop) => drop switch
        {
            0 => new Vector2(p.Y, p.Z),
            1 => new Vector2(p.X, p.Z),
            _ => new Vector2(p.X, p.Y),
        };
        return [Project(g.P0, dropAxis), Project(g.P1, dropAxis), Project(g.P2, dropAxis)];
    }

    /// <summary>True when an axis of <paramref name="a"/> separates the two projected
    /// triangles (or they only touch: overlap on some axis is not strictly positive).</summary>
    private static bool HasSeparatingAxis(Vector2[] a, Vector2[] b)
    {
        for (int i = 0; i < 3; i++)
        {
            var e = a[(i + 1) % 3] - a[i];
            var axis = new Vector2(-e.Y, e.X);
            float len = axis.Length();
            if (len < 1e-6f) continue;
            axis /= len;
            float minA = float.MaxValue, maxA = float.MinValue;
            float minB = float.MaxValue, maxB = float.MinValue;
            for (int k = 0; k < 3; k++)
            {
                float pa = Vector2.Dot(a[k], axis);
                float pb = Vector2.Dot(b[k], axis);
                if (pa < minA) minA = pa;
                if (pa > maxA) maxA = pa;
                if (pb < minB) minB = pb;
                if (pb > maxB) maxB = pb;
            }
            float overlap = MathF.Min(maxA, maxB) - MathF.Max(minA, minB);
            if (overlap <= OverlapEpsilon) return true;
        }
        return false;
    }

    // ---- editing operations ----

    /// <summary>Appends a free vertex at <paramref name="position"/> (Z-up world units) and
    /// returns its index.</summary>
    public static int AddFreeVertex(NavmeshDocument document, Vector3 position)
    {
        document.MutableVertices.Add(position);
        return document.MutableVertices.Count - 1;
    }

    /// <summary>Removes a vertex referenced by no triangle (live or deleted), remapping the
    /// remaining vertex indices. False when the index is invalid or the vertex is in use.</summary>
    public static bool RemoveFreeVertex(NavmeshDocument document, int vertexIndex)
    {
        var vertices = document.MutableVertices;
        if (vertexIndex < 0 || vertexIndex >= vertices.Count) return false;
        foreach (var t in document.MutableTriangles)
            if (t.Vertex0 == vertexIndex || t.Vertex1 == vertexIndex || t.Vertex2 == vertexIndex)
                return false;
        vertices.RemoveAt(vertexIndex);
        var triangles = document.MutableTriangles;
        for (int i = 0; i < triangles.Count; i++)
        {
            var t = triangles[i];
            var updated = t;
            if (t.Vertex0 > vertexIndex) updated = updated.WithVertex(0, t.Vertex0 - 1);
            if (t.Vertex1 > vertexIndex) updated = updated.WithVertex(1, t.Vertex1 - 1);
            if (t.Vertex2 > vertexIndex) updated = updated.WithVertex(2, t.Vertex2 - 1);
            if (updated != t) triangles[i] = updated;
        }
        return true;
    }

    /// <summary>Removes several free vertices (highest index first so the remapping stays
    /// valid). Returns how many were removed.</summary>
    public static int RemoveFreeVertices(NavmeshDocument document, IEnumerable<int> indices)
    {
        int removed = 0;
        foreach (int index in indices.Distinct().OrderByDescending(i => i))
            if (RemoveFreeVertex(document, index)) removed++;
        return removed;
    }

    /// <summary>Creates a triangle from three existing vertex indices (wound upward — positive
    /// Z normal — when the vertices are not vertical), appended with default flags and link
    /// fields recomputed. Returns its index, or null when the indices are invalid/duplicate or
    /// the triangle is degenerate.</summary>
    public static int? CreateTriangle(NavmeshDocument document, int vertex0, int vertex1, int vertex2)
    {
        int count = document.Vertices.Count;
        if (!ValidVertex(vertex0, count) || !ValidVertex(vertex1, count) || !ValidVertex(vertex2, count)) return null;
        if (vertex0 == vertex1 || vertex1 == vertex2 || vertex2 == vertex0) return null;
        var p0 = document.Vertices[vertex0];
        var p1 = document.Vertices[vertex1];
        var p2 = document.Vertices[vertex2];
        var normal = TriangleNormal(p0, p1, p2);
        if (normal.LengthSquared() <= DegenerateEpsilon) return null;
        if (normal.Z < 0f) (vertex1, vertex2) = (vertex2, vertex1);

        var triangles = document.MutableTriangles;
        int index = triangles.Count;
        triangles.Add(new NavmeshTriangleState(vertex0, vertex1, vertex2));
        RecomputeEdgeLinks(document);
        RecomputeOverlaps(document);
        return index;
    }

    /// <summary>Deletes the listed live triangles by setting their Deleted flag (their indices
    /// stay stable for door/edge references) and recomputes links/overlaps. Returns how many
    /// were newly deleted.</summary>
    public static int DeleteTriangles(NavmeshDocument document, IEnumerable<int> triangleIndices)
    {
        var triangles = document.MutableTriangles;
        int deleted = 0;
        foreach (int index in triangleIndices.Distinct())
        {
            if (index < 0 || index >= triangles.Count) continue;
            var t = triangles[index];
            if (!t.IsLive) continue;
            triangles[index] = t.WithoutEdgeLinks() with { Flags = t.Flags | NavmeshTriangleFlags.Deleted };
            deleted++;
        }
        if (deleted > 0)
        {
            RecomputeEdgeLinks(document);
            RecomputeOverlaps(document);
        }
        return deleted;
    }

    /// <summary>Toggles <paramref name="flag"/> on the listed live triangles: sets it on all
    /// when any lacks it, clears it from all when every one already has it. Returns how many
    /// triangles changed.</summary>
    public static int ToggleFlag(NavmeshDocument document, IEnumerable<int> triangleIndices, NavmeshTriangleFlags flag)
    {
        var triangles = document.MutableTriangles;
        var live = triangleIndices.Distinct().Where(i => i >= 0 && i < triangles.Count && triangles[i].IsLive).ToList();
        if (live.Count == 0) return 0;
        bool allSet = live.All(i => (triangles[i].Flags & flag) != 0);
        int changed = 0;
        foreach (int i in live)
        {
            var flags = allSet ? triangles[i].Flags & ~flag : triangles[i].Flags | flag;
            if (flags != triangles[i].Flags)
            {
                triangles[i] = triangles[i] with { Flags = flags };
                changed++;
            }
        }
        return changed;
    }

    /// <summary>Finds all live triangles sharing the unordered endpoint pair of
    /// <paramref name="edge"/> of <paramref name="triangleIndex"/>.</summary>
    public static List<int> AdjacentLiveTriangles(NavmeshDocument document, int triangleIndex, int edge,
        out int edgeA, out int edgeB)
    {
        edgeA = edgeB = -1;
        var result = new List<int>();
        var triangles = document.MutableTriangles;
        if (triangleIndex < 0 || triangleIndex >= triangles.Count || edge is < 0 or >= EdgeCount) return result;
        var source = triangles[triangleIndex];
        if (!source.IsLive) return result;
        (edgeA, edgeB) = EdgeVertices(source, edge);
        if (edgeA == edgeB) return result;
        for (int i = 0; i < triangles.Count; i++)
        {
            var t = triangles[i];
            if (!t.IsLive) continue;
            if (SharesEdge(t, edgeA, edgeB)) result.Add(i);
        }
        return result;
    }

    private static bool SharesEdge(NavmeshTriangleState triangle, int a, int b)
    {
        for (int e = 0; e < EdgeCount; e++)
        {
            var (x, y) = EdgeVertices(triangle, e);
            if ((x == a && y == b) || (x == b && y == a)) return true;
        }
        return false;
    }

    /// <summary>Splits every live triangle sharing the edge of <paramref name="triangleIndex"/>
    /// (a shared edge splits both neighbours) at <paramref name="point"/> (projected onto the
    /// edge; null uses the midpoint). The new vertex is appended; each source triangle becomes
    /// two triangles, the original index keeping the first half and inheriting flags/cover; the
    /// second is appended with the same flags/cover and cleared links. Returns the new vertex
    /// index, or null when the edge is not on a live triangle/endpoints are invalid.</summary>
    public static int? SplitEdge(NavmeshDocument document, int triangleIndex, int edge, Vector3? point = null)
    {
        var triangles = document.MutableTriangles;
        if (triangleIndex < 0 || triangleIndex >= triangles.Count || edge is < 0 or >= EdgeCount) return null;
        var source = triangles[triangleIndex];
        if (!source.IsLive) return null;
        var (a, b) = EdgeVertices(source, edge);
        int vertexCount = document.Vertices.Count;
        if (!ValidVertex(a, vertexCount) || !ValidVertex(b, vertexCount) || a == b) return null;

        var targets = new List<(int Index, int Edge)>();
        for (int i = 0; i < triangles.Count; i++)
        {
            var t = triangles[i];
            if (!t.IsLive) continue;
            for (int e = 0; e < EdgeCount; e++)
            {
                var (x, y) = EdgeVertices(t, e);
                if ((x == a && y == b) || (x == b && y == a))
                {
                    targets.Add((i, e));
                    break;
                }
            }
        }
        if (targets.Count == 0) return null;

        var pa = document.Vertices[a];
        var pb = document.Vertices[b];
        var vertexPos = point is { } p ? ClosestPointOnSegment(p, pa, pb) : (pa + pb) * 0.5f;
        int newVertex = AddFreeVertex(document, vertexPos);

        foreach (var (index, slot) in targets)
        {
            var t = triangles[index];
            int u = t.Vertex(slot);
            int v = t.Vertex((slot + 1) % 3);
            int opposite = t.Vertex(OppositeVertexSlot(slot));
            var first = new NavmeshTriangleState(u, newVertex, opposite,
                Flags: t.Flags & ~NavmeshTriangleState.EdgeLinkMask, CoverFlags: t.CoverFlags, IsCover: t.IsCover);
            var second = new NavmeshTriangleState(newVertex, v, opposite,
                Flags: t.Flags & ~NavmeshTriangleState.EdgeLinkMask, CoverFlags: t.CoverFlags, IsCover: t.IsCover);
            triangles[index] = first;
            triangles.Add(second);
        }
        RecomputeEdgeLinks(document);
        RecomputeOverlaps(document);
        return newVertex;
    }

    private static Vector3 ClosestPointOnSegment(Vector3 point, Vector3 a, Vector3 b)
    {
        var ab = b - a;
        float len2 = ab.LengthSquared();
        if (len2 < 1e-8f) return a;
        float t = Math.Clamp(Vector3.Dot(point - a, ab) / len2, 0f, 1f);
        return a + ab * t;
    }

    /// <summary>Duplicates a live triangle in place with three fresh vertices at the source
    /// positions; the copy inherits flags/cover (links cleared). The overlap pass marks both
    /// copies Overlapping until moved apart. Returns the new triangle index, or null when the
    /// source is not a live triangle.</summary>
    public static int? DuplicateTriangle(NavmeshDocument document, int triangleIndex)
    {
        var triangles = document.MutableTriangles;
        if (triangleIndex < 0 || triangleIndex >= triangles.Count) return null;
        var source = triangles[triangleIndex];
        if (!source.IsLive) return null;
        int vertexCount = document.Vertices.Count;
        if (!ValidVertex(source.Vertex0, vertexCount) || !ValidVertex(source.Vertex1, vertexCount) || !ValidVertex(source.Vertex2, vertexCount))
            return null;
        var vertices = document.MutableVertices;
        int v0 = AddFreeVertex(document, vertices[source.Vertex0]);
        int v1 = AddFreeVertex(document, vertices[source.Vertex1]);
        int v2 = AddFreeVertex(document, vertices[source.Vertex2]);
        var copy = new NavmeshTriangleState(v0, v1, v2,
            Flags: source.Flags & ~NavmeshTriangleState.EdgeLinkMask,
            CoverFlags: source.CoverFlags, IsCover: source.IsCover);
        int index = triangles.Count;
        triangles.Add(copy);
        RecomputeEdgeLinks(document);
        RecomputeOverlaps(document);
        return index;
    }

    /// <summary>Extrudes across a boundary edge of a live triangle: creates a new vertex beside
    /// the edge, outward in the triangle's plane by the edge's length, and a new triangle
    /// sharing the edge (opposite winding across the edge, same plane normal) that inherits
    /// the source flags/cover. Returns the new triangle index, or null when the edge is shared
    /// with another live triangle (not a boundary) or invalid.</summary>
    public static int? ExtrudeEdge(NavmeshDocument document, int triangleIndex, int edge)
    {
        var triangles = document.MutableTriangles;
        if (triangleIndex < 0 || triangleIndex >= triangles.Count || edge is < 0 or >= EdgeCount) return null;
        var source = triangles[triangleIndex];
        if (!source.IsLive) return null;
        var (a, b) = EdgeVertices(source, edge);
        var vertices = document.Vertices;
        if (!ValidVertex(a, vertices.Count) || !ValidVertex(b, vertices.Count) || a == b) return null;

        // Only a boundary edge can be extruded.
        for (int i = 0; i < triangles.Count; i++)
        {
            if (i == triangleIndex || !triangles[i].IsLive) continue;
            if (SharesEdge(triangles[i], a, b)) return null;
        }

        int slot = edge;
        int u = source.Vertex(slot);
        int v = source.Vertex((slot + 1) % 3);
        int opposite = source.Vertex(OppositeVertexSlot(slot));
        var pu = vertices[u];
        var pv = vertices[v];
        var po = vertices[opposite];
        var edgeVec = pv - pu;
        float len = edgeVec.Length();
        if (len <= 1e-4f) return null;
        var normal = TriangleNormal(pu, pv, po);
        if (normal.LengthSquared() <= DegenerateEpsilon) return null;
        normal = Vector3.Normalize(normal);
        var mid = (pu + pv) * 0.5f;
        var perp = Vector3.Cross(normal, edgeVec);
        if (perp.LengthSquared() <= 1e-8f) return null;
        perp = Vector3.Normalize(perp);
        if (Vector3.Dot(perp, po - mid) > 0f) perp = -perp;
        var apex = mid + perp * len;
        int newVertex = AddFreeVertex(document, apex);
        var created = new NavmeshTriangleState(v, u, newVertex,
            Flags: source.Flags & ~NavmeshTriangleState.EdgeLinkMask,
            CoverFlags: source.CoverFlags, IsCover: source.IsCover);
        int index = triangles.Count;
        triangles.Add(created);
        RecomputeEdgeLinks(document);
        RecomputeOverlaps(document);
        return index;
    }

    /// <summary>Welds the selected vertices into one at their average position: all triangle
    /// references collapse onto the survivor (lowest selected index), triangles that collapse
    /// to fewer than three distinct vertices are marked Deleted, the welded-away vertices are
    /// removed and every vertex index remapped. Returns false when fewer than two distinct
    /// valid vertices were given.</summary>
    public static bool WeldVertices(NavmeshDocument document, IEnumerable<int> vertexIndices)
    {
        var vertices = document.MutableVertices;
        var selected = vertexIndices.Distinct().Where(i => i >= 0 && i < vertices.Count).OrderBy(i => i).ToList();
        if (selected.Count < 2) return false;
        int survivor = selected[0];
        Vector3 average = Vector3.Zero;
        foreach (int i in selected) average += vertices[i];
        average /= selected.Count;
        var removed = new HashSet<int>(selected.Skip(1));

        var remap = new int[vertices.Count];
        var newVertices = new List<Vector3>(vertices.Count - removed.Count);
        for (int i = 0; i < vertices.Count; i++)
        {
            if (removed.Contains(i))
            {
                remap[i] = remap[survivor];
                continue;
            }
            remap[i] = newVertices.Count;
            newVertices.Add(i == survivor ? average : vertices[i]);
        }

        vertices.Clear();
        vertices.AddRange(newVertices);

        var triangles = document.MutableTriangles;
        for (int i = 0; i < triangles.Count; i++)
        {
            var t = triangles[i];
            int a = remap[Math.Clamp(t.Vertex0, 0, remap.Length - 1)];
            int b = remap[Math.Clamp(t.Vertex1, 0, remap.Length - 1)];
            int c = remap[Math.Clamp(t.Vertex2, 0, remap.Length - 1)];
            bool collapsed = a == b || b == c || a == c;
            var flags = collapsed ? (t.Flags | NavmeshTriangleFlags.Deleted) & ~NavmeshTriangleState.EdgeLinkMask : t.Flags;
            triangles[i] = t.WithVertex(0, a).WithVertex(1, b).WithVertex(2, c) with { Flags = flags };
        }
        RecomputeEdgeLinks(document);
        RecomputeOverlaps(document);
        return true;
    }
}
