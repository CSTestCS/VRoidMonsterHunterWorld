using System.Numerics;
using VRoidAvatar.Util;

namespace VRoidAvatar.MtFormats;

/// <summary>One node of a mod3 skeleton.</summary>
public sealed class Mod3Bone
{
    /// <summary>Bone function id: how the game's animations and physics address the bone (0 root, 1 waist, ...).</summary>
    public short Function;
    public byte Parent = 255;
    /// <summary>Symmetric partner (left/right) skeleton index, 255 if none.</summary>
    public byte Symmetry = 255;
    public float Unknown;
    public float Length;
    public Vector3 Position; // relative to the parent
    /// <summary>Transform relative to the parent (row-vector convention).</summary>
    public Matrix4x4 Local = Matrix4x4.Identity;
    /// <summary>Inverse of the bone's rest world transform.</summary>
    public Matrix4x4 InverseWorld = Matrix4x4.Identity;

    public Matrix4x4 World
    {
        get { Matrix4x4.Invert(InverseWorld, out var w); return w; }
    }

    public Mod3Bone Clone() => (Mod3Bone)MemberwiseClone();
}

/// <summary>Per-mesh-part flags copied from game models.</summary>
public sealed class Mod3MeshFlags
{
    public ushort ShadowCast = 0x13;
    public ushort VisibleCondition;
    public int Lod = 0xFFFF;
    public ushort WeightDynamics = 25;
    public byte Unknown3;
    public ushort UnknownIndex;
    public short MapData0 = -1, MapData1 = -1;
    public int IntUnknown;
    public Mod3MeshFlags Clone() => (Mod3MeshFlags)MemberwiseClone();
}

public sealed class Mod3BoundingBox
{
    public int Bone;
    public Vector3 Center;
    public float Radius;
    public Vector4 Min, Max;
    public Matrix4x4 Obb = Matrix4x4.Identity;
    public Vector4 ObbExtent;
}

/// <summary>A skinned mesh part as written (IASkin4wt1UV / IASkin8wt1UV vertex layouts).</summary>
public sealed class Mod3MeshPart
{
    public int Material;
    public Mod3MeshFlags Flags = new();
    public Vector3[] Positions = Array.Empty<Vector3>();
    public Vector3[] Normals = Array.Empty<Vector3>();
    public Vector4[] Tangents = Array.Empty<Vector4>();
    public Vector2[] Uvs = Array.Empty<Vector2>();
    /// <summary>Influences per vertex (4 or 8): skeleton indices and weights (descending).</summary>
    public int InfluenceCount = 4;
    public byte[] BoneIds = Array.Empty<byte>();
    public float[] Weights = Array.Empty<float>();
    public ushort[] Indices = Array.Empty<ushort>();
    public List<Mod3BoundingBox> Boxes = new();
}

/// <summary>Raw mesh header as found in a game file (for copying flags).</summary>
public sealed class Mod3MeshHeaderInfo
{
    public Mod3MeshFlags Flags = new();
    public int VertexCount;
    public uint BlockType;
    public byte BlockSize;
    public int Material;
}

/// <summary>
/// MT Framework model (.mod3, version 237) as used by Monster Hunter: World. The layout follows the
/// community specification (AsteriskAmpersand's Mod3 importer, TheCrazyT's templates). Reading keeps every
/// section the converter does not understand (header segments, group data, trailing data) so a new model can
/// reuse a game model's values verbatim.
/// </summary>
public sealed class Mod3File
{
    public const uint Magic = 0x444F4D; // "MOD\0"
    public const byte Version = 237;
    public const int BoneMapSize = 512;
    public const uint BlockSkin4wt1UV = 0xF637401C;
    public const uint BlockSkin8wt1UV = 0x81F58067;

