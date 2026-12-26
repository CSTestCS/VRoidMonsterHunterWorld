using System.Numerics;
using SharpPluginLoader.Core;
using SharpPluginLoader.Core.Models;
using SharpPluginLoader.Core.Resources;
using VRoidAvatar.Animation;
using VRoidAvatar.Conversion;
using VRoidAvatar.Game;

namespace VRoidAvatar.Native;

/// <summary>
/// The avatar as an extra game model: loads the generated model file, creates a model unit for it next to
/// the hunter (only on this PC: it is never sent over the network or saved), and every frame writes the
/// avatar's own skeleton, posed from the hunter's joints, into the model's joints. The game then draws it
/// with its own renderer and the materials borrowed from the hunter, so lighting, shadows, wetness and snow
/// come from the game.
/// </summary>
internal sealed unsafe class AvatarUnit
{
    private static readonly string[] UnitClasses = { "uMhActorModel", "uMhModel", "uModel" };

    public readonly AvatarRig Rig;
    public readonly SpringBones Springs;
    public readonly string ModelPath;
    public Model? Unit { get; private set; }
    public string UnitClass = "";
    public string Status = "not created";
    public bool DriveAll { get; private set; }
    public bool WetRateWritable => _wetRateOffset >= 0;
    public string WetStatus { get; private set; } = "";
    public string CullStatus { get; private set; } = "not set yet";

    // ---- visibility report: every change of the values that decide whether the avatar is drawn ----
    private readonly Queue<string> _visLog = new();
    private string _lastVis = "";

    /// <summary>Records the avatar's (and the hunter's) drawing state when it changes; read by the visibility report.</summary>
    public void SampleVisibility(HunterTracker hunter, bool wanted)
    {
        if (!Alive || hunter.Player is not Unit hu) return;
        var u = Unit!;
        string State(Unit x) =>
            $"Draw {Reflect.GetPseudo(x, "Draw")}, flags 0x{x.Get<uint>(0x14):X}, drawMode 0x{x.Get<uint>(0x48):X}, view {Reflect.GetPseudo(x, "mDrawView")}, " +
            $"transp {x.Get<float>(0x314):0.##}, lodLimit {x.Get<uint>(0x370)}, cull {Reflect.GetPseudo(x, "mVFCullLevel")}, passThrough {Reflect.GetPseudo(x, "mPassThrough")}/{Reflect.GetPseudo(x, "mPassThroughCulling")}";
        var pos = u.Get<Vector3>(0x160);
        string joint = _joints.Count > 0 ? $"{Vector3.Distance(_joints.World(0).Translation, hunter.Position):0}" : "?";
        string line = $"mod wants {(wanted ? "shown" : "hidden")} | avatar: {State(u)}, pos-hunter {Vector3.Distance(pos, hunter.Position):0}, joint0-hunter {joint} | hunter: {State(hu)}";
        if (line == _lastVis) return;
        _lastVis = line;
        _visLog.Enqueue($"{DateTime.Now:HH:mm:ss.fff} {line}");
        while (_visLog.Count > 300) _visLog.Dequeue();
    }

    public IEnumerable<string> VisibilityLog => _visLog;

    /// <summary>Adds an event line to the visibility report.</summary>
    public void Note(string what)
    {
        _visLog.Enqueue($"{DateTime.Now:HH:mm:ss.fff} EVENT {what}");
        while (_visLog.Count > 300) _visLog.Dequeue();
        _lastVis = "";
    }
    private int _cullFrame;

    /// <summary>
    /// The game fades ordinary objects out when the camera comes close ("pass-through", the fade the "New
    /// Camera" plugin can turn off), which hid the avatar when looking up while the hunter's weapon stayed.
    /// The avatar is taken out of it, and takes the hunter's own culling settings.
    /// </summary>
    private void MatchHunterCulling(Unit hunter)
    {
        var unit = Unit!;
        var before = $"{Reflect.GetPseudo(unit, "mPassThrough")}/{Reflect.GetPseudo(unit, "mPassThroughCulling")}";
        var hunterPt = $"{Reflect.GetPseudo(hunter, "mPassThrough")}/{Reflect.GetPseudo(hunter, "mPassThroughCulling")}";
        Reflect.SetPseudo(unit, "mPassThrough", 0);
        Reflect.SetPseudo(unit, "mPassThroughCulling", 0);
        if (Reflect.GetPseudo(hunter, "mVFCullLevel") is int level) Reflect.SetPseudo(unit, "mVFCullLevel", level);
        if (Reflect.GetPseudo(hunter, "mLinkParentFarCulling") is int far) Reflect.SetPseudo(unit, "mLinkParentFarCulling", far);
        // the visibility report showed the hunter (never culled when looking up) with draw mode 0xB and LOD
        // limit 1, the avatar with 0x9 and 0: the avatar takes the hunter's draw-mode bit 0x2 and LOD limit
        uint hm = hunter.Get<uint>(0x48), am = unit.Get<uint>(0x48);
        if ((hm & 0x2) != 0 && (am & 0x2) == 0 && hm < 0x100 && am < 0x100) unit.Set((nint)0x48, am | 0x2u);
        uint hl = hunter.Get<uint>(0x370);
        if (hl <= 8) unit.Set((nint)0x370, hl);
        CullStatus = $"pass-through fade/culling: hunter {hunterPt}, avatar was {before}, now {Reflect.GetPseudo(unit, "mPassThrough")}/{Reflect.GetPseudo(unit, "mPassThroughCulling")}; culling level {Reflect.GetPseudo(unit, "mVFCullLevel")} (hunter {Reflect.GetPseudo(hunter, "mVFCullLevel")})";
    }
    private static long _modelBaseSize = -1;
    /// <summary>Size of the game's uModel class: fields below it mean the same in every model class.</summary>
    private static long ModelBaseSize => _modelBaseSize >= 0 ? _modelBaseSize : (_modelBaseSize = MtDti.Find("uModel")?.Size ?? 0);
    private long _wetRateOffset = -1;
    private nint _vtable;

