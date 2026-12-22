namespace VRoidAvatar.Imaging;

/// <summary>8-bit RGBA image, rows top to bottom.</summary>
public sealed class RgbaImage
{
    public int Width { get; }
    public int Height { get; }
    public byte[] Pixels { get; }

    public RgbaImage(int width, int height)
    {
        if (width <= 0 || height <= 0) throw new ArgumentException("Image size must be positive");
        Width = width;
        Height = height;
        Pixels = new byte[width * height * 4];
    }

    public RgbaImage(int width, int height, byte[] pixels)
    {
        if (pixels.Length != width * height * 4) throw new ArgumentException("Pixel buffer size mismatch");
        Width = width; Height = height; Pixels = pixels;
    }

    public static RgbaImage Solid(int w, int h, byte r, byte g, byte b, byte a)
    {
        var img = new RgbaImage(w, h);
        var p = img.Pixels;
        for (int i = 0; i < p.Length; i += 4) { p[i] = r; p[i + 1] = g; p[i + 2] = b; p[i + 3] = a; }
        return img;
    }

    public static RgbaImage Decode(byte[] data, string mime)
    {
        if (PngDecoder.IsPng(data)) return PngDecoder.Decode(data);
        throw new NotSupportedException(mime.Contains("jpeg", StringComparison.OrdinalIgnoreCase) || (data.Length > 2 && data[0] == 0xFF && data[1] == 0xD8)
            ? "JPEG textures are not supported (VRoid Studio exports PNG); the material's flat colour is used instead"
            : $"Unsupported image format '{mime}'");
    }

    public static bool IsPowerOfTwo(int v) => v > 0 && (v & (v - 1)) == 0;

    public static int NextPowerOfTwo(int v)
    {
        int p = 1;
        while (p < v) p <<= 1;
        return p;
    }

    /// <summary>Bilinear resample (good enough for downsizing by up to 2x per call; used repeatedly for more).</summary>
    public RgbaImage Resize(int w, int h)
    {
        if (w == Width && h == Height) return this;
        // big reductions: halve with a box filter first so no texels are skipped
        var src = this;
        while (src.Width >= w * 2 && src.Height >= h * 2) src = src.HalfBox();
        if (src.Width == w && src.Height == h) return src;
        var dst = new RgbaImage(w, h);
        var sp = src.Pixels; var dp = dst.Pixels;
        float sx = (float)src.Width / w, sy = (float)src.Height / h;
        for (int y = 0; y < h; y++)
        {
            float fy = (y + 0.5f) * sy - 0.5f;
            int y0 = Math.Clamp((int)MathF.Floor(fy), 0, src.Height - 1);
            int y1 = Math.Min(y0 + 1, src.Height - 1);
            float ty = Math.Clamp(fy - y0, 0, 1);
            for (int x = 0; x < w; x++)
            {
                float fx = (x + 0.5f) * sx - 0.5f;
                int x0 = Math.Clamp((int)MathF.Floor(fx), 0, src.Width - 1);
                int x1 = Math.Min(x0 + 1, src.Width - 1);
                float tx = Math.Clamp(fx - x0, 0, 1);
                for (int c = 0; c < 4; c++)
                {
                    float a = sp[(y0 * src.Width + x0) * 4 + c] * (1 - tx) + sp[(y0 * src.Width + x1) * 4 + c] * tx;
                    float b = sp[(y1 * src.Width + x0) * 4 + c] * (1 - tx) + sp[(y1 * src.Width + x1) * 4 + c] * tx;
                    dp[(y * w + x) * 4 + c] = (byte)Math.Clamp((int)MathF.Round(a * (1 - ty) + b * ty), 0, 255);
                }
            }
        }
        return dst;
    }

    /// <summary>Next mip level: 2x2 box filter (alpha-weighted colour so cut-out edges don't go dark).</summary>
    public RgbaImage HalfBox()
    {
        int w = Math.Max(1, Width / 2), h = Math.Max(1, Height / 2);
        var dst = new RgbaImage(w, h);
        var sp = Pixels; var dp = dst.Pixels;
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int r = 0, g = 0, b = 0, a = 0, wsum = 0, n = 0;
                for (int dy = 0; dy < 2; dy++)
                    for (int dx = 0; dx < 2; dx++)
                    {
                        int sx = Math.Min(x * 2 + dx, Width - 1), sy = Math.Min(y * 2 + dy, Height - 1);
                        int o = (sy * Width + sx) * 4;
                        int al = sp[o + 3] + 1;
                        r += sp[o] * al; g += sp[o + 1] * al; b += sp[o + 2] * al; wsum += al;
                        a += sp[o + 3]; n++;
                    }
                int d = (y * w + x) * 4;
                dp[d] = (byte)((r + wsum / 2) / wsum);
                dp[d + 1] = (byte)((g + wsum / 2) / wsum);
                dp[d + 2] = (byte)((b + wsum / 2) / wsum);
                dp[d + 3] = (byte)((a + n / 2) / n);
            }
        return dst;
    }

    /// <summary>Plain 2x2 average (for data textures such as normal maps).</summary>
    public RgbaImage HalfBoxLinear()
    {
        int w = Math.Max(1, Width / 2), h = Math.Max(1, Height / 2);
        var dst = new RgbaImage(w, h);
        var sp = Pixels; var dp = dst.Pixels;
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
                for (int c = 0; c < 4; c++)
                {
                    int s = 0;
                    for (int dy = 0; dy < 2; dy++)
                        for (int dx = 0; dx < 2; dx++)
                            s += sp[(Math.Min(y * 2 + dy, Height - 1) * Width + Math.Min(x * 2 + dx, Width - 1)) * 4 + c];
                    dp[(y * w + x) * 4 + c] = (byte)((s + 2) / 4);
                }
        return dst;
    }

    public RgbaImage Clone() => new(Width, Height, (byte[])Pixels.Clone());

    public void Sample(float u, float v, Span<byte> rgba)
    {
        // wrap addressing, nearest texel (used only for small lookups)
        u -= MathF.Floor(u); v -= MathF.Floor(v);
        int x = Math.Clamp((int)(u * Width), 0, Width - 1);
        int y = Math.Clamp((int)(v * Height), 0, Height - 1);
        Pixels.AsSpan((y * Width + x) * 4, 4).CopyTo(rgba);
    }
}
