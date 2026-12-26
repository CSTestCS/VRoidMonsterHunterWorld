using System.Numerics;
using ImGuiNET;
using SharpPluginLoader.Core;
using SharpPluginLoader.Core.Components;
using SharpPluginLoader.Core.Entities;
using SharpPluginLoader.Core.IO;
using SharpPluginLoader.Core.Resources;
using VRoidAvatar.Conversion;
using VRoidAvatar.Game;
using VRoidAvatar.Gltf;

namespace VRoidAvatar.Native;

/// <summary>
/// VRoid Avatar (native model) for Monster Hunter: World. Shows a VRM avatar in place of the local player's
/// hunter as an extra game model: the avatar keeps its own proportions, is scaled to the hunter's height and
/// copies the hunter's animation every frame. Its materials are copies of the hunter's own game materials, so
/// the game lights and shadows it and makes it wet in water and rain. Everything happens on this PC only:
/// no game file is replaced, nothing is sent over the network and nothing is saved to the save data.
/// </summary>
public sealed class NativePlugin : IPlugin
{
    public string Name => "VRoid Avatar (native model)";
    public string Author => "VRoid Avatar contributors";

    private const string OutputRoot = "vroid";
    private readonly ModPaths _paths = new("VRoidAvatarNative");
    private AvatarSettings _settings = new();
    private TemplateStore _store = null!;
    private ResourceCapture _capture = null!;
    private readonly HunterTracker _hunter = new();
    private readonly HunterParts _parts = new();
    private readonly WeatherState _weather = new();

    private string[] _avatarFiles = Array.Empty<string>();
    private List<VrmMaterial> _materials = new();
    private Task<NativeBuildResult>? _build;
    private NativeBuildResult? _built;
    private AvatarUnit? _unit;
    private IEnumerable<AvatarUnit> Units => new[] { _unit }.OfType<AvatarUnit>();
    // gradual wet look: the avatar's material colour and roughness values, changed a little every frame
    private readonly WetLook _wetLook = new();
    private string _status = "Pick an avatar";
    private readonly List<string> _log = new();
    private bool _wantBuild;
    private bool _dirty;
    private DateTime _lastChange;
    private Key _toggleKey = Key.F7;
    private bool _animatedThisFrame;
    private int _spawnFailures;
    private int _generation = -1;

    public PluginData Initialize()
    {
        GameLog.Startup(_paths.PluginDir, "loaded by SharpPluginLoader");
        return new() { ImGuiWrappedInTreeNode = true };
    }

    private string? _loadError;

    private readonly System.Diagnostics.Stopwatch _sinceLoad = new();
    private bool _firstUpdateLogged;

    public void OnLoad()
    {
        GameLog.Startup(_paths.PluginDir, "OnLoad");
        _sinceLoad.Start();
        try { Start(); GameLog.Startup(_paths.PluginDir, "started"); }
        catch (Exception e)
        {
            // keep the plugin (and its menu) alive so the error can be seen in game
            _loadError = e.ToString();
            Log.Error($"{GameLog.Tag} failed to start: {e}");
        }
    }

    private void Start()
    {
        GameLog.StartSteps(_paths.PluginDir);
        GameLog.Startup(_paths.PluginDir, "logging ready");
        GameLog.Step("plugin start");
        GameLog.Tag = "[VRoidAvatar native]";
        Directory.CreateDirectory(_paths.AvatarDir);
        _settings = AvatarSettings.Load(_paths.SettingsPath);
        _store = new TemplateStore(Path.Combine(_paths.CacheDir, "templates"));
        _capture = new ResourceCapture(_store) { Extensions = new[] { "mod3", "mrl3", "tex" } };
        if (!Enum.TryParse(_settings.ToggleKey, true, out _toggleKey)) _toggleKey = Key.F7;
        _avatarFiles = _paths.ScanAvatars();
        if (_settings.Avatar.Length == 0 && _avatarFiles.Length > 0) _settings.Avatar = _avatarFiles[0];
        CleanOldBuilds();
        LoadMaterialList();
        _wantBuild = _settings.Avatar.Length > 0;
        if (File.Exists(Path.Combine(_paths.PluginDir, "..", "VRoidAvatarOverlay", "VRoidAvatarOverlay.dll")))
            Log.Warn($"{GameLog.Tag} the custom-renderer version is installed too; use only one of the two mods");
        Log.Info($"{GameLog.Tag} loaded; {_store.Count} captured hunter files, {_avatarFiles.Length} avatars");
    }

