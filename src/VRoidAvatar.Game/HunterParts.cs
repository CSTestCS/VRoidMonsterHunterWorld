using SharpPluginLoader.Core;
using SharpPluginLoader.Core.Resources;
using VRoidAvatar.Conversion;

namespace VRoidAvatar.Game;

internal sealed class HunterPart
{
    public Unit Unit = null!;
    public nint VTable;               // recorded at scan time: a different value means the unit was destroyed or reused
    public string Kind = "other";     // helm, body, arm, wst, leg, face, hair, weapon, other
    public string Path = "";
    public string Class = "";
    public bool HiddenByUs;
}

/// <summary>
/// Finds the models attached to the local player's hunter (armour pieces, face, hair, weapon) and hides the
/// ones the user picked, by clearing their draw flag. This only changes what this PC draws: other players
/// still see the normal hunter, nothing is saved, and showing the parts again restores them. The same model
/// list also yields the hunter's wetness and snow values for the avatar.
///
/// Safety: nothing is touched unless the hunter tracker reports a steady scene; every cached unit is checked
/// against its recorded vtable before use; when the hunter or the stage changes, cached units are dropped
/// without writing to them; and the engine's getter functions are avoided in repeated work (the parent
/// pointer's field offset is learned once, wetness is read from plain fields only).
/// </summary>
internal sealed unsafe class HunterParts
{
    public readonly List<HunterPart> Parts = new();
    public float Wetness { get; private set; } = -1;
    public float Snow { get; private set; } = -1;
    public string WeatherSource = "none found";
    public readonly List<string> WeatherProperties = new();
    private int _frame;
    private int _generation = -1;
    private readonly HashSet<nint> _exclude = new();
    // units this mod hid (by instance and vtable), remembered across rescans so they can be shown again
    private readonly Dictionary<nint, nint> _hidden = new();

    // field offset of uModel's parent pointer, learned from the "mpParent" getter
    private static long _parentOffset = -1;
    private static HashSet<long>? _parentCandidates;
    private static int _parentSamples;

    public void Exclude(nint unit) { if (unit != 0) _exclude.Add(unit); }

    /// <summary>Rescans now and then; applies the hide flags every frame (the game may reset them).</summary>
    public void Update(HunterTracker hunter, AvatarSettings s, bool avatarVisible)
    {
        if (hunter.Generation != _generation)
        {
            // new hunter object or new stage: the cached units may be gone; drop them without touching them
            _generation = hunter.Generation;
            Parts.Clear();
            _frame = 0;
            Wetness = Snow = -1;
        }
        var player = hunter.Player;
        if (!hunter.Stable || player == null) return;
        if (_frame++ % 90 == 0) { GameLog.Phase("scan hunter parts"); Scan(player); }
        GameLog.Phase("hide hunter parts");
        foreach (var part in Parts)
        {
            if (!Alive(part)) continue;
            bool hide = avatarVisible && ShouldHide(part.Kind, s);
            if (hide && part.Unit.Draw) { part.Unit.Draw = false; part.HiddenByUs = true; _hidden[part.Unit.Instance] = part.VTable; }
            else if (!hide && part.HiddenByUs) { part.Unit.Draw = true; part.HiddenByUs = false; _hidden.Remove(part.Unit.Instance); }
        }
        if (_frame % 6 == 1) { GameLog.Phase("read hunter wetness"); ReadWeather(player); }
    }

    private static bool Alive(HunterPart p) => p.Unit.Instance != 0 && *(nint*)p.Unit.Instance == p.VTable;

    public static bool ShouldHide(string kind, AvatarSettings s) => kind switch
    {
        "helm" => s.HideHelm, "body" => s.HideBody, "arm" => s.HideArms, "wst" => s.HideWaist, "leg" => s.HideLegs,
        "face" => s.HideFace, "hair" => s.HideHair, "weapon" => s.HideWeapon,
        _ => false,
    };

    /// <summary>Shows again every part this mod hid that still exists.</summary>
    public void RestoreAll()
    {
        foreach (var part in Parts)
        {
            if (!part.HiddenByUs) continue;
            try { if (Alive(part)) part.Unit.Draw = true; } catch { }
            part.HiddenByUs = false;
        }
        _hidden.Clear();
    }