    public static readonly Dictionary<uint, (string Name, int Uvs, int Weights, bool Colour)> BlockTypes = new()
    {
        [0xA756F2F9] = ("IANonSkin1UV", 1, 0, false),
        [0xA5104CA0] = ("IANonSkin2UV", 2, 0, false),
        [0xC3AC03A1] = ("IANonSkin3UVColor", 3, 0, true),
        [0xC9690AB8] = ("IANonSkin4UVColor", 4, 0, true),
        [0x818904DC] = ("IANonSkin1UVColor", 1, 0, true),
        [0x0F06033F] = ("IANonSkin2UVColor", 2, 0, true),
        [0xF637401C] = ("IASkin4wt1UV", 1, 4, false),
        [0xF471FE45] = ("IASkin4wt2UV", 2, 4, false),
        [0x3C730760] = ("IASkin4wt1UVColor", 1, 4, true),
        [0xB2FC0083] = ("IASkin4wt2UVColor", 2, 4, true),
        [0x81F58067] = ("IASkin8wt1UV", 1, 8, false),
        [0x83B33E3E] = ("IASkin8wt2UV", 2, 8, false),
        [0x366995A7] = ("IASkin8wt1UVColor", 1, 8, true),
        [0xB8E69244] = ("IASkin8wt2UVColor", 2, 8, true),
    };

    public static int BlockSizeOf(uint blockType)
    {
        var b = BlockTypes[blockType];
        int size = 12 + 4 + 4 + 4 * b.Uvs;
        if (b.Weights == 4) size += 4 + 4;
        if (b.Weights == 8) size += 8 + 8;
        if (b.Colour) size += 4;
        return size;
    }

    // header values kept from a source file
    public Vector3 BoundCenter;
    public float BoundRadius;
    public Vector4 BoundMin, BoundMax;
    public byte[] FloatSegment = DefaultFloatSegment();
    public byte[] ByteSegment = new byte[64];
    public uint VertexIds;
    public ulong CreationDate;
    public byte[] GroupData = Array.Empty<byte>(); // groupCount * 32 bytes
    public int GroupCount;
    public byte[] Trailing = Array.Empty<byte>();

    public List<Mod3Bone> Bones = new();
    public byte[] BoneMap = Enumerable.Repeat((byte)255, BoneMapSize).ToArray();
    public List<string> Materials = new();
    public List<Mod3MeshHeaderInfo> MeshHeaders = new(); // read only
    public List<Mod3MeshPart> Meshes = new(); // written; filled on read for skinned 1-UV layouts

    public const int HeaderSize = 4 + 1 + 1 + 2 + 2 + 2 + 4 + 4 + 4 + 4 + 4 + 8 + 8 + 8 * 8; // 112
    public const int BoundsSize = 48;
    public const int FloatSegmentSize = 96;
    public const int ByteSegmentSize = 64;
    public const int FullHeaderSize = HeaderSize + BoundsSize + FloatSegmentSize + ByteSegmentSize; // 320
    public const int MeshHeaderSize = 80;
    public const int BoxSize = 4 + 12 + 12 + 4 + 16 + 16 + 64 + 16; // 144

    private static byte[] DefaultFloatSegment()
    {
        // editor clipping distance, (1,5), 2x [0,1,1,1,1,1,1,1], 1, LOD distances 360 60 20 10 10
        var w = new BinWriter();
        w.F32(1000f); w.S16(1); w.S16(5);
        for (int k = 0; k < 2; k++) { w.F32(0); for (int i = 0; i < 7; i++) w.F32(1); }
        w.S32(1);
        foreach (var d in new[] { 360f, 60f, 20f, 10f, 10f }) w.F32(d);
        return w.ToArray();
    }

    public Mod3Bone? ByFunction(int function) => Bones.FirstOrDefault(b => b.Function == function);

    public int IndexOfFunction(int function) => Bones.FindIndex(b => b.Function == function);

    // ---- reading ------------------------------------------------------------------------------

