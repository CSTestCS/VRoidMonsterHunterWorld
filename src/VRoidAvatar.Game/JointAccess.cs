using System.Numerics;
using SharpPluginLoader.Core;
using VRoidAvatar.Animation;

namespace VRoidAvatar.Game;

/// <summary>
/// Access to a game model's joints (uModel::Joint, 0xC0 bytes each), found through the model's
/// "mJoint" array property. Local rotation / scale / translation offsets come from the joint class's type
/// information (mQuat, mScale, mTrans); the joint's world matrix is located once by checking candidate
/// offsets against the locals, and joint ids come from the "mNo" property.
/// </summary>
internal sealed unsafe class JointAccess
{
    public const string ArrayProperty = "uModel::getJointFromIndexForProp";
    public const int JointSize = 0xC0;

    public nint Model { get; private set; }
    public nint First { get; private set; }
    public int Count { get; private set; }
    public int[] Ids = Array.Empty<int>();
    public int[] Parents = Array.Empty<int>();
    public string Status = "not read";

    // layout learned from the type information (shared by every model)
    private static long _quat = -1, _scale = -1, _trans = -1;
    private static long _world = -2; // -2 = not probed, -1 = not found
    private static nint _noGetter, _parentGetter;
    public static string Layout => _world >= 0 ? $"joint world matrix at 0x{_world:X}" : _world == -1 ? "joint world matrix not found (composing from local transforms)" : "not probed";
    public static long WorldOffset => _world;

    private long _boundAt;
    private nint _attempted;

    /// <summary>Forgets the joint array (the model may have been rebuilt).</summary>
    public void Reset() { Model = 0; First = 0; Count = 0; _attempted = 0; }

    /// <summary>
    /// (Re)reads the joint array of a model. The engine's getter functions are only called when the model
    /// changed and then every few seconds; in between the cached array is used.
    /// </summary>
    public bool Bind(MtObject model)
    {
        if (model.Instance == 0) { Status = "no model"; return false; }
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        long freq = System.Diagnostics.Stopwatch.Frequency;
        if (model.Instance == Model && Count > 0 && now - _boundAt < 5 * freq) return true;
        if (model.Instance == _attempted && Count == 0 && now - _boundAt < freq) return false; // failed recently
        _boundAt = now;
        _attempted = model.Instance;
        Count = 0; // until the array is confirmed again
        GameLog.Step("bind hunter joints");
        GameLog.Phase("bind joints");
        var prop = Reflect.Find(model, ArrayProperty);
        if (prop == null) { Status = $"{Reflect.ClassName(model)} has no joint array property"; return false; }
        int count = Reflect.ArrayCount(model, prop);
        if (count <= 0) { Status = "the model has no joints yet"; return false; }
        nint first = Reflect.ArrayPointer(model, prop, 0);
        if (!Reflect.IsReadable(first)) { Status = "joint array not readable"; return false; }

        // contiguous array? (checked on the second joint)
        if (count > 1 && Reflect.ArrayPointer(model, prop, 1) != first + JointSize)
        {
            Status = "joints are not stored as one array"; return false;
        }
        Model = model.Instance; First = first; Count = count;
        LearnLayout(new MtObject(first));
        Ids = new int[count];
        Parents = new int[count];
        for (int i = 0; i < count; i++)
        {
            nint j = first + i * JointSize;
            Ids[i] = _noGetter != 0 ? (int)((delegate* unmanaged<nint, uint>)_noGetter)(j) : i;
            int parent = _parentGetter != 0 ? (int)((delegate* unmanaged<nint, uint>)_parentGetter)(j) : -1;
            Parents[i] = parent >= 0 && parent < count ? parent : -1;
        }
        if (_world == -2) ProbeWorld();
        Status = $"{count} joints";
        return true;
    }

    private static void LearnLayout(MtObject joint)
    {
        if (_quat >= 0) return;
        var props = Reflect.Describe(joint);
        _quat = props.GetValueOrDefault("mQuat")?.Offset ?? 0x70;
        _scale = props.GetValueOrDefault("mScale")?.Offset ?? 0x80;
        _trans = props.GetValueOrDefault("mTrans")?.Offset ?? 0x90;
        _noGetter = props.GetValueOrDefault("mNo")?.Getter ?? 0;
        _parentGetter = props.GetValueOrDefault("mParent")?.Getter ?? 0;
        Log.Info($"{GameLog.Tag} joint layout: quat 0x{_quat:X}, scale 0x{_scale:X}, trans 0x{_trans:X}, ids {(_noGetter != 0 ? "yes" : "no")}, parents {(_parentGetter != 0 ? "yes" : "no")}");
    }

