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

    public bool Update()
    {
        Valid = false;
        Player? player;
        try { player = Player.MainPlayer; } catch { player = null; }
        Player = player;
        if (player == null || player.Instance == 0) { Status = "no hunter (title screen or loading)"; return false; }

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
