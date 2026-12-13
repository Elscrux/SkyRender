using FluentAssertions;
using OpenTK.Graphics.OpenGL;
using OpenTK.Mathematics;
using OpenTK.Windowing.Common;
using OpenTK.Windowing.Desktop;
using SkyRender;
using SkyRender.Viewport.Debug;
using Xunit;

namespace SkyRender.Tests;

/// <summary>The overlay surface pass's depth contracts, rendered offscreen: solids in one
/// pass occlude each other by depth (not draw order), translucent fills hide behind them,
/// and everything still draws over the scene (the pass clears the depth buffer first).</summary>
public class DebugDrawDepthTests
{
    private const int Size = 128;

    [Fact]
    public void A_nearer_tube_occludes_a_tube_behind_it_regardless_of_draw_order()
    {
        var (_, drawn) = Render(debug =>
        {
            // Green (far, z=0) first, red (near, z=2) second. DebugDraw draws in reverse
            // add order, so without a depth test the far green tube would paint over the
            // near red one at the crossing; with the depth test the red tube wins.
            debug.Tube(new Vector3(0f, -40f, 0f), new Vector3(0f, 40f, 0f), new Vector3(0.1f, 0.9f, 0.2f), widthPx: 10f);
            debug.Tube(new Vector3(-40f, 0f, 2f), new Vector3(40f, 0f, 2f), new Vector3(0.9f, 0.15f, 0.15f), widthPx: 10f);
        });
        var crossing = Px(drawn, Size / 2, Size / 2);
        ((int)crossing[0]).Should().BeGreaterThan(crossing[1] + 50,
            "the nearer red tube occludes the green tube behind it, whatever the draw order");
        // The green tube is visible away from the crossing (below the red line).
        var greenOnly = Px(drawn, Size / 2, Size / 8);
        ((int)greenOnly[1]).Should().BeGreaterThan(greenOnly[0] + 50,
            "the green tube draws where nothing occludes it");
    }

    [Fact]
    public void A_translucent_fill_hides_behind_an_opaque_tube_in_front_of_it()
    {
        var (plain, drawn) = Render(debug =>
        {
            // The red tube crosses the view centre; the translucent blue quad sits behind
            // it there (z=0 vs the tube's z=2).
            debug.Tube(new Vector3(0f, -40f, 2f), new Vector3(0f, 40f, 2f), new Vector3(0.9f, 0.15f, 0.15f), widthPx: 12f);
            debug.Quad(new Vector3(-40f, -40f, 0f), new Vector3(40f, -40f, 0f),
                new Vector3(40f, 40f, 0f), new Vector3(-40f, 40f, 0f),
                new Vector3(0.1f, 0.3f, 0.9f), alpha: 0.5f);
        });
        // On the tube: red-dominant — the fill behind it did not blend its blue over it.
        var onTube = Px(drawn, Size / 2, Size / 2);
        ((int)onTube[2]).Should().BeLessThan(onTube[0],
            "the translucent fill behind the tube must not paint over it");
        // Off the tube (left of its line): the fill shows — translucent over the sky, so
        // the sky's red drops by about half the fill's complement.
        var offTube = Px(drawn, Size / 4, Size / 2);
        (Px(plain, Size / 4, Size / 2)[0] - offTube[0]).Should().BeGreaterThan(30,
            "the fill is visible where the tube does not cover it");
    }

    [Fact]
    public void Solids_still_draw_over_the_scene()
    {
        // The scene card sits at z=0 facing the camera; the tube is behind it at z=-2. The
        // pass clears the depth buffer, so the tube draws over the card (gizmos stay
        // visible through geometry) instead of being hidden by the scene's depth.
        var (_, drawn) = Render(debug =>
            debug.Tube(new Vector3(-40f, 0f, -2f), new Vector3(40f, 0f, -2f), new Vector3(0.1f, 0.9f, 0.2f), widthPx: 10f),
            sceneCard: true);
        var over = Px(drawn, Size / 2, Size / 2);
        ((int)over[1]).Should().BeGreaterThan(over[0] + 50,
            "the tube behind the scene card still draws over it — the pass cleared the depth");
    }

    [Fact]
    public void A_tube_is_solid_looking_down_its_start_end()
    {
        // The tube runs along the view axis with its a end toward the camera: the a end
        // cap faces the viewer. With the cap wound the wrong way, back-face culling
        // deleted it and the tube's centre showed the sky through it.
        var (_, drawn) = Render(debug =>
            debug.Tube(new Vector3(0f, 0f, 5f), new Vector3(0f, 0f, -10f), new Vector3(0.9f, 0.15f, 0.15f), widthPx: 10f));
        var centre = Px(drawn, Size / 2, Size / 2);
        ((int)centre[0]).Should().BeGreaterThan(centre[2],
            "the a end cap faces the camera and draws — the tube's centre is not a hole");
    }

