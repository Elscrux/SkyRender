using FluentAssertions;
using OpenTK.Graphics.OpenGL4;
using OpenTK.Windowing.Common;
using OpenTK.Windowing.Desktop;
using Xunit;
using Xunit.Abstractions;
using Vector2i = OpenTK.Mathematics.Vector2i;

namespace SkyRender.Tests;

/// <summary>
/// The shared geometry pool (GlGeometryPool) and the capability probe (GlCapabilities),
/// on a hidden GL 3.3 context — the pool is the GL 3.3-compatible foundation the MDI path
/// builds on, so it must work without 4.x. The release workflow filters these out
/// (<c>Needs!=GL</c>).
/// </summary>
[Trait("Needs", "GL")]
[Collection(GlWindowCollection.Name)]
public class GlGeometryPoolTests
{
    private const int Size = 32;
    private readonly ITestOutputHelper _out;

    public GlGeometryPoolTests(ITestOutputHelper output) => _out = output;

    private static float[] Verts(float seed) =>
        Enumerable.Range(0, 18 * 4).Select(i => seed + i * 0.25f).ToArray();

    private static int[] Idx(int start) => [start, start + 1, start + 2, start + 3, start + 4, start + 5];

    private static NativeWindow MakeContext()
    {
        GLFWProvider.CheckForMainThread = false;
        var window = new NativeWindow(new NativeWindowSettings
        {
            StartVisible = false, StartFocused = false, APIVersion = new Version(3, 3),
            Profile = ContextProfile.Core, Flags = ContextFlags.Offscreen, WindowBorder = WindowBorder.Hidden,
            ClientSize = new Vector2i(Size, Size),
        });
        window.MakeCurrent();
        return window;
    }

    [Fact]
    public void Capabilities_parse_the_version_and_extension_list()
    {
        using var _ = MakeContext();
        GlCapabilities.Refresh();
        _out.WriteLine($"GL {GlCapabilities.VersionMajor}.{GlCapabilities.VersionMinor} on {GlCapabilities.Renderer}");
        GlCapabilities.VersionMajor.Should().Be(3, "the test context requests 3.3");
        GlCapabilities.VersionMinor.Should().Be(3, "the test context requests 3.3");
        GlCapabilities.IsAtLeast43.Should().BeFalse("a 3.3 context is not 4.3");
        // Extension flags reflect what the driver advertises on this context,
        // independent of the core version: NVIDIA exposes ARB_multi_draw_indirect
        // and ARB_shader_storage_buffer_object even on a 3.3 context, so those
        // flags may be true here. What matters is that the enumeration ran.
        // The glGetStringi enumeration must have run and found something: every
        // core context exposes extensions, and the deprecated concatenated
        // glGetString(GL_EXTENSIONS) is empty on modern drivers.
        GL.GetInteger(GetPName.NumExtensions, out int count);
        count.Should().BeGreaterThan(0, "the extension enumeration must see this driver's extensions");
        _out.WriteLine($"extensions: {count}, MDI={GlCapabilities.HasMultiDrawIndirect}, " +
                       $"bindless={GlCapabilities.HasBindlessTextures}");
    }

    [Fact]
    public void Allocations_rebase_indices_and_preserve_data()
    {
        using var _ = MakeContext();
        using var pool = new GlGeometryPool();
        pool.Allocate(Verts(0f), Idx(0), out int vo0, out int io0);
        pool.Allocate(Verts(100f), Idx(0), out int vo1, out int io1);

        vo0.Should().Be(0, "the first allocation takes the pool's head");
        vo1.Should().Be(72, "the second allocation follows the first's 4 vertices x 18 floats");
        io1.Should().Be(6, "the second allocation follows the first's 6 indices");

        // Both meshes' vertex data landed intact, and the second mesh's indices are
        // rebased into its own vertex range.
        var verts = new float[72];
        GL.BindBuffer(BufferTarget.ArrayBuffer, pool.Vbo);
        GL.GetBufferSubData(BufferTarget.ArrayBuffer, IntPtr.Zero, new IntPtr(72 * sizeof(float)), verts);
        verts[0].Should().Be(0f);
        verts[71].Should().Be(17.75f, "the first mesh's last float");
        var verts1 = new float[72];
        GL.GetBufferSubData(BufferTarget.ArrayBuffer, new IntPtr(vo1 * sizeof(float)), new IntPtr(72 * sizeof(float)), verts1);
        verts1[0].Should().Be(100f, "the second mesh's data starts at its offset");

        var idx = new int[6];
        GL.BindBuffer(BufferTarget.ElementArrayBuffer, pool.Ibo);
        GL.GetBufferSubData(BufferTarget.ElementArrayBuffer, new IntPtr(io1 * sizeof(int)), new IntPtr(6 * sizeof(int)), idx);
        idx.Should().Equal(new[] { 4, 5, 6, 7, 8, 9 }, "indices rebased by the second mesh's VERTEX index (72 floats / 18-float stride = 4), not its float offset");

        // A free followed by an allocation reuses the freed range first-fit.
        pool.Free(vo0, 72, io0, 6);
        pool.Allocate(Verts(7f), Idx(0), out int vo2, out int io2);
        vo2.Should().Be(0, "the freed head range is reused first-fit");
        io2.Should().Be(0);
    }