    private void Scan(MtObject player)
    {
        GameLog.Step("scan hunter parts");
        var previous = Parts.Where(Alive).ToDictionary(x => x.Unit.Instance);
        var found = new List<HunterPart>();
        var parents = new HashSet<nint> { player.Instance };
        var all = new List<Unit>();
        for (int line = 0; line < UnitManager.LineCount; line++)
        {
            var ml = UnitManager.GetLine(line);
            if (ml == null) continue;
            int guard = 0;
            foreach (var u in ml.Units)
            {
                if (guard++ > 4096) break;
                all.Add(u);
            }
        }

        // two passes: direct children of the hunter, then children of those (weapon parts and such)
        for (int pass = 0; pass < 2; pass++)
        {
            foreach (var u in all)
            {
                if (u.Instance == player.Instance || _exclude.Contains(u.Instance) || found.Any(f => f.Unit.Instance == u.Instance)) continue;
                if (!u.Is("uModel")) continue;
                nint parent = ParentOf(u, parents);
                if (!parents.Contains(parent)) continue;
                if (!previous.TryGetValue(u.Instance, out var part))
                {
                    part = new HunterPart { Unit = u, VTable = *(nint*)u.Instance };
                    part.Class = Reflect.ClassName(u);
                    part.Path = ModelPath(u);
                    part.Kind = HunterPartKinds.Classify(part.Path, part.Class);
                    // hidden by this mod before a rescan lost track of it?
                    if (_hidden.TryGetValue(u.Instance, out var vt) && vt == part.VTable) part.HiddenByUs = true;
                }
                found.Add(part);
            }
            foreach (var f in found) parents.Add(f.Unit.Instance);
        }
        Parts.Clear();
        Parts.AddRange(found);
    }

    /// <summary>
    /// The unit's parent. Until its field offset is known the "mpParent" getter is used, and every result that
    /// is one of the hunter's units narrows down the offsets holding the same pointer.
    /// </summary>
    private static nint ParentOf(Unit u, HashSet<nint> parents)
    {
        if (_parentOffset >= 0) return *(nint*)(u.Instance + _parentOffset);
        nint parent = Reflect.GetPointer(u, "mpParent");
        if (parent == 0 || !parents.Contains(parent)) return parent;
        var matches = new HashSet<long>();
        for (long off = 0x10; off < 0x600; off += 8)
            if (*(nint*)(u.Instance + off) == parent) matches.Add(off);
        if (_parentCandidates == null) _parentCandidates = matches;
        else _parentCandidates.IntersectWith(matches);
        if (++_parentSamples >= 3 && _parentCandidates.Count == 1)
        {
            _parentOffset = _parentCandidates.First();
            Log.Info($"{GameLog.Tag} model parent pointer at 0x{_parentOffset:X}");
        }
        else if (_parentCandidates.Count == 0) { _parentCandidates = null; _parentSamples = 0; }
        return parent;
    }

    private static string ModelPath(Unit u)
    {
        try
        {
            nint model = Reflect.GetPointer(u, "mpModel");
            return Reflect.IsReadable(model) ? TemplateStore.Normalize(new Resource(model, true).FilePath) : "";
        }
        catch { return ""; }
    }

    /// <summary>
    /// The hunter's wetness: float fields named like "...Wet..." on the hunter and its parts (the face model
    /// has mWetRate). Snow likewise. The largest value in 0..1 wins. Only plain fields are read.
    /// </summary>
    private void ReadWeather(MtObject player)
    {
        float wet = -1, snow = -1;
        string source = "";
        WeatherProperties.Clear();
        void Probe(MtObject o, string label)
        {
            foreach (var (name, v) in Reflect.FloatFieldsNamed(o, "wet", "snow"))
            {
                WeatherProperties.Add($"{label}.{name} = {v:0.###}");
                if (v < 0 || v > 1.001f) continue;
                if (name.Contains("snow", StringComparison.OrdinalIgnoreCase)) { if (name.Contains("Rate", StringComparison.OrdinalIgnoreCase) || name.Contains("Blend")) snow = Math.Max(snow, v); }
                else if (name.Contains("Rate", StringComparison.OrdinalIgnoreCase) || name.EndsWith("WetBlend")) { if (v > wet) { wet = v; source = $"{label}.{name}"; } }
            }
        }
        Probe(player, Reflect.ClassName(player));
        foreach (var part in Parts) if (Alive(part)) Probe(part.Unit, part.Kind);
        Wetness = wet;
        Snow = snow;
        WeatherSource = wet >= 0 ? source : "none found";
    }
}

internal static class HunterPartKinds
{
    public static string Classify(string path, string cls)
    {
        var part = TemplateStore.EquipPart(TemplateStore.StripExtension(path));
        if (part != null) return part;
        if (path.StartsWith("wp\\") || cls.StartsWith("uWeapon") || cls.Contains("Weapon")) return "weapon";
        if (path.Contains("\\face\\") || cls == "uPlFace") return "face";
        if (path.Contains("\\hair\\")) return "hair";
        if (path.Contains("_equip\\")) return "body";
        return "other";
    }
}
