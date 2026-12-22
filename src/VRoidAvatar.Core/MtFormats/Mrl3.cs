using VRoidAvatar.Util;

namespace VRoidAvatar.MtFormats;

public enum Mrl3ResourceKind { CBuffer = 0, Sampler = 1, Texture = 2 }

/// <summary>One entry of a material's resource list: a constant buffer, a sampler, or a texture slot.</summary>
public sealed class Mrl3Binding
{
    public byte KindByte;
    public byte[] Unknown = new byte[3];
    /// <summary>Bits 12..31: low 20 bits of the JAMCRC of the property name (e.g. "tAlbedoMap").</summary>
    public uint MapType;
    /// <summary>Texture slot: 1-based index into the file's texture list, 0 = none. Other kinds: kept as found.</summary>
    public uint TexIndex;
    public int Unknown2;

    public Mrl3ResourceKind Kind => (Mrl3ResourceKind)(KindByte & 0xF);
    public uint NameKey => MapType >> 12;
    public bool Is(string propertyName) => NameKey == JamCrc.PropertyKey(propertyName);
    public Mrl3Binding Clone() => new() { KindByte = KindByte, Unknown = (byte[])Unknown.Clone(), MapType = MapType, TexIndex = TexIndex, Unknown2 = Unknown2 };
}

public sealed class Mrl3Material
{
    // header (0x38 bytes). Only the name hash, shader ids, sizes and offset are understood; the rest is copied.
    public uint HeadId;
    public uint NameHash;
    public uint ShaderHash;
    public uint SkinId;
    public byte[] HeaderMiddle = new byte[2 + 9 + 1 + 15]; // unkn4, (floatArrayOffset written separately), unkn5..unkn7
    public int Unknown8;

    public List<Mrl3Binding> Bindings = new();
    /// <summary>Constant buffer contents, as found (one 16-byte aligned block per cbuffer binding, in order).</summary>
    public byte[] Parameters = Array.Empty<byte>();

    public Mrl3Material Clone() => new()
    {
        HeadId = HeadId, NameHash = NameHash, ShaderHash = ShaderHash, SkinId = SkinId,
        HeaderMiddle = (byte[])HeaderMiddle.Clone(), Unknown8 = Unknown8,
        Bindings = Bindings.Select(b => b.Clone()).ToList(), Parameters = (byte[])Parameters.Clone()
    };

    public IEnumerable<Mrl3Binding> Textures => Bindings.Where(b => b.Kind == Mrl3ResourceKind.Texture);
    public IEnumerable<Mrl3Binding> CBuffers => Bindings.Where(b => b.Kind == Mrl3ResourceKind.CBuffer);

    public bool HasCBuffer(string name) => CBuffers.Any(b => b.Is(name) || b.Is(name + "__disclosure"));

    public Mrl3Binding? Texture(string name) =>
        Textures.FirstOrDefault(b => b.Is(name) || b.Is(name + "__disclosure"));
}

/// <summary>
/// MT Framework material list (.mrl3) for MH World (and Iceborne). Layout after TheCrazyT's template and
/// AsteriskAmpersand's CrAs-T editor: header, texture path list (0x110 bytes each), material headers
/// (0x38 bytes each), then per material its resource bindings followed by its constant buffer data.
/// </summary>
public sealed class Mrl3File
{
    public const uint Magic = 0x4C524D; // "MRL\0"
    public const int TextureEntrySize = 0x110;
    public const int MaterialHeaderSize = 0x38;
    public const int BindingSize = 16;
    /// <summary>Type hash of rTexture entries in the texture list.</summary>
    public const uint DefaultTextureType = 0x241F5DEB;

    public static readonly byte[] IceborneSignature = { 12, 0, 0, 0, 80, 96, 132, 93, 0, 0, 0, 0 };

    public byte[] Signature = (byte[])IceborneSignature.Clone();
    public List<(uint TypeHash, byte[] Unknown, string Path)> Textures = new();
    public List<Mrl3Material> Materials = new();

