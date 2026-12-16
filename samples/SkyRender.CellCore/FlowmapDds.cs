using SkyRender.World;

namespace SkyRender.CellCore;

/// <summary>Writes a flowmap as an uncompressed 64×64 BGRA DDS — the Creation Kit 2's
/// <c>Flow.{x}.{y}.dds</c> format: a 128-byte legacy header with the 32-bit RGBA masks
/// (the same header the kit's own template file carries), then the pixels, no mipmaps.</summary>
public static class FlowmapDds
{
    public static void Write(string path, WaterFlowmap map)
    {
        using var stream = new FileStream(path, FileMode.Create, FileAccess.Write);
        stream.Write(Header());
        stream.Write(map.Encode());
    }

    private static byte[] Header()
    {
        var h = new byte[128];
        WriteInt(h, 0, 0x20534444);          // "DDS "
        WriteInt(h, 4, 124);                 // header size
        WriteInt(h, 8, 0x0000100F);          // CAPS | HEIGHT | WIDTH | PITCH | PIXELFORMAT
        WriteInt(h, 12, WaterFlowmap.Size);  // height
        WriteInt(h, 16, WaterFlowmap.Size);  // width
        WriteInt(h, 20, WaterFlowmap.Size * 4);  // pitch
        WriteInt(h, 80, 32);                 // pixel format size
        WriteInt(h, 84, 0x41);               // DDPF_ALPHAPIXELS | DDPF_RGB
        WriteInt(h, 88, 32);                 // bits per pixel
        WriteInt(h, 92, 0x00FF0000);         // R mask
        WriteInt(h, 96, 0x0000FF00);         // G mask
        WriteInt(h, 100, 0x000000FF);        // B mask
        WriteInt(h, 104, unchecked((int)0xFF000000));  // A mask
        WriteInt(h, 108, 0x1000);            // DDSCAPS_TEXTURE
        return h;
    }

    private static void WriteInt(byte[] b, int offset, int value)
    {
        b[offset] = (byte)value;
        b[offset + 1] = (byte)(value >> 8);
        b[offset + 2] = (byte)(value >> 16);
        b[offset + 3] = (byte)(value >> 24);
    }
}
