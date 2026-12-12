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
/// Phase 1 culling and shadow dirty-flagging, rendered: a scene whose off-screen meshes are
/// frustum-culled must be pixel-identical to the same scene without them, the shadow depth
/// maps must skip re-rendering when nothing that feeds them changed, and point-light shadow
/// casters must be scoped to the light's radius. Needs a GPU (a hidden GL 3.3 context, its
/// own framebuffer); the release workflow filters it out (<c>Needs!=GL</c>).
/// </summary>
[Trait("Needs", "GL")]
[Collection(GlWindowCollection.Name)]
public class CullingParityTests
{
    private const int Size = 64;
    private readonly ITestOutputHelper _out;

    public CullingParityTests(ITestOutputHelper output) => _out = output;

    /// <summary>A GL context, a renderer on its own framebuffer and helpers, for one test body.</summary>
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

        public Rig()
        {
            GLFWProvider.CheckForMainThread = false;
            _window = new NativeWindow(new NativeWindowSettings
            {
                StartVisible = false, StartFocused = false, APIVersion = new Version(3, 3),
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
        /// CpuPositions feed the bounding sphere the culling tests use.</summary>
        public static GlMesh Quad(int diffuse)
        {
            var mesh = new GlMesh
            {
                DiffuseTexture = diffuse,
                IsDoubleSided = true,
                HasEmissive = true,
                EmissiveColor = System.Numerics.Vector3.One,
                EmissiveMultiple = 1f,
            };
            // CpuPositions feed the bounding sphere the frustum culling tests.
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
            try { using var rig = new Rig(); body(rig); }
            catch (Exception e) { failure = e; }
        }) { IsBackground = true, Name = "culling parity test" };
        thread.Start();
        thread.Join(TimeSpan.FromSeconds(60)).Should().BeTrue();
        if (failure is not null) throw new Exception("The culling parity test failed on its GL thread.", failure);
    }

    // 18 floats per vertex: pos(3) + normal(3) + uv(2) + color(4) + tangent(3) + bitangent(3).
    private static float[] V(float x, float y) => [x, y, 0, 0, 0, 1, 0, 0, 1, 1, 1, 1, 1, 0, 0, 0, 1, 0];

    private static byte[] Px(byte[] img, int x, int y) => img[((y * Size + x) * 4)..((y * Size + x) * 4 + 3)];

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
    public void Off_screen_meshes_are_culled_without_changing_the_image()
    {
        OnGlThread(rig =>
        {
            int white = rig.Texture([255, 255, 255, 255]);
            int red = rig.Texture([255, 0, 0, 255]);

            // The visible quad faces the camera (which sits at (0, 0, 10) looking down -Z).
            var visible = Rig.Quad(white);
            UploadQuad(visible);
            // Two quads the frustum must reject: one far off to the side, one behind the camera.
            var offSide = Rig.Quad(red);
            UploadQuad(offSide);
            Rig.Place(offSide, new Vector3(500f, 0f, 0f));
            var behind = Rig.Quad(red);
            UploadQuad(behind);
            Rig.Place(behind, new Vector3(0f, 0f, 25f));

            rig.Renderer.AddMesh(visible);
            var alone = rig.Frame();
            rig.Renderer.AddMesh(offSide);
            rig.Renderer.AddMesh(behind);
            var withHidden = rig.Frame();

            rig.Renderer.CulledMain.Should().Be(2, "both off-screen meshes are frustum-culled");
            rig.Renderer.DrawCallsMain.Should().Be(1, "only the visible quad draws");
            FramesMatch(withHidden, alone, "culling the off-screen meshes leaves the image untouched");

            // And the visible quad really is what drew: removing it empties the frame's draws.
            rig.Renderer.RemoveMesh(visible);
            visible.Dispose();
            var empty = rig.Frame();
            rig.Renderer.DrawCallsMain.Should().Be(0, "nothing visible remains");
            int centre = ((Size / 2) * Size + Size / 2) * 4;
            empty[centre].Should().NotBe(withHidden[centre], "the centre pixel changes once the quad is gone");
        });
    }

    [Fact]
    public void Vertex_colored_alpha_blended_mesh_renders_its_vertex_color()
    {
        // The trigger-box visual: a vertex-colored, alpha-blended, emissive mesh with no
        // diffuse texture. Its vertex color (and the emissive term over it) must reach the
        // fragment shader — a black output means the color attribute never arrived.
        OnGlThread(rig =>
        {
            int white = rig.Texture([255, 255, 255, 255]);
            var background = rig.Frame();
            var box = Rig.Quad(white);
            box.HasVertexColors = true;
            box.HasAlphaBlend = true;
            box.MaterialAlpha = 0.6f;
            box.HasEmissive = true;
            box.EmissiveColor = new System.Numerics.Vector3(0.8f, 0.3f, 0.2f);
            box.EmissiveMultiple = 3f;
            // Red vertex color at floats 8-11 (the rig's V() writes white there).
            box.Upload([.. Vc(-1, -1), .. Vc(1, -1), .. Vc(1, 1), .. Vc(-1, 1)], [0, 1, 2, 0, 2, 3]);
            rig.Renderer.AddMesh(box);

            var img = rig.Frame();
            var p = Px(img, Size / 2, Size / 2);
            var b = Px(background, Size / 2, Size / 2);
            // Red-dominant: the vertex color's red channel must survive; a black or gray
            // pixel means the color attribute read (0,0,0) in the shader.
            p[0].Should().BeGreaterThan((byte)(b[0] + 40), "the red vertex color brightens the quad");
            p[0].Should().BeGreaterThan((byte)(p[1] + 40), "green must not crush the red vertex color");
            p[0].Should().BeGreaterThan((byte)(p[2] + 40), "blue must not crush the red vertex color");
        });
    }

    // Same layout as V(), but with a red vertex color at floats 8-11.
    private static float[] Vc(float x, float y) => [x, y, 0, 0, 0, 1, 0, 0, 1, 0, 0, 1, 1, 0, 0, 0, 1, 0];

    [Fact]
    public void Initially_disabled_refs_draw_only_while_the_toggle_is_on()
    {
        OnGlThread(rig =>
        {
            int white = rig.Texture([255, 255, 255, 255]);
            var disabled = Rig.Quad(white);
            UploadQuad(disabled);
            disabled.IsInitiallyDisabled = true;
            rig.Renderer.AddMesh(disabled);

            // Default (toggle off): the game-accurate view — the disabled reference draws nothing.
            rig.Frame();
            rig.Renderer.DrawCallsMain.Should().Be(0, "initially disabled refs stay hidden while the toggle is off");

            // Toggle on: the disabled reference draws like any mesh.
            rig.Renderer.ShowDisabledRefs = true;
            rig.Frame();
            rig.Renderer.DrawCallsMain.Should().Be(1, "the disabled reference draws while the toggle is on");

            // And back off.
            rig.Renderer.ShowDisabledRefs = false;
            rig.Frame();
            rig.Renderer.DrawCallsMain.Should().Be(0, "the disabled reference hides again");
        });
    }

    [Fact]
    public void Editor_markers_draw_only_while_the_toggle_is_on()
    {
        OnGlThread(rig =>
        {
            int white = rig.Texture([255, 255, 255, 255]);
            var marker = Rig.Quad(white);
            UploadQuad(marker);
            marker.IsEditorMarker = true;
            rig.Renderer.AddMesh(marker);

            // Default (toggle off): the game-accurate view — the marker draws nothing.
            rig.Frame();
            rig.Renderer.DrawCallsMain.Should().Be(0, "editor markers stay hidden while the toggle is off");

            // Toggle on: the marker draws like any mesh.
            rig.Renderer.ShowEditorMarkers = true;
            rig.Frame();
            rig.Renderer.DrawCallsMain.Should().Be(1, "the marker draws while the toggle is on");

            // And back off.
            rig.Renderer.ShowEditorMarkers = false;
            rig.Frame();
            rig.Renderer.DrawCallsMain.Should().Be(0, "the marker hides again");
        });
    }

    [Fact]
    public void Two_pooled_meshes_draw_with_rebased_indices()
    {
        // Regression: the pool originally rebased a mesh's indices by its FLOAT
        // offset (18x the vertex index), which rendered every pooled mesh after the
        // first as garbage — invisible in the single-mesh offscreen tests, obvious
        // in a real cell. Two visible quads side by side: the second one's pixels
        // only land if its rebased indices reach its own vertices.
        OnGlThread(rig =>
        {
            int white = rig.Texture([255, 255, 255, 255]);
            var background = rig.Frame();

            var left = Rig.Quad(white);
            UploadQuad(left);
            Rig.Place(left, new Vector3(-1.2f, 0f, 0f));
            var right = Rig.Quad(white);
            UploadQuad(right);
            Rig.Place(right, new Vector3(1.2f, 0f, 0f));
            rig.Renderer.AddMesh(left);
            rig.Renderer.AddMesh(right);

            left.IsPooled.Should().BeTrue("the renderer adopts plain meshes into the pool");
            right.IsPooled.Should().BeTrue();
            right.VertexOffset.Should().BeGreaterThan(0, "the second mesh sits past the first in the pool");

            var img = rig.Frame();
            // At the default 25-degree FOV and distance 10 the frustum is ~2.2 units
            // half-width at the quads' plane: quads centred at x = +/-1.2 span
            // [-2.2, -0.2] and [0.2, 2.2], leaving a background gap around the centre.
            foreach (var (x, because) in new[] { (Size / 4, "the left quad"), (3 * Size / 4, "the right quad") })
            {
                var p = Px(img, x, Size / 2);
                var b = Px(background, x, Size / 2);
                ((int)p[0]).Should().BeGreaterThan((int)b[0] + 60, $"{because} draws over the background (pooled, rebased indices)");
            }
            var centre = Px(img, Size / 2, Size / 2);
            var centreBg = Px(background, Size / 2, Size / 2);
            ((int)centre[0]).Should().BeInRange(centreBg[0] - 2, centreBg[0] + 2, "the gap between the quads stays background");
        });
    }

    [Fact]
    public void Shadow_maps_skip_rerendering_while_the_scene_is_unchanged()
    {
        OnGlThread(rig =>
        {
            var r = rig.Renderer;
            r.EnableShadows = true;
            int white = rig.Texture([255, 255, 255, 255]);
            var quad = Rig.Quad(white);
            UploadQuad(quad);
            rig.Renderer.AddMesh(quad);
            // A second caster that stays visible, so hiding the first still leaves
            // the shadow pass something to draw.
            var quad2 = Rig.Quad(white);
            UploadQuad(quad2);
            Rig.Place(quad2, new Vector3(0f, 0f, -4f));
            rig.Renderer.AddMesh(quad2);

            r.Render(rig.Camera, Size, Size);
            r.DrawCallsShadowSun.Should().BeGreaterThan(0, "the first frame renders the sun's shadow map");
            int first = r.DrawCallsShadowSun;

            r.Render(rig.Camera, Size, Size);
            r.DrawCallsShadowSun.Should().Be(0, "an unchanged scene reuses the shadow map");
            r.Render(rig.Camera, Size, Size);
            r.DrawCallsShadowSun.Should().Be(0, "and again");

            // Moving the key light invalidates the map.
            r.SetKeyLightIntensity(r.Lights[1].Intensity + 0.1f);
            r.Render(rig.Camera, Size, Size);
            r.DrawCallsShadowSun.Should().BeGreaterThan(0, "a moved key light re-renders the shadow map");

            // The escape hatch re-renders every frame.
            r.AlwaysRenderShadows = true;
            r.Render(rig.Camera, Size, Size);
            r.DrawCallsShadowSun.Should().BeGreaterThan(0, "AlwaysRenderShadows bypasses the dirty flag");
            r.AlwaysRenderShadows = false;

            // Hiding the mesh invalidates the map too (its shadow must disappear).
            quad.IsHiddenByHost = true;
            r.Render(rig.Camera, Size, Size);
            r.DrawCallsShadowSun.Should().BeGreaterThan(0, "a hidden caster re-renders the shadow map");
            _out.WriteLine($"first-frame sun shadow draws: {first}");
        });
    }

    [Fact]
    public void Point_shadow_casters_are_scoped_to_the_light_radius()
    {
        OnGlThread(rig =>
        {
            var r = rig.Renderer;
            int white = rig.Texture([255, 255, 255, 255]);
            var quad = Rig.Quad(white);
            UploadQuad(quad);
            rig.Renderer.AddMesh(quad);

            // A shadowed point light far from the mesh scopes it out of every cube face.
            r.PointLights.Add(new PointLight(new Vector3(1000f, 0f, 0f), Vector3.One, 50f) { CastsShadow = true });
            r.Render(rig.Camera, Size, Size);
            r.DrawCallsShadowPoint.Should().Be(0, "the mesh is far outside the light's radius");

            // Bringing the light next to the mesh puts it in every face's frustum.
            r.PointLights[0] = r.PointLights[0] with { Position = new Vector3(3f, 0f, 0f) };
            r.Render(rig.Camera, Size, Size);
            r.DrawCallsShadowPoint.Should().BeGreaterThan(0, "the mesh beside the light casts on its cube faces");
            int near = r.DrawCallsShadowPoint;

            // And an unchanged light keeps the cube maps from the previous frame.
            r.Render(rig.Camera, Size, Size);
            r.DrawCallsShadowPoint.Should().Be(0, "an unchanged light reuses its shadow cube maps");
            _out.WriteLine($"near-light point shadow draws: {near}");
        });
    }
}
