using System.Buffers.Binary;
using System.Numerics;
using System.Text;

namespace VRoidAvatar.Util;

/// <summary>Little-endian reader over a byte array with bounds checks that name the failing offset.</summary>
public sealed class BinReader
{
    private readonly byte[] _data;
    public int Position { get; set; }
    public int Length => _data.Length;
    public byte[] Data => _data;

    public BinReader(byte[] data, int position = 0)
    {
        _data = data;
        Position = position;
    }

    private void Need(int n)
    {
        if (Position < 0 || Position + n > _data.Length)
            throw new InvalidDataException($"Unexpected end of data at offset 0x{Position:X} (need {n} bytes, have {_data.Length - Position})");
    }

    public byte U8() { Need(1); return _data[Position++]; }
    public sbyte S8() => unchecked((sbyte)U8());
    public ushort U16() { Need(2); var v = BinaryPrimitives.ReadUInt16LittleEndian(_data.AsSpan(Position)); Position += 2; return v; }
    public short S16() { Need(2); var v = BinaryPrimitives.ReadInt16LittleEndian(_data.AsSpan(Position)); Position += 2; return v; }
    public uint U32() { Need(4); var v = BinaryPrimitives.ReadUInt32LittleEndian(_data.AsSpan(Position)); Position += 4; return v; }
    public int S32() { Need(4); var v = BinaryPrimitives.ReadInt32LittleEndian(_data.AsSpan(Position)); Position += 4; return v; }
    public ulong U64() { Need(8); var v = BinaryPrimitives.ReadUInt64LittleEndian(_data.AsSpan(Position)); Position += 8; return v; }
    public float F32() { Need(4); var v = BinaryPrimitives.ReadSingleLittleEndian(_data.AsSpan(Position)); Position += 4; return v; }
    public Vector3 Vec3() => new(F32(), F32(), F32());

    public byte[] Bytes(int n) { Need(n); var r = _data.AsSpan(Position, n).ToArray(); Position += n; return r; }

    public string FixedString(int n)
    {
        var b = Bytes(n);
        int end = Array.IndexOf(b, (byte)0);
        return Encoding.ASCII.GetString(b, 0, end < 0 ? n : end);
    }

    /// <summary>16 floats in file order. MT Framework and glTF store column-vector matrices column by column,
    /// which is exactly the row order of a System.Numerics (row-vector) matrix.</summary>
    public Matrix4x4 Matrix()
    {
        return new Matrix4x4(F32(), F32(), F32(), F32(), F32(), F32(), F32(), F32(),
                             F32(), F32(), F32(), F32(), F32(), F32(), F32(), F32());
    }

    public static uint PeekU32(byte[] d, int at) => BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(at));
    public static ulong PeekU64(byte[] d, int at) => BinaryPrimitives.ReadUInt64LittleEndian(d.AsSpan(at));
}

/// <summary>Little-endian growable writer.</summary>
public sealed class BinWriter
{
    private byte[] _buf = new byte[4096];
    public int Position { get; set; }
    public int Length { get; private set; }

    private void Ensure(int n)
    {
        int need = Position + n;
        if (need > _buf.Length)
        {
            int size = _buf.Length;
            while (size < need) size *= 2;
            Array.Resize(ref _buf, size);
        }
    }

    private void Advance(int n)
    {
        Position += n;
        if (Position > Length) Length = Position;
    }

    public void U8(byte v) { Ensure(1); _buf[Position] = v; Advance(1); }
    public void S8(sbyte v) => U8(unchecked((byte)v));
    public void U16(ushort v) { Ensure(2); BinaryPrimitives.WriteUInt16LittleEndian(_buf.AsSpan(Position), v); Advance(2); }
    public void S16(short v) { Ensure(2); BinaryPrimitives.WriteInt16LittleEndian(_buf.AsSpan(Position), v); Advance(2); }
    public void U32(uint v) { Ensure(4); BinaryPrimitives.WriteUInt32LittleEndian(_buf.AsSpan(Position), v); Advance(4); }
    public void S32(int v) { Ensure(4); BinaryPrimitives.WriteInt32LittleEndian(_buf.AsSpan(Position), v); Advance(4); }
    public void U64(ulong v) { Ensure(8); BinaryPrimitives.WriteUInt64LittleEndian(_buf.AsSpan(Position), v); Advance(8); }
    public void F32(float v) { Ensure(4); BinaryPrimitives.WriteSingleLittleEndian(_buf.AsSpan(Position), v); Advance(4); }
    public void Vec3(Vector3 v) { F32(v.X); F32(v.Y); F32(v.Z); }
    public void Vec4(Vector4 v) { F32(v.X); F32(v.Y); F32(v.Z); F32(v.W); }

    public void Bytes(ReadOnlySpan<byte> b) { Ensure(b.Length); b.CopyTo(_buf.AsSpan(Position)); Advance(b.Length); }
    public void Zeros(int n) { Ensure(n); _buf.AsSpan(Position, n).Clear(); Advance(n); }

    public void FixedString(string s, int n)
    {
        var b = Encoding.ASCII.GetBytes(s);
        if (b.Length >= n) throw new ArgumentException($"'{s}' is longer than {n - 1} characters");
        Bytes(b);
        Zeros(n - b.Length);
    }

    public void Matrix(Matrix4x4 m)
    {
        F32(m.M11); F32(m.M12); F32(m.M13); F32(m.M14);
        F32(m.M21); F32(m.M22); F32(m.M23); F32(m.M24);
        F32(m.M31); F32(m.M32); F32(m.M33); F32(m.M34);
        F32(m.M41); F32(m.M42); F32(m.M43); F32(m.M44);
    }

    public void AlignTo(int grid)
    {
        int pad = (grid - Length % grid) % grid;
        Position = Length;
        Zeros(pad);
    }

    public void PadTo(int offset)
    {
        Position = Length;
        if (offset < Length) throw new InvalidOperationException($"PadTo 0x{offset:X} behind end 0x{Length:X}");
        Zeros(offset - Length);
    }

    /// <summary>Write at an earlier position without moving the end of the stream.</summary>
    public void PatchU32(int at, uint v) { BinaryPrimitives.WriteUInt32LittleEndian(_buf.AsSpan(at), v); }
    public void PatchU64(int at, ulong v) { BinaryPrimitives.WriteUInt64LittleEndian(_buf.AsSpan(at), v); }
    public void PatchU16(int at, ushort v) { BinaryPrimitives.WriteUInt16LittleEndian(_buf.AsSpan(at), v); }

    public byte[] ToArray() => _buf.AsSpan(0, Length).ToArray();
}

public static class HalfUtil
{
    public static ushort ToBits(float f) => BitConverter.HalfToUInt16Bits((Half)f);
    public static float FromBits(ushort b) => (float)BitConverter.UInt16BitsToHalf(b);
}
