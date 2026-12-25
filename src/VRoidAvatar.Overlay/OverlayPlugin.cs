using System.Diagnostics;
using System.Numerics;
using ImGuiNET;
using SharpPluginLoader.Core;
using SharpPluginLoader.Core.Components;
using SharpPluginLoader.Core.Entities;
using SharpPluginLoader.Core.IO;
using SharpPluginLoader.Core.Resources;
using VRoidAvatar.Animation;
using VRoidAvatar.Conversion;
using VRoidAvatar.Game;
using VRoidAvatar.Gltf;
using VRoidAvatar.Overlay.D3D;

namespace VRoidAvatar.Overlay;

/// <summary>
/// VRoid Avatar (custom renderer) for Monster Hunter: World, like the Rise mod: draws the VRM avatar with its
/// own shaders in place of the local player's hunter. The avatar keeps its own proportions, is scaled to the
/// hunter's height and copies the hunter's animation every frame; VRM spring bones are simulated here. The
/// shading follows the game's sun and sky light, and the hunter's wetness and snow. It only draws on this
/// PC: no game file is changed, nothing is sent over the network, nothing is saved to the save data.
/// </summary>
public sealed class OverlayPlugin : IPlugin
{
    public string Name => "VRoid Avatar (custom renderer)";
    public string Author => "VRoid Avatar contributors";

    private sealed class Loaded
    {
        public string Key = "";
        public string Title = "";
        public AvatarRig Rig = null!;
        public SpringBones Springs = null!;
        public AvatarMesh Mesh = null!;
        public List<OverlayMaterial> Materials = new();
        public Matrix4x4[] InverseBind = Array.Empty<Matrix4x4>();
        public List<string> Log = new();
        public bool Uploaded;
    }

    private readonly ModPaths _paths = new("VRoidAvatarOverlay");
    private AvatarSettings _settings = new();
    private TemplateStore _store = null!;
    private ResourceCapture _capture = null!;
    private readonly PresentHook _hook = new();
    private readonly HunterTracker _mainHunter = new();     // main thread: parts, weather
    private readonly HunterTracker _renderHunter = new();   // render thread: pose
    private readonly HunterParts _parts = new();
    private readonly WeatherState _weather = new();
    private readonly GameLights _lights = new();

    private string[] _avatarFiles = Array.Empty<string>();
    private List<VrmMaterial> _materials = new();
    private Task<Loaded>? _loading;
    private volatile Loaded? _avatar;
    private string _status = "Pick an avatar";
    private bool _wantLoad;
    private bool _dirty;
    private DateTime _lastChange;
    private Key _toggleKey = Key.F7;

