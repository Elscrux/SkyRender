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
/// Phase 2 multi-draw indirect batching, rendered: a scene of pooled meshes must render
/// pixel-identically through the MDI batch path and the per-mesh fallback, and the batches
/// must actually collapse the draws (batches ≪ meshes). Needs a GPU with a GL 4.3+ context
/// (a hidden offscreen framebuffer); gracefully skips where the driver cannot give one, and
/// the release workflow filters the whole class out (<c>Needs!=GL</c>).
/// </summary>
[Trait("Needs", "GL")]
[Collection(GlWindowCollection.Name)]
public class MdiParityTests
{
    private const int Size = 64;
    private readonly ITestOutputHelper _out;

    public MdiParityTests(ITestOutputHelper output) => _out = output;

    /// <summary>A GL 4.6 context (3.3 would leave the MDI variant uncompiled), a renderer on
    /// its own framebuffer and helpers, for one test body. Null when the driver refuses the
    /// context — the tests then skip.</summary>
    private sealed class Rig : IDisposable
    {
        private readonly NativeWindow _window;
        private readonly int _fbo, _color, _depth;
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
            _fbo = GL.GenFramebuffer(); _color = GL.GenRenderbuffer(); _depth = GL.GenRenderbuffer();
            GL.BindRenderbuffer(RenderbufferTarget.Renderbuffer, _color);
            GL.RenderbufferStorage(RenderbufferTarget.Renderbuffer, RenderbufferStorage.Rgba8, Size, Size);
            GL.BindRenderbuffer(RenderbufferTarget.Renderbuffer, _depth);
            GL.RenderbufferStorage(RenderbufferTarget.Renderbuffer, RenderbufferStorage.Depth24Stencil8, Size, Size);
            GL.BindFramebuffer(FramebufferTarget.Framebuffer, _fbo);
            GL.FramebufferRenderbuffer(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0, RenderbufferTarget.Renderbuffer, _color);
            GL.FramebufferRenderbuffer(FramebufferTarget.Framebuffer, FramebufferAttachment.DepthStencilAttachment, RenderbufferTarget.Renderbuffer, _depth);
            Renderer = new GlRenderer();
            Renderer.Initialize(null);
            Renderer.EnableShadows = false;
            Renderer.EnableAmbientOcclusion = false;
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

        /// <summary>A 2x2 quad in the Z=0 plane, double-sided so its facing never matters.
        /// Emissive white so its pixels are bright regardless of the default lights.
        /// CpuPositions feed the bounding sphere the frustum culling uses.</summary>
        public static GlMesh Quad(int diffuse, bool alphaTest = false)
        {
            var mesh = new GlMesh
            {
                DiffuseTexture = diffuse,
                IsDoubleSided = true,
                HasEmissive = true,
                EmissiveColor = System.Numerics.Vector3.One,
                EmissiveMultiple = 1f,
                UseAlphaTest = alphaTest,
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

        public byte[] Frame()
        {
            GL.BindFramebuffer(FramebufferTarget.Framebuffer, _fbo);
            GL.Viewport(0, 0, Size, Size);
            Renderer.Render(Camera, Size, Size);
            GL.BindFramebuffer(FramebufferTarget.ReadFramebuffer, _fbo);
            var buf = new byte[Size * Size * 4];
            GL.ReadPixels(0, 0, Size, Size, PixelFormat.Rgba, PixelType.UnsignedByte, buf);
            return buf;
        }

        public void Dispose()
        {
            Renderer.Dispose();
            foreach (var t in Textures) GL.DeleteTexture(t);
            GL.DeleteFramebuffer(_fbo); GL.DeleteRenderbuffer(_color); GL.DeleteRenderbuffer(_depth);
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
                // The context must be created (and stay current) on this thread.
                using var rig = Rig.TryCreate();
                if (rig is null) return;   // driver refused a 4.6 context: skip
                body(rig);
            }
            catch (Exception e) { failure = e; }
        }) { IsBackground = true, Name = "mdi parity test" };
        thread.Start();
        thread.Join(TimeSpan.FromSeconds(60)).Should().BeTrue();
        if (failure is not null) throw new Exception("The MDI parity test failed on its GL thread.", failure);
    }

