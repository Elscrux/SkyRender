using System;

namespace SkyRender.World;

/// <summary>Encodes a cell's height grid back into VHGT form: the offset plus 33×33 signed
/// gradients (8 world units per step), the exact inverse of <see cref="LandHeightDecoder.Decode"/>.
/// Heights are rounded to whole gradient units; a slope steeper than the sbyte gradient range
/// clamps (the reconstructed height drifts from the requested one there, as the Creation Kit's
/// own export does).</summary>
public static class LandHeightEncoder
{
    /// <summary>Encodes heights (33×33, x-fastest, world Z) into the VHGT offset and
    /// gradient grid. The first vertex's height becomes the offset (its gradient is 0);
    /// every other gradient is the rounded difference to its predecessor in decode order
    /// (down column 0, then along each row).</summary>
    public static (float Offset, sbyte[] Gradients) Encode(ReadOnlySpan<float> heights)
    {
        const int side = TerrainCell.Side;
        if (heights.Length != side * side)
            throw new ArgumentException($"a cell's height grid is {side}×{side} = {side * side} values, got {heights.Length}", nameof(heights));

        var gradients = new sbyte[side * side];
        float offset = MathF.Round(heights[0] / LandHeightDecoder.Unit);
        float previous = offset;   // the accumulated decode value at the previous vertex, in units
        for (int y = 0; y < side; y++)
            for (int x = 0; x < side; x++)
            {
                int i = y * side + x;
                float units = MathF.Round(heights[i] / LandHeightDecoder.Unit);
                int g = (int)Math.Clamp(units - previous, sbyte.MinValue, sbyte.MaxValue);
                gradients[i] = (sbyte)g;
                previous = units;   // the decode accumulates the requested height, not the clamped one
            }
        return (offset * LandHeightDecoder.Unit, gradients);
    }
}

/// <summary>Normals regenerated from a cell's height grid — what a host writes back into a
/// LAND record's VNML after sculpting (the record's stored normals no longer match the
/// edited heights).</summary>
public static class LandNormalBuilder
{
    /// <summary>Per-vertex normals (unit length, Skyrim Z-up), 33×33 x-fastest, from central
    /// differences of the height grid (one-sided at the borders). The same shape
    /// <see cref="TerrainCell.DecodeNormals"/> reads back.</summary>
    public static System.Numerics.Vector3[] Build(ReadOnlySpan<float> heights)
    {
        const int side = TerrainCell.Side;
        if (heights.Length != side * side)
            throw new ArgumentException($"a cell's height grid is {side}×{side} = {side * side} values, got {heights.Length}", nameof(heights));

        float[] h = heights.ToArray();
        float Height(int x, int y) => h[Math.Clamp(y, 0, side - 1) * side + Math.Clamp(x, 0, side - 1)];
        var normals = new System.Numerics.Vector3[side * side];
        float spacing = TerrainCell.VertexSpacing;
        for (int y = 0; y < side; y++)
            for (int x = 0; x < side; x++)
            {
                float dx = (Height(x - 1, y) - Height(x + 1, y)) / (2f * spacing);
                float dy = (Height(x, y - 1) - Height(x, y + 1)) / (2f * spacing);
                var n = new System.Numerics.Vector3(dx, dy, 1f);
                float len = n.Length();
                normals[y * side + x] = len > 1e-6f ? n / len : System.Numerics.Vector3.UnitZ;
            }
        return normals;
    }
}
