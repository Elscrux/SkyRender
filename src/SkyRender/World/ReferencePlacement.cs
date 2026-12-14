using System;
using OpenTK.Mathematics;
using NVec3 = System.Numerics.Vector3;
using NMat4 = System.Numerics.Matrix4x4;
using NQuaternion = System.Numerics.Quaternion;

namespace SkyRender.World;

/// <summary>
/// Places a model the way the engine places a reference (a REFR's position, rotation and scale) in
/// the renderer's Y-up mesh space, as a <see cref="GlMesh.ModelTransform"/>. Inputs are in Skyrim
/// world units, Z up: what a host reads from a placed record. See RENDERING_PIPELINE.md,
/// "Placing references".
/// </summary>
public static class ReferencePlacement
{
    /// <summary>A Skyrim (Z-up) point in the renderer's Y-up mesh space: (x, z, -y), the same swap
    /// <see cref="NifMeshBuilder"/> applies to NIF geometry.</summary>
    public static Vector3 ToMeshSpace(NVec3 zUp) => new(zUp.X, zUp.Z, -zUp.Y);

    /// <summary>A mesh-space (Y-up) point back in Skyrim's Z-up world: (x, -z, y).</summary>
    public static NVec3 ToWorldSpace(Vector3 yUp) => new(yUp.X, -yUp.Z, yUp.Y);

    /// <summary>
    /// The engine's rotation for a reference's three angles (radians, as the record stores them),
    /// for row vectors in Z-up space (<see cref="NVec3"/> times the matrix). The engine builds it
    /// with <c>NiMatrix3::SetEulerAnglesXYZ(x, y, z)</c>, whose entries are
    /// <c>(Rz(z) Ry(y) Rx(x))</c> transposed in the column-vector sense: the angles act clockwise
    /// (a heading of 90 degrees turns north to east) and the Z turn is applied first, then Y, then
    /// X. The order only shows on references tilted about more than one axis.
    /// </summary>
    public static NMat4 Rotation(NVec3 anglesRadians)
        => NMat4.CreateRotationZ(-anglesRadians.Z) * NMat4.CreateRotationY(-anglesRadians.Y)
         * NMat4.CreateRotationX(-anglesRadians.X);

    /// <summary>The same rotation as <see cref="Rotation"/>, as a quaternion
    /// (<c>Quaternion.Transform(v, q)</c> applies the engine's angles to <paramref name="v"/>
    /// — System.Numerics is row-vector throughout, so the quaternion carries
    /// <see cref="Rotation"/>'s matrix as is). The rotate drag composes turns in quaternion
    /// space and reads the result back with <see cref="ToEulerAngles"/>.</summary>
    public static NQuaternion RotationQuaternion(NVec3 anglesRadians)
        => NQuaternion.CreateFromRotationMatrix(Rotation(anglesRadians));

    /// <summary>The record's three angles (radians) for a rotation quaternion
    /// (<see cref="RotationQuaternion"/>'s convention). The inverse of the quaternion path:
    /// the quaternion's matrix is transposed into the standard column-vector form and
    /// decomposed straight out of its entries, with the gimbal-lock case (pitch ±90°)
    /// zeroing the Z turn and putting the whole turn in X.</summary>
    public static NVec3 ToEulerAngles(NQuaternion rotation)
    {
        // CreateFromQuaternion yields the row-vector (clockwise) matrix; its transpose is
        // the standard column-vector form RotX(-x)·RotY(-y)·RotZ(-z) of the same rotation,
        // whose entries decompose with the standard ZYX formulas.
        var m = NMat4.Transpose(NMat4.CreateFromQuaternion(rotation));
        float sy = Math.Clamp(m.M13, -1f, 1f);
        float y = -MathF.Asin(sy);
        if (MathF.Abs(sy) < 1f - 1e-6f)
            return new NVec3(MathF.Atan2(m.M23, m.M33), y, MathF.Atan2(m.M12, m.M11));
        // Gimbal lock: only the X±Z sum survives; the convention zeroes Z.
        return y < 0f
            ? new NVec3(-MathF.Atan2(m.M21, m.M22), y, 0f)
            : new NVec3(MathF.Atan2(m.M21, m.M22), y, 0f);
    }

