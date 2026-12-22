using System.Numerics;
using VRoidAvatar.Util;

namespace VRoidAvatar.MtFormats;

/// <summary>Physics chain file header (.ctc). Field names follow AsteriskAmpersand's CTC research.</summary>
public sealed class CtcHeader
{
    public int[] UnknownInts = { 28, 0, 1000 };
    public int UnknownConstant = 64;
    public float StepTime = 1f / 60f;
    public float SpringScaling = 1f;      // "pose snapping": how strongly chains return to their rest pose
    public float GlobalDamping;
    public float TransmissiveForce = 1f;  // "reaction speed": how much the hunter's movement drives the chains
    public float GravityScaling = 1f;
    public float WindScale = 2f, WindMin = 1f, WindMax = 3f;
    public float ReflectScaling = 0.3f;
    public float[] UnknownFloats = { 0.5f, 0.2f };
    public byte[] FixedBytes = { 1, 1, 1, 1, 1, 1 };
    public byte[] CursedBytes = { 0, 0 };
    public CtcHeader Clone()
    {
        var c = (CtcHeader)MemberwiseClone();
        c.UnknownInts = (int[])UnknownInts.Clone(); c.UnknownFloats = (float[])UnknownFloats.Clone();
        c.FixedBytes = (byte[])FixedBytes.Clone(); c.CursedBytes = (byte[])CursedBytes.Clone();
        return c;
    }
}

public sealed class CtcChain
{
    public byte Collision = 4;   // 0 = ignore the .ccl colliders, 4 = collide
    public byte Weightiness = 7;
    public byte[] UnknownBytes = { 0, 0 };
    public byte[] Fixed1 = { 255, 255, 255, 255 };
    public byte[] Fixed2 = { 1, 0, 0, 0 };
    public byte[] Fixed3 = { 1, 0, 0, 0 };
    public byte[] Fixed4 = Enumerable.Repeat((byte)0xCD, 12).ToArray();
    public Vector3 Gravity = new(0, -980, 0);
    public float ZeroFloat;
    public float Damping = 0.25f;
    public float ConeLimit = 1f;  // "reduce self rate"
    public float Tension = 0.25f; // "elasticity"
    public float Unknown2 = 100f, Unknown3 = 0f, Unknown4 = 0.1f;
    public float WindMultiplier = 1f;
    public short Lod = -1;
    public List<CtcNode> Nodes = new();
}

public sealed class CtcNode
{
    public Matrix4x4 Frame = Matrix4x4.Identity;
    public byte FixedEnd; // 1 on the first node of a chain (anchored to its parent bone)
    public byte[] UnknownBytes = { 0, 1, 0, 1, 1 };
    public int BoneFunction;
    public byte Unknown50;
    public float Radius = 1f;
    public float[] UnknownFloats = { 1.3962630f, 1f, 1f };
    public float OneFloat = 1f;
}

public sealed class CtcFile
{
    public const uint Magic = 0x435443; // "CTC\0"
    public CtcHeader Header = new();
    public List<CtcChain> Chains = new();

    public static CtcFile Read(byte[] data)
    {
        var r = new BinReader(data);
        if ((r.U32() & 0xFFFFFF) != Magic) throw new InvalidDataException("Not a ctc file");
        var f = new CtcFile();
        var h = f.Header;
        h.UnknownInts = new[] { r.S32(), r.S32(), r.S32() };
        int na = r.S32(), nb = r.S32();
        h.UnknownConstant = r.S32();
        h.StepTime = r.F32(); h.SpringScaling = r.F32(); h.GlobalDamping = r.F32(); h.TransmissiveForce = r.F32(); h.GravityScaling = r.F32();
        h.WindScale = r.F32(); h.WindMin = r.F32(); h.WindMax = r.F32(); h.ReflectScaling = r.F32();
        h.UnknownFloats = new[] { r.F32(), r.F32() };
        h.FixedBytes = r.Bytes(6); h.CursedBytes = r.Bytes(2);
        var counts = new List<int>();
        for (int i = 0; i < na; i++)
        {
            int len = r.S32();
            counts.Add(len);
            var c = new CtcChain
            {
                Collision = r.U8(), Weightiness = r.U8(), UnknownBytes = r.Bytes(2), Fixed1 = r.Bytes(4), Fixed2 = r.Bytes(4), Fixed3 = r.Bytes(4), Fixed4 = r.Bytes(12),
                Gravity = r.Vec3(), ZeroFloat = r.F32(), Damping = r.F32(), ConeLimit = r.F32(), Tension = r.F32(),
                Unknown2 = r.F32(), Unknown3 = r.F32(), Unknown4 = r.F32(), WindMultiplier = r.F32(), Lod = r.S16()
            };
            r.U16();
            f.Chains.Add(c);
        }
        var nodes = new List<CtcNode>();
        for (int i = 0; i < nb; i++)
        {
            var n = new CtcNode { Frame = r.Matrix() };
            r.Bytes(2);
            n.FixedEnd = r.U8();
            n.UnknownBytes = r.Bytes(5);
            n.BoneFunction = r.S32();
            n.Unknown50 = r.U8();
            r.Bytes(3);
            n.Radius = r.F32();
            n.UnknownFloats = new[] { r.F32(), r.F32(), r.F32() };
            n.OneFloat = r.F32();
            r.Bytes(12);
            nodes.Add(n);
        }
        int k = 0;
        for (int i = 0; i < na; i++)
            for (int j = 0; j < counts[i] && k < nodes.Count; j++) f.Chains[i].Nodes.Add(nodes[k++]);
        return f;
    }

