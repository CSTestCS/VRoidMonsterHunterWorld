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

    private (nint Instance, nint VTable) _hunterHidden;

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
    public void RestoreAll(MtObject? player = null)
    {
        if (player is Unit u && _hunterHidden.Instance == u.Instance && *(nint*)u.Instance == _hunterHidden.VTable)
        {
            try { u.Draw = true; } catch { }
        }
        _hunterHidden = default;
        foreach (var part in Parts)
        {
            if (!part.HiddenByUs) continue;
            try { if (Alive(part)) part.Unit.Draw = true; } catch { }
            part.HiddenByUs = false;
        }
        _hidden.Clear();
    }

    // per class (by vtable): is it a model, and how many bytes the object has (reads stay inside it)
    private static readonly Dictionary<nint, (bool IsModel, long Size)> ClassInfo = new();

    private static (bool IsModel, long Size) Info(Unit u)
    {
        nint vt = *(nint*)u.Instance;
        if (ClassInfo.TryGetValue(vt, out var known)) return known;
        var dti = u.GetDti();
        var info = dti == null ? (false, 0L) : (dti.InheritsFrom("uModel"), (long)dti.Size);
        ClassInfo[vt] = info;
        return info;
    }

    private void Scan(MtObject player)
    {
        GameLog.Step("scan hunter parts");
        var previous = Parts.Where(Alive).ToDictionary(x => x.Unit.Instance);
        var models = new List<(Unit Unit, long Size)>();
        for (int line = 0; line < UnitManager.LineCount; line++)
        {
            var ml = UnitManager.GetLine(line);
            if (ml == null) continue;
            int guard = 0;
            foreach (var u in ml.Units)
            {
                if (guard++ > 4096) break;
                if (u.Instance == 0 || u.Instance == player.Instance || _exclude.Contains(u.Instance)) continue;
                var (isModel, size) = Info(u);
                if (isModel) models.Add((u, Math.Min(size, 0x600)));
            }
        }
        if (_parentOffset < 0 && !LearnParentOffset(player, models)) { Parts.Clear(); return; }

        var found = new List<HunterPart>();
        var taken = new HashSet<nint>();
        var parents = new HashSet<nint> { player.Instance };
        // two passes: direct children of the hunter, then children of those (weapon parts and such)
        for (int pass = 0; pass < 2; pass++)
        {
            foreach (var (u, size) in models)
            {
                if (taken.Contains(u.Instance) || _parentOffset + 8 > size) continue;
                nint parent = *(nint*)(u.Instance + _parentOffset);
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
                taken.Add(u.Instance);
            }
            foreach (var f in found) parents.Add(f.Unit.Instance);
        }

        // Pieces attached some other way (helm, body, face, hair): player models standing where the hunter is.
        // Their model file is read directly once the field holding it is known (learned from the parts above).
        LearnModelOffset(found);
        if (_modelOffset >= 0)
        {
            var at = player.Get<System.Numerics.Vector3>(0x160);
            foreach (var (u, size) in models)
            {
                if (taken.Contains(u.Instance) || _modelOffset + 8 > size || size < 0x170) continue;
                if (System.Numerics.Vector3.Distance(u.Get<System.Numerics.Vector3>(0x160), at) > NearHunter) continue;
                string path = PathAt(u);
                if (!path.StartsWith("pl\\")) continue;
                if (!previous.TryGetValue(u.Instance, out var part))
                {
                    part = new HunterPart { Unit = u, VTable = *(nint*)u.Instance, Class = Reflect.ClassName(u), Path = path };
                    part.Kind = HunterPartKinds.Classify(path, part.Class);
                    if (_hidden.TryGetValue(u.Instance, out var vt) && vt == part.VTable) part.HiddenByUs = true;
                }
                found.Add(part);
                taken.Add(u.Instance);
            }
        }
        Parts.Clear();
        Parts.AddRange(found);
    }

    private const float NearHunter = 40f;

    // field offset of uModel's model resource pointer, learned from the "mpModel" getter on the hunter's parts
    private static long _modelOffset = -1;

    private static void LearnModelOffset(List<HunterPart> parts)
    {
        if (_modelOffset >= 0 || parts.Count < 2) return;
        HashSet<long>? common = null;
        foreach (var p in parts.Take(4))
        {
            var info = Info(p.Unit);
            nint model = Reflect.GetPointer(p.Unit, "mpModel");
            if (model == 0) continue;
            var offs = new HashSet<long>();
            for (long off = 0x10; off + 8 <= Math.Min(info.Size, 0x600); off += 8)
                if (*(nint*)(p.Unit.Instance + off) == model) offs.Add(off);
            if (common == null) common = offs; else common.IntersectWith(offs);
        }
        if (common is { Count: > 0 })
        {
            _modelOffset = common.Min();
            Log.Info($"{GameLog.Tag} model resource pointer at 0x{_modelOffset:X}");
            GameLog.Step("model resource pointer found");
        }
    }

    private static string PathAt(Unit u)
    {
        if (_modelOffset < 0) return "";
        nint model = *(nint*)(u.Instance + _modelOffset);
        if (model == 0 || !Reflect.IsReadable(model)) return "";
        try { return TemplateStore.Normalize(new Resource(model, true).FilePath); } catch { return ""; }
    }

    /// <summary>Writes every model near the hunter to a text file, for working out how the game attaches the hunter's pieces.</summary>
    public string DumpNearby(MtObject? player, string file)
    {
        if (player is not Unit pu || pu.Instance == 0) return "no hunter";
        var at = pu.Get<System.Numerics.Vector3>(0x160);
        var lines = new List<string>
        {
            $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  hunter 0x{pu.Instance:X} {Reflect.ClassName(pu)} at {at}, own model: {PathAt(pu)}",
            $"parent field 0x{_parentOffset:X}, model field 0x{_modelOffset:X}, draw flags of hunter 0x{pu.Get<uint>(20):X}",
            "line  instance           dist   flags      class                          parent             path",
        };
        int total = 0;
        for (int line = 0; line < UnitManager.LineCount; line++)
        {
            var ml = UnitManager.GetLine(line);
            if (ml == null) continue;
            int guard = 0;
            foreach (var u in ml.Units)
            {
                if (guard++ > 4096) break;
                total++;
                if (u.Instance == 0) continue;
                var (isModel, size) = Info(u);
                if (!isModel || size < 0x170) continue;
                float d = System.Numerics.Vector3.Distance(u.Get<System.Numerics.Vector3>(0x160), at);
                if (d > 300) continue;
                nint parent = _parentOffset >= 0 && _parentOffset + 8 <= size ? *(nint*)(u.Instance + _parentOffset) : 0;
                string rel = parent == pu.Instance ? " (hunter)" : Parts.Any(x => x.Unit.Instance == parent) ? " (part)" : "";
                lines.Add($"{line,4}  0x{u.Instance:X16} {d,6:0.0} 0x{u.Get<uint>(20):X8} {Reflect.ClassName(u),-30} 0x{parent:X}{rel} {PathAt(u)}");
            }
        }
        lines.Add($"{total} units in all lines");
        File.WriteAllLines(file, lines);
        return $"{lines.Count - 4} models written to {Path.GetFileName(file)}";
    }

    /// <summary>
    /// Finds the field offset of uModel's parent pointer without calling engine code on arbitrary units:
    /// offsets that hold the hunter's address in several models are candidates, and the "mpParent" getter is
    /// called on one of those models only (one of the hunter's own parts) to pick the right one.
    /// </summary>
    private static bool LearnParentOffset(MtObject player, List<(Unit Unit, long Size)> models)
    {
        GameLog.Phase("learn parent pointer");
        var counts = new Dictionary<long, int>();
        (Unit Unit, long Size)? sample = null;
        foreach (var (u, size) in models)
        {
            bool any = false;
            for (long off = 0x10; off + 8 <= size; off += 8)
                if (*(nint*)(u.Instance + off) == player.Instance) { counts[off] = counts.GetValueOrDefault(off) + 1; any = true; }
            if (any) sample ??= (u, size);
        }
        var candidates = counts.Where(kv => kv.Value >= 2).Select(kv => kv.Key).ToHashSet();
        if (candidates.Count == 0 || sample == null) return false;
        if (candidates.Count > 1)
        {
            GameLog.Step("ask the engine for one part's parent");
            var (su, ssize) = sample.Value;
            nint parent = Reflect.GetPointer(su, "mpParent");
            if (parent != player.Instance) return false;
            candidates.RemoveWhere(off => off + 8 > ssize || *(nint*)(su.Instance + off) != parent);
            if (_parentCandidates == null) _parentCandidates = candidates;
            else _parentCandidates.IntersectWith(candidates);
            if (_parentCandidates.Count == 0) { _parentCandidates = null; _parentSamples = 0; return false; }
            if (++_parentSamples < 3 && _parentCandidates.Count > 1) return false;
            candidates = _parentCandidates;
        }
        _parentOffset = candidates.Min();
        Log.Info($"{GameLog.Tag} model parent pointer at 0x{_parentOffset:X} ({candidates.Count} candidate(s))");
        GameLog.Step("parent pointer found");
        return true;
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
