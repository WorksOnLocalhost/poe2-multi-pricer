using System.Buffers.Binary;
using System.IO.Compression;
using Poe2MultiPricer.Core.Models;

namespace Poe2MultiPricer.Core.Imaging;

/// <summary>
/// Pure in-memory BGRA32 image buffer with zero third-party dependencies.
/// The live overlay never writes instances of this class to disk.
/// PNG read/write helpers exist solely for loading local catalog icons and running
/// the explicit offline preview CLI/test mode.
/// </summary>
public sealed class RawImage
{
    public int Width { get; }
    public int Height { get; }
    /// <summary>Tightly packed BGRA32 pixels (4 bytes per pixel, length = Width * Height * 4).</summary>
    public byte[] Pixels { get; }

    public RawImage(int width, int height, byte[]? pixels = null)
    {
        if (width <= 0) throw new ArgumentOutOfRangeException(nameof(width));
        if (height <= 0) throw new ArgumentOutOfRangeException(nameof(height));
        Width = width;
        Height = height;
        var expected = width * height * 4;
        if (pixels is not null && pixels.Length != expected)
            throw new ArgumentException($"Expected {expected} bytes, got {pixels.Length}.", nameof(pixels));
        Pixels = pixels ?? new byte[expected];
    }

    public (byte B, byte G, byte R, byte A) GetPixel(int x, int y)
    {
        var idx = (y * Width + x) * 4;
        return (Pixels[idx], Pixels[idx + 1], Pixels[idx + 2], Pixels[idx + 3]);
    }

    public void SetPixel(int x, int y, byte r, byte g, byte b, byte a = 255)
    {
        if ((uint)x >= (uint)Width || (uint)y >= (uint)Height) return;
        var idx = (y * Width + x) * 4;
        Pixels[idx] = b;
        Pixels[idx + 1] = g;
        Pixels[idx + 2] = r;
        Pixels[idx + 3] = a;
    }

    public void BlendPixel(int x, int y, byte r, byte g, byte b, byte a)
    {
        if ((uint)x >= (uint)Width || (uint)y >= (uint)Height || a == 0) return;
        var idx = (y * Width + x) * 4;
        var af = a / 255.0;
        var inv = 1.0 - af;
        Pixels[idx] = (byte)Math.Clamp(b * af + Pixels[idx] * inv, 0, 255);
        Pixels[idx + 1] = (byte)Math.Clamp(g * af + Pixels[idx + 1] * inv, 0, 255);
        Pixels[idx + 2] = (byte)Math.Clamp(r * af + Pixels[idx + 2] * inv, 0, 255);
        Pixels[idx + 3] = 255;
    }

    public void FillRect(PixelRect rect, byte r, byte g, byte b, byte a = 255)
    {
        var x0 = Math.Max(0, rect.X);
        var y0 = Math.Max(0, rect.Y);
        var x1 = Math.Min(Width, rect.Right);
        var y1 = Math.Min(Height, rect.Bottom);
        for (var y = y0; y < y1; y++)
            for (var x = x0; x < x1; x++)
                BlendPixel(x, y, r, g, b, a);
    }

    public void DrawRectOutline(PixelRect rect, byte r, byte g, byte b, int thickness = 2)
    {
        FillRect(new PixelRect(rect.X, rect.Y, rect.Width, thickness), r, g, b, 255);
        FillRect(new PixelRect(rect.X, rect.Bottom - thickness, rect.Width, thickness), r, g, b, 255);
        FillRect(new PixelRect(rect.X, rect.Y, thickness, rect.Height), r, g, b, 255);
        FillRect(new PixelRect(rect.Right - thickness, rect.Y, thickness, rect.Height), r, g, b, 255);
    }

    public RawImage Crop(PixelRect rect)
    {
        var x0 = Math.Clamp(rect.X, 0, Width - 1);
        var y0 = Math.Clamp(rect.Y, 0, Height - 1);
        var w = Math.Clamp(rect.Width, 1, Width - x0);
        var h = Math.Clamp(rect.Height, 1, Height - y0);
        var outImg = new RawImage(w, h);
        for (var y = 0; y < h; y++)
        {
            Buffer.BlockCopy(Pixels, ((y0 + y) * Width + x0) * 4, outImg.Pixels, y * w * 4, w * 4);
        }
        return outImg;
    }

