using OpenTK.Graphics.OpenGL4;

namespace SkyRender;

/// <summary>
/// One shared VAO + VBO + IBO for every plain mesh the renderer draws. A dense cell
/// otherwise carries thousands of per-mesh buffer objects, and every draw pays a VAO
/// bind plus the driver's per-VAO validation; with the pool the whole pass binds one
/// VAO and each mesh is a (vertexOffset, indexOffset, count) range in shared buffers,
/// its indices rebased at allocation so draws need no base-vertex parameter.
///
/// <para>Meshes with extra per-mesh attribute streams (terrain layer weights, LOD
/// cells, grass instances) keep their own VAO and never enter the pool — the renderer
/// adopts only plain meshes, at <see cref="GlRenderer.AddMesh"/> time, reading the
/// mesh's buffers back once. GL 3.3-compatible: no base vertex, no indirect draws;
/// the MDI path builds on this pool later.</para>
/// </summary>
public sealed class GlGeometryPool : IDisposable
{
    // The interleaved layout every NIF mesh uploads (GlMesh.STRIDE).
    private const int StrideFloats = 18;
    // Every VBO capacity and allocation boundary is a multiple of the stride: a
    // mesh whose vertex range starts mid-vertex would have its indices rebased by
    // the truncated offset/stride and render shifted by up to 17 floats. Mesh data
    // lengths are vertexCount * 18 (always aligned); only the capacities need it.
    private static readonly long InitialVboFloats = AlignUp(1L << 23);   // 32 MB
    private const long InitialIboInts = 1 << 21;     // 8 MB

    private static long AlignUp(long v) => (v + StrideFloats - 1) / StrideFloats * StrideFloats;

    private int _vao;
    private int _vbo;
    private int _ibo;
    private long _vboCapacity;
    private long _iboCapacity;
    // Set when the context died (ForgetResourcesFromDeadContext): every GL call
    // becomes a no-op so host-held meshes can free their ranges safely.
    private bool _dead;

    // Free ranges, ascending by offset and non-overlapping (coalesced on free).
    // First fit keeps allocation O(n) with n = live holes, which stays small when
    // meshes are freed in bulk (cell unload) rather than one at a time.
    private readonly List<(long Offset, long Size)> _vboFree = new();
    private readonly List<(long Offset, long Size)> _iboFree = new();

    public GlGeometryPool()
    {
        _vao = GL.GenVertexArray();
        _vbo = GL.GenBuffer();
        _ibo = GL.GenBuffer();
        _vboCapacity = InitialVboFloats;
        _iboCapacity = InitialIboInts;
        GL.BindBuffer(BufferTarget.ArrayBuffer, _vbo);
        GL.BufferData(BufferTarget.ArrayBuffer, new IntPtr(_vboCapacity * sizeof(float)), IntPtr.Zero, BufferUsageHint.StaticDraw);
        GL.BindBuffer(BufferTarget.ElementArrayBuffer, _ibo);
        GL.BufferData(BufferTarget.ElementArrayBuffer, new IntPtr(_iboCapacity * sizeof(int)), IntPtr.Zero, BufferUsageHint.StaticDraw);
        SetupVao();
        _vboFree.Add((0, _vboCapacity));
        _iboFree.Add((0, _iboCapacity));
    }

    /// <summary>The VAO every pooled mesh draws through.</summary>
    public int Vao => _vao;

    // Buffer names, for tests and diagnostics.
    internal int Vbo => _vbo;
    internal int Ibo => _ibo;

    private void SetupVao()
    {
        GL.BindVertexArray(_vao);
        GL.BindBuffer(BufferTarget.ArrayBuffer, _vbo);
        int stride = StrideFloats * sizeof(float);
        int offset = 0;
        // location 0: position (vec3), 1: normal (vec3), 2: texcoord (vec2),
        // 3: vertex color (vec4), 4: tangent (vec3), 5: bitangent (vec3) —
        // the same layout GlMesh.Upload builds for its private VAOs.
        (int Location, int Components)[] layout =
        {
            (0, 3), (1, 3), (2, 2), (3, 4), (4, 3), (5, 3),
        };
        foreach (var (location, components) in layout)
        {
            GL.VertexAttribPointer(location, components, VertexAttribPointerType.Float, false, stride, offset);
            GL.EnableVertexAttribArray(location);
            offset += components * sizeof(float);
        }
        GL.BindBuffer(BufferTarget.ElementArrayBuffer, _ibo);
        GL.BindVertexArray(0);
    }

