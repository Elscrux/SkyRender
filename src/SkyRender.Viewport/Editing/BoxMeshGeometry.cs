using SkyRender;

namespace SkyRender.Viewport.Editing;

/// <summary>Builds and resizes the axis-aligned box meshes the editor draws for triggers and
/// marker fallbacks. The vertices are in mesh-space local axes (the caller maps its Z-up
/// extents through (x, y, z) → (x, z, y) before calling, matching
/// <see cref="SkyRender.World.ReferencePlacement.ModelTransform"/>'s own swap). Resize
/// rewrites the same 24 vertices in place, so a host can apply a bounds edit without
/// rebuilding the mesh.</summary>
public static class BoxMeshGeometry
{
    // Six faces, corners wound counter-clockwise seen from outside (u x v = n). Every
    // face's u x v must equal its n — a face wound the wrong way is back-facing from
    // outside and disappears under backface culling (the trigger boxes' missing sides).
    private static readonly (System.Numerics.Vector3 N, System.Numerics.Vector3 U, System.Numerics.Vector3 V)[] Faces =
    [
        (new(1, 0, 0), new(0, 1, 0), new(0, 0, 1)),
        (new(-1, 0, 0), new(0, 0, 1), new(0, 1, 0)),
        (new(0, 1, 0), new(0, 0, 1), new(1, 0, 0)),
        (new(0, -1, 0), new(1, 0, 0), new(0, 0, 1)),
        (new(0, 0, 1), new(1, 0, 0), new(0, 1, 0)),
        (new(0, 0, -1), new(0, 1, 0), new(1, 0, 0)),
    ];

    /// <summary>Builds a box mesh with corners at ±<paramref name="halfExtents"/> (mesh-space
    /// local axes), per-face normals and the given per-vertex colours (white when null).</summary>
    public static GlMesh Create(System.Numerics.Vector3 halfExtents, System.Numerics.Vector4[]? vertexColors = null)
    {
        var (positions, normals, indices) = CreateGeometry(halfExtents);
        var mesh = new GlMesh();
        mesh.Upload(GlMeshFactory.Interleave(positions, normals, [], [], [], vertexColors), indices);
        mesh.CpuPositions = positions;
        mesh.CpuIndices = indices;
        return mesh;
    }

    /// <summary>The pure geometry of a box with corners at ±<paramref name="halfExtents"/>:
    /// 24 vertices (4 per face, per-face normals) and 36 indices. CPU-only — hosts upload it
    /// themselves, and tests can inspect it without a GL context.</summary>
    public static (System.Numerics.Vector3[] Positions, System.Numerics.Vector3[] Normals, int[] Indices)
        CreateGeometry(System.Numerics.Vector3 halfExtents) => Build(halfExtents);

    /// <summary>Rewrites an existing box mesh's vertices for new half extents (same vertex
    /// count, so it works for pooled meshes too). Colours must be passed again — the
    /// interleaved buffer is rebuilt. A CPU-only mesh (never uploaded) just gets its CPU
    /// geometry updated.</summary>
    public static void Resize(GlMesh mesh, System.Numerics.Vector3 halfExtents,
        System.Numerics.Vector4[]? vertexColors = null)
    {
        var (positions, normals, indices) = Build(halfExtents);
        if (mesh.IsPooled || mesh.Vbo != 0)
            mesh.UpdateVertexData(GlMeshFactory.Interleave(positions, normals, [], [], [], vertexColors));
        mesh.CpuPositions = positions;
        mesh.CpuIndices = indices;
    }

    private static (System.Numerics.Vector3[] Positions, System.Numerics.Vector3[] Normals, int[] Indices) Build(
        System.Numerics.Vector3 halfExtents)
    {
        var positions = new System.Numerics.Vector3[24];
        var normals = new System.Numerics.Vector3[24];
        var indices = new int[36];
        for (int f = 0; f < 6; f++)
        {
            var (n, u, v) = Faces[f];
            for (int c = 0; c < 4; c++)
            {
                int i = f * 4 + c;
                float su = c is 0 or 3 ? -1f : 1f;
                float sv = c is 0 or 1 ? -1f : 1f;
                positions[i] = n * halfExtents + u * (halfExtents * su) + v * (halfExtents * sv);
                normals[i] = n;
            }
            int b = f * 4;
            indices[f * 6] = b;
            indices[f * 6 + 1] = b + 1;
            indices[f * 6 + 2] = b + 2;
            indices[f * 6 + 3] = b;
            indices[f * 6 + 4] = b + 2;
            indices[f * 6 + 5] = b + 3;
        }
        return (positions, normals, indices);
    }
}
