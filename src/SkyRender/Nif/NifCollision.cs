using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using NiflySharp;
using NiflySharp.Blocks;
using NiflySharp.Structs;
using Vector3 = System.Numerics.Vector3;
using Vector4 = System.Numerics.Vector4;

namespace SkyRender;

/// <summary>One collision shape extracted from a NIF's bhk blocks: a triangle soup in the
/// model's render space (Y-up, model-root space — the same space
/// <see cref="NifMeshBuilder.BuiltMesh.Positions"/> uses), so a host can draw it with the
/// model's own transform.</summary>
/// <param name="Name">A stable label: the shape type and the node that carries it.</param>
/// <param name="Positions">Triangle vertices, three per corner, Y-up root space.</param>
/// <param name="Normals">Flat per-triangle normals, one per corner.</param>
/// <param name="Indices">Triangle corner indices into <paramref name="Positions"/>.</param>
public sealed record CollisionShape(string Name, Vector3[] Positions, Vector3[] Normals, int[] Indices);

/// <summary>Reads a NIF's Havok collision shapes (the bhk blocks the physics engine uses and
/// the game never draws) as drawable geometry, for an editor's "show collision" view.
///
/// <para>What is extracted exactly: <c>bhkBoxShape</c> (its box), <c>bhkSphereShape</c> (a
/// tessellated sphere), <c>bhkListShape</c> (its children), <c>bhkConvexTransformShape</c>
/// (its child under its transform) and <c>bhkConvexVerticesShape</c> (the hull's vertices —
/// drawn as their bounding box; the file carries no face connectivity to draw the hull
/// itself). MOPP / compressed-mesh shapes are skipped: the file format stores their vertex
/// data in a form the reader does not expose. Each shape lands where the physics engine puts
/// it: the carrying node's transform to the file root, then the rigid body's own offset, then
/// any transform shapes on the way down.</para></summary>
public static class NifCollision
{
    private static readonly ConcurrentDictionary<string, List<CollisionShape>> Cache = new();

    /// <summary>The collision shapes of one NIF file, cached by path and modification time
    /// (the same cache key the mesh builder uses). Empty when the file has no collision or
    /// does not load.</summary>
    public static List<CollisionShape> ExtractFromFile(string nifPath, GameAssetResolver? resolver)
    {
        long mtime = 0;
        try { mtime = File.GetLastWriteTimeUtc(nifPath).Ticks; } catch { /* unreadable: no cache key stability */ }
        return Cache.GetOrAdd($"{nifPath.ToLowerInvariant()}|{mtime}", _ =>
        {
            if (NifFileLoader.TryLoad(nifPath, resolver) is not { } loaded) return [];
            try { return Extract(loaded); }
            catch { return []; }
        });
    }

    /// <summary>The collision shapes of a loaded NIF.</summary>
    public static List<CollisionShape> Extract(LoadedNif loaded)
    {
        var nif = loaded.File;
        var shapes = new List<CollisionShape>();
        foreach (var block in nif.Blocks)
        {
            if (block is not NiAVObject av || av.CollisionObject.IsEmpty())
                continue;
            if (NifAccess.Block<NiCollisionObject>(nif, av.CollisionObject) is not bhkNiCollisionObject collisionObject)
                continue;
            if (NifAccess.Block<bhkWorldObject>(nif, collisionObject.Body) is not { } body)
                continue;
            if (NifAccess.Block<bhkShape>(nif, body.Shape) is not { } root)
                continue;

            // The carrying node's transform to the file root, then the body's own offset
            // (a bhkRigidBody carries a translation and rotation; usually identity).
            var toRoot = NifAccess.TransformToGlobal(nif, av);
            if (body is bhkRigidBody rigid)
                toRoot = toRoot.Compose(BodyXform(rigid));

            Walk(nif, root, toRoot, NifAccess.Name(av) ?? "node", shapes);
        }
        return shapes;
    }