    /// <summary>
    /// The world matrix is the one whose relation parent->child equals the joint's local transform.
    /// Candidates lie between the header and the local transform (0x20..0x60 hold exactly one 4x4 matrix).
    /// </summary>
    private void ProbeWorld()
    {
        GameLog.Step("probe joint world matrices");
        foreach (long off in new long[] { 0x20, 0x18, 0x10 })
        {
            int good = 0, tested = 0;
            for (int i = 1; i < Count && tested < 24; i++)
            {
                int p = Parents[i];
                if (p < 0) continue;
                var wc = MatrixAt(First + i * JointSize, off);
                var wp = MatrixAt(First + p * JointSize, off);
                if (!Reflect.Finite(wc) || !Reflect.Finite(wp)) continue;
                tested++;
                var local = LocalMatrix(i);
                var expect = local * wp;
                if (Vector3.Distance(expect.Translation, wc.Translation) < 0.5f + 0.01f * wc.Translation.Length()) good++;
            }
            if (tested >= 4 && good >= tested * 3 / 4)
            {
                _world = off;
                Log.Info($"{GameLog.Tag} {Layout} ({good}/{tested} joints agree)");
                return;
            }
        }
        _world = -1;
        Log.Warn($"{GameLog.Tag} {Layout}");
    }

    private static Matrix4x4 MatrixAt(nint p, long off) => *(Matrix4x4*)(p + off);

    public Quaternion LocalRotation(int i) => *(Quaternion*)(First + i * JointSize + _quat);
    public Vector3 LocalTranslation(int i) => *(Vector3*)(First + i * JointSize + _trans);
    public Vector3 LocalScale(int i) => *(Vector3*)(First + i * JointSize + _scale);

    public Matrix4x4 LocalMatrix(int i)
    {
        var s = LocalScale(i);
        if (!float.IsFinite(s.X) || s.LengthSquared() < 1e-8f) s = Vector3.One;
        var m = Matrix4x4.CreateScale(s) * Matrix4x4.CreateFromQuaternion(Quaternion.Normalize(LocalRotation(i)));
        m.Translation = LocalTranslation(i);
        return m;
    }

    /// <summary>World matrix of every joint (as the game computed it, or composed from the locals).</summary>
    public void WorldMatrices(Span<Matrix4x4> world, Matrix4x4 modelWorld)
    {
        if (_world >= 0)
        {
            for (int i = 0; i < Count; i++) world[i] = MatrixAt(First + i * JointSize, _world);
            return;
        }
        for (int i = 0; i < Count; i++)
        {
            int p = Parents[i];
            world[i] = p >= 0 && p < i ? LocalMatrix(i) * world[p] : LocalMatrix(i) * modelWorld;
        }
    }

    /// <summary>Writes a joint's local transform (and its world matrix, when the layout is known).</summary>
    public void Write(int i, Quaternion localRotation, Vector3 localTranslation, Matrix4x4? world)
    {
        nint j = First + i * JointSize;
        *(Quaternion*)(j + _quat) = localRotation;
        *(Vector3*)(j + _trans) = localTranslation;
        *(Vector3*)(j + _scale) = Vector3.One;
        if (world is { } w && _world >= 0) *(Matrix4x4*)(j + _world) = w;
    }

    public Matrix4x4 World(int i) => _world >= 0 ? MatrixAt(First + i * JointSize, _world) : Matrix4x4.Identity;

    /// <summary>The hunter's pose (by joint id) in model space.</summary>
    public bool ReadPose(HunterPose pose, Matrix4x4 modelWorld, bool worldSpace, Span<Matrix4x4> scratch)
    {
        pose.Clear();
        if (Count == 0 || scratch.Length < Count) return false;
        WorldMatrices(scratch, modelWorld);
        Matrix4x4 toModel = Matrix4x4.Identity;
        if (worldSpace || _world < 0) Matrix4x4.Invert(modelWorld, out toModel);
        for (int i = 0; i < Count; i++)
        {
            var m = scratch[i];
            if (!Reflect.Finite(m)) continue;
            if (worldSpace || _world < 0) m *= toModel;
            pose.Set(Ids[i], m);
        }
        return pose.Count > 0;
    }
}
