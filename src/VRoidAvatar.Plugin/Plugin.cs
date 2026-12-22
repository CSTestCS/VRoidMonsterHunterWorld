using System.Text.RegularExpressions;
using ImGuiNET;
using SharpPluginLoader.Core;
using SharpPluginLoader.Core.IO;
using SharpPluginLoader.Core.Resources;
using VRoidAvatar.Conversion;
using VRoidAvatar.Gltf;

namespace VRoidAvatar.Plugin;

/// <summary>
/// VRoid Avatar for Monster Hunter: World. Replaces the player's armour with a VRM avatar that is converted
/// into a native game model, so the game itself animates, lights, shadows and weathers it: the avatar's
/// materials are copies of the game's own hunter materials (armour, skin, hair shaders) and react to water,
/// rain, mud and snow the way armour does.
/// </summary>
public sealed partial class VRoidAvatarPlugin : IPlugin
{
    public string Name => "VRoid Avatar";
    public string Author => "VRoid Avatar contributors";

    // folders, relative to the game directory (the loader's working directory)
    private static readonly string PluginDir = Path.Combine("nativePC", "plugins", "CSharp", "VRoidAvatar");
    private static readonly string AvatarDir = Path.Combine(PluginDir, "avatars");
    private static readonly string TemplateDir = Path.Combine(PluginDir, "templates");
    private static readonly string SettingsPath = Path.Combine(PluginDir, "settings.json");
    private static readonly string StatePath = Path.Combine(PluginDir, "state.json");
    private const string OutputFolder = "vroid";

    private AvatarSettings _settings = new();
    private TemplateStore _store = null!;
    private ResourceCapture _capture = null!;
    private PluginState _state = new();

    // current build: part -> generated model path; replaced atomically when a build finishes
    private volatile Dictionary<string, string> _partModels = new();
    private volatile string _emptyModel = "";
    private Task? _build;
    private string _buildStatus = "No avatar built yet";
    private readonly List<string> _buildLog = new();
    private string[] _avatarFiles = Array.Empty<string>();
    private List<VrmMaterial> _avatarMaterials = new();
    private string _materialsOf = "";
    private bool _detecting;
    private DateTime _detectStarted;
    private bool _dirty;
    private DateTime _lastChange = DateTime.MinValue;
    private Key _toggleKey = Key.F7;

    public PluginData Initialize() => new() { ImGuiWrappedInTreeNode = true };

    public void OnLoad()
    {
        Directory.CreateDirectory(AvatarDir);
        Directory.CreateDirectory(TemplateDir);
        _settings = AvatarSettings.Load(SettingsPath);
        _state = PluginState.Load(StatePath);
        _store = new TemplateStore(TemplateDir);
        _capture = new ResourceCapture(_store);
        if (!Enum.TryParse(_settings.ToggleKey, true, out _toggleKey)) _toggleKey = Key.F7;
        ScanAvatars();
        Log.Info($"[VRoidAvatar] loaded; {_store.Count} template files cached, {_avatarFiles.Length} avatars");
        // reuse the files built last session if they are still there
        if (_settings.Enabled && _state.Built.Count > 0 && _state.Built.Values.All(p => File.Exists(GameFile(p + ".mod3"))))
        {
            _partModels = new Dictionary<string, string>(_state.Built);
            _emptyModel = _state.Empty;
            _buildStatus = $"Using the avatar built last time ({_state.Avatar})";
        }
    }

    public void OnUnload() => _capture?.Dispose();

    // ---- the player's equipment ---------------------------------------------------------------------

    public void OnSelectSaveSlot(int slot)
    {
        // the first armour pieces loaded after choosing a save are the player's
        lock (_state) { _detecting = true; _state.PlayerParts.Clear(); }
    }

    [GeneratedRegex(@"^pl\\([fm])_equip\\pl\d{3}_\d{4}\\(helm|body|arm|wst|leg)\\mod\\[fm]_(?:helm|body|arm|wst|leg)\d{3}_\d{4}$", RegexOptions.IgnoreCase)]
    private static partial Regex EquipRegex();

    [GeneratedRegex(@"^pl\\([fm]_face|hair)\\", RegexOptions.IgnoreCase)]
    private static partial Regex FaceHairRegex();