    public static Mod3File Read(byte[] data)
    {
        var r = new BinReader(data);
        uint magic = r.U32();
        if ((magic & 0xFFFFFF) != Magic) throw new InvalidDataException("Not a mod3 file");
        byte version = r.U8(); r.U8();
        if (version != Version) throw new InvalidDataException($"mod3 version {version} (expected {Version}: Monster Hunter World)");
        var m = new Mod3File();
        int boneCount = r.U16(), meshCount = r.U16(), materialCount = r.U16();
        r.S32(); r.S32(); // vertex count, face count
        m.VertexIds = r.U32();
        r.U32(); r.U32(); // vertex buffer size, second buffer size
        m.GroupCount = (int)r.U64();
        m.CreationDate = r.U64();
        long boneOffset = (long)r.U64(), groupOffset = (long)r.U64(), materialOffset = (long)r.U64();
        long meshOffset = (long)r.U64(), vertexOffset = (long)r.U64(), facesOffset = (long)r.U64();
        long trailOffset = (long)r.U64(); r.U64();
        m.BoundCenter = r.Vec3(); m.BoundRadius = r.F32();
        m.BoundMin = new Vector4(r.F32(), r.F32(), r.F32(), r.F32());
        m.BoundMax = new Vector4(r.F32(), r.F32(), r.F32(), r.F32());
        m.FloatSegment = r.Bytes(FloatSegmentSize);
        m.ByteSegment = r.Bytes(ByteSegmentSize);

        if (boneCount > 0)
        {
            r.Position = checked((int)boneOffset);
            for (int i = 0; i < boneCount; i++)
            {
                var b = new Mod3Bone
                {
                    Function = r.S16(), Parent = r.U8(), Symmetry = r.U8(), Unknown = r.F32(), Length = r.F32(), Position = r.Vec3()
                };
                m.Bones.Add(b);
            }
            foreach (var b in m.Bones) b.Local = r.Matrix();
            foreach (var b in m.Bones) b.InverseWorld = r.Matrix();
            m.BoneMap = r.Bytes(BoneMapSize);
        }
        if (m.GroupCount > 0 && groupOffset > 0)
        {
            r.Position = checked((int)groupOffset);
            m.GroupData = r.Bytes(m.GroupCount * 32);
        }
        r.Position = checked((int)materialOffset);
        for (int i = 0; i < materialCount; i++) m.Materials.Add(r.FixedString(128));

        r.Position = checked((int)meshOffset);
        for (int i = 0; i < meshCount; i++)
        {
            int start = r.Position;
            var f = new Mod3MeshFlags { ShadowCast = r.U16() };
            int vcount = r.U16();
            f.VisibleCondition = r.U16();
            int material = r.U16();
            f.Lod = r.S32();
            f.WeightDynamics = r.U16();
            byte blockSize = r.U8();
            f.Unknown3 = r.U8();
            uint vSub = r.U32(), vOff = r.U32();
            uint blockType = r.U32();
            uint faceOff = r.U32(), faceCount = r.U32(), vBase = r.U32();
            r.U8(); r.U8(); // null, box count
            f.UnknownIndex = r.U16();
            r.U16(); r.U16(); // vertex sub mirror, vertex index sub
            f.MapData0 = r.S16(); f.MapData1 = r.S16();
            r.S32();
            f.IntUnknown = r.S32();
            r.Position = start + MeshHeaderSize;
            m.MeshHeaders.Add(new Mod3MeshHeaderInfo { Flags = f, VertexCount = vcount, BlockType = blockType, BlockSize = blockSize, Material = material });
            if (blockType is BlockSkin4wt1UV or BlockSkin8wt1UV)
            {
                try
                {
                    long at = vertexOffset + vOff + (long)blockSize * (vSub + vBase);
                    var part = ReadSkinVertices(data, checked((int)at), vcount, blockType == BlockSkin8wt1UV ? 8 : 4, blockSize);
                    part.Material = material;
                    part.Flags = f.Clone();
                    var ix = new ushort[faceCount];
                    int fo = checked((int)(facesOffset + faceOff * 2));
                    for (int k = 0; k < faceCount; k++) ix[k] = (ushort)(BitConverter.ToUInt16(data, fo + k * 2) - vSub);
                    part.Indices = ix;
                    m.Meshes.Add(part);
                }
                catch (Exception) { /* geometry is optional for templates */ }
            }
        }
        if (trailOffset > 0 && trailOffset < data.Length)
            m.Trailing = data.AsSpan((int)trailOffset).ToArray();
        return m;
    }

    // ---- writing ------------------------------------------------------------------------------

