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
internal sealed class AvatarUnit
{
    private static readonly string[] UnitClasses = { "uMhActorModel", "uMhModel", "uModel" };

    public readonly AvatarRig Rig;
    public readonly SpringBones Springs;
    public readonly string ModelPath;
    public Model? Unit { get; private set; }
    public string UnitClass = "";
    public string Status = "not created";
    public bool DriveAll { get; private set; }
    public bool WetRateWritable { get; private set; }

    private readonly JointAccess _joints = new();
    private readonly Quaternion[] _rot, _localRot;
    private readonly Vector3[] _pos, _localPos;
    private Vector3 _expectedHips;
    private bool _checkPending;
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
            WetRateWritable = Reflect.Find(unit, "mWetRate") != null;
            Status = $"created ({cls})";
            Log.Info($"{GameLog.Tag} avatar model {ModelPath} created as {cls}");
            return true;
        }
        Status = "no model class accepted the avatar";
        return false;
    }

    public void SetVisible(bool visible)
    {
        _visible = visible;
        if (Unit == null) return;
        Unit.Draw = visible;
        if (DriveAll) Unit.Move = false;
    }

    /// <summary>Hides the unit for good (the game cleans its units up on area changes).</summary>
    public void Retire()
    {
        if (Unit == null) return;
        try { Unit.Draw = false; } catch { }
        Unit = null;
    }

    /// <summary>
    /// Poses the avatar from the hunter. Called after the hunter's animation update and again each frame.
    /// </summary>
    public void Drive(HunterTracker hunter, AvatarSettings s, float dt, float wetness, bool simulate)
    {
        GameLog.Step("drive avatar joints");
        if (Unit == null || !hunter.Valid) return;
        if (!_joints.Bind(Unit)) { Status = "waiting for the avatar's joints (" + _joints.Status + ")"; return; }
        if (_joints.Count < Rig.Bones.Count) { Status = $"the avatar model has {_joints.Count} joints, expected {Rig.Bones.Count}"; return; }

        // where the model stands: the hunter's transform plus the user's offsets
        var rot = hunter.Rotation;
        var offset = Vector3.Transform(new Vector3(s.SideOffset, 0, s.ForwardOffset) * hunter.Scale, rot);
        var position = hunter.Position + offset;
        Unit.Position = position;
        Unit.Rotation = new SharpPluginLoader.Core.MtTypes.MtQuaternion(rot.X, rot.Y, rot.Z, rot.W);
        Unit.Size = new Vector3(hunter.Scale);
        var modelWorld = Matrix4x4.CreateScale(hunter.Scale) * Matrix4x4.CreateFromQuaternion(rot) * Matrix4x4.CreateTranslation(position);

        Rig.Pose(hunter.Pose, _rot, _pos);
        if (simulate)
        {
            var sp = s.Physics;
            Springs.Update(_rot, _pos, rot, position, hunter.Scale, dt, new SpringSettings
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
        if (DriveAll) CoordMatrix.Write(Unit, modelWorld);
        if (WetRateWritable) Reflect.TrySetFloat(Unit, "mWetRate", wetness);

        if (Rig.HipsBone >= 0)
        {
            var hips = AvatarRig.Compose(_rot[Rig.HipsBone], _pos[Rig.HipsBone]);
            if (world) hips *= modelWorld;
            _expectedHips = hips.Translation;
            _checkPending = JointAccess.WorldOffset >= 0;
        }
        Status = $"following the hunter ({(DriveAll ? "driven by the mod" : "updated by the game")})";
    }

    /// <summary>
    /// Called before the game's update: if the joints no longer hold what was written last frame, the game
    /// overwrote them, so switch to driving the model completely (the game's update for it is turned off).
    /// </summary>
    public void CheckOverride()
    {
        if (!_checkPending || Unit == null || DriveAll || Rig.HipsBone < 0) return;
        _checkPending = false;
        var actual = _joints.World(Rig.HipsBone).Translation;
        if (Vector3.Distance(actual, _expectedHips) > 2f) _mismatch++;
        else { _matches++; _mismatch = 0; }
        if (_mismatch > 30)
        {
            DriveAll = true;
            Unit.Move = false;
            Log.Warn($"{GameLog.Tag} the game resets the avatar's joints; the mod now drives the avatar model by itself");
        }
    }

    private float _time;
    private Vector3 WindVector()
    {
        _time += 1f / 60f;
        return new Vector3(MathF.Sin(_time * 0.7f), 0, MathF.Cos(_time * 0.5f)) * (0.5f + 0.5f * MathF.Sin(_time * 1.3f));
    }
}