    private static NifAccess.Xform BodyXform(bhkRigidBody body)
    {
        // The body's offset lives in its versioned info struct; SSE writes 2010. Take the
        // first variant that carries a real offset, so a LE-sourced file still lands right.
        var (t, q) = Pick(body.RigidBodyInfo_bRBCI2010.Translation, body.RigidBodyInfo_bRBCI2010.Rotation,
            body.RigidBodyInfo_bRBCI2014.Translation, body.RigidBodyInfo_bRBCI2014.Rotation,
            body.RigidBodyInfo_bRBCI550660.Translation, body.RigidBodyInfo_bRBCI550660.Rotation);
        // Unit quaternion → rotation rows (column-vector convention, the rows Xform.Rotate
        // dots against). Havok stores (x, y, z, w).
        float x = q.X, y = q.Y, z = q.Z, w = q.W;
        var r0 = new Vector3(1f - 2f * (y * y + z * z), 2f * (x * y - w * z), 2f * (x * z + w * y));
        var r1 = new Vector3(2f * (x * y + w * z), 1f - 2f * (x * x + z * z), 2f * (y * z - w * x));
        var r2 = new Vector3(2f * (x * z - w * y), 2f * (y * z + w * x), 1f - 2f * (x * x + y * y));
        return new NifAccess.Xform(new Vector3(t.X, t.Y, t.Z), r0, r1, r2, 1f);
    }

    private static (Vector4 Translation, hkQuaternion Rotation) Pick(
        Vector4 t2010, hkQuaternion q2010, Vector4 t2014, hkQuaternion q2014, Vector4 tOld, hkQuaternion qOld) =>
        !IsIdentity(t2010, q2010) ? (t2010, q2010)
        : !IsIdentity(t2014, q2014) ? (t2014, q2014)
        : (tOld, qOld);

    private static bool IsIdentity(Vector4 t, hkQuaternion q) =>
        t.X == 0f && t.Y == 0f && t.Z == 0f && q.X == 0f && q.Y == 0f && q.Z == 0f && MathF.Abs(q.W - 1f) < 1e-5f;

    private static void Walk(NifFile nif, bhkShape shape, NifAccess.Xform toRoot,
        string label, List<CollisionShape> shapes)
    {
        switch (shape)
        {
            case bhkListShape list:
                foreach (var child in list.SubShapes.GetBlocks(nif))
                    Walk(nif, child, toRoot, label, shapes);
                break;

            case bhkTransformShape transform:
                if (NifAccess.Block<bhkShape>(nif, transform.Shape) is { } inner)
                    Walk(nif, inner, toRoot.Compose(TransformShapeXform(transform.Transform)), label, shapes);
                break;

            case bhkBoxShape box:
                Add(shapes, label, "bhkBoxShape", BoxCorners(box.Dimensions, toRoot));
                break;

            case bhkSphereShape sphere:
                Add(shapes, label, "bhkSphereShape", Sphere(((bhkConvexShape)sphere).Radius, toRoot));
                break;

            case bhkConvexVerticesShape hull:
                // The hull's vertices, no faces: draw their bounding box (the file carries
                // no connectivity for the hull itself).
                var min = new Vector3(float.MaxValue);
                var max = new Vector3(float.MinValue);
                foreach (var v in hull.Vertices)
                {
                    var p = toRoot.Apply(new Vector3(v.X, v.Y, v.Z));
                    min = Vector3.Min(min, p);
                    max = Vector3.Max(max, p);
                }
                if (min.X > max.X) break;   // no vertices
                Add(shapes, label, "bhkConvexVerticesShape",
                    BoxCorners((max - min) / 2f, NifAccess.Xform.Identity, center: (min + max) / 2f));
                break;

                // MOPP / compressed-mesh shapes: no exposed vertex data; skipped.
        }
    }

    /// <summary>A transform shape's matrix as an <see cref="NifAccess.Xform"/>: Havok stores
    /// the rotation in rows 1–3 and the translation in row 4.</summary>
    private static NifAccess.Xform TransformShapeXform(Matrix44 m) => new(
        new Vector3(m.M41, m.M42, m.M43),
        new Vector3(m.M11, m.M12, m.M13),
        new Vector3(m.M21, m.M22, m.M23),
        new Vector3(m.M31, m.M32, m.M33),
        1f);

    private static void Add(List<CollisionShape> shapes, string label, string kind,
        (Vector3[] Positions, int[] Indices) geometry)
    {
        if (geometry.Indices.Length == 0) return;
        // Flat per-triangle normals, one per corner (the boxes' faces and the sphere's
        // facets shade as the flat pieces they are).
        var normals = new Vector3[geometry.Positions.Length];
        for (int i = 0; i < geometry.Indices.Length; i += 3)
        {
            var a = geometry.Positions[geometry.Indices[i]];
            var b = geometry.Positions[geometry.Indices[i + 1]];
            var c = geometry.Positions[geometry.Indices[i + 2]];
            var n = Vector3.Normalize(Vector3.Cross(b - a, c - a));
            normals[geometry.Indices[i]] = n;
            normals[geometry.Indices[i + 1]] = n;
            normals[geometry.Indices[i + 2]] = n;
        }
        shapes.Add(new CollisionShape($"{kind}:{label}", geometry.Positions, normals, geometry.Indices));
    }

