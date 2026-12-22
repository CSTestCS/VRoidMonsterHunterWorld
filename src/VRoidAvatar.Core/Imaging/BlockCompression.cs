namespace VRoidAvatar.Imaging;

/// <summary>Pixel formats the avatar's textures can be written in. The game's own textures decide which is used
/// for which map (learned from the captured game files, see <see cref="MtFormats.TexFile"/>).</summary>
public enum PixelFormat
{
    Rgba8,
    Bc1,
    Bc4,
    Bc5,
    Bc7
}

/// <summary>Small, dependency-free block compressors: BC1, BC4, BC5 and BC7 (mode 6).</summary>
public static class BlockCompression
{
    public static int BlockBytes(PixelFormat f) => f switch
    {
        PixelFormat.Bc1 or PixelFormat.Bc4 => 8,
        PixelFormat.Bc5 or PixelFormat.Bc7 => 16,
        _ => 0
    };

    public static int SurfaceSize(PixelFormat f, int w, int h) => f == PixelFormat.Rgba8
        ? w * h * 4
        : ((w + 3) / 4) * ((h + 3) / 4) * BlockBytes(f);

    public static byte[] Encode(RgbaImage img, PixelFormat f)
    {
        if (f == PixelFormat.Rgba8) return (byte[])img.Pixels.Clone();
        int bw = (img.Width + 3) / 4, bh = (img.Height + 3) / 4;
        int bb = BlockBytes(f);
        var output = new byte[bw * bh * bb];
        System.Threading.Tasks.Parallel.For(0, bh, by =>
        {
            Span<byte> block = stackalloc byte[64];
            for (int bx = 0; bx < bw; bx++)
            {
                for (int y = 0; y < 4; y++)
                    for (int x = 0; x < 4; x++)
                    {
                        int sx = Math.Min(bx * 4 + x, img.Width - 1), sy = Math.Min(by * 4 + y, img.Height - 1);
                        img.Pixels.AsSpan((sy * img.Width + sx) * 4, 4).CopyTo(block.Slice((y * 4 + x) * 4));
                    }
                var dst = output.AsSpan((by * bw + bx) * bb, bb);
                switch (f)
                {
                    case PixelFormat.Bc1: EncodeBc1(block, dst); break;
                    case PixelFormat.Bc4: EncodeBc4(block, 0, dst); break;
                    case PixelFormat.Bc5: EncodeBc4(block, 0, dst.Slice(0, 8)); EncodeBc4(block, 1, dst.Slice(8, 8)); break;
                    case PixelFormat.Bc7: EncodeBc7Mode6(block, dst); break;
                }
            }
        });
        return output;
    }

    // ---- BC4 / BC5 ----------------------------------------------------------------------------

    private static void EncodeBc4(ReadOnlySpan<byte> block, int channel, Span<byte> dst)
    {
        int lo = 255, hi = 0;
        for (int i = 0; i < 16; i++) { int v = block[i * 4 + channel]; lo = Math.Min(lo, v); hi = Math.Max(hi, v); }
        dst.Clear();
        dst[0] = (byte)hi; dst[1] = (byte)lo;
        if (hi == lo) return; // all indices 0 -> hi
        ulong bits = 0;
        for (int i = 0; i < 16; i++)
        {
            int v = block[i * 4 + channel];
            int t = (int)MathF.Round((hi - v) * 7f / (hi - lo)); // 0 = hi .. 7 = lo
            int code = t == 0 ? 0 : t == 7 ? 1 : t + 1;
            bits |= (ulong)code << (3 * i);
        }
        for (int i = 0; i < 6; i++) dst[2 + i] = (byte)(bits >> (8 * i));
    }

    public static void DecodeBc4(ReadOnlySpan<byte> src, Span<byte> out16)
    {
        int r0 = src[0], r1 = src[1];
        Span<int> pal = stackalloc int[8];
        pal[0] = r0; pal[1] = r1;
        if (r0 > r1) for (int i = 1; i < 7; i++) pal[i + 1] = ((7 - i) * r0 + i * r1) / 7;
        else { for (int i = 1; i < 5; i++) pal[i + 1] = ((5 - i) * r0 + i * r1) / 5; pal[6] = 0; pal[7] = 255; }
        ulong bits = 0;
        for (int i = 0; i < 6; i++) bits |= (ulong)src[2 + i] << (8 * i);
        for (int i = 0; i < 16; i++) out16[i] = (byte)pal[(int)((bits >> (3 * i)) & 7)];
    }

