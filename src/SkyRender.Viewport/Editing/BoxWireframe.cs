using System.Numerics;

namespace SkyRender.Viewport.Editing;

/// <summary>The line segments of a box drawn as a wireframe handle: the twelve box edges,
/// plus corner brackets — the first stretch of the three edges leaving each corner — which a
/// host draws thicker so the corners read at a glance without filling the box's faces.</summary>
public static class BoxWireframe
{
    /// <summary>The box's eight corners from its local min/max, indexed by bit 0 = max X,
    /// bit 1 = max Y, bit 2 = max Z.</summary>
    public static Vector3[] Corners(Vector3 min, Vector3 max)
    {
        var corners = new Vector3[8];
        for (int i = 0; i < 8; i++)
            corners[i] = new Vector3(
                (i & 1) != 0 ? max.X : min.X,
                (i & 2) != 0 ? max.Y : min.Y,
                (i & 4) != 0 ? max.Z : min.Z);
        return corners;
    }

    /// <summary>The twelve edges as pairs of corner indices (see <see cref="Corners"/>).</summary>
    public static readonly (int A, int B)[] Edges =
    [
        (0, 1), (2, 3), (4, 5), (6, 7),   // X
        (0, 2), (1, 3), (4, 6), (5, 7),   // Y
        (0, 4), (1, 5), (2, 6), (3, 7),   // Z
    ];

    /// <summary>Appends the box's corner brackets: at both ends of every edge, the edge's
    /// first <paramref name="fraction"/> of its length (clamped to (0, 0.5] so a bracket
    /// never reaches past the edge's midpoint, where the neighbour's bracket would start).
    /// Two segments per edge — 24 for the box.</summary>
    public static void CornerBrackets(Vector3[] corners, float fraction, List<(Vector3 A, Vector3 B)> into)
    {
        fraction = Math.Clamp(fraction, 0f, 0.5f);
        foreach (var (a, b) in Edges)
        {
            var pa = corners[a];
            var pb = corners[b];
            into.Add((pa, pa + (pb - pa) * fraction));
            into.Add((pb, pb + (pa - pb) * fraction));
        }
    }
}