    public byte[] Write()
    {
        var w = new BinWriter();
        var h = Header;
        w.U32(Magic);
        foreach (var v in h.UnknownInts) w.S32(v);
        w.S32(Chains.Count);
        w.S32(Chains.Sum(c => c.Nodes.Count));
        w.S32(h.UnknownConstant);
        w.F32(h.StepTime); w.F32(h.SpringScaling); w.F32(h.GlobalDamping); w.F32(h.TransmissiveForce); w.F32(h.GravityScaling);
        w.F32(h.WindScale); w.F32(h.WindMin); w.F32(h.WindMax); w.F32(h.ReflectScaling);
        w.F32(h.UnknownFloats[0]); w.F32(h.UnknownFloats[1]);
        w.Bytes(h.FixedBytes); w.Bytes(h.CursedBytes);
        foreach (var c in Chains)
        {
            w.S32(c.Nodes.Count);
            w.U8(c.Collision); w.U8(c.Weightiness); w.Bytes(c.UnknownBytes);
            w.Bytes(c.Fixed1); w.Bytes(c.Fixed2); w.Bytes(c.Fixed3); w.Bytes(c.Fixed4);
            w.Vec3(c.Gravity); w.F32(c.ZeroFloat); w.F32(c.Damping); w.F32(c.ConeLimit); w.F32(c.Tension);
            w.F32(c.Unknown2); w.F32(c.Unknown3); w.F32(c.Unknown4); w.F32(c.WindMultiplier);
            w.S16(c.Lod); w.U16(0xCDCD);
        }
        foreach (var n in Chains.SelectMany(c => c.Nodes))
        {
            w.Matrix(n.Frame);
            w.U8(0); w.U8(0);
            w.U8(n.FixedEnd);
            w.Bytes(n.UnknownBytes);
            w.S32(n.BoneFunction);
            w.U8(n.Unknown50); w.Zeros(3);
            w.F32(n.Radius);
            foreach (var v in n.UnknownFloats) w.F32(v);
            w.F32(n.OneFloat);
            for (int i = 0; i < 12; i++) w.U8(0xCD);
        }
        return w.ToArray();
    }
}

/// <summary>Collision capsules for physics chains (.ccl): two spheres, each following a body bone (by function id).</summary>
public sealed class CclCapsule
{
    public short BoneA, BoneB;
    public byte[] UnknownFront = new byte[8];
    public Vector3 OffsetA, OffsetB;
    public float RadiusA, RadiusB;
    public byte[] UnknownEnd = new byte[4];
}

public sealed class CclFile
{
    public const uint Magic = 0x4C4343; // "CCL\0"
    public byte[] HeaderBytes = { 24, 6, 8, 0 };
    public List<CclCapsule> Capsules = new();

    public static CclFile Read(byte[] data)
    {
        var r = new BinReader(data);
        if ((r.U32() & 0xFFFFFF) != Magic) throw new InvalidDataException("Not a ccl file");
        var f = new CclFile { HeaderBytes = r.Bytes(4) };
        int n = r.S32();
        r.S32();
        for (int i = 0; i < n; i++)
        {
            r.Bytes(4);
            var c = new CclCapsule { BoneA = r.S16(), BoneB = r.S16(), UnknownFront = r.Bytes(8) };
            c.OffsetA = r.Vec3(); c.RadiusA = r.F32();
            c.OffsetB = r.Vec3(); c.RadiusB = r.F32();
            r.Bytes(12);
            c.UnknownEnd = r.Bytes(4);
            f.Capsules.Add(c);
        }
        return f;
    }

    public byte[] Write()
    {
        var w = new BinWriter();
        w.U32(Magic); w.Bytes(HeaderBytes);
        w.S32(Capsules.Count);
        w.S32(Capsules.Count * 0x40);
        foreach (var c in Capsules)
        {
            w.Zeros(4);
            w.S16(c.BoneA); w.S16(c.BoneB); w.Bytes(c.UnknownFront);
            w.Vec3(c.OffsetA); w.F32(c.RadiusA);
            w.Vec3(c.OffsetB); w.F32(c.RadiusB);
            w.Zeros(12);
            w.Bytes(c.UnknownEnd);
        }
        return w.ToArray();
    }
}