    /// <summary>Copies <paramref name="vertexData"/> into the pool and
    /// <paramref name="indices"/> rebased by the mesh's vertex index (float offset
    /// divided by the stride), returning the mesh's vertex offset (floats) and index
    /// offset (ints). GL thread only.</summary>
    public void Allocate(float[] vertexData, int[] indices, out int vertexOffset, out int indexOffset) =>
        Allocate(vertexData, indices, indices.LongLength, out vertexOffset, out indexOffset);

    /// <summary>As above, but the index range is reserved for <paramref name="indexCapacity"/>
    /// ints while only <paramref name="indices"/>.Length are written: a mesh whose partitions a
    /// host can hide reserves its FULL index set, because unhiding writes the full set back
    /// into the range later.</summary>
    public void Allocate(float[] vertexData, int[] indices, long indexCapacity, out int vertexOffset, out int indexOffset)
    {
        long vFloats = vertexData.LongLength;
        long iInts = indices.LongLength;
        if (vFloats % StrideFloats != 0)
            throw new ArgumentException($"vertex data must be a multiple of the {StrideFloats}-float stride, got {vFloats}");
        bool vboGrew = false;
        bool iboGrew = false;
        vertexOffset = (int)Take(_vboFree, vFloats, () => { Grow(ref _vbo, ref _vboCapacity, vFloats, sizeof(float), _vboFree); vboGrew = true; });
        indexOffset = (int)Take(_iboFree, indexCapacity, () => { Grow(ref _ibo, ref _iboCapacity, indexCapacity, sizeof(int), _iboFree); iboGrew = true; });
        // Either buffer's growth invalidates VAO state: the attribute pointers
        // reference the VBO by name, and the element-buffer binding is VAO state
        // referencing the IBO by name.
        if (vboGrew || iboGrew) SetupVao();

        GL.BindBuffer(BufferTarget.ArrayBuffer, _vbo);
        GL.BufferSubData(BufferTarget.ArrayBuffer, (IntPtr)(vertexOffset * sizeof(float)),
            new IntPtr(vFloats * sizeof(float)), vertexData);

        // Rebase once here so every later draw is a plain DrawElements at the
        // mesh's index offset — no base-vertex parameter, no 3.3 concerns. Indices
        // reference vertex NUMBERS, so the rebase is by the vertex index (the float
        // offset divided by the 18-float stride), not by the float offset.
        int vertexBase = vertexOffset / StrideFloats;
        var rebased = new int[iInts];
        for (int i = 0; i < indices.Length; i++) rebased[i] = indices[i] + vertexBase;
        GL.BindBuffer(BufferTarget.ElementArrayBuffer, _ibo);
        GL.BufferSubData(BufferTarget.ElementArrayBuffer, (IntPtr)(indexOffset * sizeof(int)),
            new IntPtr(iInts * sizeof(int)), rebased);
    }

    /// <summary>Copies a pooled mesh's vertex range out of the buffer (a duplicate's source
    /// data). GL thread only.</summary>
    internal float[] ReadVertices(int vertexOffset, long vertexFloats)
    {
        var data = new float[vertexFloats];
        if (_dead) return data;
        GL.BindBuffer(BufferTarget.ArrayBuffer, _vbo);
        GL.GetBufferSubData(BufferTarget.ArrayBuffer, (IntPtr)(vertexOffset * sizeof(float)),
            new IntPtr(vertexFloats * sizeof(float)), data);
        return data;
    }

    /// <summary>Copies <paramref name="indexCount"/> indices out of a pooled mesh's range,
    /// un-rebased to mesh-space vertex numbers (so <see cref="Allocate"/> can rebase them by
    /// the new allocation's vertex base). GL thread only.</summary>
    internal int[] ReadIndices(int indexOffset, int indexCount, int vertexOffset)
    {
        var data = new int[indexCount];
        if (_dead) return data;
        int vertexBase = vertexOffset / StrideFloats;
        GL.BindBuffer(BufferTarget.ElementArrayBuffer, _ibo);
        GL.GetBufferSubData(BufferTarget.ElementArrayBuffer, (IntPtr)(indexOffset * sizeof(int)),
            new IntPtr(indexCount * sizeof(int)), data);
        for (int i = 0; i < data.Length; i++) data[i] -= vertexBase;
        return data;
    }

    /// <summary>Rewrites a pooled mesh's vertex data in place (same size as its
    /// allocation — the deformation case).</summary>
    public void UpdateVertices(int vertexOffset, float[] vertexData)
    {
        if (_dead) return;
        GL.BindBuffer(BufferTarget.ArrayBuffer, _vbo);
        GL.BufferSubData(BufferTarget.ArrayBuffer, (IntPtr)(vertexOffset * sizeof(float)),
            new IntPtr(vertexData.LongLength * sizeof(float)), vertexData);
    }

