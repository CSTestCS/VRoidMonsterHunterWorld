using System.Runtime.InteropServices;
using VRoidAvatar.Conversion;
using VRoidAvatar.Game;

namespace VRoidAvatar.Native;

/// <summary>
/// The wet look. Every avatar material borrows a game material whose constant buffer holds a base colour
/// factor, a roughness and a specular value (see <see cref="WetParam"/>). The build marks each buffer in its
/// padding; here every copy of the marked buffers the game made in memory is found, and their colour,
/// roughness and specular are set from the wetness: soaked = glossy and a little darker, dry = as built.
///
/// The search goes through all of the game's writable memory on a background thread with ReadProcessMemory,
/// which fails safely on memory that is gone instead of crashing. Writes use WriteProcessMemory, and only
/// where the avatar's own marker still is.
/// </summary>
internal sealed class WetLook
{
    public const float Darken = 0.62f, SkinDarken = 0.85f, WetRoughness = 0.3f, WetSpecular = 1.4f;

    private readonly List<(WetParam P, nint Block)> _found = new();
    private Task<List<(WetParam, nint)>>? _search;
    private int _tries;
    private long _nextTry;
    private float _applied = -1;
    public string Status { get; private set; } = "waiting for the avatar";

    public void Reset() { _found.Clear(); _search = null; _tries = 0; _nextTry = 0; _applied = -1; Status = "waiting for the avatar"; }

    /// <summary>Starts a search when needed (after the avatar appears; again later if nothing was found) and collects its result.</summary>
    public void Find(IReadOnlyList<WetParam> wanted)
    {
        if (wanted.Count == 0) { Status = "no material values located when building"; return; }
        if (_search is { IsCompleted: true } done)
        {
            _search = null;
            if (done.IsCompletedSuccessfully) { _found.Clear(); _found.AddRange(done.Result); }
            int materials = _found.Select(f => f.P.Material).Distinct().Count();
            Status = _found.Count > 0
                ? $"working ({materials} of {wanted.Count} materials, {_found.Count} copies in memory)"
                : done.IsFaulted ? "search failed: " + done.Exception!.GetBaseException().Message
                : _tries >= 3 ? "the material values were not found in memory" : "not found yet; looking again shortly";
            GameLog.Step(_found.Count > 0 ? "avatar material values found" : "avatar material values not found");
            _applied = -1;
        }
        if (_search != null || _found.Count > 0 || _tries >= 3) return;
        long now = Environment.TickCount64;
        if (now < _nextTry) return;
        _nextTry = now + 10000;
        _tries++;
        Status = $"searching the game's memory (try {_tries})";
        GameLog.Step("search memory for the avatar's material values");
        var list = wanted.ToList();
        _search = Task.Run(() => Search(list));
    }

    /// <summary>Sets every found buffer for this wetness (0 = the material as built, 1 = soaked).</summary>
    public void Apply(float wet)
    {
        if (_found.Count == 0) return;
        wet = Math.Clamp(wet, 0f, 1f);
        if (MathF.Abs(wet - _applied) < 0.002f) return;
        _applied = wet;
        var buf = new byte[40];
        foreach (var (w, block) in _found)
        {
            if (!Read(block + w.MarkerOffset, buf.AsSpan(0, 8)) || !buf.AsSpan(0, 8).SequenceEqual(w.Marker)) continue;   // not ours (any more)
            float dark = 1f + ((w.Skin ? SkinDarken : Darken) - 1f) * wet;
            var vals = new float[] { w.BaseColor[0] * dark, w.BaseColor[1] * dark, w.BaseColor[2] * dark };
            Write(block + WetParam.ColorOffset, MemoryMarshal.AsBytes(vals.AsSpan()));
            var rs = new float[] { w.Roughness * (1f + (WetRoughness - 1f) * wet), Math.Min(1f, w.Specular * (1f + (WetSpecular - 1f) * wet)) };
            Write(block + WetParam.RoughnessOffset, MemoryMarshal.AsBytes(rs.AsSpan()));
        }
    }