    // 18 floats per vertex: pos(3) + normal(3) + uv(2) + color(4) + tangent(3) + bitangent(3).
    private static float[] V(float x, float y) => [x, y, 0, 0, 0, 1, 0, 0, 1, 1, 1, 1, 1, 0, 0, 0, 1, 0];

    private static void UploadQuad(GlMesh mesh)
    {
        mesh.Upload([.. V(-1, -1), .. V(1, -1), .. V(1, 1), .. V(-1, 1)], [0, 1, 2, 0, 2, 3]);
    }

    private static void FramesMatch(byte[] a, byte[] b, string because)
    {
        a.Length.Should().Be(b.Length, because);
        for (int i = 0; i < a.Length; i++)
            a[i].Should().Be(b[i], $"{because} (byte {i})");
    }

    [Fact]
    public void Batched_draws_render_pixel_identically_to_the_per_mesh_path()
    {
        OnGlThread(rig =>
        {
            var r = rig.Renderer;
            r.EnableMultiDrawIndirect.Should().BeTrue("MDI is on by default where the context supports it");
            r.EnableFrustumCulling = false;   // keep every mesh drawing: the test is about batching, not culling

            int white = rig.Texture([255, 255, 255, 255]);
            int red = rig.Texture([255, 0, 0, 255]);

            // Three white quads (one material batch) and two red ones (another), spread so
            // each is visible; plus an alpha-tested quad, which batches in pass 1.
            var meshes = new List<GlMesh>();
            for (int i = 0; i < 3; i++)
            {
                var m = Rig.Quad(white);
                UploadQuad(m);
                Rig.Place(m, new Vector3(-2f + i * 2f, 0f, 0f));
                meshes.Add(m);
            }
            for (int i = 0; i < 2; i++)
            {
                var m = Rig.Quad(red);
                UploadQuad(m);
                Rig.Place(m, new Vector3(-1f + i * 2f, 2.5f, 0f));
                meshes.Add(m);
            }
            var cutout = Rig.Quad(white, alphaTest: true);
            UploadQuad(cutout);
            Rig.Place(cutout, new Vector3(0f, -2.5f, 0f));
            meshes.Add(cutout);
            foreach (var m in meshes) r.AddMesh(m);
            meshes.Should().OnlyContain(m => m.IsPooled, "the renderer adopts plain meshes into the pool");

            var withMdi = rig.Frame();
            int batches = r.MdiBatchesLastFrame;
            int draws = r.DrawCallsMain;

            r.EnableMultiDrawIndirect = false;
            var perMesh = rig.Frame();

            FramesMatch(withMdi, perMesh, "the MDI batch path renders exactly what the per-mesh path renders");
            draws.Should().Be(6, "every visible mesh draws once");
            batches.Should().BeLessThan(draws,
                "meshes sharing material state collapse into shared batches (3 white + 2 red + 1 cutout)");
            batches.Should().Be(3, "one batch per distinct material per pass (white, red, cutout)");
        });
    }

    [Fact]
    public void Disabling_mdi_mid_scene_keeps_the_same_image()
    {
        // The fallback contract hosts rely on: flipping EnableMultiDrawIndirect off must not
        // change what is on screen, per frame, with the scene already loaded.
        OnGlThread(rig =>
        {
            var r = rig.Renderer;
            r.EnableFrustumCulling = false;
            int white = rig.Texture([255, 255, 255, 255]);
            var meshes = new List<GlMesh>();
            for (int i = 0; i < 4; i++)
            {
                var m = Rig.Quad(white);
                UploadQuad(m);
                Rig.Place(m, new Vector3(-3f + i * 2f, (i % 2) * 0.25f, 0f));
                meshes.Add(m);
            }
            foreach (var m in meshes) r.AddMesh(m);

            var first = rig.Frame();
            r.EnableMultiDrawIndirect = false;
            var second = rig.Frame();
            FramesMatch(first, second, "toggling MDI off leaves the image untouched");
        });
    }
}
