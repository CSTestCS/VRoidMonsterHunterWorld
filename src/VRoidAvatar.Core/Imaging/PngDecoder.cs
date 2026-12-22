using System.Buffers.Binary;
using System.IO.Compression;

namespace VRoidAvatar.Imaging;

/// <summary>PNG decoder: all colour types, bit depths 1-16, Adam7 interlacing, tRNS transparency.</summary>
public static class PngDecoder
{
    private static readonly byte[] Signature = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };

    public static bool IsPng(byte[] d) => d.Length > 8 && d.AsSpan(0, 8).SequenceEqual(Signature);

    public static RgbaImage Decode(byte[] data)
    {
        if (!IsPng(data)) throw new InvalidDataException("Not a PNG file");
        int pos = 8;
        int width = 0, height = 0, depth = 0, colorType = 0, interlace = 0;
        byte[]? palette = null, trns = null;
        using var idat = new MemoryStream();
        while (pos + 8 <= data.Length)
        {
            int len = (int)BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(pos));
            string type = System.Text.Encoding.ASCII.GetString(data, pos + 4, 4);
            pos += 8;
            if (len < 0 || pos + len > data.Length) throw new InvalidDataException("Truncated PNG chunk");
            var body = data.AsSpan(pos, len);
            switch (type)
            {
                case "IHDR":
                    width = (int)BinaryPrimitives.ReadUInt32BigEndian(body);
                    height = (int)BinaryPrimitives.ReadUInt32BigEndian(body.Slice(4));
                    depth = body[8]; colorType = body[9]; interlace = body[12];
                    if (body[10] != 0 || body[11] != 0) throw new InvalidDataException("Unsupported PNG compression/filter method");
                    break;
                case "PLTE": palette = body.ToArray(); break;
                case "tRNS": trns = body.ToArray(); break;
                case "IDAT": idat.Write(body); break;
                case "IEND": pos = data.Length; break;
            }
            pos += len + 4; // skip CRC
        }
        if (width <= 0 || height <= 0 || width > 16384 || height > 16384) throw new InvalidDataException($"Unsupported PNG size {width}x{height}");

        int channels = colorType switch { 0 => 1, 2 => 3, 3 => 1, 4 => 2, 6 => 4, _ => throw new InvalidDataException($"Bad PNG colour type {colorType}") };
        int bitsPerPixel = channels * depth;
        int bpp = Math.Max(1, bitsPerPixel / 8);

        idat.Position = 0;
        byte[] raw;
        using (var z = new ZLibStream(idat, CompressionMode.Decompress))
        using (var outMs = new MemoryStream())
        {
            z.CopyTo(outMs);
            raw = outMs.ToArray();
        }

        var img = new RgbaImage(width, height);
        int rp = 0;
        if (interlace == 0)
        {
            Unfilter(raw, ref rp, width, height, bitsPerPixel, bpp, (x, y, line, lx) => Put(img, x, y, line, lx));
        }
        else
        {
            int[] sx = { 0, 4, 0, 2, 0, 1, 0 }, sy = { 0, 0, 4, 0, 2, 0, 1 };
            int[] dx = { 8, 8, 4, 4, 2, 2, 1 }, dy = { 8, 8, 8, 4, 4, 2, 2 };
            for (int pass = 0; pass < 7; pass++)
            {
                int pw = (width - sx[pass] + dx[pass] - 1) / dx[pass];
                int ph = (height - sy[pass] + dy[pass] - 1) / dy[pass];
                if (pw <= 0 || ph <= 0) continue;
                int p = pass;
                Unfilter(raw, ref rp, pw, ph, bitsPerPixel, bpp, (x, y, line, lx) => Put(img, sx[p] + x * dx[p], sy[p] + y * dy[p], line, lx));
            }
        }
        return img;

        void Put(RgbaImage im, int x, int y, byte[] line, int lx)
        {
            int o = (y * im.Width + x) * 4;
            var px = im.Pixels;
            int Sample(int c)
            {
                if (depth == 8) return line[lx * channels + c];
                if (depth == 16) return line[(lx * channels + c) * 2];
                int bit = (lx * channels + c) * depth;
                int v = (line[bit >> 3] >> (8 - depth - (bit & 7))) & ((1 << depth) - 1);
                return colorType == 3 ? v : v * 255 / ((1 << depth) - 1);
            }
            int Raw16(int c) => depth == 16 ? (line[(lx * channels + c) * 2] << 8) | line[(lx * channels + c) * 2 + 1] : -1;
            switch (colorType)
            {
                case 0:
                {
                    int g = Sample(0);
                    px[o] = px[o + 1] = px[o + 2] = (byte)g;
                    px[o + 3] = 255;
                    if (trns != null && trns.Length >= 2)
                    {
                        int key = (trns[0] << 8) | trns[1];
                        int rawv = depth == 16 ? Raw16(0) : (depth == 8 ? g : g * ((1 << depth) - 1) / 255);
                        if (rawv == key) px[o + 3] = 0;
                    }
                    break;
                }
                case 2:
                    px[o] = (byte)Sample(0); px[o + 1] = (byte)Sample(1); px[o + 2] = (byte)Sample(2); px[o + 3] = 255;
                    if (trns != null && trns.Length >= 6 && depth == 8 &&
                        px[o] == trns[1] && px[o + 1] == trns[3] && px[o + 2] == trns[5]) px[o + 3] = 0;
                    break;
                case 3:
                {
                    int i = Sample(0);
                    if (palette != null && i * 3 + 2 < palette.Length)
                    { px[o] = palette[i * 3]; px[o + 1] = palette[i * 3 + 1]; px[o + 2] = palette[i * 3 + 2]; }
                    px[o + 3] = trns != null && i < trns.Length ? trns[i] : (byte)255;
                    break;
                }
                case 4:
                    px[o] = px[o + 1] = px[o + 2] = (byte)Sample(0); px[o + 3] = (byte)Sample(1);
                    break;
                case 6:
                    px[o] = (byte)Sample(0); px[o + 1] = (byte)Sample(1); px[o + 2] = (byte)Sample(2); px[o + 3] = (byte)Sample(3);
                    break;
            }
        }
    }

    private static void Unfilter(byte[] raw, ref int rp, int w, int h, int bitsPerPixel, int bpp, Action<int, int, byte[], int> put)
    {
        int stride = (w * bitsPerPixel + 7) / 8;
        var prev = new byte[stride];
        var cur = new byte[stride];
        for (int y = 0; y < h; y++)
        {
            if (rp + 1 + stride > raw.Length) throw new InvalidDataException("PNG image data is truncated");
            int filter = raw[rp++];
            Buffer.BlockCopy(raw, rp, cur, 0, stride);
            rp += stride;
            for (int i = 0; i < stride; i++)
            {
                int a = i >= bpp ? cur[i - bpp] : 0;
                int b = prev[i];
                int c = i >= bpp ? prev[i - bpp] : 0;
                cur[i] = filter switch
                {
                    0 => cur[i],
                    1 => (byte)(cur[i] + a),
                    2 => (byte)(cur[i] + b),
                    3 => (byte)(cur[i] + ((a + b) >> 1)),
                    4 => (byte)(cur[i] + Paeth(a, b, c)),
                    _ => throw new InvalidDataException($"Bad PNG filter {filter}")
                };
            }
            for (int x = 0; x < w; x++) put(x, y, cur, x);
            (prev, cur) = (cur, prev);
        }
    }

    private static int Paeth(int a, int b, int c)
    {
        int p = a + b - c;
        int pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
        return pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
    }
}
