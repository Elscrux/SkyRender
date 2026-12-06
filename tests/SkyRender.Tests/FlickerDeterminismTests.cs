using FluentAssertions;
using OpenTK.Graphics.OpenGL4;
using OpenTK.Mathematics;
using OpenTK.Windowing.Common;
using OpenTK.Windowing.Desktop;
using Xunit;
using Xunit.Abstractions;
using Vector2i = OpenTK.Mathematics.Vector2i;

namespace SkyRender.Tests;

/// <summary>
/// Flicker regression tests: a static scene rendered repeatedly must produce the identical image
/// every frame. Two failure shapes are covered:
/// <list type="bullet">
/// <item>Cross-frame races — a host like Avalonia's <c>OpenGlControlBase</c> renders frames back to
/// back with no <c>SwapBuffers</c> sync between them, so frame N+1's buffer uploads can clobber
/// data frame N's draws are still reading (meshes vanish or jump for one frame). The unsynced tests
/// render consecutive frames into alternating framebuffers and only read them back at the end, so
/// corruption baked in mid-flight is still visible.</item>
/// <item>Per-frame state flips — a flag, sort order or signature that alternates between frames
/// changes the image without any input. The stability test renders many frames and requires every
/// one to match, with identical draw counts.</item>
/// </list>
/// The scene mixes the pass kinds flicker reports cluster around: opaque, alpha-tested (leaf/grass
/// cards) and alpha-blended (water) meshes, drawn through the MDI batch path with frustum culling,
/// sun shadows and SSAO on. Needs a GL 4.6 context; skips where the driver refuses one.
/// </summary>
[Trait("Needs", "GL")]
[Collection(GlWindowCollection.Name)]
public class FlickerDeterminismTests
{
    private const int Size = 96;
    private readonly ITestOutputHelper _out;

    public FlickerDeterminismTests(ITestOutputHelper output) => _out = output;

    /// <summary>A GL 4.6 context, a renderer with two private framebuffers (so consecutive frames
    /// can be captured without a readback sync between them) and quad helpers.</summary>
    private sealed class Rig : IDisposable
    {
        private readonly NativeWindow _window;
        private readonly int[] _fbo = new int[2], _color = new int[2], _depth = new int[2];
        public readonly List<int> Textures = new();
        public GlRenderer Renderer { get; }
        public OrbitCamera Camera { get; } = new()
        {
            Target = Vector3.Zero, Azimuth = 0f, Elevation = 0f, Distance = 10f,
            NearPlane = 1f, FarPlane = 1000f,
        };

        public static Rig? TryCreate()
        {
            try { return new Rig(); }
            catch { return null; }
        }

        private Rig()
        {
            GLFWProvider.CheckForMainThread = false;
            _window = new NativeWindow(new NativeWindowSettings
            {
                StartVisible = false, StartFocused = false, APIVersion = new Version(4, 6),
                Profile = ContextProfile.Core, Flags = ContextFlags.Offscreen, WindowBorder = WindowBorder.Hidden,
                ClientSize = new Vector2i(Size, Size),
            });
            _window.MakeCurrent();
            for (int i = 0; i < 2; i++)
            {
                _fbo[i] = GL.GenFramebuffer(); _color[i] = GL.GenRenderbuffer(); _depth[i] = GL.GenRenderbuffer();
                GL.BindRenderbuffer(RenderbufferTarget.Renderbuffer, _color[i]);
                GL.RenderbufferStorage(RenderbufferTarget.Renderbuffer, RenderbufferStorage.Rgba8, Size, Size);
                GL.BindRenderbuffer(RenderbufferTarget.Renderbuffer, _depth[i]);
                GL.RenderbufferStorage(RenderbufferTarget.Renderbuffer, RenderbufferStorage.Depth24Stencil8, Size, Size);
                GL.BindFramebuffer(FramebufferTarget.Framebuffer, _fbo[i]);
                GL.FramebufferRenderbuffer(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0, RenderbufferTarget.Renderbuffer, _color[i]);
                GL.FramebufferRenderbuffer(FramebufferTarget.Framebuffer, FramebufferAttachment.DepthStencilAttachment, RenderbufferTarget.Renderbuffer, _depth[i]);
            }
            Renderer = new GlRenderer();
            Renderer.Initialize(null);
            Renderer.EnableShadows = true;
            Renderer.EnableAmbientOcclusion = true;
            Renderer.EnableBloom = false;
        }