    /// <summary>Recomputes AMatrices (inverse world) from the local matrices, the way the exporter does.</summary>
    public void RecomputeInverseWorld()
    {
        var world = new Matrix4x4[Bones.Count];
        for (int i = 0; i < Bones.Count; i++)
        {
            var b = Bones[i];
            if (b.Parent != 255 && b.Parent >= i) throw new InvalidOperationException($"Bone {i} comes before its parent {b.Parent}");
            world[i] = b.Parent == 255 ? b.Local : b.Local * world[b.Parent];
            Matrix4x4.Invert(world[i], out b.InverseWorld);
        }
    }

    public void RebuildBoneMap()
    {
        BoneMap = Enumerable.Repeat((byte)255, BoneMapSize).ToArray();
        for (int i = 0; i < Bones.Count; i++)
        {
            int f = Bones[i].Function;
            if (f < 0 || f >= BoneMapSize) continue;
            if (BoneMap[f] != 255) throw new InvalidOperationException($"Bone function {f} is used twice");
            BoneMap[f] = (byte)i;
        }
    }

    public byte[] Write()
    {
        if (Bones.Count > 255) throw new InvalidOperationException($"A mod3 model can hold at most 255 bones ({Bones.Count})");
        foreach (var mesh in Meshes)
        {
            if (mesh.Positions.Length > 65535) throw new InvalidOperationException("A mesh part can hold at most 65535 vertices");
            if (mesh.Material < 0 || mesh.Material >= Materials.Count) throw new InvalidOperationException("Mesh part references a missing material");
        }

        var w = new BinWriter();
        // header placeholder; filled in at the end
        w.Zeros(FullHeaderSize);

        int boneOffset = 0;
        if (Bones.Count > 0)
        {
            w.AlignTo(16);
            boneOffset = w.Length;
            foreach (var b in Bones)
            {
                w.S16(b.Function); w.U8(b.Parent); w.U8(b.Symmetry); w.F32(b.Unknown); w.F32(b.Length); w.Vec3(b.Position);
            }
            foreach (var b in Bones) w.Matrix(b.Local);
            foreach (var b in Bones) w.Matrix(b.InverseWorld);
            w.Bytes(BoneMap);
        }
        w.AlignTo(16);
        int groupOffset = w.Length;
        w.Bytes(GroupData);
        w.AlignTo(16);
        int materialOffset = w.Length;
        foreach (var name in Materials) w.FixedString(name, 128);
        w.AlignTo(16);
        int meshOffset = w.Length;

        // vertex bookkeeping (see "Vertex Base, Sub and Offset" in the mod3 notes)
        int n = Meshes.Count;
        var blockType = new uint[n];
        var blockSize = new int[n];
        var vSub = new uint[n]; var vBase = new uint[n]; var vOff = new uint[n]; var vSubTotal = new uint[n];
        var faceOff = new uint[n];
        int vCount = 0, vBufferLen = 0, prevBase = 0, prevSub = 0, prevBlock = 0;
        for (int i = 0; i < n; i++)
        {
            var m = Meshes[i];
            blockType[i] = m.InfluenceCount == 8 ? BlockSkin8wt1UV : BlockSkin4wt1UV;
            blockSize[i] = BlockSizeOf(blockType[i]);
            int count = m.Positions.Length;
            if (blockSize[i] != prevBlock)
            {
                vOff[i] = (uint)vBufferLen; vSub[i] = 0; vBase[i] = 0;
            }
            else
            {
                if (count + prevSub > 0xFFFF) { vSub[i] = 0; vBase[i] = (uint)(prevBase + prevSub); }
                else { vSub[i] = (uint)prevSub; vBase[i] = (uint)prevBase; }
                vOff[i] = (uint)(vBufferLen - (vBase[i] + vSub[i]) * blockSize[i]);
            }
            vSubTotal[i] = (uint)vCount;
            vCount += count;
            vBufferLen += count * blockSize[i];
            prevBase = (int)vBase[i]; prevSub = (int)(vSub[i] + count); prevBlock = blockSize[i];
        }
        int faceTotal = 0;
        for (int i = 0; i < n; i++) { faceOff[i] = (uint)faceTotal; faceTotal += Meshes[i].Indices.Length; }

        // mesh headers
        for (int i = 0; i < n; i++)
        {
            var m = Meshes[i]; var f = m.Flags;
            int count = m.Positions.Length;
            w.U16(f.ShadowCast); w.U16((ushort)count); w.U16(f.VisibleCondition); w.U16((ushort)m.Material);
            w.S32(f.Lod); w.U16(f.WeightDynamics); w.U8((byte)blockSize[i]); w.U8(f.Unknown3);
            w.U32(vSub[i]); w.U32(vOff[i]); w.U32(blockType[i]); w.U32(faceOff[i]); w.U32((uint)m.Indices.Length); w.U32(vBase[i]);
            w.U8(0); w.U8((byte)m.Boxes.Count); w.U16(f.UnknownIndex);
            w.U16((ushort)vSub[i]); w.U16((ushort)(vSub[i] + count - 1));
            w.S16(f.MapData0); w.S16(f.MapData1);
            w.S32(0); w.S32(f.IntUnknown); w.U32(vSubTotal[i]);
            w.Zeros(16);
        }
        // bounding boxes
        var boxes = Meshes.SelectMany(m => m.Boxes).ToList();
        w.U32((uint)boxes.Count);
        foreach (var b in boxes)
        {
            w.S32(b.Bone);
            for (int k = 0; k < 12; k++) w.U8(0xCD);
            w.Vec3(b.Center); w.F32(b.Radius);
            w.Vec4(b.Min); w.Vec4(b.Max);
            w.Matrix(b.Obb);
            w.Vec4(b.ObbExtent);
        }
        int vertexOffset = w.Length;
        for (int i = 0; i < n; i++) WriteVertices(w, Meshes[i]);
        int facesOffset = w.Length;
        for (int i = 0; i < n; i++)
            foreach (var ix in Meshes[i].Indices)
            {
                int v = ix + (int)vSub[i];
                if (v > 0xFFFF) throw new InvalidOperationException("Face index overflow");
                w.U16((ushort)v);
            }
        w.AlignTo(4);
        int trailOffset = w.Length;
        w.Bytes(Trailing);

        // header
        var bytes = w.ToArray();
        var h = new BinWriter();
        h.U32(Magic); h.U8(Version); h.U8(0);
        h.U16((ushort)Bones.Count); h.U16((ushort)n); h.U16((ushort)Materials.Count);
        h.S32(vCount); h.S32(faceTotal); h.U32(VertexIds); h.U32((uint)vBufferLen); h.U32(0);
        h.U64((ulong)GroupCount); h.U64(CreationDate);
        h.U64((ulong)boneOffset); h.U64((ulong)groupOffset); h.U64((ulong)materialOffset); h.U64((ulong)meshOffset);
        h.U64((ulong)vertexOffset); h.U64((ulong)facesOffset); h.U64((ulong)trailOffset); h.U64(0);
        h.Vec3(BoundCenter); h.F32(BoundRadius); h.Vec4(BoundMin); h.Vec4(BoundMax);
        h.Bytes(FloatSegment); h.Bytes(ByteSegment);
        var head = h.ToArray();
        if (head.Length != FullHeaderSize) throw new InvalidOperationException("mod3 header size mismatch");
        head.CopyTo(bytes, 0);
        return bytes;
    }