    [Fact]
    public void Growth_preserves_earlier_allocations()
    {
        using var _ = MakeContext();
        using var pool = new GlGeometryPool();
        pool.Allocate(Verts(0f), Idx(0), out int vo0, out int io0);

        // One allocation past the initial VBO capacity forces the growth path,
        // and one past the initial IBO capacity forces the IBO's. Sizes are
        // rounded to the 18-float stride: the pool rejects unaligned vertex data.
        long hugeFloats = (((1L << 23) + 72) + 17) / 18 * 18;
        var huge = new float[hugeFloats];
        pool.Allocate(huge, new int[3], out int vo1, out int _);
        var hugeIdx = new int[(1 << 21) + 3];
        pool.Allocate(Verts(1f), hugeIdx, out int _, out int io1);

        vo1.Should().BeGreaterThanOrEqualTo(1 << 23, "the huge allocation forced at least one growth");
        vo0.Should().Be(0, "earlier allocations keep their offsets across growth");
        io0.Should().Be(0);

        // The copied head data is still intact after the growth copy.
        var verts = new float[72];
        GL.BindBuffer(BufferTarget.ArrayBuffer, pool.Vbo);
        GL.GetBufferSubData(BufferTarget.ArrayBuffer, IntPtr.Zero, new IntPtr(72 * sizeof(float)), verts);
        verts[0].Should().Be(0f, "the head mesh's data survived the growth copy");
        verts[71].Should().Be(17.75f);

        // The VAO must reference the CURRENT buffers after growth: the attribute
        // pointers name the VBO and the element binding names the IBO, both by
        // object name — a stale name after a growth swap draws through a deleted
        // buffer (the "half the cell missing" regression).
        GL.BindVertexArray(pool.Vao);
        GL.GetInteger(GetPName.ArrayBufferBinding, out int vaoVbo);
        GL.GetInteger(GetPName.ElementArrayBufferBinding, out int vaoIbo);
        GL.BindVertexArray(0);
        vaoVbo.Should().Be(pool.Vbo, "the VAO's attribute pointers reference the grown VBO");
        vaoIbo.Should().Be(pool.Ibo, "the VAO's element binding references the grown IBO");
    }

    [Fact]
    public void Allocations_stay_stride_aligned_across_growth()
    {
        using var _ = MakeContext();
        using var pool = new GlGeometryPool();

        // Fill the initial VBO exactly, then allocate past it: the mesh that starts
        // at the growth boundary must begin at a multiple of the 18-float stride.
        // The capacities are powers of two (32 MB, then doubled), which are never
        // multiples of 18 — an unaligned boundary rebased that mesh's indices by the
        // truncated offset/18 and rendered it shifted by up to 17 floats (the
        // "distorted meshes / missing geometry away from the spawn view" regression).
        long initial = ((1L << 23) + 17) / 18 * 18; // the pool's stride-aligned initial capacity
        pool.Allocate(new float[initial], new int[3], out int vo0, out int _io0);
        vo0.Should().Be(0);
        pool.Allocate(Verts(1f), Idx(0), out int vo1, out int _io1);
        vo1.Should().Be((int)initial, "the first post-growth allocation starts at the (aligned) old capacity");
        (vo1 % 18).Should().Be(0, "every vertex offset is a multiple of the stride");
        // And the next one, so the whole tail stays aligned.
        pool.Allocate(Verts(2f), Idx(0), out int vo2, out int _io2);
        (vo2 % 18).Should().Be(0);

        // A mesh whose data is not a multiple of the stride is rejected outright
        // rather than silently desyncing every later allocation.
        var act = () => pool.Allocate(new float[10], Idx(0), out int _vx, out int _ix);
        act.Should().Throw<ArgumentException>().WithMessage("*stride*");
    }
}
