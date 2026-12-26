using System.Runtime.InteropServices;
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
            _hiddenModels.Clear();   // the resources may have been unloaded with the old stage: not touched
            _frame = 0;
            Wetness = Snow = -1;
        }
        var player = hunter.Player;
        if (!hunter.Stable || player == null) return;
        if (_frame++ % 90 == 0) { GameLog.Phase("scan hunter parts"); Scan(player); }
        // the hunter's transparency as the game sets it (not while this mod writes it)
        var pu = (Unit)player;
        float t = pu.Get<float>((nint)TransparencyOffset);
        HunterTransparency = float.IsFinite(t) && t >= 0 && t <= 1.001f ? t : float.NaN;
        GameLog.Phase("hide hunter parts");
        Apply(hunter, s, avatarVisible);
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
    // The hunter's pieces are hidden in their model resource (rModel, at the unit's model field): its mesh
    // table (pointer at 0xC8, count at 0xD0, 80 bytes per mesh) holds a visibility value in each mesh's first
    // 16 bits. Hiding moves that value into the mesh's spare 16 bits at +10 (zero otherwise) and writes 0;
    // showing moves it back. This is the technique the "New Camera" plugin uses to toggle armour parts.
    // Neither the unit's draw flag nor its transparency hides anything: the game drives those every frame.
    // The resource is shared by every model loaded from the same file, so other hunters wearing the same
    // piece lose it on this screen too; nothing is saved or sent, and showing restores it.

    public static string HideStatus { get; private set; } = "not tried yet";
    private const int MeshTable = 0xC8, MeshCount = 0xD0, MeshSize = 80;
    private const long TransparencyOffset = 0x314;  // uModel::mTransparency (plain field)
    // model resources this mod hid meshes in (resource -> unit it was found through)
    private readonly Dictionary<nint, nint> _hiddenModels = new();

    /// <summary>The hunter's own transparency value, as the game set it (the avatar copies it); NaN if unknown.</summary>
    public float HunterTransparency { get; private set; } = float.NaN;

    private static nint ModelOf(Unit u) => _modelOffset >= 0 ? *(nint*)(u.Instance + _modelOffset) : 0;

    /// <summary>Sets every mesh of a model resource hidden or shown; returns how many meshes it changed, -1 if unreadable.</summary>
    // vtable of the game's model resource class (rModel), from the first model whose path checked out
    private static nint _rModelVTable;

    private static int SetMeshes(nint model, bool hide, bool ours = false)
    {
        if (model == 0 || !Reflect.IsReadable(model)) return -1;
        nint vt = *(nint*)model;
        if (_rModelVTable == 0)
        {
            var path = Marshal.PtrToStringAnsi(model + 12) ?? "";
            if (!path.StartsWith("pl\\") || vt < 0x140000000 || vt >= 0x150000000) return -1;
            _rModelVTable = vt;
        }
        if (vt != _rModelVTable) return -1;   // not (or no longer) a model resource: never written
        nint meshes = *(nint*)(model + MeshTable);
        int count = *(int*)(model + MeshCount);
        if (meshes == 0 || count <= 0 || count > 8192) return -1;
        if (!Reflect.IsReadable(meshes) || !Reflect.IsReadable(meshes + (count - 1) * MeshSize)) return -1;
        int changed = 0;
        for (int i = 0; i < count; i++)
        {
            ushort* vis = (ushort*)(meshes + i * MeshSize);
            ushort* stash = (ushort*)(meshes + i * MeshSize + 10);
            if (hide && *vis != 0 && *stash == 0) { *stash = *vis; *vis = 0; changed++; }
            else if (hide && ours && *vis != 0) { *vis = 0; changed++; }   // the game wrote the value back; the stash still holds it
            else if (!hide && *vis == 0 && *stash != 0) { *vis = *stash; *stash = 0; changed++; }
        }
        return changed;
    }

    private void Hide(HunterPart part)
    {
        nint model = ModelOf(part.Unit);
        if (model == 0) { HideStatus = "the model field is not known yet"; return; }
        int changed = SetMeshes(model, true, _hiddenModels.ContainsKey(model));
        if (changed < 0) { HideStatus = $"the mesh table of {part.Kind} could not be read"; return; }
        if (!part.HiddenByUs)
        {
            GameLog.Step("hide a hunter part (meshes)");
            part.HiddenByUs = true;
            _hidden[part.Unit.Instance] = part.VTable;
        }
        _hiddenModels[model] = part.Unit.Instance;
        HideStatus = $"working ({_hiddenModels.Count} models hidden)";
    }

    private void Show(HunterPart part)
    {
        nint model = ModelOf(part.Unit);
        if (model != 0 && _hiddenModels.Remove(model)) SetMeshes(model, false);
        part.HiddenByUs = false;
        _hidden.Remove(part.Unit.Instance);
    }

    /// <summary>Applies the hiding to every live part; called each update and again right after the hunter animates.</summary>
    public void Apply(HunterTracker hunter, AvatarSettings s, bool avatarVisible)
    {
        // parts found before a scene change may have been freed: they are dropped on the next update
        if (hunter.Generation != _generation || !hunter.Stable) return;
        foreach (var part in Parts)
        {
            if (!Alive(part)) continue;
            bool hide = avatarVisible && ShouldHide(part.Kind, s);
            if (hide) Hide(part);
            else if (part.HiddenByUs) Show(part);
        }
    }

    // kept for the avatar's own visibility: the game's Draw property
    private static bool InGameCode(nint f) => f >= 0x140001000 && f < 0x150000000;

    public static bool SetDraw(Unit u, bool value)
    {
        var p = Reflect.Find(u, "Draw");
        if (p == null || p.IsArray || p.Offset >= 0 || p.Setter == 0 || !InGameCode(p.Setter)) return false;
        ((delegate* unmanaged<nint, byte, void>)p.Setter)(u.Instance, (byte)(value ? 1 : 0));
        return true;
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
    // The hunter's wetness per body region (head, body, waist, legs; 40 bytes apart), as the game keeps it on
    // the player object. Offset from the "New Camera" plugin's wetness controls.
    private const int PlayerWetness = 0x13BD0, PlayerWetnessStride = 40;

    /// <summary>The hunter's four wetness values, or null if they do not look like wetness.</summary>
    public static float[]? PlayerWet(MtObject player)
    {
        var w = new float[4];
        for (int i = 0; i < 4; i++)
        {
            w[i] = *(float*)(player.Instance + PlayerWetness + i * PlayerWetnessStride);
            if (!float.IsFinite(w[i]) || w[i] < -0.001f || w[i] > 1.001f) return null;
        }
        return w;
    }

    // ---- where armour pieces keep their wetness ----
    // The game copies the hunter's wetness into each armour piece, and the piece's shader reads it from there.
    // The avatar has no wetness property of its own, so while the hunter is wet the mod looks for the field in
    // the armour pieces that holds the same value over several different values. If it lies in the part of the
    // object every model has (uModel), the avatar gets the value written to the same field.
    public static long ArmourWetOffset { get; private set; } = -1;
    public static string WetSearch { get; private set; } = "waits until the hunter is wet";
    private readonly Dictionary<long, (int Hits, float Last, int Distinct)> _wetCandidates = new();
    private int _wetSamples;

    private void SearchWetField(float[] w)
    {
        if (ArmourWetOffset >= 0) return;
        float max = w.Max();
        if (max < 0.05f || max > 0.995f) return;
        var piece = Parts.FirstOrDefault(p => Alive(p) && p.Kind is "leg" or "arm" or "wst");
        if (piece == null) { WetSearch = "no armour piece to compare with"; return; }
        long size = Math.Min(Info(piece.Unit).Size, 0x2000);
        _wetSamples++;
        var seen = new HashSet<long>();
        for (long off = 0x10; off + 4 <= size; off += 4)
        {
            float v = *(float*)(piece.Unit.Instance + off);
            if (!float.IsFinite(v) || v < 0.04f || v > 1f) continue;
            if (!w.Any(x => MathF.Abs(x - v) < 0.0005f)) continue;
            seen.Add(off);
            var c = _wetCandidates.TryGetValue(off, out var k) ? k : (Hits: 0, Last: -1f, Distinct: 0);
            _wetCandidates[off] = (c.Hits + 1, v, c.Distinct + (MathF.Abs(c.Last - v) > 0.002f ? 1 : 0));
        }
        foreach (var off in _wetCandidates.Keys.Where(o => !seen.Contains(o)).ToList()) _wetCandidates.Remove(off);
        var best = _wetCandidates.Where(kv => kv.Value.Distinct >= 4).OrderBy(kv => kv.Key).Select(kv => (long?)kv.Key).FirstOrDefault();
        if (best is long found)
        {
            ArmourWetOffset = found;
            WetSearch = $"found at 0x{found:X} in the armour pieces";
            GameLog.Step($"armour wetness field found at 0x{found:X}");
            Log.Info($"{GameLog.Tag} armour wetness field at 0x{found:X}");
        }
        else WetSearch = $"searching ({_wetCandidates.Count} candidates after {_wetSamples} samples; stay wet a little longer)";
    }

    // ---- where the hunter's materials keep their wetness ----
    // Armour keeps its wetness in a field only armour has (0x540), so writing it on the avatar does nothing.
    // The shader reads it from the model's materials (mpMaterials): the mod looks, in the body's materials and
    // one pointer deep, for the float that follows the hunter's wetness, then writes the same place in the
    // avatar's materials, which are copies of the body armour's (same class, same layout).
    private const int MatScan = 0x600, MatPtrScan = 0x200, MatDeepScan = 0x400;
    private static long _matPtr = -2, _matOff = -1;   // pointer field (-1: in the material itself) and offset
    private static nint _matVTable;
    public static string MaterialWetSearch { get; private set; } = "waits until the hunter is wet";
    private readonly Dictionary<(long Ptr, long Off), (float Last, int Distinct)> _matCandidates = new();
    private int _matSamples;

    private static nint MatBase(nint mat, long ptr)
    {
        if (ptr < 0) return mat;
        nint deep = *(nint*)(mat + ptr);
        return Reflect.IsMapped(deep, MatDeepScan) ? deep : 0;
    }

    private void SearchMaterialWet(MtObject player, float[] w)
    {
        if (_matOff >= 0) return;
        float max = w.Max();
        if (max < 0.05f || max > 0.995f) return;
        var mats = Reflect.Objects(player, "mpMaterials");
        if (mats.Count == 0) { MaterialWetSearch = "the hunter's materials could not be read"; return; }
        _matSamples++;
        var seen = new HashSet<(long, long)>();
        void Look(nint mat, long ptr, nint at, long len)
        {
            if (!Reflect.IsMapped(at, len)) return;
            for (long off = 0; off + 4 <= len; off += 4)
            {
                float v = *(float*)(at + off);
                if (!float.IsFinite(v) || v < 0.04f || v > 1f || !w.Any(x => MathF.Abs(x - v) < 0.0005f)) continue;
                var key = (ptr, off);
                if (!seen.Add(key)) continue;
                var c = _matCandidates.TryGetValue(key, out var k) ? k : (Last: -1f, Distinct: 0);
                _matCandidates[key] = (v, c.Distinct + (MathF.Abs(c.Last - v) > 0.002f ? 1 : 0));
            }
        }
        foreach (var mat in mats.Take(16))
        {
            Look(mat, -1, mat, MatScan);
            if (!Reflect.IsMapped(mat, MatPtrScan)) continue;
            for (long po = 8; po < MatPtrScan; po += 8)
            {
                nint deep = *(nint*)(mat + po);
                if (deep != mat && Reflect.IsReadable(deep)) Look(mat, po, deep, MatDeepScan);
            }
        }
        foreach (var key in _matCandidates.Keys.Where(k => !seen.Contains(k)).ToList()) _matCandidates.Remove(key);
        var best = _matCandidates.Where(kv => kv.Value.Distinct >= 4).OrderBy(kv => kv.Key.Ptr).ThenBy(kv => kv.Key.Off).Select(kv => kv.Key).FirstOrDefault((Ptr: -2L, Off: -1L));
        if (best.Off >= 0)
        {
            _matPtr = best.Ptr; _matOff = best.Off; _matVTable = *(nint*)mats[0];
            MaterialWetSearch = best.Ptr < 0 ? $"found at 0x{best.Off:X} in each material" : $"found at 0x{best.Off:X} behind the pointer at 0x{best.Ptr:X} of each material";
            GameLog.Step("material wetness field found");
            Log.Info($"{GameLog.Tag} material wetness: {MaterialWetSearch}");
        }
        else MaterialWetSearch = $"searching ({_matCandidates.Count} candidates after {_matSamples} samples; stay wet a little longer)";
    }

    /// <summary>Writes the wetness into the avatar's materials where the hunter's keep it; how many were written.</summary>
    public static int WriteMaterialWetness(MtObject avatar, float wet)
    {
        if (_matOff < 0) return 0;
        int n = 0;
        foreach (var mat in Reflect.Objects(avatar, "mpMaterials"))
        {
            if (*(nint*)mat != _matVTable) continue;   // only the same kind of material object
            nint at = MatBase(mat, _matPtr);
            if (at == 0 || !Reflect.IsMapped(at + (nint)_matOff, 4)) continue;
            *(float*)(at + (nint)_matOff) = wet;
            n++;
        }
        return n;
    }

    /// <summary>
    /// Reads the hunter's wetness and snow. Wetness comes from the player's own wetness values (the largest
    /// of the four regions); the named-property probe below is only a fallback and reports what it finds.
    /// </summary>
    private void ReadWeather(MtObject player)
    {
        float wet = -1, snow = -1;
        string source = "";
        WeatherProperties.Clear();
        var pw = PlayerWet(player);
        if (pw != null)
        {
            wet = pw.Max();
            source = $"hunter (head {pw[0]:0.##}, body {pw[1]:0.##}, waist {pw[2]:0.##}, legs {pw[3]:0.##})";
            SearchWetField(pw);
            SearchMaterialWet(player, pw);
        }
        void Probe(MtObject o, string label)
        {
            foreach (var (name, v) in Reflect.FloatFieldsNamed(o, "wet", "snow"))
            {
                WeatherProperties.Add($"{label}.{name} = {v:0.###}");
                if (v < 0 || v > 1.001f) continue;
                if (name.Contains("snow", StringComparison.OrdinalIgnoreCase)) { if (name.Contains("Rate", StringComparison.OrdinalIgnoreCase) || name.Contains("Blend")) snow = Math.Max(snow, v); }
                else if (pw == null && (name.Contains("Rate", StringComparison.OrdinalIgnoreCase) || name.EndsWith("WetBlend"))) { if (v > wet) { wet = v; source = $"{label}.{name}"; } }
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
