using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace UnityAiBridge.E2E;

/// <summary>The pixels of a PNG file as Unity writes it: 8 bits per channel, RGB or RGBA, not interlaced.</summary>
public sealed class Picture
{
    private static readonly byte[] Signature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    private readonly byte[] _rows;
    private readonly int _pixelSize;

    public Picture(byte[] png)
    {
        Assert.Equal(Signature, png[..8]);
        using var packed = new MemoryStream();
        for (var at = 8; at < png.Length;)
        {
            var length = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(at));
            var kind = Encoding.ASCII.GetString(png, at + 4, 4);
            var body = png.AsSpan(at + 8, length);
            if (kind == "IHDR")
            {
                Width = BinaryPrimitives.ReadInt32BigEndian(body);
                Height = BinaryPrimitives.ReadInt32BigEndian(body[4..]);
                Assert.Equal((8, 0), (body[8], body[12]));
                _pixelSize = body[9] switch { 2 => 3, 6 => 4, var type => throw new NotSupportedException($"Color type {type}.") };
            }
            else if (kind == "IDAT")
            {
                packed.Write(body);
            }

            at += 12 + length;
        }

        packed.Position = 0;
        using var unpacked = new ZLibStream(packed, CompressionMode.Decompress);
        _rows = Unfilter(unpacked);
    }

    public int Width { get; }

    public int Height { get; }

    /// <param name="x">From the left.</param>
    /// <param name="y">From the top.</param>
    public (byte R, byte G, byte B) this[int x, int y]
    {
        get
        {
            var at = ((y * Width) + x) * _pixelSize;
            return (_rows[at], _rows[at + 1], _rows[at + 2]);
        }
    }

    private byte[] Unfilter(Stream unpacked)
    {
        var stride = Width * _pixelSize;
        var rows = new byte[stride * Height];
        for (var y = 0; y < Height; y++)
        {
            var filter = unpacked.ReadByte();
            var row = y * stride;
            unpacked.ReadExactly(rows, row, stride);
            for (var i = 0; i < stride; i++)
            {
                int left = i >= _pixelSize ? rows[row + i - _pixelSize] : 0;
                int up = y > 0 ? rows[row + i - stride] : 0;
                int corner = y > 0 && i >= _pixelSize ? rows[row + i - stride - _pixelSize] : 0;
                rows[row + i] += (byte)(filter switch
                {
                    0 => 0,
                    1 => left,
                    2 => up,
                    3 => (left + up) / 2,
                    4 => Paeth(left, up, corner),
                    _ => throw new NotSupportedException($"Filter {filter}.")
                });
            }
        }

        return rows;
    }

    private static int Paeth(int left, int up, int corner)
    {
        var guess = left + up - corner;
        var (a, b, c) = (Math.Abs(guess - left), Math.Abs(guess - up), Math.Abs(guess - corner));
        return a <= b && a <= c ? left : b <= c ? up : corner;
    }
}