    [Fact]
    public void A_tube_keeps_its_width_at_an_off_axis_azimuth()
    {
        // Regression: the tube radius came from a depth read off View.Row2, which is the
        // camera's backward axis only when the camera looks straight down -Z. At azimuth
        // 45 Row2's X component is negated, every depth on this tube read as <= 0, the
        // radius clamped to ~0 and the tube vanished — the gizmos were invisible from
        // most sides. The backward axis lives in the view matrix's third column.
        var (_, drawn) = Render(debug =>
            debug.Tube(new Vector3(0f, -40f, 0f), new Vector3(0f, 40f, 0f), new Vector3(0.9f, 0.15f, 0.15f), widthPx: 10f),
            azimuthDegrees: 45f);
        int red = 0;
        for (int i = 0; i < drawn.Length; i += 4)
            if (drawn[i] > drawn[i + 1] + 50 && drawn[i] > drawn[i + 2] + 50) red++;
        red.Should().BeGreaterThan(300,
            "the tube draws at its full 10 px width from an off-axis camera, not collapsed to nothing");
    }

    private static byte[] Px(byte[] rgba, int x, int y) => rgba[((y * Size + x) * 4)..((y * Size + x) * 4 + 3)];

    /// <summary>Renders one plain frame, then one with a DebugDraw overlay drawing the given
    /// shapes, offscreen, and returns both frames' RGB. With <paramref name="sceneCard"/> an
    /// opaque red card sits at z=0 facing the camera, so an overlay behind it tests the
    /// pass's cleared depth. <paramref name="azimuthDegrees"/> orbits the camera so the
    /// view matrix's rows stop coinciding with the camera axes.</summary>
    private static (byte[] plain, byte[] drawn) Render(Action<DebugDraw> shapes, bool sceneCard = false, float azimuthDegrees = 0f)
    {
        GLFWProvider.CheckForMainThread = false;
        byte[] plain = [], drawn = [];
        var thread = new Thread(() =>
        {
            using var window = new NativeWindow(new NativeWindowSettings
            {
                StartVisible = false, StartFocused = false, APIVersion = new Version(3, 3),
                Profile = ContextProfile.Core, Flags = ContextFlags.Offscreen, WindowBorder = WindowBorder.Hidden,
                ClientSize = new Vector2i(Size, Size),
            });
            window.MakeCurrent();

            int fbo = GL.GenFramebuffer(), color = GL.GenRenderbuffer(), depth = GL.GenRenderbuffer();
            GL.BindRenderbuffer(RenderbufferTarget.Renderbuffer, color);
            GL.RenderbufferStorage(RenderbufferTarget.Renderbuffer, RenderbufferStorage.Rgba8, Size, Size);
            GL.BindRenderbuffer(RenderbufferTarget.Renderbuffer, depth);
            GL.RenderbufferStorage(RenderbufferTarget.Renderbuffer, RenderbufferStorage.Depth24Stencil8, Size, Size);
            GL.BindFramebuffer(FramebufferTarget.Framebuffer, fbo);
            GL.FramebufferRenderbuffer(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0, RenderbufferTarget.Renderbuffer, color);
            GL.FramebufferRenderbuffer(FramebufferTarget.Framebuffer, FramebufferAttachment.DepthStencilAttachment, RenderbufferTarget.Renderbuffer, depth);
            GL.CheckFramebufferStatus(FramebufferTarget.Framebuffer).Should().Be(FramebufferErrorCode.FramebufferComplete);

            var renderer = new GlRenderer();
            renderer.Initialize(null);
            renderer.EnableShadows = false;
            renderer.EnableAmbientOcclusion = false;

            if (sceneCard)
            {
                // An opaque red quad at z=0 facing +Z (toward the camera at z=+10). Layout:
                // pos3 normal3 uv2 color4 tangent3 bitangent3.
                static float[] V(float x, float y) => [x, y, 0, 0, 0, 1, 0, 0, 1, 0.2f, 0.2f, 1, 1, 0, 0, 0, 1, 0];
                var card = new GlMesh();
                card.Upload([.. V(-40, -40), .. V(40, -40), .. V(40, 40), .. V(-40, 40)], [0, 1, 2, 0, 2, 3]);
                renderer.AddMesh(card);
            }

            var camera = new OrbitCamera { Target = Vector3.Zero, Azimuth = azimuthDegrees, Elevation = 0f, Distance = 10f };

            byte[] Frame()
            {
                GL.BindFramebuffer(FramebufferTarget.Framebuffer, fbo);
                GL.Viewport(0, 0, Size, Size);
                renderer.Render(camera, Size, Size);
                GL.BindFramebuffer(FramebufferTarget.ReadFramebuffer, fbo);
                var buf = new byte[Size * Size * 4];
                GL.ReadPixels(0, 0, Size, Size, PixelFormat.Rgba, PixelType.UnsignedByte, buf);
                return buf;
            }

            plain = Frame();
            var debug = new DebugDraw();
            shapes(debug);
            renderer.Overlays.Add(debug);
            drawn = Frame();

            renderer.Dispose();
            GL.DeleteFramebuffer(fbo);
            GL.DeleteRenderbuffer(color);
            GL.DeleteRenderbuffer(depth);
        }) { IsBackground = true, Name = "debug draw depth test" };
        thread.Start();
        thread.Join(TimeSpan.FromSeconds(30)).Should().BeTrue("the render should finish within 30 s");
        return (plain, drawn);
    }
}