    private static Mod3MeshPart ReadSkinVertices(byte[] data, int at, int count, int k, int blockSize)
    {
        var m = new Mod3MeshPart
        {
            InfluenceCount = k, Positions = new Vector3[count], Normals = new Vector3[count], Tangents = new Vector4[count],
            Uvs = new Vector2[count], BoneIds = new byte[count * k], Weights = new float[count * k],
        };
        for (int v = 0; v < count; v++)
        {
            var r = new BinReader(data, at + v * blockSize);
            m.Positions[v] = r.Vec3();
            var n = new Vector3(r.S8(), r.S8(), r.S8()); r.S8();
            m.Normals[v] = n.LengthSquared() > 0 ? Vector3.Normalize(n) : Vector3.UnitY;
            var t = new Vector3(r.S8(), r.S8(), r.S8());
            float tw = r.S8() < 0 ? -1 : 1;
            m.Tangents[v] = new Vector4(t.LengthSquared() > 0 ? Vector3.Normalize(t) : Vector3.UnitX, tw);
            m.Uvs[v] = new Vector2(HalfUtil.FromBits(r.U16()), HalfUtil.FromBits(r.U16()));
            uint packed = r.U32();
            var extra = k == 8 ? r.Bytes(4) : Array.Empty<byte>();
            DecodeWeights(packed, extra, k).CopyTo(m.Weights, v * k);
            for (int i = 0; i < k; i++) m.BoneIds[v * k + i] = r.U8();
        }
        return m;
    }

