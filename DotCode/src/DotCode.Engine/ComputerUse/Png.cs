using System.Buffers.Binary;
using System.IO.Compression;

namespace DotCode.Engine.ComputerUse;

/// <summary>Minimal PNG encoder (8-bit RGB, "Up" filter — screenshots compress well with it).</summary>
public static class Png
{
    private static readonly uint[] CrcTable = BuildCrcTable();

    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            var c = n;
            for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            table[n] = c;
        }
        return table;
    }

    private static uint Crc(ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        var c = 0xFFFFFFFFu;
        foreach (var b in type) c = CrcTable[(c ^ b) & 0xFF] ^ (c >> 8);
        foreach (var b in data) c = CrcTable[(c ^ b) & 0xFF] ^ (c >> 8);
        return c ^ 0xFFFFFFFFu;
    }

    private static void Chunk(Stream s, string type, ReadOnlySpan<byte> data)
    {
        Span<byte> len = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(len, (uint)data.Length);
        s.Write(len);
        var t = System.Text.Encoding.ASCII.GetBytes(type);
        s.Write(t);
        s.Write(data);
        BinaryPrimitives.WriteUInt32BigEndian(len, Crc(t, data));
        s.Write(len);
    }

    /// <summary>Encodes 32-bit BGRA (Windows DIB order), top-down rows of <paramref name="stride"/> bytes.</summary>
    public static byte[] EncodeBgra(ReadOnlySpan<byte> bgra, int width, int height, int stride)
    {
        using var output = new MemoryStream();
        output.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        Span<byte> ihdr = stackalloc byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(ihdr, (uint)width);
        BinaryPrimitives.WriteUInt32BigEndian(ihdr[4..], (uint)height);
        ihdr[8] = 8;   // bit depth
        ihdr[9] = 2;   // RGB
        Chunk(output, "IHDR", ihdr);

        using (var idat = new MemoryStream())
        {
            using (var z = new ZLibStream(idat, CompressionLevel.Fastest, leaveOpen: true))
            {
                var row = new byte[1 + width * 3];
                var prev = new byte[width * 3];
                var cur = new byte[width * 3];
                for (var y = 0; y < height; y++)
                {
                    var src = bgra.Slice(y * stride, width * 4);
                    for (var x = 0; x < width; x++)
                    {
                        cur[x * 3] = src[x * 4 + 2];
                        cur[x * 3 + 1] = src[x * 4 + 1];
                        cur[x * 3 + 2] = src[x * 4];
                    }
                    row[0] = 2;   // Up
                    for (var i = 0; i < cur.Length; i++) row[i + 1] = (byte)(cur[i] - prev[i]);
                    z.Write(row);
                    (prev, cur) = (cur, prev);
                }
            }
            Chunk(output, "IDAT", idat.ToArray());
        }
        Chunk(output, "IEND", []);
        return output.ToArray();
    }

    /// <summary>Width and height from a PNG header (null when the bytes aren't a PNG).</summary>
    public static (int Width, int Height)? Size(ReadOnlySpan<byte> png) =>
        png.Length >= 24 && png[0] == 0x89 && png[1] == 0x50
            ? ((int)BinaryPrimitives.ReadUInt32BigEndian(png[16..]), (int)BinaryPrimitives.ReadUInt32BigEndian(png[20..]))
            : null;
}
