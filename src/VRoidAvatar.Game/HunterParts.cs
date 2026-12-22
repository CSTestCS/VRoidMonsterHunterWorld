using SharpPluginLoader.Core;
using SharpPluginLoader.Core.Resources;
using VRoidAvatar.Conversion;

namespace VRoidAvatar.Game;

internal sealed class HunterPart
{
    public Unit Unit = null!;
    public string Kind = "other";   // helm, body, arm, wst, leg, face, hair, weapon, other
    public string Path = "";
    public string Class = "";
    public bool HiddenByUs;
}

/// <summary>
/// Finds the models attached to the local player's hunter (armour pieces, face, hair, weapon) and hides
/// the ones the user picked, by clearing their draw flag. This only changes what this PC draws: other
/// players still see the normal hunter, nothing is saved, and showing the parts again restores them.
/// The same model list also yields the hunter's wetness and snow values for the avatar.
/// </summary>
internal sealed class HunterParts
{
    public readonly List<HunterPart> Parts = new();
    public float Wetness { get; private set; } = -1;
    public float Snow { get; private set; } = -1;
    public string WeatherSource = "none found";
    public readonly List<string> WeatherProperties = new();
    private int _frame;
    private nint _player;
    private readonly HashSet<nint> _exclude = new();

    public void Exclude(nint unit) { if (unit != 0) _exclude.Add(unit); }

    /// <summary>Rescans now and then; applies the hide flags every frame (the game may reset them).</summary>
    public void Update(MtObject? player, AvatarSettings s, bool avatarVisible)
    {
        nint p = player?.Instance ?? 0;
        if (p != _player) { RestoreAll(); Parts.Clear(); _player = p; _frame = 0; }
        if (p == 0) return;
        if (_frame++ % 90 == 0) Scan(player!);
        foreach (var part in Parts)
        {
            bool hide = avatarVisible && ShouldHide(part.Kind, s);
            try
            {
                if (hide && part.Unit.Draw) { part.Unit.Draw = false; part.HiddenByUs = true; }
                else if (!hide && part.HiddenByUs) { part.Unit.Draw = true; part.HiddenByUs = false; }
            }
            catch { /* unit went away; the next scan drops it */ }
        }
        ReadWeather(player!);
    }

    public static bool ShouldHide(string kind, AvatarSettings s) => kind switch
    {
        "helm" => s.HideHelm, "body" => s.HideBody, "arm" => s.HideArms, "wst" => s.HideWaist, "leg" => s.HideLegs,
        "face" => s.HideFace, "hair" => s.HideHair, "weapon" => s.HideWeapon,
        _ => false,
    };

    public void RestoreAll()
    {
        foreach (var part in Parts)
        {
            if (!part.HiddenByUs) continue;
            try { part.Unit.Draw = true; } catch { }
            part.HiddenByUs = false;
        }
    }

    private void Scan(MtObject player)
    {
        GameLog.Step("scan hunter parts");
        var previous = Parts.ToDictionary(x => x.Unit.Instance);
        var found = new List<HunterPart>();
        var parents = new HashSet<nint> { player.Instance };
        var all = new List<Unit>();
        try
        {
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
        }
        catch (Exception e) { Log.Warn($"{GameLog.Tag} unit scan failed: {e.Message}"); return; }

        // two passes: direct children of the hunter, then children of those (weapon parts and such)
        for (int pass = 0; pass < 2; pass++)
        {
            foreach (var u in all)
            {
                if (u.Instance == player.Instance || _exclude.Contains(u.Instance) || found.Any(f => f.Unit.Instance == u.Instance)) continue;
                nint parent;
                try
                {
                    if (!u.Is("uModel")) continue;
                    parent = Reflect.GetPointer(u, "mpParent");
                }
                catch { continue; }
                if (!parents.Contains(parent)) continue;
                var part = previous.TryGetValue(u.Instance, out var old) ? old : new HunterPart { Unit = u };
                part.Class = Reflect.ClassName(u);
                part.Path = ModelPath(u);
                part.Kind = Classify(part.Path, part.Class);
                found.Add(part);
            }
            foreach (var f in found) parents.Add(f.Unit.Instance);
        }
        // parts that disappeared: forget them (their units are gone or re-parented)
        Parts.Clear();
        Parts.AddRange(found);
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

    /// <summary>
    /// The hunter's wetness: float properties named like "...Wet..." on the hunter and its parts (the face
    /// model exposes mWetRate). Snow likewise. The largest value in 0..1 wins.
    /// </summary>
    private void ReadWeather(MtObject player)
    {
        if (_frame % 6 != 1) return;
        float wet = -1, snow = -1;
        string source = "";
        WeatherProperties.Clear();
        void Probe(MtObject o, string label)
        {
            foreach (var (name, v) in Reflect.FloatsNamed(o, "wet", "snow"))
            {
                WeatherProperties.Add($"{label}.{name} = {v:0.###}");
                if (v < 0 || v > 1.001f) continue;
                if (name.Contains("snow", StringComparison.OrdinalIgnoreCase)) { if (name.Contains("Rate", StringComparison.OrdinalIgnoreCase) || name.Contains("Blend")) snow = Math.Max(snow, v); }
                else if (name.Contains("Rate", StringComparison.OrdinalIgnoreCase) || name.EndsWith("WetBlend")) { if (v > wet) { wet = v; source = $"{label}.{name}"; } }
            }
        }
        try
        {
            Probe(player, Reflect.ClassName(player));
            foreach (var part in Parts) Probe(part.Unit, part.Kind);
        }
        catch { }
        Wetness = wet;
        Snow = snow;
        WeatherSource = wet >= 0 ? source : "none found";
    }
}