    /// <summary>A box's 12 triangles from its half extents, every corner transformed to root
    /// space first (a rotated box keeps its rotation), then converted to Y-up render space.</summary>
    private static (Vector3[] Positions, int[] Indices) BoxCorners(Vector3 halfExtents,
        NifAccess.Xform toRoot, Vector3? center = null)
    {
        var c = center ?? Vector3.Zero;
        var (x, y, z) = (halfExtents.X, halfExtents.Y, halfExtents.Z);
        Vector3[] local =
        [
            new(-x, -y, -z), new(x, -y, -z), new(x, y, -z), new(-x, y, -z),
            new(-x, -y, z), new(x, -y, z), new(x, y, z), new(-x, y, z),
        ];
        var corners = local.Select(p => ToYUp(toRoot.Apply(p + c))).ToArray();
        int[][] faces =
        [
            [0, 1, 2, 3],   // -Z
            [4, 5, 6, 7],   // +Z
            [0, 1, 5, 4],   // -Y
            [1, 2, 6, 5],   // +X
            [2, 3, 7, 6],   // +Y
            [3, 0, 4, 7],   // -X
        ];
        var positions = new List<Vector3>(24);
        var indices = new List<int>(36);
        foreach (var face in faces)
        {
            int b = positions.Count;
            positions.AddRange([corners[face[0]], corners[face[1]], corners[face[2]], corners[face[3]]]);
            indices.AddRange([b, b + 1, b + 2, b, b + 2, b + 3]);
        }
        return (positions.ToArray(), indices.ToArray());
    }

    /// <summary>A UV sphere (12 segments × 8 rings) at the transformed centre, with the
    /// radius scaled by the transform, in Y-up render space.</summary>
    private static (Vector3[] Positions, int[] Indices) Sphere(float radius, NifAccess.Xform toRoot)
    {
        var center = ToYUp(toRoot.Apply(Vector3.Zero));
        float scale = MathF.Max(MathF.Abs(toRoot.S), 1e-3f) * radius;
        const int segments = 12, rings = 8;
        var positions = new List<Vector3>((rings - 1) * segments + 2) { center + new Vector3(0, scale, 0) };
        for (int ring = 1; ring < rings; ring++)
        {
            float phi = MathF.PI * ring / rings;
            for (int s = 0; s < segments; s++)
            {
                float theta = MathF.Tau * s / segments;
                positions.Add(center + new Vector3(
                    MathF.Sin(phi) * MathF.Cos(theta), MathF.Cos(phi), MathF.Sin(phi) * MathF.Sin(theta)) * scale);
            }
        }
        positions.Add(center - new Vector3(0, scale, 0));
        var indices = new List<int>(segments * (rings - 1) * 6);
        int top = 0, bottom = positions.Count - 1;
        for (int s = 0; s < segments; s++)
        {
            int next = (s + 1) % segments;
            indices.AddRange([top, 1 + next, 1 + s]);
        }
        for (int ring = 1; ring < rings - 1; ring++)
        {
            int row = 1 + (ring - 1) * segments;
            int nextRow = row + segments;
            for (int s = 0; s < segments; s++)
            {
                int next = (s + 1) % segments;
                indices.AddRange([row + s, row + next, nextRow + next, row + s, nextRow + next, nextRow + s]);
            }
        }
        int lastRow = 1 + (rings - 2) * segments;
        for (int s = 0; s < segments; s++)
        {
            int next = (s + 1) % segments;
            indices.AddRange([bottom, lastRow + s, lastRow + next]);
        }
        return (positions.ToArray(), indices.ToArray());
    }

    /// <summary>NIF Z-up → render Y-up: (x, y, z) → (x, z, -y), the same conversion the mesh
    /// builder applies to every shape's vertices.</summary>
    private static Vector3 ToYUp(Vector3 zUp) => new(zUp.X, zUp.Z, -zUp.Y);
}