    // ---- BC1 ----------------------------------------------------------------------------------

    private static ushort To565(int r, int g, int b) => (ushort)(((r * 31 + 127) / 255 << 11) | ((g * 63 + 127) / 255 << 5) | ((b * 31 + 127) / 255));

    private static void From565(ushort c, out int r, out int g, out int b)
    {
        r = ((c >> 11) & 31) * 255 / 31; g = ((c >> 5) & 63) * 255 / 63; b = (c & 31) * 255 / 31;
    }

    private static void EncodeBc1(ReadOnlySpan<byte> block, Span<byte> dst)
    {
        PrincipalEndpoints(block, 3, out var e0, out var e1);
        ushort c0 = To565(e0[0], e0[1], e0[2]), c1 = To565(e1[0], e1[1], e1[2]);
        if (c0 < c1) (c0, c1) = (c1, c0);
        dst.Clear();
        dst[0] = (byte)c0; dst[1] = (byte)(c0 >> 8); dst[2] = (byte)c1; dst[3] = (byte)(c1 >> 8);
        if (c0 == c1) return;
        From565(c0, out int r0, out int g0, out int b0);
        From565(c1, out int r1, out int g1, out int b1);
        Span<int> pal = stackalloc int[12] { r0, g0, b0, r1, g1, b1, (2 * r0 + r1) / 3, (2 * g0 + g1) / 3, (2 * b0 + b1) / 3, (r0 + 2 * r1) / 3, (g0 + 2 * g1) / 3, (b0 + 2 * b1) / 3 };
        uint idx = 0;
        for (int i = 0; i < 16; i++)
        {
            int best = 0, bestD = int.MaxValue;
            for (int p = 0; p < 4; p++)
            {
                int dr = block[i * 4] - pal[p * 3], dg = block[i * 4 + 1] - pal[p * 3 + 1], db = block[i * 4 + 2] - pal[p * 3 + 2];
                int d = dr * dr + dg * dg + db * db;
                if (d < bestD) { bestD = d; best = p; }
            }
            idx |= (uint)best << (2 * i);
        }
        dst[4] = (byte)idx; dst[5] = (byte)(idx >> 8); dst[6] = (byte)(idx >> 16); dst[7] = (byte)(idx >> 24);
    }

    // ---- BC7 mode 6 ---------------------------------------------------------------------------

    private static readonly int[] Weights4 = { 0, 4, 9, 13, 17, 21, 26, 30, 34, 38, 43, 47, 51, 55, 60, 64 };

