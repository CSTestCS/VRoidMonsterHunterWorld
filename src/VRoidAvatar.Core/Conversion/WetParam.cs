using System.Buffers.Binary;
using VRoidAvatar.MtFormats;

namespace VRoidAvatar.Conversion;

/// <summary>
/// One avatar material's colour and roughness values, for the gradual wet look. The borrowed game materials
/// keep them in their local constant buffer (CBMhMaterialPLLocal: fBaseMapFactor colour at 0, fRoughness at 32,
/// fSpecular at 36; CBMhMaterialPLSkinLocal the same), per the layout in the MHW_Model_Editor material tables.
/// The build writes a marker into the buffer's padding (ignored by the shader) so the plugin can find the
/// live copy of the values in memory and change them a little every frame as the avatar gets wet or dries.
/// </summary>
public sealed class WetParam
{
    public const int LocalSize = 336, SkinSize = 144;
    public const int ColorOffset = 0, RoughnessOffset = 32, SpecularOffset = 36;

    public int Material;
    public bool Skin;
    /// <summary>Where the marker sits inside the constant buffer (padding: 72 in the armour layout, 116 in the skin one).</summary>
    public int MarkerOffset;
    public byte[] Marker = Array.Empty<byte>();
    public float[] BaseColor = new float[4];
    public float Roughness, Specular;

    public static byte[] MakeMarker(int material) => new byte[] { (byte)'V', (byte)'R', (byte)'w', (byte)'t', (byte)material, 0x5A, 0xC3, 0x77 };

    /// <summary>Finds the local constant buffer in a material's values, marks it and returns what it holds; null if not found.</summary>
    public static WetParam? Mark(Mrl3Material m, int material, bool skinPreset)
    {
        bool skinBuffer = m.HasCBuffer("CBMhMaterialPLSkinLocal");
        int size = skinBuffer ? SkinSize : LocalSize;
        int at = FindBlock(m.Parameters, skinBuffer);
        if (at < 0) return null;
        var p = m.Parameters;
        var w = new WetParam
        {
            Material = material, Skin = skinPreset || skinBuffer, MarkerOffset = skinBuffer ? 116 : 72, Marker = MakeMarker(material),
            Roughness = F(p, at + RoughnessOffset), Specular = F(p, at + SpecularOffset),
        };
        for (int i = 0; i < 4; i++) w.BaseColor[i] = F(p, at + ColorOffset + i * 4);
        w.Marker.CopyTo(p, at + w.MarkerOffset);
        _ = size;
        return w;
    }

    private static float F(byte[] p, int at) => BinaryPrimitives.ReadSingleLittleEndian(p.AsSpan(at));
    private static uint U(byte[] p, int at) => BinaryPrimitives.ReadUInt32LittleEndian(p.AsSpan(at));
    private static bool Unit(float v) => float.IsFinite(v) && v >= 0f && v <= 1.0001f;
    private static bool Bool(uint v) => v <= 1;

    /// <summary>
    /// The 16-byte aligned position of the local buffer in the material's values, recognised by its layout
    /// (a colour, then values in 0..1, a small profile number and true/false flags where the layout has them).
    /// </summary>
    public static int FindBlock(byte[] p, bool skin)
    {
        int size = skin ? SkinSize : LocalSize;
        int best = -1, bestScore = 0;
        for (int at = 0; at + size <= p.Length; at += 16)
        {
            int score = 0;
            for (int i = 0; i < 4; i++) { float c = F(p, at + i * 4); if (float.IsFinite(c) && c >= 0 && c <= 8) score++; else score -= 4; }
            foreach (int o in new[] { 28, 32, 36, 40, 48 }) score += Unit(F(p, at + o)) ? 1 : -4;
            score += U(p, at + 44) < 64 ? 1 : -4;
            foreach (int o in skin ? new[] { 52, 56, 76 } : new[] { 52, 56, 68 }) score += Bool(U(p, at + o)) ? 1 : -4;
            if (!skin) score += U(p, at + 72) == 0 && U(p, at + 76) == 0 ? 2 : -2;   // padding is zero in game files
            if (score > bestScore) { bestScore = score; best = at; }
        }
        return bestScore >= 12 ? best : -1;
    }
}