    public void OnUnload()
    {
        try { Unload(); } catch (Exception e) { Safe.Report("unload", e); }
    }

    private void Unload()
    {
        _parts.RestoreAll(_hunter.Player);
        foreach (var u in Units) u.Retire();
        _capture?.Dispose();
    }

    // capture only: the path is never changed
    public void OnResourceLoad(Resource? resource, MtDti dti, string path, LoadFlags flags) =>
        Safe.Run("resource load", () => { if (_loadError == null) _capture?.Observe(resource, dti); });

    public void OnUpdate(float deltaTime)
    {
        try { Update(deltaTime); } catch (Exception e) { Safe.Report("update", e); }
    }

    private void Update(float deltaTime)
    {
        if (!_firstUpdateLogged) { _firstUpdateLogged = true; GameLog.Startup(_paths.PluginDir, "first update"); }
        GameLog.Step("first update");
        if (_loadError != null) return;
        if (_sinceLoad.Elapsed.TotalSeconds < 3) return; // let the game finish starting before doing anything
        if (Input.IsPressed(_toggleKey)) { _settings.Enabled = !_settings.Enabled; _dirty = true; _lastChange = DateTime.Now; }
        if (_dirty && (DateTime.Now - _lastChange).TotalSeconds > 1.5) { _dirty = false; _settings.Save(_paths.SettingsPath); }

        GameLog.Phase("update: hunter");
        _hunter.Update();
        if (_hunter.Generation != _generation)
        {
            // new hunter object or new stage: the avatar unit may have been deleted with the old stage
            _generation = _hunter.Generation;
            // a new hunter object: the avatar unit may have gone with the old one. A stage change alone keeps a
            // unit that is still there (the game removes it itself on real area changes; that is noticed below)
            foreach (var u in Units)
            {
                u.Note("scene change: " + _hunter.LastChange);
                if (_hunter.LastChangeWasHunter || !u.Alive) { u.Forget(); _wetLook.Reset(); }
            }
            _spawnFailures = 0;
        }
        foreach (var u in Units) if (u.Unit != null && !u.Alive) { u.Note("the game removed the avatar object; making a new one"); u.Forget(); _wetLook.Reset(); }
        if (_hunter.Valid) { GameLog.Phase("update: check avatar"); foreach (var u in Units) u.CheckOverride(); }
        GameLog.Phase("update: build");
        FinishBuild();
        // the first build may have been made before any of the hunter's textures were seen (their header and
        // format codes are copied); build once more when they have been
        if (_built != null && _build == null && !_builtWithTextures && TextureKinds() >= 3 && !_rebuiltForTextures)
        {
            _rebuiltForTextures = true;
            _wantBuild = true;
            GameLog.Step("rebuild with the game's texture format");
        }
        if (_wantBuild && _build == null && _hunter.Valid && HasTemplates()) StartBuild();

        bool show = _settings.Enabled && _hunter.Valid;
        if (_unit != null && _unit.Unit == null && show && _hunter.Player != null && _spawnFailures < 3)
        {
            GameLog.Phase("update: spawn avatar");
            if (!_unit.Create(_hunter.Player)) { _spawnFailures++; _status = _unit.Status; }
            else { _parts.Exclude(_unit.Unit!.Instance); CheckTextures(); }
        }
        if (_unit?.Alive == true && _built != null) { GameLog.Phase("update: wet look"); _wetLook.Find(_built.WetParams); }
        if (_hunter.Valid) { GameLog.Phase("update: probe"); CoordMatrix.Probe(_hunter.Player!, _hunter.Position, _hunter.Rotation, _hunter.Scale); }
        if (_hunter.Stable)
        {
            GameLog.Phase("update: avatar visibility");
            _unit?.SetVisible(show);
            _unit?.SampleVisibility(_hunter, show);
        }
        _parts.Update(_hunter, _settings, show && Units.Any(u => u.Alive));
        _weather.Update(_settings, _parts, deltaTime);
        if (_unit?.Alive == true) _wetLook.Apply(_settings.Weather.WetLook ? _weather.Wet : 0f);
        foreach (var u in Units) u.Transparency = _settings.FadeNearCamera ? _parts.HunterTransparency : 1f;   // the game fades the hunter out when the camera is low or close
        // the main drive happens after the hunter's animation (OnEntityAnimationUpdate); this one keeps the
        // avatar in place when that event does not fire (cutscenes, menus)
        // only when the animation updates stop: mixing the two (this one reads the pose a frame earlier) jittered
        if (show && !_animatedThisFrame && !_hunter.AnimationFlowing) foreach (var u in Units) u.Drive(_hunter, _settings, deltaTime, _weather.Wet, true);
        GameLog.Phase("idle");
        _animatedThisFrame = false;
    }