    public static Mrl3File Read(byte[] data)
    {
        var r = new BinReader(data);
        if (r.U32() != Magic) throw new InvalidDataException("Not an mrl3 file");
        var f = new Mrl3File { Signature = r.Bytes(12) };
        int materialCount = (int)r.U32();
        int textureCount = (int)r.U32();
        long textureOffset = (long)r.U64();
        long materialOffset = (long)r.U64();
        r.Position = checked((int)textureOffset);
        for (int i = 0; i < textureCount; i++)
        {
            uint type = r.U32();
            var unk = r.Bytes(12);
            string path = r.FixedString(256);
            f.Textures.Add((type, unk, path));
        }
        r.Position = checked((int)materialOffset);
        var starts = new List<(Mrl3Material Mat, int Size, int BindingBytes, int Start)>();
        for (int i = 0; i < materialCount; i++)
        {
            var m = new Mrl3Material { HeadId = r.U32(), NameHash = r.U32(), ShaderHash = r.U32(), SkinId = r.U32() };
            int matSize = (int)r.U32();
            var unkn4 = r.Bytes(2);
            int floatArrayOffset = r.U8(); // in units of 8 bytes: size of the binding list
            var rest = r.Bytes(9 + 1 + 15);
            m.HeaderMiddle = unkn4.Concat(rest).ToArray();
            int start = (int)r.U32();
            m.Unknown8 = r.S32();
            starts.Add((m, matSize, floatArrayOffset * 8, start));
            f.Materials.Add(m);
        }
        foreach (var (m, size, bindingBytes, start) in starts)
        {
            if (start < 0 || start + size > data.Length || bindingBytes > size)
                throw new InvalidDataException("mrl3 material data is outside the file");
            var br = new BinReader(data, start);
            int count = bindingBytes / BindingSize;
            for (int i = 0; i < count; i++)
            {
                var b = new Mrl3Binding { KindByte = br.U8(), Unknown = br.Bytes(3), MapType = br.U32() };
                b.TexIndex = br.U32();
                b.Unknown2 = br.S32();
                m.Bindings.Add(b);
            }
            m.Parameters = data.AsSpan(start + bindingBytes, size - bindingBytes).ToArray();
        }
        return f;
    }

    /// <summary>Returns the texture path for a 1-based slot index, or null.</summary>
    public string? TexturePath(uint index) => index >= 1 && index <= Textures.Count ? Textures[(int)index - 1].Path : null;

    public byte[] Write()
    {
        var w = new BinWriter();
        w.U32(Magic);
        w.Bytes(Signature);
        w.U32((uint)Materials.Count);
        w.U32((uint)Textures.Count);
        int textureOffset = 0x28;
        w.U64((ulong)textureOffset);
        int materialOffset = textureOffset + Textures.Count * TextureEntrySize;
        w.U64((ulong)materialOffset);
        foreach (var (type, unk, path) in Textures)
        {
            w.U32(type);
            w.Bytes(unk.Length == 12 ? unk : new byte[12]);
            w.FixedString(path, 256);
        }
        // material blocks start after all headers, each 16-byte aligned
        int dataStart = materialOffset + Materials.Count * MaterialHeaderSize;
        int cursor = Align(dataStart, 16);
        var blocks = new List<(int Start, byte[] Bytes, int BindingUnits)>();
        foreach (var m in Materials)
        {
            var bw = new BinWriter();
            foreach (var b in m.Bindings)
            {
                bw.U8(b.KindByte); bw.Bytes(b.Unknown); bw.U32(b.MapType); bw.U32(b.TexIndex); bw.S32(b.Unknown2);
            }
            int bindingBytes = bw.Length;
            if (bindingBytes % 8 != 0) throw new InvalidOperationException("mrl3 binding list is not a multiple of 8 bytes");
            if (bindingBytes / 8 > 255) throw new InvalidOperationException("Too many resource bindings in one material");
            bw.Bytes(m.Parameters);
            var bytes = bw.ToArray();
            blocks.Add((cursor, bytes, bindingBytes / 8));
            cursor = Align(cursor + bytes.Length, 16);
        }
        for (int i = 0; i < Materials.Count; i++)
        {
            var m = Materials[i];
            w.U32(m.HeadId); w.U32(m.NameHash); w.U32(m.ShaderHash); w.U32(m.SkinId);
            w.U32((uint)blocks[i].Bytes.Length);
            w.Bytes(m.HeaderMiddle.AsSpan(0, 2));
            w.U8((byte)blocks[i].BindingUnits);
            w.Bytes(m.HeaderMiddle.AsSpan(2));
            w.U32((uint)blocks[i].Start);
            w.S32(m.Unknown8);
        }
        foreach (var (start, bytes, _) in blocks)
        {
            w.PadTo(start);
            w.Bytes(bytes);
        }
        w.AlignTo(16);
        return w.ToArray();
    }

    private static int Align(int v, int a) => (v + a - 1) / a * a;
}
