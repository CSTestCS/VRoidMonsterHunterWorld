using System.Numerics;
using ImGuiNET;
using VRoidAvatar.Conversion;
using VRoidAvatar.Gltf;

namespace VRoidAvatar.Game;

/// <summary>Menu sections both mods share (the layout follows the Rise mod's menu).</summary>
internal static class SharedUi
{
    public static readonly string[] PresetNames = Enum.GetNames<SurfacePreset>();
    public static readonly Vector4 Warn = new(1f, 0.6f, 0.3f, 1f);
    public static readonly Vector4 Good = new(0.5f, 1f, 0.5f, 1f);

    public static bool AvatarPicker(AvatarSettings s, string[] files, string avatarDir, out bool reload)
    {
        bool changed = false;
        reload = false;
        if (files.Length == 0)
        {
            ImGui.TextColored(Warn, "No avatars found!");
            ImGui.Text("Put your .vrm files into:");
            ImGui.Text($"  <game folder>\\{avatarDir}");
        }
        else
        {
            int current = Math.Max(0, Array.IndexOf(files, s.Avatar));
            if (ImGui.Combo("Avatar", ref current, files, files.Length) && files[current] != s.Avatar)
            {
                s.Avatar = files[current];
                changed = reload = true;
            }
        }
        if (ImGui.Button("Reload avatar / re-scan folder")) reload = true;
        return changed;
    }

    public static bool Size(AvatarSettings s, string note)
    {
        if (!ImGui.TreeNode("Size & position")) return false;
        bool changed = false;
        float size = s.SizeScale, h = s.HeightOffset, f = s.ForwardOffset, side = s.SideOffset;
        if (ImGui.SliderFloat("Size (1 = hunter's height)", ref size, 0.5f, 1.5f)) { s.SizeScale = size; changed = true; }
        if (ImGui.SliderFloat("Raise / lower", ref h, -20f, 20f)) { s.HeightOffset = h; changed = true; }
        if (ImGui.SliderFloat("Forward / back", ref f, -20f, 20f)) { s.ForwardOffset = f; changed = true; }
        if (ImGui.SliderFloat("Left / right", ref side, -20f, 20f)) { s.SideOffset = side; changed = true; }
        if (ImGui.Button("Reset size and position")) { s.SizeScale = 1; s.HeightOffset = s.ForwardOffset = s.SideOffset = 0; changed = true; }
        ImGui.TextWrapped("The avatar keeps its own proportions; it is scaled as a whole so its head is as high as the hunter's, and it copies the hunter's movements bone by bone. " + note);
        ImGui.TreePop();
        return changed;
    }

    public static bool Materials(AvatarSettings s, string avatarKey, IReadOnlyList<VrmMaterial> materials, string note, bool emissive = true)
    {
        if (!ImGui.TreeNode("Materials")) return false;
        bool changed = false;
        if (materials.Count == 0) ImGui.Text("(load an avatar to edit its materials)");
        else ImGui.Text($"Surface of each part (saved for {avatarKey}):");
        ImGui.TextWrapped(note);
        foreach (var m in materials)
        {
            var ms = s.MaterialFor(avatarKey, m.Name);
            int preset = (int)ms.Preset;
            ImGui.PushID(m.Name);
            if (ImGui.Combo(m.Name, ref preset, PresetNames, PresetNames.Length)) { ms.Preset = (SurfacePreset)preset; changed = true; }
            if (ms.Preset == SurfacePreset.Auto) { ImGui.SameLine(); ImGui.TextDisabled($"({SurfacePresets.Guess(m)})"); }
            float rough = ms.Roughness;
            if (ImGui.SliderFloat("roughness", ref rough, 0.2f, 2f)) { ms.Roughness = rough; changed = true; }
            if (emissive)
            {
                float em = ms.Emissive;
                if (ImGui.SliderFloat("glow", ref em, 0f, 3f)) { ms.Emissive = em; changed = true; }
            }
            ImGui.PopID();
        }
        if (materials.Count > 0 && ImGui.Button("Reset this avatar's materials to automatic"))
        {
            foreach (var m in materials) s.Materials.Remove(avatarKey + "|" + m.Name);
            changed = true;
        }
        int max = s.MaxTextureSize;
        if (ImGui.SliderInt("Max texture size", ref max, 256, 4096)) { s.MaxTextureSize = max; changed = true; }
        ImGui.TreePop();
        return changed;
    }

