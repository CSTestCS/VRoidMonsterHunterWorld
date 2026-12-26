using System.Numerics;
using SharpPluginLoader.Core;
using SharpPluginLoader.Core.Entities;
using VRoidAvatar.Animation;

namespace VRoidAvatar.Game;

/// <summary>
/// Follows the local player's hunter: its model transform and its joints, read every frame into a
/// <see cref="HunterPose"/> in model space. Only reads memory; nothing about the hunter is changed here.
/// </summary>
internal sealed class HunterTracker
{
    public readonly HunterPose Pose = new();
    public readonly JointAccess Joints = new();
    public Player? Player { get; private set; }
    public Quaternion Rotation { get; private set; } = Quaternion.Identity;
    public Vector3 Position { get; private set; }
    public float Scale { get; private set; } = 1;
    public Matrix4x4 ModelWorld { get; private set; } = Matrix4x4.Identity;
    public bool Valid { get; private set; }
    public string Status = "waiting for the hunter";
    /// <summary>Whether the game keeps joint matrices in world space (true) or model space (false); null until known.</summary>
    public bool? WorldSpace { get; private set; }
    private Matrix4x4[] _scratch = new Matrix4x4[256];

    // the hunter is only touched once the scene is running steadily: same hunter object, same stage, and the
    // hunter's animation updating (it does not during loading screens) for a few seconds
    private nint _player;
    private uint _stage = uint.MaxValue;
    private long _changedAt, _animSince, _lastAnim;
    private uint _pendingStage = uint.MaxValue;
    private long _pendingSince;
    /// <summary>The last time the hunter object or the stage changed, and how (for the visibility report).</summary>
    public string LastChange { get; private set; } = "none";
    public bool LastChangeWasHunter { get; private set; }
    /// <summary>True while the game sends the hunter's animation updates (the avatar is driven from them).</summary>
    public bool AnimationFlowing => System.Diagnostics.Stopwatch.GetTimestamp() - _lastAnim < Ticks / 4;
    private static readonly long Ticks = System.Diagnostics.Stopwatch.Frequency;
    public const double SettleSeconds = 3.0;
    /// <summary>Increases whenever the hunter object or the stage changes: cached game pointers are stale then.</summary>
    public int Generation { get; private set; }
    public bool Stable { get; private set; }
    public nint PlayerInstance => _player;

    /// <summary>Call from OnEntityAnimationUpdate for every entity.</summary>
    public void NoteAnimation(nint entity)
    {
        if (entity == 0 || entity != _player) return;
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        if (now - _lastAnim > Ticks / 2) _animSince = now;
        _lastAnim = now;
    }

    // sMhArea, looked up once the hunter exists (and at most every few seconds while it is not known)
    private static MtObject? _area;
    private static long _areaLookup;
    private const int StageOffset = 0xD328; // as SharpPluginLoader's Area.CurrentStage

    private static uint ReadStage()
    {
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        if (_area == null && now - _areaLookup > 5 * Ticks)
        {
            _areaLookup = now;
            try { _area = SingletonManager.GetSingleton("sMhArea"); } catch { _area = null; }
            GameLog.Step(_area is { Instance: not 0 } ? "area found" : "area not found");
        }
        if (_area == null || _area.Instance == 0) return uint.MaxValue - 1;
        return _area.Get<uint>(StageOffset);
    }

    private int _settledGeneration = -1;

    public bool Update()
    {
        Valid = false;
        Stable = false;
        Player? player;
        try { player = Player.MainPlayer; } catch { player = null; }
        uint stage = player != null && player.Instance != 0 ? ReadStage() : uint.MaxValue - 1;
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        nint instance = player?.Instance ?? 0;
        // a different stage value must hold for half a second before it counts: a single odd read must not
        // make the mod drop and re-create the avatar (that showed as a flicker)
        if (stage != _stage && instance == _player && _stage != uint.MaxValue)
        {
            if (stage != _pendingStage) { _pendingStage = stage; _pendingSince = now; }
            if (now - _pendingSince < Ticks / 2) stage = _stage;
        }
        else _pendingStage = uint.MaxValue;
        if (instance != _player || stage != _stage)
        {
            LastChangeWasHunter = instance != _player;
            LastChange = $"{DateTime.Now:HH:mm:ss.fff} " + (instance != _player ? $"hunter object 0x{_player:X} -> 0x{instance:X}" : $"stage {_stage} -> {stage}");
            Log.Info($"{GameLog.Tag} scene change: {LastChange}");
            _player = instance;
            _stage = stage;
            _changedAt = now;
            Generation++;
            Joints.Reset();
        }
        Player = player;
        if (player == null || instance == 0) { Status = "no hunter (title screen or loading)"; return false; }
        bool animating = now - _lastAnim < Ticks / 2;
        double settled = (now - Math.Max(_changedAt, _animSince)) / (double)Ticks;
        // once the scene has settled it stays settled until the hunter object or the stage changes: a paused
        // animation (menus, screenshots, photo mode) must not stop the avatar from being posed
        if (_settledGeneration != Generation)
        {
            if (!animating || settled < SettleSeconds) { Status = "waiting for the game to finish loading"; return false; }
            _settledGeneration = Generation;
        }
        Stable = true;

        var q = player.Rotation;
        Rotation = Quaternion.Normalize(new Quaternion(q.X, q.Y, q.Z, q.W));
        if (!float.IsFinite(Rotation.X)) Rotation = Quaternion.Identity;
        Position = player.Position;
        var size = player.Size;
        Scale = float.IsFinite(size.Y) && size.Y > 0.05f && size.Y < 20f ? size.Y : 1f;
        ModelWorld = Matrix4x4.CreateScale(Scale) * Matrix4x4.CreateFromQuaternion(Rotation) * Matrix4x4.CreateTranslation(Position);

        if (!Joints.Bind(player)) { Status = "hunter joints: " + Joints.Status; return false; }
        if (_scratch.Length < Joints.Count) _scratch = new Matrix4x4[Joints.Count];
        DetectSpace();
        if (!Joints.ReadPose(Pose, ModelWorld, WorldSpace ?? true, _scratch)) { Status = "hunter joints unreadable"; return false; }
        Valid = Pose.Contains(1) || Pose.Contains(13);
        Status = Valid ? $"{Joints.Count} joints ({JointAccess.Layout}; {(WorldSpace == false ? "model" : "world")} space)" : "the hunter has no waist joint";
        return Valid;
    }

    /// <summary>Joint matrices in world space sit near the hunter; in model space near the origin.</summary>
    private void DetectSpace()
    {
        if (WorldSpace != null || JointAccess.WorldOffset < 0) return;
        if (Position.Length() < 300f) return; // too close to the origin to tell
        for (int i = 0; i < Joints.Count; i++)
        {
            if (Joints.Ids[i] != 1 && Joints.Ids[i] != 13) continue;
            var t = Joints.World(i).Translation;
            if (!float.IsFinite(t.X)) return;
            WorldSpace = Vector3.Distance(t, Position) < Vector3.Distance(t, Vector3.Zero);
            Log.Info($"{GameLog.Tag} hunter joints are in {(WorldSpace.Value ? "world" : "model")} space");
            return;
        }
    }

    /// <summary>Model space -> world for points produced by the rig.</summary>
    public Vector3 ToWorld(Vector3 p) => Vector3.Transform(p, ModelWorld);
}