    /// <summary>Rewrites a pooled mesh's index range in place (partition hiding),
    /// rebasing <paramref name="indices"/> by the mesh's vertex index (its float
    /// offset divided by the stride).</summary>
    public void UpdateIndices(int indexOffset, int[] indices, int vertexOffset)
    {
        if (_dead) return;
        int vertexBase = vertexOffset / StrideFloats;
        var rebased = new int[indices.Length];
        for (int i = 0; i < indices.Length; i++) rebased[i] = indices[i] + vertexBase;
        GL.BindBuffer(BufferTarget.ElementArrayBuffer, _ibo);
        GL.BufferSubData(BufferTarget.ElementArrayBuffer, (IntPtr)(indexOffset * sizeof(int)),
            new IntPtr(indices.Length * sizeof(int)), rebased);
    }

    /// <summary>Returns a mesh's ranges to the free lists. Safe on a dead pool
    /// (no-op) so host-held meshes can be disposed after a context loss.</summary>
    public void Free(int vertexOffset, long vertexFloats, int indexOffset, long indexInts)
    {
        if (_dead) return;
        Release(_vboFree, vertexOffset, vertexFloats);
        Release(_iboFree, indexOffset, indexInts);
    }

    private static long Take(List<(long Offset, long Size)> free, long size, Action grow)
    {
        for (int i = 0; i < free.Count; i++)
        {
            var (offset, hole) = free[i];
            if (hole < size) continue;
            if (hole == size) free.RemoveAt(i);
            else free[i] = (offset + size, hole - size);
            return offset;
        }
        grow();
        // A fresh tail range is always big enough.
        var last = free[^1];
        free.RemoveAt(free.Count - 1);
        if (last.Size > size) free.Add((last.Offset + size, last.Size - size));
        return last.Offset;
    }

    private static void Release(List<(long Offset, long Size)> free, long offset, long size)
    {
        // Insert sorted, coalescing with the neighbours the free list never lets
        // overlap. Linear scan: frees are rare next to allocates.
        int i = 0;
        while (i < free.Count && free[i].Offset < offset) i++;
        free.Insert(i, (offset, size));
        if (i + 1 < free.Count && free[i].Offset + free[i].Size == free[i + 1].Offset)
        {
            free[i] = (free[i].Offset, free[i].Size + free[i + 1].Size);
            free.RemoveAt(i + 1);
        }
        if (i > 0 && free[i - 1].Offset + free[i - 1].Size == free[i].Offset)
        {
            free[i - 1] = (free[i - 1].Offset, free[i - 1].Size + free[i].Size);
            free.RemoveAt(i);
        }
    }

    private void Grow(ref int buffer, ref long capacity, long needed, int elementSize,
        List<(long Offset, long Size)> free)
    {
        long newCapacity = elementSize == sizeof(float) ? AlignUp(Math.Max(needed, capacity * 2))
            : Math.Max(needed, capacity * 2);
        int newBuffer = GL.GenBuffer();
        GL.BindBuffer(BufferTarget.CopyReadBuffer, buffer);
        GL.BindBuffer(BufferTarget.CopyWriteBuffer, newBuffer);
        GL.BufferData(BufferTarget.CopyWriteBuffer, new IntPtr(newCapacity * elementSize), IntPtr.Zero, BufferUsageHint.StaticDraw);
        GL.CopyBufferSubData(BufferTarget.CopyReadBuffer, BufferTarget.CopyWriteBuffer,
            IntPtr.Zero, IntPtr.Zero, new IntPtr(capacity * elementSize));
        GL.BindBuffer(BufferTarget.CopyReadBuffer, 0);
        GL.BindBuffer(BufferTarget.CopyWriteBuffer, 0);
        GL.DeleteBuffer(buffer);
        buffer = newBuffer;
        // The new tail range starts at the old capacity, which is above every
        // existing hole, so appending keeps the list sorted by offset.
        free.Add((capacity, newCapacity - capacity));
        capacity = newCapacity;
    }

    /// <summary>Deletes the pool's GL objects (renderer Dispose).</summary>
    public void Dispose()
    {
        if (_dead) return;
        GL.DeleteVertexArray(_vao);
        GL.DeleteBuffer(_vbo);
        GL.DeleteBuffer(_ibo);
        _dead = true;
    }

    /// <summary>Drops the handles without GL calls — the context that owned them is
    /// gone (ForgetResourcesFromDeadContext). Host-held meshes freeing their ranges
    /// afterwards become no-ops.</summary>
    public void Reset()
    {
        _dead = true;
    }
}