    // render-thread state
    private readonly FrameData _frame = new();
    private Quaternion[] _rot = Array.Empty<Quaternion>();
    private Vector3[] _pos = Array.Empty<Vector3>();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private double _lastFrameTime;
    private int _frameCount;
    private string _windingStatus = "not measured", _depthStatus = "not measured";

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
        GameLog.Tag = "[VRoidAvatar renderer]";
        Directory.CreateDirectory(_paths.AvatarDir);
        _settings = AvatarSettings.Load(_paths.SettingsPath);
        _store = new TemplateStore(Path.Combine(_paths.CacheDir, "templates"));
        _capture = new ResourceCapture(_store) { Extensions = new[] { "mod3" } };
        if (!Enum.TryParse(_settings.ToggleKey, true, out _toggleKey)) _toggleKey = Key.F7;
        _avatarFiles = _paths.ScanAvatars();
        if (_settings.Avatar.Length == 0 && _avatarFiles.Length > 0) _settings.Avatar = _avatarFiles[0];
        LoadMaterialList();
        _wantLoad = _settings.Avatar.Length > 0;
        _hook.OnFrame = RenderFrame;
        if (File.Exists(Path.Combine(_paths.PluginDir, "..", "VRoidAvatarNative", "VRoidAvatarNative.dll")))
            Log.Warn($"{GameLog.Tag} the native-model version is installed too; use only one of the two mods");
        Log.Info($"{GameLog.Tag} loaded; {_store.Count} captured hunter files, {_avatarFiles.Length} avatars");
    }

    public void OnUnload()
    {
        try { Unload(); } catch (Exception e) { Safe.Report("unload", e); }
    }

    private void Unload()
    {
        _parts.RestoreAll();
        _hook.Dispose();
        _capture?.Dispose();
    }

    public void OnResourceLoad(Resource? resource, MtDti dti, string path, LoadFlags flags) =>
        Safe.Run("resource load", () => { if (_loadError == null) _capture?.Observe(resource, dti); });

    public void OnEntityAnimationUpdate(Entity entity, AnimationId currentAnimation, float deltaTime)
    {
        try
        {
            nint e = entity.Instance;
            _mainHunter.NoteAnimation(e);
            _renderHunter.NoteAnimation(e);
        }
        catch (Exception ex) { Safe.Report("animation update", ex); }
    }

    public void OnUpdate(float deltaTime)
    {
        try { Update(deltaTime); } catch (Exception e) { Safe.Report("update", e); }
    }

    private int _updates;
    private bool _hookTried;

    private void Update(float deltaTime)
    {
        if (!_firstUpdateLogged) { _firstUpdateLogged = true; GameLog.Startup(_paths.PluginDir, "first update"); }
        GameLog.Step("first update");
        if (_loadError != null) return;
        if (_sinceLoad.Elapsed.TotalSeconds < 3) return; // let the game finish starting before doing anything
        // the drawing hooks go in once the game has been running for a few seconds (its renderer is up by then),
        // not while the game is still starting
        if (!_hookTried && ++_updates > 300)
        {
            _hookTried = true;
            _hook.Install();
            Log.Info($"{GameLog.Tag} {_hook.Status}");
        }
        if (Input.IsPressed(_toggleKey)) { _settings.Enabled = !_settings.Enabled; _dirty = true; _lastChange = DateTime.Now; }
        if (_dirty && (DateTime.Now - _lastChange).TotalSeconds > 1.5) { _dirty = false; _settings.Save(_paths.SettingsPath); }
        _hook.TrackDepth = _settings.Lighting.HideBehindScenery;

        _mainHunter.Update();
        FinishLoad();
        if (_wantLoad && _loading == null && HasHunterSkeleton()) StartLoad();

        bool drawing = _settings.Enabled && _avatar is { Uploaded: true } && _mainHunter.Valid && !_hook.IsD3D12;
        _parts.Update(_mainHunter, _settings, drawing);
        _weather.Update(_settings, _parts, deltaTime);
        if (_settings.Lighting.FollowGameSun) _lights.Update();
    }

    // ---- loading -------------------------------------------------------------------------------

    private bool HasHunterSkeleton() => _store.WithExtension(".mod3").Any(kv => kv.Key.StartsWith("pl\\"));

    private void StartLoad()
    {
        _wantLoad = false;
        if (_settings.Avatar.Length == 0) { _status = "Pick an avatar"; return; }
        var settings = _settings.Clone();
        string key = settings.Avatar;
        _status = $"Loading {key}...";
        _loading = Task.Run(() =>
        {
            var l = new Loaded { Key = key };
            var vrm = VrmModel.Load(File.ReadAllBytes(Path.Combine(_paths.AvatarDir, key)));
            l.Title = vrm.Title;
            l.Log.AddRange(vrm.Notes);
            var (skeleton, _) = NativeModelBuilder.HunterRest(_store);
            l.Rig = new AvatarRig(vrm, HunterPose.FromSkeleton(skeleton), new RigOptions
            {
                SizeScale = settings.SizeScale, HeightOffset = settings.HeightOffset, MaxChainLength = settings.Physics.MaxChainLength,
            });
            l.Log.AddRange(l.Rig.Notes);
            l.Materials = OverlayMaterials.Build(vrm, settings, key, l.Log);
            l.Mesh = AvatarMesh.Build(l.Rig, m => m < l.Materials.Count && l.Materials[m].Hidden);
            l.Springs = new SpringBones(l.Rig);
            l.InverseBind = l.Rig.InverseBind();
            l.Log.Add($"{l.Mesh.VertexCount} vertices, {l.Mesh.TriangleCount} triangles, {l.Rig.Bones.Count} bones, {l.Springs.JointCount} physics joints");
            return l;
        });
    }

    private void FinishLoad()
    {
        if (_loading is not { IsCompleted: true } t) return;
        _loading = null;
        if (t.IsFaulted)
        {
            var e = t.Exception!.GetBaseException();
            _status = "Loading failed: " + e.Message;
            Log.Error($"{GameLog.Tag} loading failed: {e}");
            return;
        }
        _avatar = t.Result;   // uploaded to the GPU on the next frame (render thread)
        _status = $"Loaded {t.Result.Title}";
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

    // ---- per frame (render thread, inside Present) ---------------------------------------------

    private void RenderFrame(nint swapChain)
    {
        var a = _avatar;
        if (a == null) return;
        if (!a.Uploaded)
        {
            _hook.Renderer.Upload(a.Mesh, a.Materials, a.Rig.Bones.Count);
            a.Uploaded = true;
            _frame.Skin = new Matrix4x4[a.Rig.Bones.Count];
            _rot = new Quaternion[a.Rig.Bones.Count];
            _pos = new Vector3[a.Rig.Bones.Count];
            a.Springs.Reset();
        }
        double now = _clock.Elapsed.TotalSeconds;
        float dt = (float)Math.Clamp(now - _lastFrameTime, 0, 0.1);
        _lastFrameTime = now;

        _frame.Visible = _settings.Enabled && _renderHunter.Update();
        if (!_frame.Visible) return;
        var s = _settings;
        var h = _renderHunter;

        // pose: the avatar's own skeleton follows the hunter's joints, then the spring bones swing
        a.Rig.Pose(h.Pose, _rot, _pos);
        var offset = Vector3.Transform(new Vector3(s.SideOffset, 0, s.ForwardOffset) * h.Scale, h.Rotation);
        var position = h.Position + offset;
        a.Springs.Update(_rot, _pos, h.Rotation, position, h.Scale, dt, new SpringSettings
        {
            Enabled = s.Physics.Enabled, Stiffness = s.Physics.Stiffness, Gravity = s.Physics.Gravity, Drag = s.Physics.Damping,
            Wind = s.Physics.Wind, Collision = s.Physics.Collision,
        }, Wind(now));
        var modelWorld = Matrix4x4.CreateScale(h.Scale) * Matrix4x4.CreateFromQuaternion(h.Rotation) * Matrix4x4.CreateTranslation(position);
        for (int i = 0; i < _rot.Length; i++)
            _frame.Skin[i] = a.InverseBind[i] * AvatarRig.Compose(_rot[i], _pos[i]) * modelWorld;

        // camera
        var vp = CameraSystem.MainViewport;
        var view = vp.ViewMatrix;
        var proj = vp.ProjectionMatrix;
        _frame.ViewProj = view * proj;
        Matrix4x4.Invert(view, out var invView);
        _frame.CameraPos = invView.Translation;

        // light, weather, look
        var l = s.Lighting;
        if (l.FollowGameSun && _lights.SunFound)
        {
            _frame.SunDir = _lights.SunDir; _frame.SunColor = _lights.SunColor; _frame.SunIntensity = _lights.SunIntensity;
        }
        else
        {
            float yaw = l.SunYaw * MathF.PI / 180f, pitch = l.SunPitch * MathF.PI / 180f;
            _frame.SunDir = Vector3.Normalize(new Vector3(MathF.Cos(pitch) * MathF.Sin(yaw), MathF.Sin(pitch), MathF.Cos(pitch) * MathF.Cos(yaw)));
            _frame.SunColor = Vector3.One; _frame.SunIntensity = 1;
        }
        if (l.FollowGameSun && _lights.SkyFound) { _frame.SkyColor = _lights.SkyColor; _frame.GroundColor = _lights.GroundColor; }
        else { _frame.SkyColor = new Vector3(0.55f, 0.6f, 0.7f); _frame.GroundColor = new Vector3(0.3f, 0.27f, 0.24f); }
        _frame.Wet = _weather.Wet;
        _frame.Snow = _weather.Snow;
        _frame.Toon = l.Toon; _frame.Rim = l.RimLight; _frame.Brightness = l.Brightness; _frame.Ambient = l.Ambient;
        _frame.UseGameDepth = l.HideBehindScenery;
        _frame.ReversedDepth = l.DepthMode switch
        {
            "Normal" => false,
            "Reversed" => true,
            _ => _hook.GameDepthClear is { } c ? c < 0.5f : ProjectionIsReversed(proj),
        };
        _depthStatus = $"{(_frame.ReversedDepth ? "reversed" : "normal")} ({(l.DepthMode == "Auto" ? (_hook.GameDepthClear != null ? "from the game's depth clear" : "from the projection") : "set by hand")})";
        if (_frameCount++ % 120 == 0) MeasureWinding(a);

        _hook.Renderer.Draw(swapChain, _frame, _hook.AcquireGameDepth);
    }

    private static Vector3 Wind(double t) =>
        new Vector3(MathF.Sin((float)t * 0.7f), 0, MathF.Cos((float)t * 0.5f)) * (0.5f + 0.5f * MathF.Sin((float)t * 1.3f));

    /// <summary>Depth of a near and a far point in front of the camera: decreasing depth means reversed depth.</summary>
    private static bool ProjectionIsReversed(Matrix4x4 p)
    {
        float forward = p.M34 >= 0 ? 1 : -1;
        float Depth(float d)
        {
            var c = Vector4.Transform(new Vector4(0, 0, d * forward, 1), p);
            return MathF.Abs(c.W) > 1e-6f ? c.Z / c.W : 0;
        }
        return Depth(10f) > Depth(10000f);
    }

    /// <summary>
    /// Which screen winding is "front" with the game's camera: triangles whose normal faces the camera are
    /// projected and their winding counted.
    /// </summary>
    private void MeasureWinding(Loaded a)
    {
        int ccw = 0, cw = 0;
        var rng = new Random(1);
        Span<Vector4> c = stackalloc Vector4[3];
        for (int tries = 0; tries < 400 && ccw + cw < 64; tries++)
        {
            var sm = a.Mesh.Submeshes[rng.Next(a.Mesh.Submeshes.Count)];
            if (sm.Indices.Length < 3 || sm.DoubleSided) continue;
            int t = rng.Next(sm.Indices.Length / 3) * 3;
            Vector3 n = Vector3.Zero, centre = Vector3.Zero;
            for (int k = 0; k < 3; k++)
            {
                int v = sm.Indices[t + k];
                var m = _frame.Skin[sm.Bones[v * 4]];
                var w = Vector3.Transform(sm.Positions[v], m);
                n += Vector3.TransformNormal(sm.Normals[v], m);
                centre += w / 3;
                c[k] = Vector4.Transform(new Vector4(w, 1), _frame.ViewProj);
            }
            if (c[0].W <= 0 || c[1].W <= 0 || c[2].W <= 0) continue;
            if (Vector3.Dot(n, _frame.CameraPos - centre) <= 0) continue; // only triangles facing the camera
            var p0 = new Vector2(c[0].X, c[0].Y) / c[0].W;
            var p1 = new Vector2(c[1].X, c[1].Y) / c[1].W;
            var p2 = new Vector2(c[2].X, c[2].Y) / c[2].W;
            float area = (p1.X - p0.X) * (p2.Y - p0.Y) - (p2.X - p0.X) * (p1.Y - p0.Y);
            if (MathF.Abs(area) < 1e-9f) continue;
            // counter-clockwise with y up is clockwise on the render target (y down)
            if (area > 0) cw++; else ccw++;
        }
        if (ccw + cw >= 16) _frame.FrontCounterClockwise = ccw >= cw;
        _windingStatus = ccw + cw >= 16 ? $"{(_frame.FrontCounterClockwise ? "counter-clockwise" : "clockwise")} ({ccw}/{cw})" : "not enough samples";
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
        bool changed = false, reload = false;
        bool enabled = _settings.Enabled;
        if (ImGui.Checkbox($"Show avatar (toggle: {_toggleKey})", ref enabled)) { _settings.Enabled = enabled; changed = true; }
        if (_hook.IsD3D12) ImGui.TextColored(SharedUi.Warn, "The game runs in DirectX 12. This mod draws with DirectX 11: switch the game to DirectX 11 in its display options.");

        if (SharedUi.AvatarPicker(_settings, _avatarFiles, _paths.AvatarDir, out bool pick)) changed = true;
        if (pick) { _avatarFiles = _paths.ScanAvatars(); LoadMaterialList(); reload = true; }
        ImGui.SameLine();
        if (ImGui.Button("Apply changes")) reload = true;
        ImGui.TextWrapped(_status);

        if (SharedUi.Size(_settings, "Size changes apply after \"Apply changes\"; the offsets apply at once.")) changed = true;

        if (ImGui.TreeNode("Lighting"))
        {
            var l = _settings.Lighting;
            bool follow = l.FollowGameSun, occl = l.HideBehindScenery;
            float yaw = l.SunYaw, pitch = l.SunPitch, bright = l.Brightness, amb = l.Ambient, toon = l.Toon, rim = l.RimLight;
            if (ImGui.Checkbox("Use the game's sun and sky light", ref follow)) { l.FollowGameSun = follow; changed = true; }
            ImGui.TextDisabled($"  {_lights.Status}");
            if (!follow || !_lights.SunFound)
            {
                if (ImGui.SliderFloat("Sun direction", ref yaw, -180f, 180f)) { l.SunYaw = yaw; changed = true; }
                if (ImGui.SliderFloat("Sun height", ref pitch, 5f, 90f)) { l.SunPitch = pitch; changed = true; }
            }
            if (ImGui.SliderFloat("Brightness", ref bright, 0.2f, 2.5f)) { l.Brightness = bright; changed = true; }
            if (ImGui.SliderFloat("Ambient light", ref amb, 0f, 1.5f)) { l.Ambient = amb; changed = true; }
            if (ImGui.SliderFloat("Toon shading (MToon materials)", ref toon, 0f, 1f)) { l.Toon = toon; changed = true; }
            if (ImGui.SliderFloat("Rim light", ref rim, 0f, 1f)) { l.RimLight = rim; changed = true; }
            if (ImGui.Checkbox("Hide the avatar behind scenery (experimental)", ref occl)) { l.HideBehindScenery = occl; changed = true; }
            ImGui.TextDisabled($"  {_hook.DepthStatus}");
            ImGui.TreePop();
        }
        if (SharedUi.Materials(_settings, _settings.Avatar, _materials,
                "The surface type sets roughness, shine, how much water darkens it and how snow settles on it. Changes apply after \"Apply changes\".")) changed = true;
        if (SharedUi.Physics(_settings, $"{_avatar?.Springs.JointCount ?? 0} physics joints, {_avatar?.Springs.ColliderCount ?? 0} colliders")) changed = true;
        if (SharedUi.Weather(_settings, _parts, _weather.Wet, _weather.Snow)) changed = true;
        if (SharedUi.Parts(_settings, _parts)) changed = true;

        if (ImGui.TreeNode("Troubleshooting"))
        {
            var l = _settings.Lighting;
            int mode = Math.Max(0, Array.IndexOf(DepthModes, l.DepthMode));
            if (ImGui.Combo("Depth direction", ref mode, DepthModes, DepthModes.Length)) { l.DepthMode = DepthModes[mode]; changed = true; }
            ImGui.Text("Status");
            if (Safe.Errors > 0) ImGui.TextWrapped($"  Errors caught: {Safe.Errors}; last: {Safe.LastError}");
            ImGui.Text($"  Hunter: {_renderHunter.Status}");
            ImGui.Text($"  Captured hunter models: {_store.Count}{(HasHunterSkeleton() ? "" : " (change area once, or return to the title screen and load the save again, so the hunter's models load)")}");
            ImGui.Text($"  Renderer: {_hook.Status}");
            ImGui.TextWrapped($"  Drawing: {_hook.Renderer.Status}");
            ImGui.Text($"  Scenery depth: {_depthStatus}");
            ImGui.Text($"  Front faces: {_windingStatus}");
            if (_avatar is { } av)
            {
                ImGui.Text($"  Scale: {av.Rig.Scale:0.###}, hip ratio {av.Rig.HipRatio:0.###}");
                if (ImGui.TreeNode("Bone mapping"))
                {
                    foreach (var b in av.Rig.Bones.Where(b => b.Humanoid != null))
                        ImGui.TextDisabled($"{b.Humanoid} ({b.Name}) = {(b.Function >= 0 ? "hunter bone " + b.Function : "follows its parent")}");
                    ImGui.TreePop();
                }
                if (ImGui.TreeNode("Load log"))
                {
                    SharedUi.Lines(av.Log.TakeLast(40));
                    ImGui.TreePop();
                }
            }
            ImGui.TreePop();
        }

        if (changed) { _dirty = true; _lastChange = DateTime.Now; }
        if (reload && _loading == null)
        {
            _settings.Save(_paths.SettingsPath);
            _wantLoad = true;
            if (!HasHunterSkeleton()) _status = "Waiting for the hunter's models to load (enter a hub or area)";
        }
    }

    private static readonly string[] DepthModes = { "Auto", "Normal", "Reversed" };
}