    private static sbyte Snorm(float v) => (sbyte)Math.Clamp((int)MathF.Round(v * 127f), -127, 127);

    private static void WriteVertices(BinWriter w, Mod3MeshPart m)
    {
        for (int v = 0; v < m.Positions.Length; v++)
        {
            w.Vec3(m.Positions[v]);
            // normals are scaled so the largest component is +-127, w = 0 (as the game's exporter does)
            var nrm = m.Normals[v];
            float mx = Math.Max(Math.Abs(nrm.X), Math.Max(Math.Abs(nrm.Y), Math.Abs(nrm.Z)));
            if (mx <= 0) mx = 1;
            w.S8(Snorm(nrm.X / mx)); w.S8(Snorm(nrm.Y / mx)); w.S8(Snorm(nrm.Z / mx)); w.S8(0);
            var t = m.Tangents.Length > v ? m.Tangents[v] : new Vector4(1, 0, 0, 1);
            w.S8(Snorm(t.X)); w.S8(Snorm(t.Y)); w.S8(Snorm(t.Z)); w.S8(t.W < 0 ? (sbyte)-127 : (sbyte)127);
            var uv = m.Uvs[v];
            w.U16(HalfUtil.ToBits(uv.X)); w.U16(HalfUtil.ToBits(uv.Y));
            int k = m.InfluenceCount;
            WriteWeights(w, m.Weights.AsSpan(v * k, k));
            for (int i = 0; i < k; i++) w.U8(m.BoneIds[v * k + i]);
        }
    }

    /// <summary>
    /// 3x10-bit weights (/1023) [+ 4x8-bit weights (/255) for 8 influences]; the last weight is implied as
    /// 1 - sum. Weights must be sorted strongest first so the implied one is the smallest.
    /// </summary>
    public static void WriteWeights(BinWriter w, ReadOnlySpan<float> weights)
    {
        int k = weights.Length;
        int a = Q(weights[0], 1023), b = Q(weights[1], 1023), c = Q(weights[2], 1023);
        // never let the explicit weights exceed 1
        while (a + b + c > 1023) { if (c > 0) c--; else if (b > 0) b--; else a--; }
        w.U32((uint)(a | (b << 10) | (c << 20)));
        if (k == 8)
        {
            int rem = 255 - (int)MathF.Round((a + b + c) * 255f / 1023f);
            for (int i = 3; i < 7; i++)
            {
                int q = Math.Min(Q(weights[i], 255), Math.Max(rem, 0));
                rem -= q;
                w.U8((byte)q);
            }
        }
        static int Q(float x, int scale) => Math.Clamp((int)MathF.Round(x * scale), 0, scale);
    }

    /// <summary>Reads back weights for tests: returns k weights including the implied last one.</summary>
    public static float[] DecodeWeights(uint packed, ReadOnlySpan<byte> extra, int k)
    {
        var r = new float[k];
        r[0] = (packed & 0x3FF) / 1023f; r[1] = ((packed >> 10) & 0x3FF) / 1023f; r[2] = ((packed >> 20) & 0x3FF) / 1023f;
        float sum = r[0] + r[1] + r[2];
        if (k == 8) for (int i = 0; i < 4; i++) { r[3 + i] = extra[i] / 255f; sum += r[3 + i]; }
        r[k - 1] = 1 - sum;
        return r;
    }
}