        public int Texture(byte[] rgba)
        {
            int t = GL.GenTexture();
            GL.BindTexture(TextureTarget.Texture2D, t);
            GL.TexImage2D(TextureTarget.Texture2D, 0, PixelInternalFormat.Rgba8, 1, 1, 0, PixelFormat.Rgba, PixelType.UnsignedByte, rgba);
            GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Nearest);
            GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Nearest);
            Textures.Add(t);
            return t;
        }

        /// <summary>A 2x2 quad in the Z=0 plane, double-sided, emissive so its pixels are bright
        /// regardless of the default lights. CpuPositions feed the frustum culling's bounds.</summary>
        public static GlMesh Quad(int diffuse, bool alphaTest = false, bool alphaBlend = false)
        {
            var mesh = new GlMesh
            {
                DiffuseTexture = diffuse,
                IsDoubleSided = true,
                HasEmissive = true,
                EmissiveColor = System.Numerics.Vector3.One,
                EmissiveMultiple = 1f,
                UseAlphaTest = alphaTest,
                HasAlphaBlend = alphaBlend,
                AlphaThreshold = 0.5f,
            };
            mesh.CpuPositions = new System.Numerics.Vector3[]
            {
                new(-1f, -1f, 0f), new(1f, -1f, 0f), new(1f, 1f, 0f), new(-1f, 1f, 0f),
            };
            return mesh;
        }

        public static void Place(GlMesh mesh, Vector3 position) =>
            mesh.ModelTransform = Matrix4.CreateTranslation(position);

        /// <summary>Renders one frame into framebuffer <paramref name="index"/> without reading it
        /// back — the shape of an unsynced host loop (Avalonia renders the next frame while this
        /// one may still be in flight on the GPU).</summary>
        public void RenderInto(int index)
        {
            GL.BindFramebuffer(FramebufferTarget.Framebuffer, _fbo[index]);
            GL.Viewport(0, 0, Size, Size);
            Renderer.Render(Camera, Size, Size);
        }

        public byte[] Read(int index)
        {
            GL.BindFramebuffer(FramebufferTarget.ReadFramebuffer, _fbo[index]);
            var buf = new byte[Size * Size * 4];
            GL.ReadPixels(0, 0, Size, Size, PixelFormat.Rgba, PixelType.UnsignedByte, buf);
            return buf;
        }

        public void Dispose()
        {
            Renderer.Dispose();
            foreach (var t in Textures) GL.DeleteTexture(t);
            for (int i = 0; i < 2; i++)
            {
                GL.DeleteFramebuffer(_fbo[i]); GL.DeleteRenderbuffer(_color[i]); GL.DeleteRenderbuffer(_depth[i]);
            }
            _window.Dispose();
        }
    }

    private static void OnGlThread(Action<Rig> body)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                using var rig = Rig.TryCreate();
                if (rig is null) return;   // driver refused a 4.6 context: skip
                body(rig);
            }
            catch (Exception e) { failure = e; }
        }) { IsBackground = true, Name = "flicker determinism test" };
        thread.Start();
        thread.Join(TimeSpan.FromSeconds(120)).Should().BeTrue();
        if (failure is not null) throw new Exception("The flicker determinism test failed on its GL thread.", failure);
    }

    // 18 floats per vertex: pos(3) + normal(3) + uv(2) + color(4) + tangent(3) + bitangent(3).
    private static float[] V(float x, float y) => [x, y, 0, 0, 0, 1, 0, 0, 1, 1, 1, 1, 1, 0, 0, 0, 1, 0];

    private static void UploadQuad(GlMesh mesh)
    {
        mesh.Upload([.. V(-1, -1), .. V(1, -1), .. V(1, 1), .. V(-1, 1)], [0, 1, 2, 0, 2, 3]);
    }

    /// <summary>The flicker-prone scene: opaque quads in two materials, alpha-tested cards
    /// (leaf/grass stand-ins), alpha-blended cards (water stand-in), spread across the view so
    /// frustum culling keeps them all and MDI batches them per material per pass.</summary>
    private static List<GlMesh> BuildScene(Rig rig, out int draws)
    {
        var r = rig.Renderer;
        r.EnableFrustumCulling = true;
        int white = rig.Texture([255, 255, 255, 255]);
        int red = rig.Texture([255, 0, 0, 255]);

        var meshes = new List<GlMesh>();
        for (int i = 0; i < 4; i++)
        {
            var m = Rig.Quad(white);
            UploadQuad(m);
            Rig.Place(m, new Vector3(-3f + i * 2f, 1.5f, 0f));
            meshes.Add(m);
        }
        for (int i = 0; i < 3; i++)
        {
            var m = Rig.Quad(red);
            UploadQuad(m);
            Rig.Place(m, new Vector3(-2f + i * 2f, 3.5f, 0f));
            meshes.Add(m);
        }
        for (int i = 0; i < 3; i++)   // alpha-tested: the leaf/grass pass
        {
            var m = Rig.Quad(white, alphaTest: true);
            UploadQuad(m);
            Rig.Place(m, new Vector3(-2f + i * 2f, -0.5f, 0f));
            meshes.Add(m);
        }
        for (int i = 0; i < 2; i++)   // alpha-blended: the water pass
        {
            var m = Rig.Quad(red, alphaBlend: true);
            UploadQuad(m);
            Rig.Place(m, new Vector3(-1f + i * 2f, -2.5f, 0f));
            meshes.Add(m);
        }
        foreach (var m in meshes) r.AddMesh(m);
        draws = 4 + 3 + 3 + 2;
        return meshes;
    }

    private static void FramesMatch(byte[] a, byte[] b, string because)
    {
        a.Length.Should().Be(b.Length, because);
        int firstDiff = -1;
        for (int i = 0; i < a.Length; i++)
        {
            if (a[i] == b[i]) continue;
            if (firstDiff < 0) firstDiff = i;
            a[i].Should().Be(b[i], $"{because} (byte {i}, pixel {i / 4})");
        }
        firstDiff.Should().Be(-1, because);
    }

    /// <summary>Consecutive frames with no readback between them — the Avalonia host's shape.
    /// Each pair renders back to back and is only read afterwards, so a cross-frame upload race
    /// that corrupts the first frame mid-flight is still visible in its pixels.</summary>
    [Fact]
    public void Unsynced_consecutive_frames_render_identically()
    {
        OnGlThread(rig =>
        {
            BuildScene(rig, out int draws);
            rig.Renderer.EnableMultiDrawIndirect.Should().BeTrue();

            rig.RenderInto(0);
            rig.RenderInto(1);
            var f0 = rig.Read(0);
            var f1 = rig.Read(1);
            FramesMatch(f0, f1, "frame 2, rendered unsynced right after frame 1, is pixel-identical to it");
            rig.Renderer.DrawCallsMain.Should().Be(draws,
                "every visible mesh draws once per frame through the MDI path");
        });
    }

    /// <summary>Many unsynced pairs: per-frame state flips (a signature that alternates, an
    /// unstable sort, a buffer reused while in flight) show up as some pair differing.</summary>
    [Fact]
    public void Many_unsynced_frames_stay_pixel_identical()
    {
        OnGlThread(rig =>
        {
            BuildScene(rig, out int draws);
            const int pairs = 12;
            for (int p = 0; p < pairs; p++)
            {
                rig.RenderInto(0);
                int draws0 = rig.Renderer.DrawCallsMain;
                rig.RenderInto(1);
                int draws1 = rig.Renderer.DrawCallsMain;
                var f0 = rig.Read(0);
                var f1 = rig.Read(1);
                draws0.Should().Be(draws, $"pair {p}: frame A draws every visible mesh");
                draws1.Should().Be(draws, $"pair {p}: frame B draws every visible mesh");
                FramesMatch(f0, f1, $"pair {p}: the unsynced frame matches its predecessor");
            }
        });
    }

    /// <summary>The same stability contract through the per-mesh fallback path (MDI off), so a
    /// flicker fix cannot simply trade the batch path's race for a fallback one.</summary>
    [Fact]
    public void Many_unsynced_frames_stay_identical_with_mdi_off()
    {
        OnGlThread(rig =>
        {
            BuildScene(rig, out int draws);
            rig.Renderer.EnableMultiDrawIndirect = false;
            const int pairs = 6;
            for (int p = 0; p < pairs; p++)
            {
                rig.RenderInto(0);
                rig.RenderInto(1);
                var f0 = rig.Read(0);
                var f1 = rig.Read(1);
                FramesMatch(f0, f1, $"pair {p}: the unsynced frame matches its predecessor (per-mesh path)");
            }
            rig.Renderer.DrawCallsMain.Should().Be(draws);
        });
    }
}
