using OpenTK.Mathematics;

namespace SkyRender.Viewport.Navmesh;

/// <summary>Creation Kit-style navmesh overlay colours: translucent red default/normal
/// triangles, yellow Preferred, blue Water, red Overlapping, and a selected triangle blended
/// halfway with orange rather than replacing its state colour.</summary>
public static class NavmeshVisuals
{
    public static readonly Vector3 NormalColor = new(0.86f, 0.20f, 0.18f);
    public static readonly Vector3 PreferredColor = new(0.95f, 0.82f, 0.22f);
    public static readonly Vector3 WaterColor = new(0.16f, 0.48f, 0.95f);
    public static readonly Vector3 OverlappingColor = new(1.00f, 0.12f, 0.12f);
    public static readonly Vector3 SelectionColor = new(1.00f, 0.55f, 0.10f);
    public static readonly Vector3 HoverColor = new(1.00f, 0.90f, 0.35f);

    /// <summary>The state colour of a live triangle, independent of selection/hover.</summary>
    public static Vector3 BaseTriangleColor(NavmeshTriangleFlags flags)
    {
        if ((flags & NavmeshTriangleFlags.Overlapping) != 0) return OverlappingColor;
        if ((flags & NavmeshTriangleFlags.Water) != 0) return WaterColor;
        if ((flags & NavmeshTriangleFlags.Preferred) != 0) return PreferredColor;
        return NormalColor;
    }

    /// <summary>The drawn triangle colour: selected blends 50/50 with the orange selection
    /// highlight; otherwise the triangle's state colour.</summary>
    public static Vector3 TriangleColor(NavmeshTriangleFlags flags, bool selected)
    {
        var baseColor = BaseTriangleColor(flags);
        return selected ? baseColor + (SelectionColor - baseColor) * 0.5f : baseColor;
    }

    /// <summary>Whether a draw mode respects the scene depth buffer.</summary>
    public static bool UsesDepthTest(NavmeshDrawMode mode) => mode == NavmeshDrawMode.DepthTested;
}