    /// <summary>Endpoints along the principal axis of the block's colours (first <paramref name="channels"/> channels).</summary>
    private static void PrincipalEndpoints(ReadOnlySpan<byte> block, int channels, out int[] e0, out int[] e1)
    {
        Span<float> mean = stackalloc float[4];
        for (int i = 0; i < 16; i++) for (int c = 0; c < channels; c++) mean[c] += block[i * 4 + c];
        for (int c = 0; c < channels; c++) mean[c] /= 16f;
        Span<float> cov = stackalloc float[16];
        for (int i = 0; i < 16; i++)
            for (int a = 0; a < channels; a++)
                for (int b = 0; b < channels; b++)
                    cov[a * 4 + b] += (block[i * 4 + a] - mean[a]) * (block[i * 4 + b] - mean[b]);
        // power iteration
        // start from the covariance row of the channel that varies most: a fixed start such as (1,1,1,1) is
        // orthogonal to the axis when channels are anti-correlated, and the iteration would collapse
        Span<float> axis = stackalloc float[4] { 0.5f, 0.5f, 0.5f, 0.5f };
        int maxC = 0;
        for (int c = 1; c < channels; c++) if (cov[c * 4 + c] > cov[maxC * 4 + maxC]) maxC = c;
        if (cov[maxC * 4 + maxC] > 1e-6f)
        {
            float l = 0;
            for (int c = 0; c < channels; c++) { axis[c] = cov[maxC * 4 + c]; l += axis[c] * axis[c]; }
            l = MathF.Sqrt(l);
            for (int c = 0; c < channels; c++) axis[c] /= l;
        }
        Span<float> n = stackalloc float[4];
        for (int it = 0; it < 8; it++)
        {
            n.Clear();
            for (int a = 0; a < channels; a++) for (int b = 0; b < channels; b++) n[a] += cov[a * 4 + b] * axis[b];
            float len = 0;
            for (int a = 0; a < channels; a++) len += n[a] * n[a];
            len = MathF.Sqrt(len);
            if (len < 1e-6f) break;
            for (int a = 0; a < channels; a++) axis[a] = n[a] / len;
        }
        float tmin = float.MaxValue, tmax = float.MinValue;
        for (int i = 0; i < 16; i++)
        {
            float t = 0;
            for (int c = 0; c < channels; c++) t += (block[i * 4 + c] - mean[c]) * axis[c];
            tmin = Math.Min(tmin, t); tmax = Math.Max(tmax, t);
        }
        e0 = new int[4]; e1 = new int[4];
        for (int c = 0; c < 4; c++)
        {
            if (c < channels)
            {
                e0[c] = Math.Clamp((int)MathF.Round(mean[c] + axis[c] * tmin), 0, 255);
                e1[c] = Math.Clamp((int)MathF.Round(mean[c] + axis[c] * tmax), 0, 255);
            }
            else { e0[c] = e1[c] = 255; }
        }
    }

    private static void EncodeBc7Mode6(ReadOnlySpan<byte> block, Span<byte> dst)
    {
        PrincipalEndpoints(block, 4, out var a, out var b);
        Span<int> bestIdx = stackalloc int[16];
        Span<int> idx = stackalloc int[16];
        Span<int> q0 = stackalloc int[4]; Span<int> q1 = stackalloc int[4];
        Span<int> bq0 = stackalloc int[4]; Span<int> bq1 = stackalloc int[4];
        long bestErr = long.MaxValue; int bp0 = 0, bp1 = 0;

        Span<float> axBuf = stackalloc float[4]; Span<float> bxBuf = stackalloc float[4];
        // try each p-bit combination, then refine the endpoints once by least squares
        for (int pass = 0; pass < 2; pass++)
        {
            for (int p0 = 0; p0 < 2; p0++)
                for (int p1 = 0; p1 < 2; p1++)
                {
                    for (int c = 0; c < 4; c++)
                    {
                        q0[c] = Math.Clamp((a[c] - p0 + 1) >> 1, 0, 127);
                        q1[c] = Math.Clamp((b[c] - p1 + 1) >> 1, 0, 127);
                    }
                    long err = AssignIndices(block, q0, q1, p0, p1, idx);
                    if (err < bestErr)
                    {
                        bestErr = err; bp0 = p0; bp1 = p1;
                        q0.CopyTo(bq0); q1.CopyTo(bq1); idx.CopyTo(bestIdx);
                    }
                }
            if (pass == 1 || bestErr == 0) break;
            // least-squares endpoint fit for the chosen indices
            float aa = 0, ab = 0, bb = 0;
            Span<float> ax = axBuf; Span<float> bx = bxBuf; ax.Clear(); bx.Clear();
            for (int i = 0; i < 16; i++)
            {
                float w = Weights4[bestIdx[i]] / 64f, iw = 1 - w;
                aa += iw * iw; ab += iw * w; bb += w * w;
                for (int c = 0; c < 4; c++) { ax[c] += iw * block[i * 4 + c]; bx[c] += w * block[i * 4 + c]; }
            }
            float det = aa * bb - ab * ab;
            if (MathF.Abs(det) < 1e-6f) break;
            for (int c = 0; c < 4; c++)
            {
                a[c] = Math.Clamp((int)MathF.Round((ax[c] * bb - bx[c] * ab) / det), 0, 255);
                b[c] = Math.Clamp((int)MathF.Round((bx[c] * aa - ax[c] * ab) / det), 0, 255);
            }
        }

        // anchor index (pixel 0) must have its top bit clear: swap endpoints if needed
        if (bestIdx[0] >= 8)
        {
            for (int c = 0; c < 4; c++) (bq0[c], bq1[c]) = (bq1[c], bq0[c]);
            (bp0, bp1) = (bp1, bp0);
            for (int i = 0; i < 16; i++) bestIdx[i] = 15 - bestIdx[i];
        }

        dst.Clear();
        int bit = 0;
        PutBits(dst, ref bit, 1 << 6, 7); // mode 6
        for (int c = 0; c < 4; c++) { PutBits(dst, ref bit, bq0[c], 7); PutBits(dst, ref bit, bq1[c], 7); }
        PutBits(dst, ref bit, bp0, 1); PutBits(dst, ref bit, bp1, 1);
        PutBits(dst, ref bit, bestIdx[0], 3);
        for (int i = 1; i < 16; i++) PutBits(dst, ref bit, bestIdx[i], 4);
    }

