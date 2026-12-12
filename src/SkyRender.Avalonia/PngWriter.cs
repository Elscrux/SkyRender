using System;
using System.IO;
using System.IO.Compression;

namespace SkyRender.Avalonia;

/// <summary>A minimal PNG writer for RGBA8 pixel data (what GL.ReadPixels hands back), so the
/// screenshot tooling needs no image library. Rows come in GL order (bottom-up) and are flipped.</summary>
public static class PngWriter
{
    public static void SaveRgba(string path, byte[] rgba, int width, int height, bool flipY = true)
    {
        using var file = File.Create(path);
        file.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);   // signature

        WriteChunk(file, 0x49484452, Chunk(width, height));                          // IHDR
        // IDAT: one zlib stream of the filtered (filter 0) scanlines.
        int stride = width * 4;
        var raw = new byte[(stride + 1) * height];
        for (int y = 0; y < height; y++)
        {
            int src = (flipY ? height - 1 - y : y) * stride;
            raw[y * (stride + 1)] = 0;   // filter: none
            Buffer.BlockCopy(rgba, src, raw, y * (stride + 1) + 1, stride);
        }
        using (var chunk = new MemoryStream())
        {
            // ZLibStream writes the RFC 1950 header itself — adding one manually would
            // produce a double header and a stream no decoder accepts.
            using (var deflate = new ZLibStream(chunk, CompressionLevel.Fastest, leaveOpen: true))
                deflate.Write(raw);
            WriteChunk(file, 0x49444154, chunk.ToArray());  // IDAT
        }
        WriteChunk(file, 0x49454E44, []);  // IEND
    }

    private static byte[] Chunk(int width, int height)
    {
        var d = new byte[13];
        d[0] = (byte)(width >> 24); d[1] = (byte)(width >> 16); d[2] = (byte)(width >> 8); d[3] = (byte)width;
        d[4] = (byte)(height >> 24); d[5] = (byte)(height >> 16); d[6] = (byte)(height >> 8); d[7] = (byte)height;
        d[8] = 8;    // bit depth
        d[9] = 6;    // colour type: RGBA
        return d;
    }

    private static void WriteChunk(Stream s, int type, byte[] data)
    {
        var len = BitConverter.GetBytes(data.Length);
        if (BitConverter.IsLittleEndian) Array.Reverse(len);
        s.Write(len);
        var body = new byte[4 + data.Length];
        body[0] = (byte)(type >> 24); body[1] = (byte)(type >> 16); body[2] = (byte)(type >> 8); body[3] = (byte)type;
        data.CopyTo(body, 4);
        s.Write(body);
        var crc = BitConverter.GetBytes(Crc32(body));
        if (BitConverter.IsLittleEndian) Array.Reverse(crc);
        s.Write(crc);
    }

    private static uint Crc32(byte[] data)
    {
        uint crc = 0xFFFFFFFF;
        foreach (byte b in data)
        {
            crc ^= b;
            for (int k = 0; k < 8; k++)
                crc = (crc & 1) != 0 ? 0xEDB88320 ^ (crc >> 1) : crc >> 1;
        }
        return crc ^ 0xFFFFFFFF;
    }
}