    public static bool Physics(AvatarSettings s, string status)
    {
        if (!ImGui.TreeNode("Physics (hair, skirt, accessories)")) return false;
        bool changed = false;
        var p = s.Physics;
        bool en = p.Enabled, col = p.Collision;
        float st = p.Stiffness, gr = p.Gravity, da = p.Damping, wi = p.Wind;
        int len = p.MaxChainLength;
        if (ImGui.Checkbox("Physics", ref en)) { p.Enabled = en; changed = true; }
        if (ImGui.Checkbox("Collide with the body", ref col)) { p.Collision = col; changed = true; }
        if (ImGui.SliderFloat("Stiffness", ref st, 0.1f, 4f)) { p.Stiffness = st; changed = true; }
        if (ImGui.SliderFloat("Gravity", ref gr, 0f, 3f)) { p.Gravity = gr; changed = true; }
        if (ImGui.SliderFloat("Damping", ref da, 0.1f, 3f)) { p.Damping = da; changed = true; }
        if (ImGui.SliderFloat("Wind", ref wi, 0f, 3f)) { p.Wind = wi; changed = true; }
        if (ImGui.SliderInt("Max joints per chain (0 = all)", ref len, 0, 16)) { p.MaxChainLength = len; changed = true; }
        ImGui.TextDisabled(status);
        ImGui.TreePop();
        return changed;
    }

    public static bool Weather(AvatarSettings s, HunterParts parts, float wet, float snow)
    {
        if (!ImGui.TreeNode("Water & snow")) return false;
        bool changed = false;
        var w = s.Weather;
        bool fw = w.FollowHunterWetness, fs = w.FollowHunterSnow;
        float ew = w.ExtraWetness, es = w.ExtraSnow, dry = w.DryingSpeed;
        if (ImGui.Checkbox("Get wet when the hunter does", ref fw)) { w.FollowHunterWetness = fw; changed = true; }
        if (ImGui.Checkbox("Collect snow when the hunter does", ref fs)) { w.FollowHunterSnow = fs; changed = true; }
        bool wl = w.WetLook;
        if (ImGui.Checkbox("Wet look (gradually darker and glossier while wet)", ref wl)) { w.WetLook = wl; changed = true; }
        if (ImGui.SliderFloat("Extra wetness", ref ew, 0f, 1f)) { w.ExtraWetness = ew; changed = true; }
        if (ImGui.SliderFloat("Extra snow", ref es, 0f, 1f)) { w.ExtraSnow = es; changed = true; }
        if (ImGui.SliderFloat("Drying speed", ref dry, 0.005f, 0.5f)) { w.DryingSpeed = dry; changed = true; }
        ImGui.Text($"Now: wet {wet:0.00}, snow {snow:0.00}");
        ImGui.TextDisabled($"Hunter wetness from: {parts.WeatherSource}");
        if (parts.WeatherProperties.Count > 0 && ImGui.TreeNode("Values the game reports"))
        {
            foreach (var line in parts.WeatherProperties.Take(40)) ImGui.TextDisabled(line);
            ImGui.TreePop();
        }
        ImGui.TreePop();
        return changed;
    }