    public void OnPreResourceLoad(MtDti dti, ref string path, ref LoadFlags flags)
    {
        try
        {
            _capture.Prepare(dti);
            string ext = _capture.ExtensionOf(dti) ?? "";
            if (ext.Length == 0) return;
            string key = TemplateStore.Normalize(path);
            if (key.StartsWith(OutputFolder + "\\")) return;

            var m = EquipRegex().Match(key);
            if (m.Success)
            {
                string part = m.Groups[2].Value.ToLowerInvariant();
                if (_detecting && ext == "mod3")
                {
                    lock (_state)
                    {
                        // the player's pieces load together right after the save is chosen; stop listening
                        // after a short while so other hunters' gear is never taken for the player's
                        if (_state.PlayerParts.Count > 0 && (DateTime.UtcNow - _detectStarted).TotalSeconds > 20) _detecting = false;
                        else if (!_state.PlayerParts.ContainsKey(part))
                        {
                            if (_state.PlayerParts.Count == 0) _detectStarted = DateTime.UtcNow;
                            _state.PlayerParts[part] = key;
                            if (_state.PlayerParts.Count == 5) _detecting = false;
                            _state.Save(StatePath);
                            _dirty = true; _lastChange = DateTime.UtcNow;
                        }
                    }
                }
                if (!_settings.Enabled || !IsPlayers(key, part)) return;
                if (_partModels.TryGetValue(part, out var target) && File.Exists(GameFile(target + "." + ext)))
                    path = target;
                return;
            }

            if (_settings.Enabled && _emptyModel.Length > 0 && ext == "mod3" && FaceHairRegex().Match(key) is { Success: true } fh)
            {
                bool face = fh.Groups[1].Value.EndsWith("face", StringComparison.OrdinalIgnoreCase);
                if ((face && _settings.HideFace) || (!face && _settings.HideHair)) path = _emptyModel;
            }
        }
        catch (Exception e)
        {
            Log.Error($"[VRoidAvatar] {e}");
        }
    }

    private bool IsPlayers(string key, string part)
    {
        if (_settings.ReplaceAllHunters) return true;
        lock (_state) return _state.PlayerParts.TryGetValue(part, out var mine) && mine == key;
    }

    public void OnResourceLoad(Resource? resource, MtDti dti, string path, LoadFlags flags)
    {
        // a new template (the first time the player's gear is seen) triggers a build once loading calms down
        if (_capture.Captured > 0 && _partModels.Count == 0 && !string.IsNullOrEmpty(_settings.Avatar)) { _dirty = true; _lastChange = DateTime.UtcNow; }
    }

    public void OnUpdate(float deltaTime)
    {
        if (Input.IsPressed(_toggleKey))
        {
            _settings.Enabled = !_settings.Enabled;
            _settings.Save(SettingsPath);
            _buildStatus = _settings.Enabled ? "Avatar on (takes effect when the hunter reloads: change area or equipment)" : "Avatar off (change area or equipment to restore the armour)";
        }
        if (_dirty && (DateTime.UtcNow - _lastChange).TotalSeconds > 3 && (_build == null || _build.IsCompleted))
        {
            _dirty = false;
            if (_settings.Enabled && !string.IsNullOrEmpty(_settings.Avatar) && _partModels.Count == 0) StartBuild();
        }
    }

    // ---- building ----------------------------------------------------------------------------------

    private static string GameFile(string gamePath) => Path.Combine("nativePC", gamePath.Replace('\\', Path.DirectorySeparatorChar));

    private void ScanAvatars()
    {
        _avatarFiles = Directory.Exists(AvatarDir)
            ? Directory.GetFiles(AvatarDir, "*.vrm").Select(Path.GetFileName).OfType<string>().OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToArray()
            : Array.Empty<string>();
        if (string.IsNullOrEmpty(_settings.Avatar) && _avatarFiles.Length > 0) _settings.Avatar = _avatarFiles[0];
    }

