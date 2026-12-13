namespace SkyRender.Viewport.Session;

/// <summary>The scene graph's configuration (which node kinds the scene installer should
/// auto-track, once registration lands). Passed to the builder's <c>WithSceneGraph</c>
/// (configure with a <c>with</c> expression).</summary>
public sealed record SceneGraphOptions
{
    // Auto-tracking by kind arrives with the scene installer registration; for now the host
    // adds every node itself.
}

/// <summary>The debug draw's configuration. Passed to the builder's <c>WithDebugDraw</c>
/// (configure with a <c>with</c> expression).</summary>
public sealed record DebugDrawOptions
{
    /// <summary>Maximum shapes kept at once; further adds are dropped.</summary>
    public int MaxShapes { get; init; } = 4096;
    public float LineWidth { get; init; } = 1f;
}