    public void OnEntityAnimationUpdate(Entity entity, AnimationId currentAnimation, float deltaTime)
    {
        try { AnimationUpdate(entity, currentAnimation, deltaTime); } catch (Exception e) { Safe.Report("animation update", e); }
    }

    private void AnimationUpdate(Entity entity, AnimationId currentAnimation, float deltaTime)
    {
        if (_loadError != null) return;
        _hunter.NoteAnimation(entity.Instance);
        if (_unit?.Unit == null || !_settings.Enabled || entity.Instance != _hunter.PlayerInstance) return;
        GameLog.Phase("animation: hunter");
        GameLog.Step("drive after hunter animation");
        if (!_hunter.Update()) return;
        // after a scene change (canteen meal, cutscene, stage) the cached units may be gone: wait for the
        // next update to drop them and the hunter to settle before touching anything
        if (_hunter.Generation != _generation || !_hunter.Stable) return;
        foreach (var u in Units) u.Drive(_hunter, _settings, deltaTime, _weather.Wet, true);
        _animatedThisFrame = true;
        // hide again right after the hunter's own update, in case the game showed its pieces during it
        _parts.Apply(_hunter, _settings, Units.Any(u => u.Alive));
        GameLog.Phase("idle");
    }

    // ---- building ------------------------------------------------------------------------------

    private bool HasTemplates() =>
        _store.WithExtension(".mod3").Any(kv => kv.Key.StartsWith("pl\\")) && _store.WithExtension(".mrl3").Any(kv => kv.Key.StartsWith("pl\\"));

    private bool _builtWithTextures, _rebuiltForTextures, _buildHasTextures;
    private string _textureStatus = "not checked";
    private string _dumpStatus = "", _visStatus = "";

    private int TextureKinds() => _store.WithExtension(".tex").Count(kv => kv.Key.StartsWith("pl\\"));

    /// <summary>Asks the game for each generated texture (they are loaded already, with the model's materials).</summary>
    private void CheckTextures()
    {
        if (_built == null) return;
        var dti = MtDti.Find("rTexture");
        if (dti == null) { _textureStatus = "texture class not found"; return; }
        var textures = _built.Files.Keys.Where(k => k.EndsWith(".tex")).Select(k => k[..^4]).ToList();
        int ok = 0;
        var failed = new List<string>();
        foreach (var t in textures)
        {
            var r = ResourceManager.GetResource<Resource>(t, dti, LoadFlags.Blocking);
            if (r != null && r.Instance != 0) ok++;
            else failed.Add(Path.GetFileName(t));
        }
        _textureStatus = $"{ok} of {textures.Count} loaded by the game ({(_builtWithTextures ? "format copied from the hunter's textures" : "default texture format")})"
            + (failed.Count > 0 ? "; failed: " + string.Join(", ", failed.Take(4)) : "");
        GameLog.Step("avatar textures: " + _textureStatus);
    }

    private void StartBuild()
    {
        _wantBuild = false;
        _buildHasTextures = TextureKinds() >= 3;
        if (_settings.Avatar.Length == 0) { _status = "Pick an avatar"; return; }
        var settings = _settings.Clone();
        string avatar = settings.Avatar;
        string stamp = DateTime.Now.ToString("HHmmss");
        _status = $"Building {avatar}...";
        _log.Clear();
        _build = Task.Run(() =>
        {
            var req = new NativeBuildRequest
            {
                Vrm = File.ReadAllBytes(Path.Combine(_paths.AvatarDir, avatar)),
                AvatarKey = avatar,
                Store = _store,
                Settings = settings,
                // a new folder per build: the game caches loaded files by path
                OutputFolder = $"{OutputRoot}\\{stamp}",
                Progress = m => _status = m,
            };
            var result = NativeModelBuilder.Build(req);
            foreach (var (path, data) in result.Files)
            {
                var file = GameFile(path);
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                File.WriteAllBytes(file, data);
            }
            // the material file holds the wet-look markers: no copy of it is kept in the mod's own memory, so
            // the memory search only finds the game's copies
            foreach (var k in result.Files.Keys.Where(k => k.EndsWith(".mrl3")).ToList()) result.Files[k] = Array.Empty<byte>();
            return result;
        });
    }

