using System.Buffers.Binary;
using System.Numerics;
using System.Text;
using System.Text.Json;

namespace VRoidAvatar.Gltf;

/// <summary>
/// Minimal glTF 2.0 binary (.glb / .vrm) reader: JSON chunk + BIN chunk + typed accessor access.
/// Only what VRoid / VRM exporters produce is supported (no external buffers, no sparse accessors).
/// </summary>
public sealed class Glb : IDisposable
{
    public JsonDocument Document { get; }
    public JsonElement Root => Document.RootElement;
    public byte[] Bin { get; }

    private Glb(JsonDocument doc, byte[] bin)
    {
        Document = doc;
        Bin = bin;
    }

    public void Dispose() => Document.Dispose();

    public static Glb Load(byte[] file)
    {
        if (file.Length < 20 || BinaryPrimitives.ReadUInt32LittleEndian(file) != 0x46546C67) // "glTF"
            throw new InvalidDataException("Not a binary glTF / VRM file (missing 'glTF' header)");
        uint version = BinaryPrimitives.ReadUInt32LittleEndian(file.AsSpan(4));
        if (version != 2) throw new InvalidDataException($"glTF version {version} is not supported (need 2)");
        int total = (int)Math.Min(BinaryPrimitives.ReadUInt32LittleEndian(file.AsSpan(8)), (uint)file.Length);

        int pos = 12;
        JsonDocument? json = null;
        byte[] bin = Array.Empty<byte>();
        while (pos + 8 <= total)
        {
            int len = (int)BinaryPrimitives.ReadUInt32LittleEndian(file.AsSpan(pos));
            uint type = BinaryPrimitives.ReadUInt32LittleEndian(file.AsSpan(pos + 4));
            pos += 8;
            if (len < 0 || pos + len > file.Length) throw new InvalidDataException("Truncated glTF chunk");
            if (type == 0x4E4F534A) // JSON
                json = JsonDocument.Parse(file.AsMemory(pos, len), new JsonDocumentOptions { AllowTrailingCommas = true });
            else if (type == 0x004E4942) // BIN
                bin = file.AsSpan(pos, len).ToArray();
            pos += (len + 3) & ~3;
        }
        if (json == null) throw new InvalidDataException("glTF file has no JSON chunk");
        return new Glb(json, bin);
    }

    // ---- JSON helpers -------------------------------------------------------------------------