    /// <summary>
    /// The mesh-space model transform for a reference at <paramref name="position"/> (Z-up world
    /// units), turned by <paramref name="anglesRadians"/> (<see cref="Rotation"/>) and scaled by
    /// <paramref name="scale"/>. <paramref name="modelRoot"/> is the model's root-node transform
    /// (<see cref="ReadRootTransform"/>), which the engine does not apply to a placed reference:
    /// the placement starts below the root, so the root is undone first. Null keeps the model as
    /// <see cref="NifMeshBuilder"/> built it.
    /// </summary>
    public static Matrix4 ModelTransform(NVec3 position, NVec3 anglesRadians, float scale, Matrix4? modelRoot = null)
    {
        var placeZ = NMat4.CreateScale(scale) * Rotation(anglesRadians) * NMat4.CreateTranslation(position);
        var placed = ToMeshSpaceMatrix(placeZ);
        if (modelRoot is { } root)
        {
            var inverse = root.Inverted();
            return inverse * placed;
        }
        return placed;
    }

    /// <summary>
    /// The root node's own transform (local to parent) of the NIF at <paramref name="nifPath"/>, in
    /// mesh space for row vectors, or null when the file cannot be read or the root is the
    /// identity. <see cref="NifMeshBuilder"/> composes every node up to and including the root; a
    /// placed reference does not take the root's transform (a door whose root turns it 90 degrees
    /// stands flush in its frame in game only without it), so pass this to
    /// <see cref="ModelTransform"/> to undo it. Pass the resolver that produced the path when it
    /// may be an in-memory archive file.
    /// </summary>
    public static Matrix4? ReadRootTransform(string nifPath, GameAssetResolver? resolver = null)
    {
        try
        {
            var nif = NifFileLoader.TryLoad(nifPath, resolver)?.File;
            if (nif == null) return null;
            var root = nif.GetRootNode();
            if (root is null) return null;
            var t = NifAccess.TransformToParent(root);
            // The rotation's columns, as rotation * basis vector.
            var c0 = t.Rotate(NVec3.UnitX);
            var c1 = t.Rotate(NVec3.UnitY);
            var c2 = t.Rotate(NVec3.UnitZ);
            return FromNifTransform(c0, c1, c2, t.T, t.S);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// A NIF node transform (column-vector rotation given by its columns, translation, uniform
    /// scale; Z-up) as a mesh-space row-vector matrix, or null when it is the identity.
    /// </summary>
    public static Matrix4? FromNifTransform(NVec3 column0, NVec3 column1, NVec3 column2, NVec3 translation, float scale)
    {
        // Column-vector p' = s R p + t is, for row vectors, p' = p (s R^T) + t: the rows are R's columns.
        var m = new NMat4(
            column0.X * scale, column0.Y * scale, column0.Z * scale, 0f,
            column1.X * scale, column1.Y * scale, column1.Z * scale, 0f,
            column2.X * scale, column2.Y * scale, column2.Z * scale, 0f,
            translation.X, translation.Y, translation.Z, 1f);
        if (m.IsIdentity) return null;
        return ToMeshSpaceMatrix(m);
    }

    /// <summary>A Z-up row-vector transform re-expressed in Y-up mesh space: mesh to Z-up, the
    /// transform, Z-up back to mesh.</summary>
    private static Matrix4 ToMeshSpaceMatrix(NMat4 zUp)
    {
        // (x, y, z) mesh -> (x, -z, y) Z-up, and back with (x, z, -y).
        var toZ = new NMat4(1, 0, 0, 0, 0, 0, 1, 0, 0, -1, 0, 0, 0, 0, 0, 1);
        var toMesh = new NMat4(1, 0, 0, 0, 0, 0, -1, 0, 0, 1, 0, 0, 0, 0, 0, 1);
        var m = toZ * zUp * toMesh;
        return new Matrix4(
            m.M11, m.M12, m.M13, m.M14,
            m.M21, m.M22, m.M23, m.M24,
            m.M31, m.M32, m.M33, m.M34,
            m.M41, m.M42, m.M43, m.M44);
    }
}