    private static void PutBits(Span<byte> dst, ref int bit, int value, int count)
    {
        for (int i = 0; i < count; i++, bit++)
            if (((value >> i) & 1) != 0) dst[bit >> 3] |= (byte)(1 << (bit & 7));
    }

    private static int GetBits(ReadOnlySpan<byte> src, ref int bit, int count)
    {
        int v = 0;
        for (int i = 0; i < count; i++, bit++) v |= ((src[bit >> 3] >> (bit & 7)) & 1) << i;
        return v;
    }

    private static long AssignIndices(ReadOnlySpan<byte> block, ReadOnlySpan<int> q0, ReadOnlySpan<int> q1, int p0, int p1, Span<int> idx)
    {
        Span<int> e0 = stackalloc int[4]; Span<int> e1 = stackalloc int[4];
        for (int c = 0; c < 4; c++) { e0[c] = (q0[c] << 1) | p0; e1[c] = (q1[c] << 1) | p1; }
        Span<int> pal = stackalloc int[64];
        for (int k = 0; k < 16; k++)
            for (int c = 0; c < 4; c++)
                pal[k * 4 + c] = ((64 - Weights4[k]) * e0[c] + Weights4[k] * e1[c] + 32) >> 6;
        long total = 0;
        for (int i = 0; i < 16; i++)
        {
            int best = 0; long bestD = long.MaxValue;
            for (int k = 0; k < 16; k++)
            {
                long d = 0;
                for (int c = 0; c < 4; c++) { int dd = block[i * 4 + c] - pal[k * 4 + c]; d += dd * dd; }
                if (d < bestD) { bestD = d; best = k; }
            }
            idx[i] = best; total += bestD;
        }
        return total;
    }

    /// <summary>Decoder for mode-6 blocks (used by the tests to check the encoder).</summary>
    public static void DecodeBc7Mode6(ReadOnlySpan<byte> src, Span<byte> out64)
    {
        int bit = 0;
        if (GetBits(src, ref bit, 7) != 1 << 6) throw new InvalidDataException("Not a BC7 mode 6 block");
        Span<int> e0 = stackalloc int[4]; Span<int> e1 = stackalloc int[4];
        for (int c = 0; c < 4; c++) { e0[c] = GetBits(src, ref bit, 7); e1[c] = GetBits(src, ref bit, 7); }
        int p0 = GetBits(src, ref bit, 1), p1 = GetBits(src, ref bit, 1);
        for (int c = 0; c < 4; c++) { e0[c] = (e0[c] << 1) | p0; e1[c] = (e1[c] << 1) | p1; }
        for (int i = 0; i < 16; i++)
        {
            int k = GetBits(src, ref bit, i == 0 ? 3 : 4);
            for (int c = 0; c < 4; c++)
                out64[i * 4 + c] = (byte)(((64 - Weights4[k]) * e0[c] + Weights4[k] * e1[c] + 32) >> 6);
        }
    }
}