    /// <summary>The unit still exists (the game deletes units on stage changes; then its vtable changes).</summary>
    public bool Alive => Unit != null && Unit.Instance != 0 && *(nint*)Unit.Instance == _vtable;

    private readonly JointAccess _joints = new();
    private readonly Quaternion[] _rot, _localRot;
    private readonly Vector3[] _pos, _localPos;
    private readonly int[] _checkBones;
    private readonly Vector3[] _expected;
    private bool _checkPending;
    /// <summary>Largest distance (game units) between what was written and what the joints held after the game's update.</summary>
    public float LastDeviation { get; private set; }
    private int _mismatch, _matches;
    private bool _visible = true;

    public AvatarUnit(AvatarRig rig, string modelPath)
    {
        Rig = rig;
        ModelPath = modelPath;
        Springs = new SpringBones(rig);
        int n = rig.Bones.Count;
        _rot = new Quaternion[n]; _localRot = new Quaternion[n];
        _pos = new Vector3[n]; _localPos = new Vector3[n];
        // joints compared after the game's update: hips, both hands (far from their rest place in most poses)
        // and a physics joint (moved only by the mod)
        var check = new List<int>();
        if (rig.HipsBone >= 0) check.Add(rig.HipsBone);
        foreach (var name in new[] { "leftHand", "rightHand" })
        {
            int i = rig.Bones.FindIndex(b => b.Humanoid == name);
            if (i >= 0) check.Add(i);
        }
        int spring = rig.Bones.FindIndex(b => b.Spring);
        if (spring >= 0) check.Add(spring);
        _checkBones = check.ToArray();
        _expected = new Vector3[_checkBones.Length];
    }

    /// <summary>Loads the model and creates its unit on the hunter's update line. Main thread only.</summary>
    public bool Create(Unit hunter)
    {
        GameLog.Step("spawn avatar model");
        var rModel = MtDti.Find("rModel");
        if (rModel == null) { Status = "the game's model class was not found"; return false; }
        var resource = ResourceManager.GetResource<Resource>(ModelPath, rModel, LoadFlags.Blocking);
        if (resource == null || resource.Instance == 0) { Status = $"the game could not load {ModelPath}.mod3"; return false; }

        foreach (var cls in UnitClasses)
        {
            var dti = MtDti.Find(cls);
            if (dti == null) continue;
            Model? unit;
            try { unit = dti.CreateInstance<Model>(); } catch { continue; }
            if (unit == null || unit.Instance == 0) continue;
            if (!Reflect.SetPointer(unit, "mpModel", resource.Instance))
            {
                unit.Destroy(true);
                continue;
            }
            unit.Position = hunter.Get<Vector3>(0x160);
            if (!UnitManager.AddBottom(unit, (int)hunter.LineNo, hunter.UnitGroup))
            {
                Status = "the game refused the avatar model";
                unit.Destroy(true);
                return false;
            }
            Unit = unit;
            UnitClass = cls;
            _vtable = *(nint*)unit.Instance;
            _wetRateOffset = Reflect.Find(unit, "mWetRate")?.Offset ?? -1;   // plain field only, no setter calls
            _joints.Reset();
            _cullFrame = 0;
            DriveAll = false; _mismatch = 0; _matches = 0; _checkPending = false;
            Status = $"created ({cls})";
            Log.Info($"{GameLog.Tag} avatar model {ModelPath} created as {cls}");
            return true;
        }
        Status = "no model class accepted the avatar";
        return false;
    }

    /// <summary>Drops the unit without touching it (it may already be gone). A new one is created later.</summary>
    public void Forget()
    {
        Unit = null;
        _joints.Reset();
        _checkPending = false;
        Status = "waiting to be created again";
    }

    public void SetVisible(bool visible)
    {
        _visible = visible;
        if (!Alive) return;
        HunterParts.SetDraw(Unit!, visible);   // the game's Draw property (SharpPluginLoader's Draw bit is not it)
        if (DriveAll) Unit!.Move = false;
    }

    /// <summary>Hides the unit for good (the game cleans its units up on area changes).</summary>
    public void Retire()
    {
        if (Alive) { try { HunterParts.SetDraw(Unit!, false); } catch { } }
        Unit = null;
    }

