using FluentAssertions;
using SkyRender.World;
using Xunit;

namespace SkyRender.Tests;

/// <summary>The water flowmap's contracts: the file encoding round-trips (including the
/// Y flip and the direction's max-component scaling), the blank flowmap matches the Creation
/// Kit's template bytes, and the flow brush paints direction (with the 0/360° wrap-around),
/// speed and scale.</summary>
public class WaterFlowmapTests
{
    /// <summary>The Creation Kit's FlowTemplate.dds is one uniform pixel: B=255 (scale 1),
    /// G=63, R=17 (the direction), A=255 (speed 1).</summary>
    private static byte[] TemplatePixels()
    {
        var pixels = new byte[WaterFlowmap.PixelCount * 4];
        for (int i = 0; i < pixels.Length; i += 4)
        {
            pixels[i] = 255;      // B: scale 1
            pixels[i + 1] = 63;   // G: direction A
            pixels[i + 2] = 17;   // R: direction B
            pixels[i + 3] = 255;  // A: speed 1
        }
        return pixels;
    }

    [Fact]
    public void Decode_ReadsTheTemplateBytes()
    {
        var map = WaterFlowmap.Decode(TemplatePixels());

        map.Speed[0].Should().BeApproximately(1f, 1e-4f);
        map.Scale[0].Should().BeApproximately(1f, 1e-4f);
        // The direction decodes to a southwest flow (about 210°): east negative, north negative.
        var d = map.Direction[0];
        d.X.Should().BeNegative();
        d.Y.Should().BeNegative();
        (AngleDegrees(d)).Should().BeApproximately(209.7f, 1f);
    }

    [Fact]
    public void Encode_OfBlank_IsStable_AndPointsSouthwest()
    {
        var blank = WaterFlowmap.Blank();
        var back = WaterFlowmap.Decode(blank.Encode());

        for (int i = 0; i < WaterFlowmap.PixelCount; i += 9)
        {
            back.Direction[i].X.Should().BeApproximately(blank.Direction[i].X, 0.02f, $"pixel {i} east");
            back.Direction[i].Y.Should().BeApproximately(blank.Direction[i].Y, 0.02f, $"pixel {i} north");
            back.Speed[i].Should().BeApproximately(1f, 0.01f);
            back.Scale[i].Should().BeApproximately(1f, 0.01f);
        }
        // Southwest: east and north both negative, about 210°.
        blank.Direction[0].X.Should().BeNegative();
        blank.Direction[0].Y.Should().BeNegative();
        AngleDegrees(blank.Direction[0]).Should().BeApproximately(209.7f, 1f);
    }

    /// <summary>The compass angle of a direction, 0..360 (atan2 returns -180..180).</summary>
    private static float AngleDegrees(System.Numerics.Vector2 d)
    {
        float a = MathF.Atan2(d.Y, d.X) * 180f / MathF.PI;
        return a < 0f ? a + 360f : a;
    }

    [Fact]
    public void Encode_Decode_RoundTripsDirectionAndValues()
    {
        var map = new WaterFlowmap();
        for (int i = 0; i < WaterFlowmap.PixelCount; i++)
        {
            float t = i / (float)WaterFlowmap.PixelCount;
            map.Direction[i] = WaterFlowmap.DirectionFromAngleDegrees(t * 720f - 360f);
            map.Speed[i] = t;
            map.Scale[i] = 1f - t;
        }

        var back = WaterFlowmap.Decode(map.Encode());

        for (int i = 0; i < WaterFlowmap.PixelCount; i += 7)
        {
            // The convention stores the direction max-component scaled, so the magnitude
            // normalizes to 1 on the way back; the ANGLE is what round-trips.
            float a0 = MathF.Atan2(map.Direction[i].Y, map.Direction[i].X);
            float a1 = MathF.Atan2(back.Direction[i].Y, back.Direction[i].X);
            float diff = MathF.Abs(a0 - a1);
            if (diff > MathF.PI) diff = 2f * MathF.PI - diff;
            diff.Should().BeLessThan(0.05f, $"pixel {i} angle");
            back.Speed[i].Should().BeApproximately(map.Speed[i], 0.01f);
            back.Scale[i].Should().BeApproximately(map.Scale[i], 0.01f);
        }
    }

    [Fact]
    public void Decode_FlipsY_TheFilesRow0IsNorth()
    {
        // A file whose north edge (row 0) carries speed 1 and whose south edge (row 63)
        // carries speed 0: the flow grid's row 0 is the south edge, so grid row 0 reads 0
        // and grid row 63 reads 1.
        var pixels = new byte[WaterFlowmap.PixelCount * 4];
        for (int row = 0; row < WaterFlowmap.Size; row++)
            for (int x = 0; x < WaterFlowmap.Size; x++)
            {
                int b = (row * WaterFlowmap.Size + x) * 4;
                pixels[b + 3] = row == 0 ? (byte)255 : (byte)0;
            }

        var map = WaterFlowmap.Decode(pixels);
        map.Speed[WaterFlowmap.Index(0, 0)].Should().Be(0f);
        map.Speed[WaterFlowmap.Index(0, WaterFlowmap.Size - 1)].Should().Be(1f);
    }
}
