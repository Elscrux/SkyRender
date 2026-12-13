using SkyRender.Viewport.Debug;
using SkyRender.Viewport.Scene;
namespace SkyRender.Viewport.Session;

/// <summary>What a posted command may touch on the GL thread. Commands run at the start of the
/// next frame (<see cref="ViewportSession.Update"/>), never concurrently with the render.</summary>
public sealed class ViewportFrame
{
    internal ViewportFrame(GlRenderer renderer, SceneGraph? scene, OrbitCamera camera, DebugDraw? debug)
    {
        Renderer = renderer;
        Scene = scene;
        Camera = camera;
        Debug = debug;
    }

    public GlRenderer Renderer { get; }
    public SceneGraph? Scene { get; }
    public OrbitCamera Camera { get; }
    public DebugDraw? Debug { get; }
}
