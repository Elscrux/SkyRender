namespace SkyRender.Viewport.Navmesh;

/// <summary>How the navmesh overlay is composited against the scene.</summary>
public enum NavmeshDrawMode
{
    /// <summary>Respect scene depth so occluded navmesh geometry is hidden (the normal
    /// editor view).</summary>
    DepthTested,

    /// <summary>Draw the overlay over everything, ignoring scene depth.</summary>
    AlwaysOnTop,
}