    public static bool TryProp(JsonElement e, string name, out JsonElement value)
    {
        value = default;
        return e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out value);
    }

    public static JsonElement Prop(JsonElement e, string name) =>
        TryProp(e, name, out var v) ? v : default;

    public static int Int(JsonElement e, string name, int def = -1) =>
        TryProp(e, name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : def;

    public static float Float(JsonElement e, string name, float def) =>
        TryProp(e, name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetSingle() : def;

    public static string Str(JsonElement e, string name, string def = "") =>
        TryProp(e, name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? def : def;

    public static bool Bool(JsonElement e, string name, bool def = false) =>
        TryProp(e, name, out var v) && (v.ValueKind == JsonValueKind.True || v.ValueKind == JsonValueKind.False) ? v.GetBoolean() : def;

    public static float[] Floats(JsonElement e, string name)
    {
        if (!TryProp(e, name, out var v) || v.ValueKind != JsonValueKind.Array) return Array.Empty<float>();
        var r = new float[v.GetArrayLength()];
        int i = 0;
        foreach (var x in v.EnumerateArray()) r[i++] = x.ValueKind == JsonValueKind.Number ? x.GetSingle() : 0f;
        return r;
    }

    public static IEnumerable<JsonElement> Array_(JsonElement e, string name)
    {
        if (TryProp(e, name, out var v) && v.ValueKind == JsonValueKind.Array)
            foreach (var x in v.EnumerateArray()) yield return x;
    }

    public JsonElement Item(string collection, int index)
    {
        if (index < 0 || !TryProp(Root, collection, out var arr) || arr.ValueKind != JsonValueKind.Array || index >= arr.GetArrayLength())
            throw new InvalidDataException($"glTF {collection}[{index}] does not exist");
        return arr[index];
    }

    public int Count(string collection) =>
        TryProp(Root, collection, out var arr) && arr.ValueKind == JsonValueKind.Array ? arr.GetArrayLength() : 0;

    // ---- buffers ------------------------------------------------------------------------------

    public ReadOnlySpan<byte> BufferView(int index, out int stride)
    {
        var bv = Item("bufferViews", index);
        if (Int(bv, "buffer", 0) != 0) throw new InvalidDataException("External glTF buffers are not supported");
        int off = Int(bv, "byteOffset", 0);
        int len = Int(bv, "byteLength", 0);
        stride = Int(bv, "byteStride", 0);
        if (off < 0 || len < 0 || off + len > Bin.Length) throw new InvalidDataException($"bufferView {index} is outside the BIN chunk");
        return Bin.AsSpan(off, len);
    }

    private static int ComponentSize(int componentType) => componentType switch
    {
        5120 or 5121 => 1,
        5122 or 5123 => 2,
        5125 or 5126 => 4,
        _ => throw new InvalidDataException($"Unknown accessor component type {componentType}")
    };

    private static int ComponentCount(string type) => type switch
    {
        "SCALAR" => 1, "VEC2" => 2, "VEC3" => 3, "VEC4" => 4, "MAT4" => 16, "MAT3" => 9, "MAT2" => 4,
        _ => throw new InvalidDataException($"Unknown accessor type {type}")
    };

    /// <summary>Reads any accessor as floats (normalized integers are converted to 0..1 / -1..1).</summary>
    public float[] ReadFloats(int accessorIndex, out int components)
    {
        var acc = Item("accessors", accessorIndex);
        int count = Int(acc, "count", 0);
        int ct = Int(acc, "componentType", 5126);
        components = ComponentCount(Str(acc, "type", "SCALAR"));
        bool normalized = Bool(acc, "normalized");
        var result = new float[count * components];
        if (TryProp(acc, "sparse", out _))
            throw new InvalidDataException("Sparse glTF accessors are not supported");
        if (Int(acc, "bufferView") < 0) return result; // all zeros per spec
        var view = BufferView(Int(acc, "bufferView"), out int stride);
        int csize = ComponentSize(ct);
        int elem = csize * components;
        if (stride == 0) stride = elem;
        int baseOff = Int(acc, "byteOffset", 0);
        if (count > 0 && baseOff + stride * (count - 1) + elem > view.Length)
            throw new InvalidDataException($"Accessor {accessorIndex} reads past its bufferView");
        for (int i = 0; i < count; i++)
        {
            int p = baseOff + i * stride;
            for (int c = 0; c < components; c++)
            {
                int q = p + c * csize;
                float v = ct switch
                {
                    5126 => BinaryPrimitives.ReadSingleLittleEndian(view.Slice(q)),
                    5121 => normalized ? view[q] / 255f : view[q],
                    5120 => normalized ? Math.Max((sbyte)view[q] / 127f, -1f) : (sbyte)view[q],
                    5123 => normalized ? BinaryPrimitives.ReadUInt16LittleEndian(view.Slice(q)) / 65535f : BinaryPrimitives.ReadUInt16LittleEndian(view.Slice(q)),
                    5122 => normalized ? Math.Max(BinaryPrimitives.ReadInt16LittleEndian(view.Slice(q)) / 32767f, -1f) : BinaryPrimitives.ReadInt16LittleEndian(view.Slice(q)),
                    5125 => BinaryPrimitives.ReadUInt32LittleEndian(view.Slice(q)),
                    _ => 0f
                };
                result[i * components + c] = v;
            }
        }
        return result;
    }

    /// <summary>Reads an integer accessor (indices, joints) without normalization.</summary>
    public int[] ReadInts(int accessorIndex, out int components)
    {
        var acc = Item("accessors", accessorIndex);
        int count = Int(acc, "count", 0);
        int ct = Int(acc, "componentType", 5125);
        components = ComponentCount(Str(acc, "type", "SCALAR"));
        var result = new int[count * components];
        if (Int(acc, "bufferView") < 0) return result;
        var view = BufferView(Int(acc, "bufferView"), out int stride);
        int csize = ComponentSize(ct);
        int elem = csize * components;
        if (stride == 0) stride = elem;
        int baseOff = Int(acc, "byteOffset", 0);
        if (count > 0 && baseOff + stride * (count - 1) + elem > view.Length)
            throw new InvalidDataException($"Accessor {accessorIndex} reads past its bufferView");
        for (int i = 0; i < count; i++)
        {
            int p = baseOff + i * stride;
            for (int c = 0; c < components; c++)
            {
                int q = p + c * csize;
                result[i * components + c] = ct switch
                {
                    5121 => view[q],
                    5120 => (sbyte)view[q],
                    5123 => BinaryPrimitives.ReadUInt16LittleEndian(view.Slice(q)),
                    5122 => BinaryPrimitives.ReadInt16LittleEndian(view.Slice(q)),
                    5125 => (int)BinaryPrimitives.ReadUInt32LittleEndian(view.Slice(q)),
                    5126 => (int)BinaryPrimitives.ReadSingleLittleEndian(view.Slice(q)),
                    _ => 0
                };
            }
        }
        return result;
    }

    public Matrix4x4[] ReadMatrices(int accessorIndex)
    {
        var f = ReadFloats(accessorIndex, out int comps);
        if (comps != 16) throw new InvalidDataException("inverseBindMatrices accessor is not MAT4");
        var r = new Matrix4x4[f.Length / 16];
        for (int i = 0; i < r.Length; i++)
        {
            int o = i * 16;
            r[i] = new Matrix4x4(f[o], f[o + 1], f[o + 2], f[o + 3], f[o + 4], f[o + 5], f[o + 6], f[o + 7],
                                 f[o + 8], f[o + 9], f[o + 10], f[o + 11], f[o + 12], f[o + 13], f[o + 14], f[o + 15]);
        }
        return r;
    }

    public static string Utf8(ReadOnlySpan<byte> b) => Encoding.UTF8.GetString(b);
}
