using SharpPluginLoader.Core;
using SharpPluginLoader.Core.Resources;
using VRoidAvatar.Conversion;
using VRoidAvatar.Game;

namespace VRoidAvatar.Native;

/// <summary>
/// The gradual wet look. Every avatar material borrows a game material whose constant buffer holds a base
/// colour factor and a roughness value (see <see cref="WetParam"/>). The build marks each buffer; here the live
/// copies are found in memory, through the avatar model's materials (mpMaterials) and up to two pointers deep,
/// and every frame their colour is darkened and their roughness lowered in proportion to the wetness.
/// Only memory that still holds the avatar's own marker is ever written.
/// </summary>
internal sealed unsafe class WetLook
{
    public const float Darken = 0.62f, SkinDarken = 0.85f, WetRoughness = 0.3f, WetSpecular = 1.4f;

    private readonly List<(WetParam P, nint Block)> _found = new();
    private int _tries;
    private long _nextTry;
    private float _applied = -1;
    public string Status { get; private set; } = "waiting for the avatar";

    public void Reset() { _found.Clear(); _tries = 0; _nextTry = 0; _applied = -1; Status = "waiting for the avatar"; }

    /// <summary>Looks for the marked buffers (a few tries, two seconds apart, until found).</summary>
    public void Find(AvatarUnit unit, IReadOnlyList<WetParam> wanted)
    {
        if (_found.Count > 0 || _tries >= 5 || wanted.Count == 0) { if (wanted.Count == 0) Status = "no material values located when building"; return; }
        long now = Environment.TickCount64;
        if (now < _nextTry) return;
        _nextTry = now + 2000;
        _tries++;
        GameLog.Step("look for the avatar's material values");
        var byKey = wanted.ToDictionary(w => BitConverter.ToUInt64(w.Marker));
        var blocks = new HashSet<nint>();
        var visited = new HashSet<nint>();
        void Scan(nint obj, int len, int depth)
        {
            if (!visited.Add(obj) || !Reflect.IsMapped(obj, len)) return;
            for (int off = 0; off + 8 <= len; off += 4)
            {
                ulong v = *(ulong*)(obj + off);
                if ((uint)v != 0x74775256u) continue;   // "VRwt"
                if (!byKey.TryGetValue(v, out var w)) continue;
                nint block = obj + off - w.MarkerOffset;
                if (!Matches(block, w) || !blocks.Add(block)) continue;
                _found.Add((w, block));
            }
            if (depth == 0) return;
            for (int off = 0; off + 8 <= Math.Min(len, 0x200); off += 8)
            {
                nint p = *(nint*)(obj + off);
                if (p != obj && Reflect.IsReadable(p)) Scan(p, depth == 2 ? 0x600 : 0x400, depth - 1);
            }
        }
        foreach (var mat in Reflect.Objects(unit.Unit!, "mpMaterials")) Scan(mat, 0x600, 2);
        var rMaterial = MtDti.Find("rMaterial");
        if (_found.Count == 0 && rMaterial != null)
        {
            var res = ResourceManager.GetResource<Resource>(unit.ModelPath, rMaterial, LoadFlags.Blocking);
            if (res != null && res.Instance != 0) Scan(res.Instance, 0x800, 2);
        }
        int materials = _found.Select(f => f.P.Material).Distinct().Count();
        Status = _found.Count > 0
            ? $"working ({materials} of {wanted.Count} materials, {_found.Count} value blocks)"
            : _tries >= 5 ? "the material values were not found in memory" : $"looking for the material values (try {_tries})";
        if (_found.Count > 0) GameLog.Step("avatar material values found");
        _applied = -1;
    }

    private static bool Matches(nint block, WetParam w)
    {
        if (!Reflect.IsMapped(block, WetParam.SkinSize)) return false;
        // the colour's alpha is never changed; colour and roughness may already hold a wet value
        if (MathF.Abs(*(float*)(block + WetParam.ColorOffset + 12) - w.BaseColor[3]) > 0.001f) return false;
        float r = *(float*)(block + WetParam.RoughnessOffset);
        return float.IsFinite(r) && r <= w.Roughness + 0.001f && r >= w.Roughness * WetRoughness - 0.001f;
    }

    /// <summary>Sets every found buffer for this wetness (0 = the material as built).</summary>
    public void Apply(float wet)
    {
        if (_found.Count == 0) return;
        wet = Math.Clamp(wet, 0f, 1f);
        if (MathF.Abs(wet - _applied) < 0.002f) return;
        _applied = wet;
        foreach (var (w, block) in _found)
        {
            if (*(ulong*)(block + w.MarkerOffset) != BitConverter.ToUInt64(w.Marker)) continue;   // not ours (any more)
            float dark = 1f + ((w.Skin ? SkinDarken : Darken) - 1f) * wet;
            for (int i = 0; i < 3; i++) *(float*)(block + WetParam.ColorOffset + i * 4) = w.BaseColor[i] * dark;
            *(float*)(block + WetParam.RoughnessOffset) = w.Roughness * (1f + (WetRoughness - 1f) * wet);
            *(float*)(block + WetParam.SpecularOffset) = Math.Min(1f, w.Specular * (1f + (WetSpecular - 1f) * wet));
        }
    }
}