    private void FinishBuild()
    {
        if (_build is not { IsCompleted: true } b) return;
        _build = null;
        if (b.IsFaulted)
        {
            var e = b.Exception!.GetBaseException();
            _status = "Build failed: " + e.Message;
            Log.Error($"{GameLog.Tag} build failed: {e}");
            return;
        }
        _built = b.Result;
        _builtWithTextures = _buildHasTextures;
        _textureStatus = "not checked";
        _log.Clear();
        _log.AddRange(_built.Log);
        foreach (var u in Units) u.Retire();
        _parts.RestoreAll(_hunter.Player);
        _unit = new AvatarUnit(_built.Rig!, _built.ModelPath);
        _wetLook.Reset();
        _spawnFailures = 0;
        _status = $"Built {_built.Title}: {_built.Vertices} vertices, {_built.Bones} bones";
    }

    private static string GameFile(string gamePath) => Path.Combine("nativePC", gamePath.Replace('\\', Path.DirectorySeparatorChar));

    /// <summary>Removes avatar models built in earlier sessions (they are regenerated on demand).</summary>
    private static void CleanOldBuilds()
    {
        try
        {
            var root = Path.Combine("nativePC", OutputRoot);
            if (!Directory.Exists(root)) return;
            foreach (var dir in Directory.GetDirectories(root))
                try { Directory.Delete(dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
        catch (Exception) { }
    }

    private void LoadMaterialList()
    {
        _materials = new();
        try
        {
            var path = Path.Combine(_paths.AvatarDir, _settings.Avatar);
            if (_settings.Avatar.Length > 0 && File.Exists(path)) _materials = VrmModel.Load(File.ReadAllBytes(path)).Materials;
        }
        catch (Exception e) { _status = "Could not read the avatar: " + e.Message; }
    }

    // ---- menu ----------------------------------------------------------------------------------

    public void OnImGuiRender()
    {
        try { DrawMenu(); }
        catch (Exception e)
        {
            Safe.Report("menu", e);
            try { ImGui.TextWrapped("Menu error: " + e.Message); } catch { }
        }
    }

    private void DrawMenu()
    {
        GameLog.Step("first menu draw");
        if (_loadError != null)
        {
            ImGui.TextColored(new System.Numerics.Vector4(1f, 0.4f, 0.3f, 1f), "The mod could not start. Please report this text:");
            ImGui.TextWrapped(_loadError);
            return;
        }
        bool changed = false, rebuild = false;
        bool enabled = _settings.Enabled;
        if (ImGui.Checkbox($"Show avatar (toggle: {_toggleKey})", ref enabled)) { _settings.Enabled = enabled; changed = true; }

        if (SharedUi.AvatarPicker(_settings, _avatarFiles, _paths.AvatarDir, out bool reload)) changed = true;
        if (reload)
        {
            _avatarFiles = _paths.ScanAvatars();
            LoadMaterialList();
            rebuild = true;
        }
        ImGui.SameLine();
        bool building = _build != null;
        if (building) ImGui.BeginDisabled();
        if (ImGui.Button("Apply changes (rebuild)")) rebuild = true;
        if (building) ImGui.EndDisabled();
        ImGui.TextWrapped(_status);

        if (SharedUi.Size(_settings, "Size changes apply after \"Apply changes\"; the offsets apply at once.")) changed = true;
        if (SharedUi.Materials(_settings, _settings.Avatar, _materials,
                "Each part borrows a material from your hunter (armour, skin or hair shader), so the game lights it and makes it wet in water and rain. Changes apply after \"Apply changes\".",
                emissive: true)) changed = true;
        if (SharedUi.Physics(_settings, $"{_unit?.Springs.JointCount ?? 0} physics joints, {_unit?.Springs.ColliderCount ?? 0} colliders")) changed = true;
        if (SharedUi.Weather(_settings, _parts, _weather.Wet, _weather.Snow)) changed = true;
        ImGui.TextDisabled("(wet look: colours darken and surfaces get glossier gradually with the wetness)");
        if (SharedUi.Parts(_settings, _parts)) changed = true;

        if (ImGui.TreeNode("Troubleshooting"))
        {
            ImGui.TextWrapped("Status");
            if (Safe.Errors > 0) ImGui.TextWrapped($"  Errors caught: {Safe.Errors}; last: {Safe.LastError}");
            ImGui.Text($"  Hunter: {_hunter.Status}");
            ImGui.Text($"  Captured hunter files: {_store.Count}{(HasTemplates() ? "" : " (change area once, or return to the title screen and load the save again, so the hunter's files load)")}");
            ImGui.Text($"  Avatar model: {_unit?.Status ?? "not built"}{(_unit?.UnitClass is { Length: > 0 } c ? $" [{c}]" : "")}");
            if (ImGui.Button("Save a list of models near the hunter"))
            {
                try { _dumpStatus = _parts.DumpNearby(_hunter.Player, Path.Combine(_paths.PluginDir, "nearby-models.txt")); }
                catch (Exception e) { _dumpStatus = "failed: " + e.Message; }
            }
            if (_dumpStatus.Length > 0) { ImGui.SameLine(); ImGui.TextDisabled(_dumpStatus); }
            if (_unit != null && ImGui.Button("Save visibility report (look up until she disappears, then click)"))
            {
                try
                {
                    var file = Path.Combine(_paths.PluginDir, "visibility.txt");
                    File.WriteAllLines(file, new[] { GameLog.Build, "Every change of the values that decide whether the avatar is drawn (newest last):" }.Concat(_unit.VisibilityLog));
                    _visStatus = "saved visibility.txt";
                }
                catch (Exception e) { _visStatus = "failed: " + e.Message; }
            }
            if (_visStatus.Length > 0) { ImGui.SameLine(); ImGui.TextDisabled(_visStatus); }
            ImGui.TextWrapped($"  Avatar textures: {_textureStatus}; hunter textures captured: {TextureKinds()} of 3");
            if (_unit != null)
                ImGui.TextWrapped($"  Physics: {_unit.Springs.JointCount} joints, {_unit.Springs.Steps} steps ({_unit.LastStepSeconds * 1000:0.#} ms), swing {_unit.Springs.LastSwingDegrees:0.#} degrees{(_settings.Physics.Enabled ? "" : " (turned off)")}");
            if (_unit != null)
            {
                ImGui.TextWrapped($"  Wetness: hunter {_parts.Wetness:0.##} ({_parts.WeatherSource}); avatar {_weather.Wet:0.##}; wet look: {_wetLook.Status}");
                ImGui.TextWrapped($"  Culling: {_unit.CullStatus}");
                ImGui.TextWrapped($"  Transparency: hunter {_parts.HunterTransparency:0.###}, avatar {_unit.CurrentTransparency:0.###}");
            }
            if (_unit != null)
                ImGui.TextWrapped($"  Joint check: {(_unit.DriveAll ? "the game overwrote the joints, the mod drives the model fully" : "the game keeps the joints the mod writes")} (last difference {_unit.LastDeviation:0.#})");
            if (_unit != null)
            {
                ImGui.Text($"  Scale: {_unit.Rig.Scale:0.###}, hip ratio {_unit.Rig.HipRatio:0.###}");
                ImGui.Text($"  Model world matrix: {(CoordMatrix.Offset >= 0 ? $"0x{CoordMatrix.Offset:X}" : "not found")}");
                if (ImGui.TreeNode("Bone mapping"))
                {
                    foreach (var b in _unit.Rig.Bones.Where(b => b.Humanoid != null))
                        ImGui.TextDisabled($"{b.Humanoid} ({b.Name}) = {(b.Function >= 0 ? "hunter bone " + b.Function : "follows its parent")}");
                    ImGui.TreePop();
                }
            }
            if (_log.Count > 0 && ImGui.TreeNode("Build log"))
            {
                SharedUi.Lines(_log.TakeLast(40));
                ImGui.TreePop();
            }
            ImGui.TreePop();
        }

        if (changed) { _dirty = true; _lastChange = DateTime.Now; }
        if (rebuild && _build == null)
        {
            _settings.Save(_paths.SettingsPath);
            _wantBuild = true;
            if (!_hunter.Valid || !HasTemplates()) _status = "Waiting for the hunter to load (enter a hub or area)";
        }
    }
}
