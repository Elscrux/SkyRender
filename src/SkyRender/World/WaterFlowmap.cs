using System;
using System.Numerics;

namespace SkyRender.World;

/// <summary>
/// A cell's water flowmap: 64×64 samples of how the water flows there — a direction (east/north),
/// a speed and a scale per sample. This is the Creation Kit 2 flowmap file format
/// (<c>Textures\Water\&lt;worldspace mod&gt;\Flow.{x}.{y}.dds</c>, 64×64 uncompressed BGRA):
/// blue = scale, green and red the direction's two components, alpha = speed. The file's row 0 is
/// the north edge while the flow grid's row 0 is the south edge, so <see cref="Decode"/> and
/// <see cref="Encode"/> flip Y.
/// </summary>
public sealed class WaterFlowmap
{
    public const int Size = 64;
    public const int PixelCount = Size * Size;

    /// <summary>Flow direction per sample, east/north, roughly unit length (the file stores it
    /// max-component scaled, so a decoded vector's largest component is ≤ 1).</summary>
    public readonly Vector2[] Direction = new Vector2[PixelCount];

    /// <summary>Flow speed per sample, 0..1.</summary>
    public readonly float[] Speed = new float[PixelCount];

    /// <summary>Flow scale per sample, 0..1.</summary>
    public readonly float[] Scale = new float[PixelCount];

    public static int Index(int x, int y) => y * Size + x;

    /// <summary>True when the two flowmaps carry the same direction, speed and scale —
    /// the stroke-end filter that keeps unchanged surfaces out of the undo stack.</summary>
    public bool SameAs(WaterFlowmap other)
    {
        if (other is null) return false;
        for (int i = 0; i < PixelCount; i++)
            if (Direction[i] != other.Direction[i] || Speed[i] != other.Speed[i] || Scale[i] != other.Scale[i])
                return false;
        return true;
    }

    public WaterFlowmap Clone()
    {
        var clone = new WaterFlowmap();
        Array.Copy(Direction, clone.Direction, PixelCount);
        Array.Copy(Speed, clone.Speed, PixelCount);
        Array.Copy(Scale, clone.Scale, PixelCount);
        return clone;
    }

    /// <summary>Decodes a 64×64 BGRA32 image (row 0 = the north edge) into flow data.</summary>
    public static WaterFlowmap Decode(ReadOnlySpan<byte> bgra)
    {
        if (bgra.Length != PixelCount * 4)
            throw new ArgumentException($"a flowmap carries {PixelCount * 4} bytes, got {bgra.Length}", nameof(bgra));
        var map = new WaterFlowmap();
        for (int y = 0; y < Size; y++)
            for (int x = 0; x < Size; x++)
            {
                int i = Index(x, y);
                int b = Index(x, Size - 1 - y) * 4;   // the file's row 0 is the north edge
                map.Scale[i] = bgra[b] / 255f;
                map.Direction[i] = DecodeDirection(bgra[b + 1], bgra[b + 2]);
                map.Speed[i] = bgra[b + 3] / 255f;
            }
        return map;
    }

    /// <summary>Encodes into a 64×64 BGRA32 image (row 0 = the north edge), the DDS file's pixel order.</summary>
    public byte[] Encode()
    {
        var pixels = new byte[PixelCount * 4];
        for (int y = 0; y < Size; y++)
            for (int x = 0; x < Size; x++)
            {
                int i = Index(x, y);
                int b = Index(x, Size - 1 - y) * 4;
                pixels[b] = ToByte(Scale[i]);
                (byte a, byte r) = EncodeDirection(Direction[i]);
                pixels[b + 1] = a;
                pixels[b + 2] = r;
                pixels[b + 3] = ToByte(Speed[i]);
            }
        return pixels;
    }

    /// <summary>The file's direction encoding: two bytes that reconstruct the vector by scaling
    /// with its largest component (which is what makes the 0/360° wrap-around blendable).</summary>
    private static Vector2 DecodeDirection(byte green, byte red)
    {
        float a = green / 255f * 2f - 1f, b = red / 255f * 2f - 1f;
        float m = MathF.Max(MathF.Abs(a), MathF.Abs(b));
        return m <= 0f ? Vector2.Zero : new Vector2(b * m, a * m);   // (east, north)
    }

    private static (byte Green, byte Red) EncodeDirection(Vector2 direction)
    {
        float m = MathF.Max(MathF.Abs(direction.X), MathF.Abs(direction.Y));
        if (m <= 1e-6f) return (128, 128);   // decodes back to (0, 0)
        return ((byte)Math.Clamp((int)MathF.Round((1f + direction.Y / m) * 127.5f), 0, 255),
                (byte)Math.Clamp((int)MathF.Round((1f + direction.X / m) * 127.5f), 0, 255));
    }

    /// <summary>The direction a compass angle encodes to (degrees, 0 = east, 90 = north).</summary>
    public static Vector2 DirectionFromAngleDegrees(float degrees)
    {
        float radians = degrees * MathF.PI / 180f;
        return new Vector2(MathF.Cos(radians), MathF.Sin(radians));
    }

    private static byte ToByte(float v) => (byte)Math.Clamp((int)MathF.Round(v * 255f), 0, 255);

    /// <summary>The Creation Kit's blank flowmap: full speed and scale, flowing towards
    /// about 210° (southwest) — the direction its template file's bytes decode to, stored
    /// in the convention's stable form (largest component ±1, which is what survives an
    /// encode/decode cycle).</summary>
    public static WaterFlowmap Blank()
    {
        var map = new WaterFlowmap();
        var decoded = DecodeDirection(63, 17);
        float m = MathF.Max(MathF.Abs(decoded.X), MathF.Abs(decoded.Y));
        var direction = m > 0f ? new Vector2(decoded.X / m, decoded.Y / m) : Vector2.Zero;
        for (int i = 0; i < PixelCount; i++)
        {
            map.Direction[i] = direction;
            map.Speed[i] = 1f;
            map.Scale[i] = 1f;
        }
        return map;
    }
}