    private void StartBuild()
    {
        if (_build is { IsCompleted: false }) return;
        if (string.IsNullOrEmpty(_settings.Avatar)) { _buildStatus = "Choose an avatar first"; return; }
        var settings = _settings.Clone();
        Dictionary<string, string> parts;
        lock (_state) parts = new Dictionary<string, string>(_state.PlayerParts);
        string avatar = settings.Avatar;
        _buildStatus = "Building...";
        lock (_buildLog) _buildLog.Clear();
        _build = Task.Run(() =>
        {
            try
            {
                var req = new BuildRequest
                {
                    Vrm = File.ReadAllBytes(Path.Combine(AvatarDir, avatar)),
                    AvatarKey = avatar,
                    Store = _store,
                    Settings = settings,
                    PlayerParts = parts,
                    OutputFolder = OutputFolder,
                    Progress = m => _buildStatus = "Building: " + m,
                };
                var res = AvatarBuilder.Build(req);
                foreach (var (p, data) in res.Files)
                {
                    var full = GameFile(p);
                    Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                    File.WriteAllBytes(full, data);
                }
                _emptyModel = res.Files.Keys.Where(k => k.EndsWith("empty.mod3")).Select(TemplateStore.StripExtension).FirstOrDefault() ?? "";
                _partModels = new Dictionary<string, string>(res.PartModels);
                lock (_state)
                {
                    _state.Avatar = avatar;
                    _state.Built = new Dictionary<string, string>(res.PartModels);
                    _state.Empty = _emptyModel;
                    _state.Save(StatePath);
                }
                lock (_buildLog) _buildLog.AddRange(res.Log);
                _buildStatus = $"Built '{(res.Title.Length > 0 ? res.Title : avatar)}': {res.Vertices} vertices, {res.Bones} bones, {res.PhysicsChains} physics chains. Change area or re-equip to see it.";
                Log.Info("[VRoidAvatar] " + _buildStatus);
            }
            catch (Exception e)
            {
                _buildStatus = "Build failed: " + e.Message;
                lock (_buildLog) _buildLog.Add(e.ToString());
                Log.Error("[VRoidAvatar] " + e);
            }
        });
    }

    private void LoadMaterialList()
    {
        if (_materialsOf == _settings.Avatar) return;
        _materialsOf = _settings.Avatar;
        _avatarMaterials = new();
        try
        {
            var path = Path.Combine(AvatarDir, _settings.Avatar);
            if (File.Exists(path)) _avatarMaterials = VrmModel.Load(File.ReadAllBytes(path)).Materials;
        }
        catch (Exception e) { _buildStatus = "Could not read the avatar: " + e.Message; }
    }

    // ---- menu --------------------------------------------------------------------------------------

    private static readonly string[] PresetNames = Enum.GetNames<SurfacePreset>();

