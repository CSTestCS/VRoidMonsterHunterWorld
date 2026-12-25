using VRoidAvatar.Imaging;
using VRoidAvatar.Util;

namespace VRoidAvatar.MtFormats;

/// <summary>
/// Where the fields of a MH World .tex header are. The defaults are the commonly documented layout
/// ("TEX\0", version 0x10, header 0xC0 bytes followed by a 64-bit offset per mip level). Because no
/// official specification exists, <see cref="TexFile.Learn"/> re-derives the layout from textures the game
/// itself loads and the writer then copies that layout (and every unknown header byte) from a real
/// game texture of the same pixel format.
/// </summary>
public sealed class TexLayout
{
    public int HeaderSize = 0xC0;
    public int MipCountOffset = 0x14;
    public int WidthOffset = 0x18;
    public int HeightOffset = 0x1C;
    public int ImageCountOffset = 0x20;
    public int FormatOffset = 0x24;
    public bool Learned;

    public static TexLayout Default => new();
}

/// <summary>Facts about one texture the game loaded (kept in the template library).</summary>
public sealed class TexInfo
{
    public string Path = "";
    public int Width, Height, Mips, Images;
    public uint FormatCode;
    /// <summary>Bytes per pixel of the top mip measured from the offset table (0.5, 1, 4, ...).</summary>
    public double BytesPerPixel;
    public byte[] Header = Array.Empty<byte>();
}

public static class TexFile
{
    public const uint Magic = 0x584554; // "TEX\0"

    /// <summary>
    /// Format codes for MH World textures as listed by the community converters. Any code seen on a
    /// captured game texture overrides this table (see <see cref="FormatTable.Learn"/>).
    /// </summary>
    public static readonly Dictionary<PixelFormat, (uint Linear, uint Srgb)> DefaultCodes = new()
    {
        [PixelFormat.Rgba8] = (7, 9),
        [PixelFormat.Bc1] = (22, 23),
        [PixelFormat.Bc4] = (24, 24),
        [PixelFormat.Bc5] = (26, 26),
        [PixelFormat.Bc7] = (29, 30),
    };

    /// <summary>Derives the header layout from a real texture file; null if the file does not look like one.</summary>
    public static (TexLayout Layout, TexInfo Info)? Learn(byte[] file, string path = "")
    {
        if (file.Length < 0x40 || (BinReader.PeekU32(file, 0) & 0xFFFFFF) != Magic) return null;
        // find (header size H, mip count field) such that the first 64-bit offset at H == H + 8 * mips * images
        foreach (int h in new[] { 0xC0 }.Concat(Enumerable.Range(4, 60).Select(i => i * 8)).Distinct())
        {
            if (h + 8 > file.Length) continue;
            ulong first = BinReader.PeekU64(file, h);
            for (int mo = 8; mo + 4 <= Math.Min(h, 0x80); mo += 4)
            {
                uint mips = BinReader.PeekU32(file, mo);
                if (mips < 1 || mips > 16) continue;
                foreach (int imgOff in new[] { -1, mo + 12 })
                {
                    uint images = imgOff >= 0 && imgOff + 4 <= h ? BinReader.PeekU32(file, imgOff) : 1;
                    if (images < 1 || images > 6) continue;
                    if (first != (ulong)(h + 8 * mips * images)) continue;
                    // width / height follow the mip count in every known layout
                    int wo = mo + 4, ho = mo + 8;
                    uint w = BinReader.PeekU32(file, wo), hh = BinReader.PeekU32(file, ho);
                    if (w < 1 || hh < 1 || w > 16384 || hh > 16384) continue;
                    long mip0 = mips > 1 ? (long)BinReader.PeekU64(file, h + 8) - (long)first : file.Length - (long)first;
                    if (mip0 <= 0) continue;
                    double bpp = (double)mip0 / ((long)w * hh);
                    // block formats round up to 4x4; accept anything close to a known rate
                    if (!new[] { 0.5, 1.0, 2.0, 4.0, 8.0, 16.0 }.Any(r => Math.Abs(bpp - r) / r < 0.30)) continue;
                    var layout = new TexLayout
                    {
                        HeaderSize = h, MipCountOffset = mo, WidthOffset = wo, HeightOffset = ho,
                        ImageCountOffset = imgOff >= 0 ? imgOff : mo + 12, FormatOffset = mo + 16, Learned = true
                    };
                    var info = new TexInfo
                    {
                        Path = path, Width = (int)w, Height = (int)hh, Mips = (int)mips, Images = (int)images,
                        FormatCode = BinReader.PeekU32(file, layout.FormatOffset), BytesPerPixel = bpp,
                        Header = file.AsSpan(0, h).ToArray()
                    };
                    return (layout, info);
                }
            }
        }
        return null;
    }