    /// <summary>
    /// Poses the avatar from the hunter. Called after the hunter's animation update and again each frame.
    /// </summary>
    public void Drive(HunterTracker hunter, AvatarSettings s, float dt, float wetness, bool simulate)
    {
        GameLog.Step("drive avatar joints");
        if (!hunter.Valid || !Alive) return;
        GameLog.Phase("drive avatar joints");
        var unit = Unit!;
        if (hunter.Player is Unit hu && _cullFrame++ % 120 == 0) { GameLog.Phase("avatar culling settings"); MatchHunterCulling(hu); }
        if (!_joints.Bind(unit)) { Status = "waiting for the avatar's joints (" + _joints.Status + ")"; return; }
        if (_joints.Count < Rig.Bones.Count) { Status = $"the avatar model has {_joints.Count} joints, expected {Rig.Bones.Count}"; return; }

        // where the model stands: the hunter's transform plus the user's offsets
        var rot = hunter.Rotation;
        var offset = Vector3.Transform(new Vector3(s.SideOffset, 0, s.ForwardOffset) * hunter.Scale, rot);
        var position = hunter.Position + offset;
        unit.Position = position;
        unit.Rotation = new SharpPluginLoader.Core.MtTypes.MtQuaternion(rot.X, rot.Y, rot.Z, rot.W);
        unit.Size = new Vector3(hunter.Scale);
        var modelWorld = Matrix4x4.CreateScale(hunter.Scale) * Matrix4x4.CreateFromQuaternion(rot) * Matrix4x4.CreateTranslation(position);

        Rig.Pose(hunter.Pose, _rot, _pos);
        if (simulate)
        {
            var sp = s.Physics;
            // real elapsed time: the game's animation delta is not in seconds
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            float step = _lastStep == 0 ? 1f / 60f : (float)((now - _lastStep) / (double)System.Diagnostics.Stopwatch.Frequency);
            _lastStep = now;
            LastStepSeconds = step;
            Springs.Update(_rot, _pos, rot, position, hunter.Scale, step, new SpringSettings
            {
                Enabled = sp.Enabled, Stiffness = sp.Stiffness, Gravity = sp.Gravity, Drag = sp.Damping, Wind = sp.Wind, Collision = sp.Collision,
            }, WindVector());
        }
        Rig.ToLocal(_rot, _pos, _localRot, _localPos);
        bool world = hunter.WorldSpace ?? true;
        for (int i = 0; i < Rig.Bones.Count; i++)
        {
            var m = AvatarRig.Compose(_rot[i], _pos[i]);
            if (world) m *= modelWorld;
            _joints.Write(i, _localRot[i], _localPos[i], m);
        }
        if (DriveAll) CoordMatrix.Write(unit, modelWorld);
        // the hunter's transparency (fully drawn normally; the game fades the hunter near the camera)
        if (float.IsFinite(Transparency)) unit.Set((nint)0x314, Transparency);
        if (_wetRateOffset >= 0) unit.Set((nint)_wetRateOffset, Math.Clamp(wetness, 0f, 1f));
        for (int k = 0; k < _checkBones.Length; k++)
        {
            int b = _checkBones[k];
            var m = AvatarRig.Compose(_rot[b], _pos[b]);
            if (world) m *= modelWorld;
            _expected[k] = m.Translation;
        }
        _checkPending = _checkBones.Length > 0 && JointAccess.WorldOffset >= 0;
        Status = $"following the hunter ({(DriveAll ? "driven by the mod" : "updated by the game")})";
    }

    /// <summary>
    /// Called before the game's update: if the joints no longer hold what was written last frame, the game
    /// overwrote them, so switch to driving the model completely (the game's update for it is turned off).
    /// </summary>
    public void CheckOverride()
    {
        if (!_checkPending || DriveAll || !Alive) return;
        _checkPending = false;
        float worst = 0;
        for (int k = 0; k < _checkBones.Length; k++)
            worst = Math.Max(worst, Vector3.Distance(_joints.World(_checkBones[k]).Translation, _expected[k]));
        LastDeviation = worst;
        if (worst > 2f) _mismatch++;
        else { _matches++; _mismatch = 0; }
        if (_mismatch > 30)
        {
            DriveAll = true;
            Unit!.Move = false;
            GameLog.Step("the game overwrites the avatar joints; driving it fully");
            Log.Warn($"{GameLog.Tag} the game resets the avatar's joints; the mod now drives the avatar model by itself");
        }
    }

    private long _lastStep;
    public float LastStepSeconds { get; private set; }
    /// <summary>Copied from the hunter each frame (uModel::mTransparency); NaN leaves the avatar's own value.</summary>
    public float Transparency = float.NaN;
    public float CurrentTransparency => Alive ? Unit!.Get<float>((nint)0x314) : float.NaN;
    private float _time;
    private Vector3 WindVector()
    {
        _time += 1f / 60f;
        return new Vector3(MathF.Sin(_time * 0.7f), 0, MathF.Cos(_time * 0.5f)) * (0.5f + 0.5f * MathF.Sin(_time * 1.3f));
    }
}