    public void OnImGuiRender()
    {
        bool changed = false;
        bool building = _build is { IsCompleted: false };

        bool enabled = _settings.Enabled;
        if (ImGui.Checkbox($"Enabled (toggle: {_toggleKey})", ref enabled)) { _settings.Enabled = enabled; changed = true; }

        if (_avatarFiles.Length == 0)
        {
            ImGui.TextColored(new System.Numerics.Vector4(1, 0.5f, 0.3f, 1), "No avatars found!");
            ImGui.Text("Put your .vrm files into:");
            ImGui.Text($"  <game folder>\\{AvatarDir}");
        }
        else
        {
            int current = Math.Max(0, Array.IndexOf(_avatarFiles, _settings.Avatar));
            if (ImGui.Combo("Avatar", ref current, _avatarFiles, _avatarFiles.Length)) { _settings.Avatar = _avatarFiles[current]; changed = true; }
        }
        if (ImGui.Button("Re-scan avatars folder")) ScanAvatars();
        ImGui.SameLine();
        if (building) ImGui.BeginDisabled();
        if (ImGui.Button("Build / rebuild avatar")) { _settings.Save(SettingsPath); StartBuild(); }
        if (building) ImGui.EndDisabled();
        ImGui.TextWrapped(_buildStatus);

        if (ImGui.TreeNode("Size & proportions"))
        {
            float head = _settings.HeadScale, thick = _settings.Thickness, height = _settings.HeightOffset;
            if (ImGui.SliderFloat("Head size", ref head, 0.6f, 1.4f)) { _settings.HeadScale = head; changed = true; }
            if (ImGui.SliderFloat("Body thickness", ref thick, 0.7f, 1.5f)) { _settings.Thickness = thick; changed = true; }
            if (ImGui.SliderFloat("Raise / lower", ref height, -10f, 10f)) { _settings.HeightOffset = height; changed = true; }
            ImGui.TextWrapped("The avatar is fitted to your hunter's skeleton so every game animation works; height follows the hunter.");
            ImGui.TreePop();
        }

        if (ImGui.TreeNode("Materials"))
        {
            LoadMaterialList();
            ImGui.TextWrapped("Each part borrows a material from your hunter (armour, skin or hair shader), so it gets wet in water and rain and collects snow like armour does.");
            foreach (var m in _avatarMaterials)
            {
                var ms = _settings.MaterialFor(_settings.Avatar, m.Name);
                int preset = (int)ms.Preset;
                ImGui.PushID(m.Name);
                if (ImGui.Combo(m.Name, ref preset, PresetNames, PresetNames.Length)) { ms.Preset = (SurfacePreset)preset; changed = true; }
                if (ms.Preset == SurfacePreset.Auto)
                {
                    ImGui.SameLine();
                    ImGui.TextDisabled($"({SurfacePresets.Guess(m)})");
                }
                float rough = ms.Roughness;
                if (ImGui.SliderFloat("roughness", ref rough, 0.2f, 2f)) { ms.Roughness = rough; changed = true; }
                ImGui.PopID();
            }
            int max = _settings.MaxTextureSize;
            if (ImGui.SliderInt("Max texture size", ref max, 256, 4096)) { _settings.MaxTextureSize = max; changed = true; }
            ImGui.TreePop();
        }

        if (ImGui.TreeNode("Physics (hair, skirt, accessories)"))
        {
            var p = _settings.Physics;
            bool en = p.Enabled, col = p.Collision;
            float st = p.Stiffness, gr = p.Gravity, da = p.Damping, wi = p.Wind;
            int len = p.MaxChainLength;
            if (ImGui.Checkbox("Physics", ref en)) { p.Enabled = en; changed = true; }
            if (ImGui.Checkbox("Collide with the body", ref col)) { p.Collision = col; changed = true; }
            if (ImGui.SliderFloat("Stiffness", ref st, 0.1f, 4f)) { p.Stiffness = st; changed = true; }
            if (ImGui.SliderFloat("Gravity", ref gr, 0f, 3f)) { p.Gravity = gr; changed = true; }
            if (ImGui.SliderFloat("Damping", ref da, 0.1f, 3f)) { p.Damping = da; changed = true; }
            if (ImGui.SliderFloat("Wind", ref wi, 0f, 3f)) { p.Wind = wi; changed = true; }
            if (ImGui.SliderInt("Max joints per chain", ref len, 2, 12)) { p.MaxChainLength = len; changed = true; }
            ImGui.TreePop();
        }

        if (ImGui.TreeNode("Hunter parts"))
        {
            bool h = _settings.HideHelm, a = _settings.HideArms, w = _settings.HideWaist, l = _settings.HideLegs, f = _settings.HideFace, hr = _settings.HideHair, all = _settings.ReplaceAllHunters;
            if (ImGui.Checkbox("Hide helm", ref h)) { _settings.HideHelm = h; changed = true; }
            if (ImGui.Checkbox("Hide arms", ref a)) { _settings.HideArms = a; changed = true; }
            if (ImGui.Checkbox("Hide waist", ref w)) { _settings.HideWaist = w; changed = true; }
            if (ImGui.Checkbox("Hide legs", ref l)) { _settings.HideLegs = l; changed = true; }
            if (ImGui.Checkbox("Hide face", ref f)) { _settings.HideFace = f; changed = true; }
            if (ImGui.Checkbox("Hide hair", ref hr)) { _settings.HideHair = hr; changed = true; }
            ImGui.TextWrapped("Face and hair models are shared: hiding them also hides them on other hunters that use the same face or hairstyle.");
            if (ImGui.Checkbox("Replace every hunter's armour (solo use)", ref all)) { _settings.ReplaceAllHunters = all; changed = true; }
            ImGui.TreePop();
        }

        if (ImGui.TreeNode("Status"))
        {
            ImGui.Text($"Captured game files: {_store.Count} (in {TemplateDir})");
            ImGui.Text(_detecting ? "Detecting your equipment..." : "Your equipment:");
            lock (_state)
                foreach (var (part, p) in _state.PlayerParts) ImGui.Text($"  {part}: {p}");
            if (ImGui.Button("Detect my equipment again on the next load")) lock (_state) { _detecting = true; _state.PlayerParts.Clear(); }
            ImGui.Text("Active replacements:");
            foreach (var (part, p) in _partModels) ImGui.Text($"  {part} -> {p}");
            lock (_buildLog)
                foreach (var line in _buildLog.TakeLast(30)) ImGui.TextWrapped(line);
            ImGui.TreePop();
        }

        if (changed)
        {
            _settings.Save(SettingsPath);
            if (!building && _partModels.Count > 0) _buildStatus = "Settings changed: press Build / rebuild avatar to apply";
        }
    }
}