    /// <summary>Writes a texture: a header (copied from <paramref name="template"/> when given), the mip offsets, the mips.</summary>
    public static byte[] Write(RgbaImage top, PixelFormat format, uint formatCode, bool linearMips, TexLayout layout, byte[]? templateHeader)
    {
        var mips = new List<RgbaImage> { top };
        while (mips[^1].Width > 1 || mips[^1].Height > 1)
            mips.Add(linearMips ? mips[^1].HalfBoxLinear() : mips[^1].HalfBox());

        var w = new BinWriter();
        var header = new byte[layout.HeaderSize];
        if (templateHeader != null && templateHeader.Length >= layout.HeaderSize)
            Array.Copy(templateHeader, header, layout.HeaderSize);
        else
            WriteDefaultHeader(header);
        w.Bytes(header);
        w.PatchU32(layout.MipCountOffset, (uint)mips.Count);
        w.PatchU32(layout.WidthOffset, (uint)top.Width);
        w.PatchU32(layout.HeightOffset, (uint)top.Height);
        w.PatchU32(layout.ImageCountOffset, 1);
        w.PatchU32(layout.FormatOffset, formatCode);

        var encoded = mips.Select(m => BlockCompression.Encode(m, format)).ToList();
        long offset = layout.HeaderSize + 8L * mips.Count;
        foreach (var e in encoded) { w.U64((ulong)offset); offset += e.Length; }
        foreach (var e in encoded) w.Bytes(e);
        return w.ToArray();
    }

    /// <summary>The documented MH World header for a plain 2D texture (used only when no game texture was captured).</summary>
    private static void WriteDefaultHeader(byte[] h)
    {
        void U32(int at, uint v) => BitConverter.TryWriteBytes(h.AsSpan(at), v);
        U32(0x00, Magic);
        U32(0x04, 0x10);    // version
        U32(0x10, 0);       // type
        U32(0x28, 1);
        U32(0x38, 0xFFFFFFFF);
        // 0x40..0xBF: cube-map factors and flags, zero for ordinary textures
    }
}

/// <summary>
/// Format code per pixel format, starting from <see cref="TexFile.DefaultCodes"/> and corrected by what the
/// game's own textures use. A code is only trusted if its measured bytes per pixel match the format.
/// </summary>
public sealed class FormatTable
{
    public readonly Dictionary<(PixelFormat, bool Srgb), uint> Codes = new();
    public readonly Dictionary<(PixelFormat, bool Srgb), byte[]> Headers = new();
    public TexLayout Layout = TexLayout.Default;
    public readonly List<string> Notes = new();

    public FormatTable()
    {
        foreach (var (f, (lin, srgb)) in TexFile.DefaultCodes)
        {
            Codes[(f, false)] = lin;
            Codes[(f, true)] = srgb;
        }
    }

    public uint Code(PixelFormat f, bool srgb) => Codes[(f, srgb)];

    /// <summary>
    /// A header copied from one of the game's textures: the one of the same kind when known, else any captured one
    /// (the mod patches size, mip count and format into it). The documented default header is not accepted by
    /// the game, so it is used only when no texture was captured at all.
    /// </summary>
    public byte[]? Header(PixelFormat f, bool srgb) =>
        Headers.TryGetValue((f, srgb), out var h) ? h
        : Headers.TryGetValue((f, !srgb), out h) ? h
        : AnyHeader;

    /// <summary>The header of any captured game texture of a plain 2D type (kept even when its format is not used).</summary>
    public byte[]? AnyHeader;

    private static double Rate(PixelFormat f) => f switch
    {
        PixelFormat.Bc1 or PixelFormat.Bc4 => 0.5, PixelFormat.Bc5 or PixelFormat.Bc7 => 1.0, _ => 4.0
    };

    /// <summary>
    /// Learns from a captured texture. The map suffix tells what the game stores in it:
    /// _BML/_BM (colour, sRGB), _NM (normal map), _RMT (roughness/metal/translucency, linear).
    /// </summary>
    public void Learn(TexLayout layout, TexInfo info)
    {
        if (layout.Learned) Layout = layout;
        if (info.Images == 1) AnyHeader ??= info.Header;
        string name = Path.GetFileName(info.Path).ToUpperInvariant();
        (PixelFormat F, bool Srgb)? key = null;
        if (name.EndsWith("_BML") || name.EndsWith("_BM")) key = (PixelFormat.Bc7, true);
        else if (name.EndsWith("_NM")) key = (PixelFormat.Bc5, false);
        else if (name.EndsWith("_RMT")) key = (PixelFormat.Bc7, false);
        if (key == null) return;
        // a 1 byte/px colour map is BC7; 0.5 byte/px would be BC1 (BC4 for single-channel)
        var k = key.Value;
        if (Math.Abs(info.BytesPerPixel - Rate(k.F)) / Rate(k.F) > 0.3)
        {
            Notes.Add($"{info.Path}: {info.BytesPerPixel:0.##} bytes/pixel (format code {info.FormatCode}); not used as a template");
            return;
        }
        if (Codes[k] != info.FormatCode)
            Notes.Add($"Format code for {k.F}{(k.Srgb ? " sRGB" : "")} learned from {info.Path}: {info.FormatCode} (default was {Codes[k]})");
        Codes[k] = info.FormatCode;
        Headers[k] = info.Header;
    }
}
