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
            _savedTransparency.Clear();
            _frame = 0;
            Wetness = Snow = -1;
        }
        var player = hunter.Player;
        if (!hunter.Stable || player == null) return;
        if (_frame++ % 90 == 0) { GameLog.Phase("scan hunter parts"); Scan(player); }
        // the hunter's transparency as the game sets it (not while this mod writes it)
        var pu = (Unit)player;
        float t = pu.Get<float>((nint)TransparencyOffset);
        if (_savedTransparency.TryGetValue(pu.Instance, out var saved)) t = saved;
        HunterTransparency = float.IsFinite(t) && t >= 0 && t <= 1.001f ? t : float.NaN;
        GameLog.Phase("hide hunter parts");
        Apply(s, avatarVisible);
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
        foreach (var part in Parts)
        {
            if (!part.HiddenByUs) continue;
            try { if (Alive(part)) Show(part); } catch { }
            part.HiddenByUs = false;
        }
        _hidden.Clear();
    }

    // ---- hiding ---------------------------------------------------------------------------------------
    // SharpPluginLoader's Unit.Draw is a guessed bit of the unit flags; the game re-sets it every frame and on
    // the hunter it only darkened the model. The game's own "Draw" property (getter/setter in its type
    // information) is used instead, re-applied every frame. The second method writes mTransparency = 0.
    // Setters are only called if their address lies in the game's code; the Draw result is read back.

    public static string HideStatus { get; private set; } = "not tried yet";
    private string _method = "";
    private readonly Dictionary<nint, float> _savedTransparency = new();
    private const long TransparencyOffset = 0x314;  // uModel::mTransparency (plain field)

    /// <summary>The hunter's own transparency value, as the game set it (the avatar copies it); NaN if unknown.</summary>
    public float HunterTransparency { get; private set; } = float.NaN;

    private static bool InGameCode(nint f) => f >= 0x140001000 && f < 0x150000000;

    private static bool? GetDraw(Unit u)
    {
        var p = Reflect.Find(u, "Draw");
        if (p == null || p.IsArray || p.Offset >= 0 || p.Getter == 0 || !InGameCode(p.Getter)) return null;
        return ((delegate* unmanaged<nint, byte>)p.Getter)(u.Instance) != 0;
    }

    public static bool SetDraw(Unit u, bool value)
    {
        var p = Reflect.Find(u, "Draw");
        if (p == null || p.IsArray || p.Offset >= 0 || p.Setter == 0 || !InGameCode(p.Setter)) return false;
        ((delegate* unmanaged<nint, byte, void>)p.Setter)(u.Instance, (byte)(value ? 1 : 0));
        return true;
    }

    private static bool UsesTransparency(AvatarSettings s) => s.HideMethod == "transparency";

    private void Hide(HunterPart part, AvatarSettings s)
    {
        var u = part.Unit;
        if (UsesTransparency(s))
        {
            if (!_savedTransparency.ContainsKey(u.Instance)) _savedTransparency[u.Instance] = u.Get<float>((nint)TransparencyOffset);
            u.Set((nint)TransparencyOffset, 0f);
            if (!part.HiddenByUs) GameLog.Step("hide a hunter part (transparency)");
            HideStatus = "transparency set to 0 every frame";
        }
        else
        {
            bool? shown = GetDraw(u);
            if (shown == null) { HideStatus = $"{part.Class} has no usable Draw property"; return; }
            if (shown == true)
            {
                if (!part.HiddenByUs) GameLog.Step("hide a hunter part (Draw property)");
                if (!SetDraw(u, false)) { HideStatus = $"{part.Class} has no usable Draw setter"; return; }
                if (GetDraw(u) != false) { HideStatus = $"the game kept {part.Kind} drawn after Draw = false"; GameLog.Step("Draw = false did not take"); return; }
            }
            HideStatus = "Draw property set to false every frame";
        }
        part.HiddenByUs = true;
        _hidden[u.Instance] = part.VTable;
    }

    private void Show(HunterPart part)
    {
        var u = part.Unit;
        if (_savedTransparency.Remove(u.Instance, out var t)) u.Set((nint)TransparencyOffset, t);
        if (_method != "transparency") SetDraw(u, true);
        part.HiddenByUs = false;
        _hidden.Remove(u.Instance);
    }

    /// <summary>Applies the hiding to every live part; called each update and again right after the hunter animates.</summary>
    public void Apply(AvatarSettings s, bool avatarVisible)
    {
        if (_method != s.HideMethod)
        {
            // method changed: undo the old one first
            foreach (var part in Parts) if (part.HiddenByUs && Alive(part)) Show(part);
            _savedTransparency.Clear();
            _method = s.HideMethod;
        }
        foreach (var part in Parts)
        {
            if (!Alive(part)) continue;
            bool hide = avatarVisible && ShouldHide(part.Kind, s);
            if (hide) Hide(part, s);
            else if (part.HiddenByUs) Show(part);
        }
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
                if (isModel) models.Add((u, size));
            }
        }
        if (_parentOffset < 0) LearnParentOffset(player, models);   // the search below works without it too

        var found = new List<HunterPart>();
        var taken = new HashSet<nint>();
        var parents = new HashSet<nint> { player.Instance };
        // two passes: direct children of the hunter, then children of those (weapon parts and such)
        for (int pass = 0; pass < 2; pass++)
        {
            foreach (var (u, size) in models)
            {
                if (_parentOffset < 0 || taken.Contains(u.Instance) || _parentOffset + 8 > Math.Min(size, 0x600)) continue;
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

        // Pieces attached some other way: the face holds the hunter in another field, and the helm and hair hang
        // from the face. A player model (pl\...) that holds a pointer to the hunter or to one of its pieces belongs
        // to this hunter (other hunters' pieces point at their own hunter). Model files are read directly once
        // the field holding them is known (learned from the parts above).
        if (_modelOffset < 0 && player is Unit hu) TryKnownModelOffset(hu);
        LearnModelOffset(found);
        if (_modelOffset >= 0)
        {
            for (int pass = 0; pass < 4; pass++)
            {
                bool added = false;
                foreach (var (u, size) in models)
                {
                    if (taken.Contains(u.Instance)) continue;
                    string path = PathAt(u, size);
                    if (!path.StartsWith("pl\\")) continue;
                    if (!HoldsPointer(u, size, parents)) continue;
                    found.Add(Make(u, path, previous));
                    taken.Add(u.Instance);
                    parents.Add(u.Instance);
                    added = true;
                }
                if (!added) break;
            }
        }
        // the hunter object itself draws the body armour
        if (player is Unit pu && PathAt(pu, 0x600).StartsWith("pl\\"))
            found.Add(Make(pu, PathAt(pu, 0x600), previous));   // last: hiding is first tried on an armour piece
        Parts.Clear();
        Parts.AddRange(found);
    }

    private HunterPart Make(Unit u, string path, Dictionary<nint, HunterPart> previous)
    {
        if (previous.TryGetValue(u.Instance, out var part)) return part;
        part = new HunterPart { Unit = u, VTable = *(nint*)u.Instance, Class = Reflect.ClassName(u), Path = path };
        part.Kind = HunterPartKinds.Classify(path, part.Class);
        if (_hidden.TryGetValue(u.Instance, out var vt) && vt == part.VTable) part.HiddenByUs = true;
        return part;
    }

    private static bool HoldsPointer(Unit u, long size, HashSet<nint> targets)
    {
        long end = Math.Min(size, 0x2000);
        for (long off = 0x10; off + 8 <= end; off += 8)
            if (targets.Contains(*(nint*)(u.Instance + off))) return true;
        return false;
    }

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

    private static string PathAt(Unit u, long size = 0x600)
    {
        if (_modelOffset < 0 || _modelOffset + 8 > size) return "";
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
    private const long KnownParentOffset = 0x548, KnownModelOffset = 0x2A0;
    private static int _parentTries;

    /// <summary>The model-file field seen in this game version, accepted if the hunter's own model is found there.</summary>
    private static void TryKnownModelOffset(Unit hunter)
    {
        nint model = *(nint*)(hunter.Instance + KnownModelOffset);
        if (model == 0 || !Reflect.IsReadable(model)) return;
        try
        {
            var path = TemplateStore.Normalize(new Resource(model, true).FilePath);
            if (!path.StartsWith("pl\\")) return;
        }
        catch { return; }
        _modelOffset = KnownModelOffset;
        GameLog.Step("model resource pointer found");
    }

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
        if (candidates.Count == 0) return false;
        if (candidates.Contains(KnownParentOffset)) candidates = new HashSet<long> { KnownParentOffset };   // as seen in this game version
        if (candidates.Count > 1)
        {
            // ask the engine about a different model each time (one that holds the hunter at a candidate field)
            var samples = models.Where(m => candidates.Any(off => off + 8 <= m.Size && *(nint*)(m.Unit.Instance + off) == player.Instance)).ToList();
            if (samples.Count == 0) return false;
            var (su, ssize) = samples[_parentTries++ % samples.Count];
            GameLog.Step("ask the engine for one part's parent");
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
        if (path.Contains("\\face\\") || path.Contains("f_face") || path.Contains("m_face") || cls == "uFacialModel" || cls == "uPlFace") return "face";
        if (path.Contains("\\hair\\")) return "hair";
        if (path.Contains("_equip\\")) return "body";
        return "other";
    }
}
