namespace VRoidAvatar.Util;

/// <summary>
/// CRC-32 "JAMCRC" (the standard CRC-32 without the final inversion). MT Framework uses it for
/// material names (mod3 -> mrl3 link) and for shader property names (mrl3 resource bindings, where
/// the low 20 bits of the name hash sit in bits 12..31 of the binding's type field).
/// </summary>
public static class JamCrc
{
    private static readonly uint[] Table = BuildTable();

    private static uint[] BuildTable()
    {
        var t = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint c = i;
            for (int k = 0; k < 8; k++)
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            t[i] = c;
        }
        return t;
    }

    public static uint Compute(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFFu;
        foreach (var b in data)
            crc = Table[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return crc; // no final xor: JAMCRC
    }

    public static uint Compute(string text) => Compute(System.Text.Encoding.ASCII.GetBytes(text));

    /// <summary>The 20-bit key a shader property name has in an mrl3 resource binding.</summary>
    public static uint PropertyKey(string name) => Compute(name) & 0xFFFFF;
}