    // ---- memory search ----

    private static List<(WetParam, nint)> Search(List<WetParam> wanted)
    {
        // drop the build's leftover arrays (they hold the markers too) before looking
        GC.Collect(2, GCCollectionMode.Forced, true, true);
        var byKey = wanted.ToDictionary(w => BitConverter.ToUInt64(w.Marker));
        var found = new List<(WetParam, nint)>();
        const int Chunk = 4 << 20;
        var buf = new byte[Chunk + 8];
        var block = new byte[48];
        nint at = 0x10000;
        while (at < unchecked((nint)0x7FFF_FFFF_0000))
        {
            if (VirtualQuery(at, out var mi, (nuint)Marshal.SizeOf<MemoryInfo>()) == 0) break;
            nint start = mi.BaseAddress, end = mi.BaseAddress + mi.RegionSize;
            if (end <= at) break;
            bool usable = mi.State == 0x1000 && mi.Type == 0x20000 && (mi.Protect & 0x100) == 0 && (mi.Protect & (0x04 | 0x40)) != 0;   // committed, private, read-write
            if (usable)
            {
                for (nint p = start; p < end; p += Chunk)
                {
                    int len = (int)Math.Min(Chunk + 8, (long)(end - p));
                    if (len < 8 || !Read(p, buf.AsSpan(0, len))) continue;
                    var span = buf.AsSpan(0, len);
                    int i = 0;
                    while ((i = IndexOfTag(span, i)) >= 0)
                    {
                        if (i + 8 <= len && byKey.TryGetValue(BitConverter.ToUInt64(span.Slice(i, 8)), out var w))
                        {
                            nint b = p + i - w.MarkerOffset;
                            if (Read(b, block) && Plausible(block, w)) found.Add((w, b));
                        }
                        i += 4;
                    }
                }
            }
            at = end;
        }
        return found;
    }

    private static int IndexOfTag(ReadOnlySpan<byte> s, int from)
    {
        ReadOnlySpan<byte> tag = "VRwt"u8;
        int k = s[from..].IndexOf(tag);
        return k < 0 ? -1 : from + k;
    }

    // the colour's alpha is never changed; colour and roughness may already hold a wet value
    private static bool Plausible(byte[] b, WetParam w)
    {
        float alpha = BitConverter.ToSingle(b, WetParam.ColorOffset + 12);
        float r = BitConverter.ToSingle(b, WetParam.RoughnessOffset);
        return MathF.Abs(alpha - w.BaseColor[3]) < 0.001f && float.IsFinite(r) && r <= w.Roughness + 0.001f && r >= w.Roughness * WetRoughness - 0.001f;
    }

    private static bool Read(nint address, Span<byte> into)
    {
        unsafe { fixed (byte* p = into) return ReadProcessMemory(Self, address, (nint)p, (nuint)into.Length, out var n) && (int)n == into.Length; }
    }

    private static void Write(nint address, ReadOnlySpan<byte> data)
    {
        unsafe { fixed (byte* p = data) WriteProcessMemory(Self, address, (nint)p, (nuint)data.Length, out _); }
    }

    private static readonly nint Self = GetCurrentProcess();

    [DllImport("kernel32.dll")] private static extern nint GetCurrentProcess();
    [DllImport("kernel32.dll")] private static extern bool ReadProcessMemory(nint process, nint address, nint buffer, nuint size, out nuint read);
    [DllImport("kernel32.dll")] private static extern bool WriteProcessMemory(nint process, nint address, nint buffer, nuint size, out nuint written);
    [DllImport("kernel32.dll")] private static extern nuint VirtualQuery(nint address, out MemoryInfo info, nuint length);

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryInfo
    {
        public nint BaseAddress, AllocationBase;
        public uint AllocationProtect;
        public ushort PartitionId;
        public nint RegionSize;
        public uint State, Protect, Type;
    }
}