    public static bool Parts(AvatarSettings s, HunterParts parts)
    {
        if (!ImGui.TreeNode("Hunter")) return false;
        bool changed = false;
        bool Box(string label, bool v, Action<bool> set)
        {
            if (ImGui.Checkbox(label, ref v)) { set(v); changed = true; }
            return v;
        }
        Box("Hide helm", s.HideHelm, v => s.HideHelm = v);
        Box("Hide body armour", s.HideBody, v => s.HideBody = v);
        Box("Hide arms", s.HideArms, v => s.HideArms = v);
        Box("Hide waist", s.HideWaist, v => s.HideWaist = v);
        Box("Hide legs", s.HideLegs, v => s.HideLegs = v);
        Box("Hide face", s.HideFace, v => s.HideFace = v);
        Box("Hide hair", s.HideHair, v => s.HideHair = v);
        Box("Hide weapon", s.HideWeapon, v => s.HideWeapon = v);
        Box("Fade out when the camera is close (like the hunter)", s.FadeNearCamera, v => s.FadeNearCamera = v);
        ImGui.TextWrapped("Hiding only changes what your PC draws; other players see your normal hunter. Other hunters wearing the same piece also lose it on your screen while it is hidden.");
        ImGui.TextDisabled("Hiding: " + HunterParts.HideStatus);
        if (parts.Parts.Count == 0) ImGui.TextDisabled("No hunter parts found yet.");
        if (parts.Parts.Count > 0 && ImGui.TreeNode($"Hunter parts ({parts.Parts.Count})"))
        {
            foreach (var p in parts.Parts)
                ImGui.TextDisabled($"{(p.HiddenByUs ? "[hidden]  " : "[visible] ")}{p.Kind}: {(p.Path.Length > 0 ? p.Path : p.Class)}");
            ImGui.TreePop();
        }
        ImGui.TreePop();
        return changed;
    }

    public static void Lines(IEnumerable<string> lines)
    {
        foreach (var l in lines) ImGui.TextWrapped("  " + l);
    }
}

/// <summary>The avatars folder and settings file of one mod.</summary>
internal sealed class ModPaths
{
    public readonly string PluginDir, AvatarDir, SettingsPath, CacheDir;

    public ModPaths(string folderName)
    {
        PluginDir = Path.Combine("nativePC", "plugins", "CSharp", folderName);
        AvatarDir = Path.Combine(PluginDir, "avatars");
        SettingsPath = Path.Combine(PluginDir, "settings.json");
        CacheDir = Path.Combine(PluginDir, "cache");
    }

    public string[] ScanAvatars()
    {
        try
        {
            Directory.CreateDirectory(AvatarDir);
            return Directory.GetFiles(AvatarDir, "*.vrm").Select(Path.GetFileName).OfType<string>().OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray();
        }
        catch (Exception) { return Array.Empty<string>(); }
    }
}

/// <summary>Smoothed wetness / snow for the avatar: follows the game's value when there is one, dries slowly otherwise.</summary>
internal sealed class WeatherState
{
    public float Wet, Snow;

    public void Update(AvatarSettings s, HunterParts parts, float dt)
    {
        var w = s.Weather;
        // following the hunter: exactly the hunter's value (soaked hunter = soaked avatar, drying together);
        // "extra" is a floor on top. Without a game value, the avatar dries at its own speed.
        if (w.FollowHunterWetness && parts.Wetness >= 0) Wet = Math.Clamp(Math.Max(parts.Wetness, w.ExtraWetness), 0f, 1f);
        else Wet = Approach(Wet, w.ExtraWetness, dt, w.DryingSpeed);
        if (w.FollowHunterSnow && parts.Snow >= 0) Snow = Math.Clamp(Math.Max(parts.Snow, w.ExtraSnow), 0f, 1f);
        else Snow = Approach(Snow, w.ExtraSnow, dt, w.DryingSpeed);
    }

    private static float Approach(float v, float target, float dt, float drySpeed)
    {
        // soaking is quick, drying is slow
        float rate = target > v ? 2f : drySpeed;
        float step = rate * Math.Clamp(dt, 0f, 0.25f);
        return target > v ? MathF.Min(target, v + step) : MathF.Max(target, v - step);
    }
}
