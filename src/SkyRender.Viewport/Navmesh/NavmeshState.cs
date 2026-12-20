using System.Numerics;
using SkyRender.Viewport.Host;

namespace SkyRender.Viewport.Navmesh;

/// <summary>The Skyrim NVNM triangle flags. <see cref="Preferred"/> and <see cref="Water"/>
/// are the user-editable flags; the edge-link bits, <see cref="Deleted"/> and
/// <see cref="Overlapping"/> are maintained automatically by the navmesh editor; the rest
/// are preserved/inherited. The bit values are this library's own (the host maps them to
/// Mutagen's enum by name).</summary>
[Flags]
public enum NavmeshTriangleFlags : ushort
{
    None = 0,
    EdgeLink_0_1 = 1 << 0,
    EdgeLink_1_2 = 1 << 1,
    EdgeLink_2_0 = 1 << 2,
    Deleted = 1 << 3,
    NoLargeCreatures = 1 << 4,
    Overlapping = 1 << 5,
    Preferred = 1 << 6,
    Water = 1 << 7,
    Door = 1 << 8,
    Found = 1 << 9,
}

/// <summary>One navmesh triangle in a <see cref="NavmeshState"/>: three vertex indices, the
/// three neighbour triangle indices (-1 = no link) with their edge-link flag bits kept in
/// sync, the flags and the cover fields. Immutable values — edits replace the triangle.</summary>
public sealed record NavmeshTriangleState(
    int Vertex0, int Vertex1, int Vertex2,
    int EdgeLink0 = -1, int EdgeLink1 = -1, int EdgeLink2 = -1,
    NavmeshTriangleFlags Flags = NavmeshTriangleFlags.None,
    ushort CoverFlags = 0,
    bool IsCover = false)
{
    public const NavmeshTriangleFlags EdgeLinkMask =
        NavmeshTriangleFlags.EdgeLink_0_1 | NavmeshTriangleFlags.EdgeLink_1_2 | NavmeshTriangleFlags.EdgeLink_2_0;

    public bool IsLive => (Flags & NavmeshTriangleFlags.Deleted) == 0;

    public int Vertex(int slot) => slot switch
    {
        0 => Vertex0,
        1 => Vertex1,
        _ => Vertex2,
    };

    public int EdgeLink(int edge) => edge switch
    {
        0 => EdgeLink0,
        1 => EdgeLink1,
        _ => EdgeLink2,
    };

    public NavmeshTriangleState WithVertex(int slot, int value) => slot switch
    {
        0 => this with { Vertex0 = value },
        1 => this with { Vertex1 = value },
        _ => this with { Vertex2 = value },
    };

    public NavmeshTriangleState WithEdgeLink(int edge, int link)
    {
        var flags = Flags;
        bool linked = link >= 0;
        flags = edge switch
        {
            0 => linked ? flags | NavmeshTriangleFlags.EdgeLink_0_1 : flags & ~NavmeshTriangleFlags.EdgeLink_0_1,
            1 => linked ? flags | NavmeshTriangleFlags.EdgeLink_1_2 : flags & ~NavmeshTriangleFlags.EdgeLink_1_2,
            _ => linked ? flags | NavmeshTriangleFlags.EdgeLink_2_0 : flags & ~NavmeshTriangleFlags.EdgeLink_2_0,
        };
        return edge switch
        {
            0 => this with { EdgeLink0 = link, Flags = flags },
            1 => this with { EdgeLink1 = link, Flags = flags },
            _ => this with { EdgeLink2 = link, Flags = flags },
        };
    }

    public NavmeshTriangleState WithoutEdgeLinks() => this
        .WithEdgeLink(0, -1)
        .WithEdgeLink(1, -1)
        .WithEdgeLink(2, -1);
}

/// <summary>An immutable snapshot of one NAVM record's editable geometry: vertices in Skyrim
/// world units (Z-up) and triangles referencing them by index. What the viewport edits and
/// what the host API exchanges; the host keeps the record's other NVNM/record fields.</summary>
public sealed record NavmeshState(
    RecordKey Key,
    RecordKey? Cell,
    IReadOnlyList<Vector3> Vertices,
    IReadOnlyList<NavmeshTriangleState> Triangles)
{
    public static NavmeshState Empty(RecordKey key, RecordKey? cell = null) =>
        new(key, cell, [], []);

    public NavmeshDocument ToDocument() => NavmeshDocument.FromState(this);

    /// <summary>Content equality of the editable geometry (positions, topology, links and
    /// flags) — used to filter no-op edits.</summary>
    public bool GeometryEquals(NavmeshState? other)
    {
        if (other is null || Key != other.Key || Cell != other.Cell) return false;
        if (Vertices.Count != other.Vertices.Count || Triangles.Count != other.Triangles.Count) return false;
        for (int i = 0; i < Vertices.Count; i++)
            if (Vertices[i] != other.Vertices[i]) return false;
        for (int i = 0; i < Triangles.Count; i++)
            if (Triangles[i] != other.Triangles[i]) return false;
        return true;
    }
}

/// <summary>The live editable form of one navmesh: mutable vertex and triangle lists (edited
/// in place by <see cref="NavmeshTopology"/> and drags) with snapshot capture for undo and
/// host events. Owned by the session's <see cref="NavmeshRegistry"/>.</summary>
public sealed class NavmeshDocument
{
    private readonly List<Vector3> _vertices;
    private readonly List<NavmeshTriangleState> _triangles;

    private NavmeshDocument(NavmeshState state)
    {
        Key = state.Key;
        Cell = state.Cell;
        _vertices = state.Vertices.ToList();
        _triangles = state.Triangles.ToList();
    }

    public static NavmeshDocument FromState(NavmeshState state) => new(state);

    public RecordKey Key { get; }
    public RecordKey? Cell { get; set; }
    public IReadOnlyList<Vector3> Vertices => _vertices;
    public IReadOnlyList<NavmeshTriangleState> Triangles => _triangles;

    internal List<Vector3> MutableVertices => _vertices;
    internal List<NavmeshTriangleState> MutableTriangles => _triangles;

    public bool IsLive(int triangleIndex) =>
        triangleIndex >= 0 && triangleIndex < _triangles.Count && _triangles[triangleIndex].IsLive;

    public NavmeshState Snapshot() =>
        new(Key, Cell, _vertices.ToArray(), _triangles.ToArray());

    internal void Replace(NavmeshState state)
    {
        Cell = state.Cell;
        _vertices.Clear();
        _vertices.AddRange(state.Vertices);
        _triangles.Clear();
        _triangles.AddRange(state.Triangles);
    }
}