    public RawImage Resize(int targetWidth, int targetHeight)
    {
        if (targetWidth == Width && targetHeight == Height)
            return new RawImage(Width, Height, (byte[])Pixels.Clone());

        var dst = new RawImage(targetWidth, targetHeight);
        var scaleX = (double)Width / targetWidth;
        var scaleY = (double)Height / targetHeight;

        for (var dy = 0; dy < targetHeight; dy++)
        {
            var sy = (dy + 0.5) * scaleY - 0.5;
            var y0 = Math.Clamp((int)Math.Floor(sy), 0, Height - 1);
            var y1 = Math.Clamp(y0 + 1, 0, Height - 1);
            var fy = Math.Clamp(sy - y0, 0, 1);

            for (var dx = 0; dx < targetWidth; dx++)
            {
                var sx = (dx + 0.5) * scaleX - 0.5;
                var x0 = Math.Clamp((int)Math.Floor(sx), 0, Width - 1);
                var x1 = Math.Clamp(x0 + 1, 0, Width - 1);
                var fx = Math.Clamp(sx - x0, 0, 1);

                var i00 = (y0 * Width + x0) * 4;
                var i10 = (y0 * Width + x1) * 4;
                var i01 = (y1 * Width + x0) * 4;
                var i11 = (y1 * Width + x1) * 4;
                var di = (dy * targetWidth + dx) * 4;

                for (var c = 0; c < 4; c++)
                {
                    var top = Pixels[i00 + c] * (1 - fx) + Pixels[i10 + c] * fx;
                    var bot = Pixels[i01 + c] * (1 - fx) + Pixels[i11 + c] * fx;
                    dst.Pixels[di + c] = (byte)Math.Clamp(Math.Round(top * (1 - fy) + bot * fy), 0, 255);
                }
            }
        }
        return dst;
    }

    public static RawImage LoadPngFile(string path)
    {
        var bytes = File.ReadAllBytes(path);
        return DecodePng(bytes);
    }

    public void SavePngFile(string path)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        File.WriteAllBytes(path, EncodePng());
    }

    private static readonly byte[] PngSignature = { 137, 80, 78, 71, 13, 10, 26, 10 };

    public static RawImage DecodePng(ReadOnlySpan<byte> data)
    {
        if (data.Length < 8 || !data[..8].SequenceEqual(PngSignature))
            throw new InvalidDataException("Invalid PNG signature.");

        var pos = 8;
        int width = 0, height = 0;
        byte bitDepth = 0, colorType = 0;
        using var idat = new MemoryStream();
        byte[]? palette = null;
        byte[]? trns = null;

        while (pos + 8 <= data.Length)
        {
            var length = (int)BinaryPrimitives.ReadUInt32BigEndian(data.Slice(pos, 4));
            var type = System.Text.Encoding.ASCII.GetString(data.Slice(pos + 4, 4));
            pos += 8;
            if (pos + length + 4 > data.Length)
                throw new InvalidDataException("Truncated PNG chunk.");

            var chunk = data.Slice(pos, length);
            pos += length + 4; // skip CRC

            switch (type)
            {
                case "IHDR":
                    width = (int)BinaryPrimitives.ReadUInt32BigEndian(chunk[..4]);
                    height = (int)BinaryPrimitives.ReadUInt32BigEndian(chunk.Slice(4, 4));
                    bitDepth = chunk[8];
                    colorType = chunk[9];
                    if (chunk[12] != 0)
                        throw new NotSupportedException("Interlaced PNG images are not supported.");
                    if (bitDepth != 8)
                        throw new NotSupportedException($"Only 8-bit PNG images are supported (got {bitDepth}-bit).");
                    break;
                case "PLTE":
                    palette = chunk.ToArray();
                    break;
                case "tRNS":
                    trns = chunk.ToArray();
                    break;
                case "IDAT":
                    idat.Write(chunk);
                    break;
                case "IEND":
                    pos = data.Length;
                    break;
            }
        }

        if (width <= 0 || height <= 0)
            throw new InvalidDataException("Missing PNG IHDR chunk.");

        var bpp = colorType switch
        {
            0 => 1, // grayscale
            2 => 3, // RGB
            3 => 1, // indexed
            4 => 2, // grayscale+alpha
            6 => 4, // RGBA
            _ => throw new NotSupportedException($"Unsupported PNG color type {colorType}.")
        };

        idat.Position = 0;
        var stride = width * bpp;
        var raw = new byte[height * (stride + 1)];
        using (var zlib = new ZLibStream(idat, CompressionMode.Decompress))
        {
            var offset = 0;
            while (offset < raw.Length)
            {
                var read = zlib.Read(raw, offset, raw.Length - offset);
                if (read == 0) break;
                offset += read;
            }
        }

        // Unfilter scanlines
        var recon = new byte[height * stride];
        for (var y = 0; y < height; y++)
        {
            var filter = raw[y * (stride + 1)];
            var srcRow = y * (stride + 1) + 1;
            var dstRow = y * stride;
            var prevRow = (y - 1) * stride;

            for (var x = 0; x < stride; x++)
            {
                var rawByte = raw[srcRow + x];
                var a = x >= bpp ? recon[dstRow + x - bpp] : 0;
                var b = y > 0 ? recon[prevRow + x] : 0;
                var c = (y > 0 && x >= bpp) ? recon[prevRow + x - bpp] : 0;

                recon[dstRow + x] = filter switch
                {
                    0 => rawByte,
                    1 => (byte)(rawByte + a),
                    2 => (byte)(rawByte + b),
                    3 => (byte)(rawByte + ((a + b) >> 1)),
                    4 => (byte)(rawByte + Paeth(a, b, c)),
                    _ => throw new InvalidDataException($"Unknown PNG filter type {filter}.")
                };
            }
        }

        var img = new RawImage(width, height);
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var si = y * stride + x * bpp;
                var di = (y * width + x) * 4;
                byte r, g, b, a = 255;
                switch (colorType)
                {
                    case 6: // RGBA
                        r = recon[si]; g = recon[si + 1]; b = recon[si + 2]; a = recon[si + 3];
                        break;
                    case 2: // RGB
                        r = recon[si]; g = recon[si + 1]; b = recon[si + 2];
                        break;
                    case 0: // Gray
                        r = g = b = recon[si];
                        break;
                    case 4: // Gray+A
                        r = g = b = recon[si]; a = recon[si + 1];
                        break;
                    case 3: // Indexed
                        var pi = recon[si] * 3;
                        if (palette is null || pi + 2 >= palette.Length)
                            throw new InvalidDataException("Invalid PNG palette index.");
                        r = palette[pi]; g = palette[pi + 1]; b = palette[pi + 2];
                        if (trns is not null && recon[si] < trns.Length)
                            a = trns[recon[si]];
                        break;
                    default:
                        r = g = b = 0;
                        break;
                }
                img.Pixels[di] = b;
                img.Pixels[di + 1] = g;
                img.Pixels[di + 2] = r;
                img.Pixels[di + 3] = a;
            }
        }
        return img;
    }

    public byte[] EncodePng()
    {
        var stride = Width * 4;
        var filtered = new byte[Height * (stride + 1)];
        for (var y = 0; y < Height; y++)
        {
            var dstRow = y * (stride + 1);
            filtered[dstRow] = 0; // Filter None
            for (var x = 0; x < Width; x++)
            {
                var si = (y * Width + x) * 4;
                var di = dstRow + 1 + x * 4;
                filtered[di] = Pixels[si + 2];     // R
                filtered[di + 1] = Pixels[si + 1]; // G
                filtered[di + 2] = Pixels[si];     // B
                filtered[di + 3] = Pixels[si + 3]; // A
            }
        }

        using var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, CompressionLevel.Fastest, leaveOpen: true))
        {
            zlib.Write(filtered, 0, filtered.Length);
        }

        using var ms = new MemoryStream();
        ms.Write(PngSignature);

        Span<byte> ihdr = stackalloc byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(ihdr[..4], (uint)Width);
        BinaryPrimitives.WriteUInt32BigEndian(ihdr.Slice(4, 4), (uint)Height);
        ihdr[8] = 8; // bit depth
        ihdr[9] = 6; // RGBA
        ihdr[10] = 0;
        ihdr[11] = 0;
        ihdr[12] = 0;
        WriteChunk(ms, "IHDR", ihdr);
        WriteChunk(ms, "IDAT", compressed.ToArray());
        WriteChunk(ms, "IEND", ReadOnlySpan<byte>.Empty);
        return ms.ToArray();
    }

    private static void WriteChunk(Stream s, string type, ReadOnlySpan<byte> data)
    {
        Span<byte> len = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(len, (uint)data.Length);
        s.Write(len);
        var typeBytes = System.Text.Encoding.ASCII.GetBytes(type);
        s.Write(typeBytes);
        s.Write(data);

        var crc = ComputeCrc32(typeBytes, data);
        BinaryPrimitives.WriteUInt32BigEndian(len, crc);
        s.Write(len);
    }

    private static int Paeth(int a, int b, int c)
    {
        var p = a + b - c;
        var pa = Math.Abs(p - a);
        var pb = Math.Abs(p - b);
        var pc = Math.Abs(p - c);
        if (pa <= pb && pa <= pc) return a;
        if (pb <= pc) return b;
        return c;
    }

    private static readonly uint[] CrcTable = BuildCrcTable();

    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            var c = n;
            for (var k = 0; k < 8; k++)
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            table[n] = c;
        }
        return table;
    }

    private static uint ComputeCrc32(ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        var c = 0xFFFFFFFFu;
        foreach (var b in type)
            c = CrcTable[(c ^ b) & 0xFF] ^ (c >> 8);
        foreach (var b in data)
            c = CrcTable[(c ^ b) & 0xFF] ^ (c >> 8);
        return c ^ 0xFFFFFFFFu;
    }
}
