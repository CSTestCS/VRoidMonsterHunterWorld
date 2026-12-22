using System.Numerics;
using VRoidAvatar.Gltf;

namespace VRoidAvatar.Animation;

public sealed class RigOptions
{
    /// <summary>Extra size multiplier on top of the automatic match to the hunter's height.</summary>
    public float SizeScale = 1f;
    /// <summary>Raises (or lowers) the avatar, in game units.</summary>
    public float HeightOffset;
    /// <summary>Most bones the rig may have (a game model holds 255). Spring chains are thinned to fit.</summary>
    public int MaxBones = int.MaxValue;
    /// <summary>Longest spring chain kept when thinning (0 = no limit).</summary>
    public int MaxChainLength;
}

public sealed class RigBone
{
    public int Index;
    public int Node;              // VRM node
    public string Name = "";
    public int Parent = -1;       // rig bone (hierarchy as in the VRM)
    public string? Humanoid;      // VRM humanoid name, if any
    public int Function = -1;     // hunter bone it copies its rotation from (-1 = none)
    public bool Spring;           // simulated by the spring-bone physics
    /// <summary>The bone this one moves rigidly with when it copies nothing (normally the parent).</summary>
    public int Follow = -1;
    public Quaternion RestRotation;     // model space
    public Vector3 RestPosition;        // model space
    public Quaternion RestFollowRotation;   // rest rotation relative to Follow
    public Vector3 RestFollowPosition;      // rest position in Follow's frame
    /// <summary>Live rotation = Correction * hunter live rotation (row-vector order).</summary>
    public Quaternion Correction = Quaternion.Identity;
}

/// <summary>
/// The avatar's own skeleton, in the hunter model's space and units, scaled uniformly so the avatar is as
/// tall as the hunter (head joint above the feet). It keeps its own proportions: every frame the humanoid
/// bones copy the rotation of the matching hunter bone, corrected for the difference between the two rest
/// poses, and the bone positions follow from the avatar's own bone lengths. The hips move by the hunter's
/// hip motion scaled by the ratio of the two hip heights, so crouches and jumps keep the feet on the ground.
/// </summary>
public sealed class AvatarRig
{
    /// <summary>VRM humanoid bone -> hunter bone function id.</summary>
    public static readonly (string Bone, int Function)[] Table =
    {
        ("hips", 13), ("spine", 1), ("chest", 2), ("upperChest", 2), ("neck", 3), ("head", 4),
        ("leftShoulder", 5), ("leftUpperArm", 6), ("leftLowerArm", 7), ("leftHand", 8),
        ("rightShoulder", 9), ("rightUpperArm", 10), ("rightLowerArm", 11), ("rightHand", 12),
        ("leftUpperLeg", 14), ("leftLowerLeg", 15), ("leftFoot", 16), ("leftToes", 17),
        ("rightUpperLeg", 18), ("rightLowerLeg", 19), ("rightFoot", 20), ("rightToes", 21),
        ("leftThumb1", 31), ("leftThumb2", 32), ("leftThumb3", 33),
        ("leftIndexProximal", 34), ("leftIndexIntermediate", 35), ("leftIndexDistal", 36),
        ("leftMiddleProximal", 37), ("leftMiddleIntermediate", 38), ("leftMiddleDistal", 39),
        ("leftRingProximal", 41), ("leftRingIntermediate", 42), ("leftRingDistal", 43),
        ("leftLittleProximal", 44), ("leftLittleIntermediate", 45), ("leftLittleDistal", 46),
        ("rightThumb1", 48), ("rightThumb2", 49), ("rightThumb3", 50),
        ("rightIndexProximal", 51), ("rightIndexIntermediate", 52), ("rightIndexDistal", 53),
        ("rightMiddleProximal", 54), ("rightMiddleIntermediate", 55), ("rightMiddleDistal", 56),
        ("rightRingProximal", 58), ("rightRingIntermediate", 59), ("rightRingDistal", 60),
        ("rightLittleProximal", 61), ("rightLittleIntermediate", 62), ("rightLittleDistal", 63),
    };

    private static readonly Dictionary<string, string> Aim = BuildAim();

    private static Dictionary<string, string> BuildAim()
    {
        var a = new Dictionary<string, string>
        {
            ["hips"] = "spine", ["spine"] = "chest", ["chest"] = "neck", ["upperChest"] = "neck", ["neck"] = "head",
        };
        foreach (var s in new[] { "left", "right" })
        {
            a[s + "Shoulder"] = s + "UpperArm"; a[s + "UpperArm"] = s + "LowerArm"; a[s + "LowerArm"] = s + "Hand";
            a[s + "Hand"] = s + "MiddleProximal";
            a[s + "UpperLeg"] = s + "LowerLeg"; a[s + "LowerLeg"] = s + "Foot"; a[s + "Foot"] = s + "Toes";
            a[s + "Thumb1"] = s + "Thumb2"; a[s + "Thumb2"] = s + "Thumb3";
            foreach (var f in new[] { "Index", "Middle", "Ring", "Little" })
            {
                a[s + f + "Proximal"] = s + f + "Intermediate"; a[s + f + "Intermediate"] = s + f + "Distal";
            }
        }
        return a;
    }

    private static string? LeafFrom(string bone)
    {
        if (bone.EndsWith("Hand")) return bone.Replace("Hand", "LowerArm");
        if (bone.EndsWith("Distal")) return bone.Replace("Distal", "Intermediate");
        if (bone.EndsWith("Thumb3")) return bone.Replace("Thumb3", "Thumb2");
        if (bone.EndsWith("Toes")) return bone.Replace("Toes", "Foot");
        if (bone == "head") return "neck";
        return null;
    }

    public readonly List<RigBone> Bones = new();
    /// <summary>VRM node -> the rig bone its vertices are skinned to (itself, or its nearest kept ancestor).</summary>
    public readonly int[] NodeBone;
    public readonly Dictionary<string, int> Functions = new();
    public readonly List<string> Notes = new();
    public float Scale { get; private set; }
    /// <summary>VRM world -> hunter model space (rotation only; positions also get <see cref="Scale"/> and <see cref="Offset"/>).</summary>
    public Quaternion Axes { get; private set; }
    public Vector3 Offset { get; private set; }
    public Vector3 HunterUp { get; private set; }
    public Vector3 HunterForward { get; private set; }
    public Vector3 HunterLeft { get; private set; }
    public bool SidesSwapped { get; private set; }
    public float AvatarHeight { get; private set; }
    public float HunterHeight { get; private set; }
    public int HipsBone { get; private set; } = -1;
    public int HipsFunction { get; private set; } = -1;
    public float HipRatio { get; private set; } = 1;
    public HunterPose HunterRest { get; }
    public VrmModel Vrm { get; }

    private Vector3 _hipsRestHunter;

    public AvatarRig(VrmModel vrm, HunterPose hunterRest, RigOptions? options = null)
    {
        options ??= new RigOptions();
        Vrm = vrm;
        HunterRest = hunterRest;
        NodeBone = Enumerable.Repeat(-1, vrm.Nodes.Count).ToArray();
        foreach (var (bone, f) in Table) Functions[bone] = f;
        foreach (var need in new[] { "hips", "head", "leftUpperArm", "rightUpperArm", "leftFoot", "rightFoot" })
            if (vrm.Bone(need) < 0) throw new InvalidDataException($"The VRM has no humanoid bone \"{need}\"");
        foreach (var need in new[] { 4, 6, 10, 16, 20 })
            if (!hunterRest.Contains(need)) throw new InvalidDataException($"The hunter skeleton has no bone {need}; capture the hunter's body model first");

        var (vUp, vLeft, vForward) = VrmAxes();
        SetupHunterAxes();
        // rows: left, up, forward. VRM -> those coordinates -> hunter
        var bv = Basis(vLeft, vUp, vForward);
        var bh = Basis(HunterLeft, HunterUp, HunterForward);
        var m = Matrix4x4.Transpose(bv) * bh;
        Axes = Quaternion.Normalize(Quaternion.CreateFromRotationMatrix(m));

        AvatarHeight = Vector3.Dot(VPos("head") - VFeet(), vUp);
        HunterHeight = Vector3.Dot(HPos(Functions["head"]) - HFeet(), HunterUp);
        Scale = (AvatarHeight > 1e-5f && HunterHeight > 1e-5f ? HunterHeight / AvatarHeight : 100f) * options.SizeScale;
        Offset = Vector3.Zero;
        Offset = HFeet() - ToModel(VFeet()) + HunterUp * options.HeightOffset;
        Notes.Add($"Avatar height {AvatarHeight:0.###} m, hunter height {HunterHeight:0.#} units, scale {Scale:0.###}");

        SelectBones(options);
        ComputeRest();
        ComputeCorrections();
    }

    // ---- setup -----------------------------------------------------------------------------------

    private Vector3 VPos(string bone) => Vrm.Nodes[Vrm.Bone(bone)].WorldPosition;
    private bool VHas(string bone) => Vrm.Bone(bone) >= 0;
    private Vector3 HPos(int f) => HunterRest.Position[f];
    private Vector3 VFeet() => (VPos("leftFoot") + VPos("rightFoot")) * 0.5f;
    private Vector3 HFeet() => (HPos(Functions["leftFoot"]) + HPos(Functions["rightFoot"])) * 0.5f;

    /// <summary>VRM world position -> hunter model space.</summary>
    public Vector3 ToModel(Vector3 vrmPoint) => Vector3.Transform(vrmPoint, Axes) * Scale + Offset;
    public Vector3 ToModelDirection(Vector3 vrmDir) => Vector3.Transform(vrmDir, Axes);

    private static Matrix4x4 Basis(Vector3 x, Vector3 y, Vector3 z) =>
        new(x.X, x.Y, x.Z, 0, y.X, y.Y, y.Z, 0, z.X, z.Y, z.Z, 0, 0, 0, 0, 1);

    private static Vector3 Orthogonal(Vector3 v, Vector3 axis)
    {
        var o = v - axis * Vector3.Dot(v, axis);
        return o.LengthSquared() < 1e-12f ? Vector3.UnitX : Vector3.Normalize(o);
    }

    private (Vector3 Up, Vector3 Left, Vector3 Forward) VrmAxes()
    {
        // data driven: works for VRM 0 (faces -Z) and VRM 1 (faces +Z)
        var up = Vector3.Normalize(VPos("head") - VPos("hips"));
        var left = Orthogonal(VPos("leftUpperArm") - VPos("rightUpperArm"), up);
        return (up, left, Vector3.Cross(left, up));
    }

    private void SetupHunterAxes()
    {
        int waist = HunterRest.Contains(13) ? 13 : 1;
        if (!HunterRest.Contains(waist)) throw new InvalidDataException("The hunter skeleton has no waist bone");
        HunterUp = Vector3.Normalize(HPos(Functions["head"]) - HPos(waist));
        HunterLeft = Orthogonal(HPos(Functions["leftUpperArm"]) - HPos(Functions["rightUpperArm"]), HunterUp);
        HunterForward = Vector3.Cross(HunterLeft, HunterUp);
        int lf = 16, lt = 17, rf = 20, rt = 21;
        if (HunterRest.Contains(lt) && HunterRest.Contains(rt))
        {
            var toes = (HPos(lt) - HPos(lf)) + (HPos(rt) - HPos(rf));
            toes -= HunterUp * Vector3.Dot(toes, HunterUp);
            if (toes.Length() > 1e-4f && Vector3.Dot(toes, HunterForward) < 0)
            {
                SidesSwapped = true;
                Notes.Add("The hunter skeleton's left/right bone ids are the other way round; swapped.");
                foreach (var (bone, f) in Table)
                {
                    string other = bone.StartsWith("left") ? "right" + bone[4..] : bone.StartsWith("right") ? "left" + bone[5..] : bone;
                    if (other != bone) Functions[other] = f;
                }
                HunterLeft = -HunterLeft;
                HunterForward = Vector3.Cross(HunterLeft, HunterUp);
            }
        }
    }

    /// <summary>
    /// Bones: humanoid bones, joints that carry vertex weights, spring joints and every ancestor of those.
    /// When there are too many, spring chains are thinned (their joints merge into the kept joint above).
    /// </summary>
    private void SelectBones(RigOptions options)
    {
        int n = Vrm.Nodes.Count;
        var needed = new bool[n];
        var spring = new bool[n];
        var weighted = new bool[n];
        foreach (var prim in Vrm.Primitives)
            for (int i = 0; i < prim.JointNodes.Length; i++)
                if (prim.JointNodes[i] >= 0 && prim.JointNodes[i] < n && prim.Weights[i] > 0) weighted[prim.JointNodes[i]] = true;
        foreach (var c in Vrm.Springs) foreach (var node in c.Nodes) if (node >= 0 && node < n) spring[node] = true;
        foreach (var node in Vrm.Humanoid.Values) if (node >= 0 && node < n) needed[node] = true;
        for (int i = 0; i < n; i++) if (weighted[i] || spring[i]) needed[i] = true;

        // thin spring chains: keep at most MaxChainLength joints per chain, then halve until it fits
        var drop = new bool[n];
        int CountNeeded()
        {
            var keep = new bool[n];
            for (int i = 0; i < n; i++)
            {
                if (!needed[i] || drop[i]) continue;
                for (int a = i; a >= 0; a = Vrm.Nodes[a].Parent)
                {
                    if (drop[a]) continue;
                    if (keep[a]) break;
                    keep[a] = true;
                }
            }
            return keep.Count(k => k);
        }
        if (options.MaxChainLength > 0)
            foreach (var c in Vrm.Springs)
                ThinChain(c.Nodes, options.MaxChainLength, drop);
        int pass = 0;
        while (CountNeeded() > options.MaxBones && pass++ < 8)
        {
            bool changed = false;
            foreach (var c in Vrm.Springs)
            {
                int kept = c.Nodes.Count(x => !drop[x]);
                if (kept > 2) { ThinChain(c.Nodes, Math.Max(2, (kept + 1) / 2), drop); changed = true; }
            }
            if (!changed) break;
        }

        var inRig = new bool[n];
        for (int i = 0; i < n; i++)
        {
            if (!needed[i] || drop[i]) continue;
            for (int a = i; a >= 0; a = Vrm.Nodes[a].Parent)
            {
                if (drop[a]) continue; // thinned joints: their children hang off the kept joint above
                if (inRig[a]) break;
                inRig[a] = true;
            }
        }
        int total = inRig.Count(x => x);
        if (total > options.MaxBones)
            throw new InvalidDataException($"The avatar needs {total} bones; at most {options.MaxBones} are possible. Lower the maximum chain length.");
        if (pass > 0 || options.MaxChainLength > 0)
        {
            int dropped = drop.Count(d => d);
            if (dropped > 0) Notes.Add($"{dropped} spring joints merged into their neighbours to fit the bone limit.");
        }

        // hierarchy order: parents first
        var humanoidOf = Vrm.Humanoid.GroupBy(kv => kv.Value).ToDictionary(g => g.Key, g => g.First().Key);
        void Visit(int node, int parentBone)
        {
            int me = parentBone;
            if (inRig[node])
            {
                var b = new RigBone
                {
                    Index = Bones.Count, Node = node, Name = Vrm.Nodes[node].Name, Parent = parentBone,
                    Spring = spring[node], Follow = parentBone,
                };
                if (humanoidOf.TryGetValue(node, out var h))
                {
                    b.Humanoid = h;
                    if (Functions.TryGetValue(h, out var f) && HunterRest.Contains(f)) b.Function = f;
                    else if (h == "hips" && HunterRest.Contains(1)) b.Function = 1;
                }
                Bones.Add(b);
                me = b.Index;
                NodeBone[node] = me;
            }
            foreach (var c in Vrm.Nodes[node].Children) Visit(c, me);
        }
        for (int i = 0; i < n; i++) if (Vrm.Nodes[i].Parent < 0) Visit(i, -1);
        // nodes outside the rig skin to their nearest kept ancestor
        for (int i = 0; i < n; i++)
        {
            if (NodeBone[i] >= 0) continue;
            int a = Vrm.Nodes[i].Parent, guard = 0;
            while (a >= 0 && NodeBone[a] < 0 && guard++ < 1024) a = Vrm.Nodes[a].Parent;
            NodeBone[i] = a >= 0 ? NodeBone[a] : 0;
        }
        var hips = Bones.FirstOrDefault(b => b.Humanoid == "hips");
        HipsBone = hips?.Index ?? -1;
        HipsFunction = hips?.Function ?? -1;
        int unmatched = Bones.Count(b => b.Humanoid != null && b.Function < 0);
        Notes.Add($"{Bones.Count} bones, {Bones.Count(b => b.Function >= 0)} follow the hunter, {Bones.Count(b => b.Spring)} physics" +
                  (unmatched > 0 ? $", {unmatched} humanoid bones without a hunter match" : ""));
    }

    private static void ThinChain(List<int> nodes, int keep, bool[] drop)
    {
        var alive = nodes.Where(x => !drop[x]).ToList();
        if (alive.Count <= keep || keep < 1) return;
        // always keep the first and last joint, spread the rest evenly
        var keepSet = new HashSet<int>();
        for (int k = 0; k < keep; k++)
        {
            int idx = keep == 1 ? 0 : (int)MathF.Round(k * (alive.Count - 1) / (float)(keep - 1));
            keepSet.Add(alive[idx]);
        }
        foreach (var x in alive) if (!keepSet.Contains(x)) drop[x] = true;
    }

    private void ComputeRest()
    {
        foreach (var b in Bones)
        {
            HunterPose.Decompose(Vrm.Nodes[b.Node].World, out var r, out var p);
            b.RestRotation = Quaternion.Normalize(Quaternion.Concatenate(r, Axes));
            b.RestPosition = ToModel(p);
        }
        // helper bones (non-humanoid, non-spring) that hang off a parent but sit on a child limb segment
        // (e.g. an upper-arm twist bone parented to the shoulder) move with that segment instead
        foreach (var b in Bones)
        {
            if (b.Humanoid != null || b.Spring || b.Parent < 0) continue;
            int anchor = NearestHumanoidAncestor(b.Index);
            if (anchor < 0) continue;
            int best = anchor;
            float bestDist = SegmentDistance(anchor, b.RestPosition);
            foreach (var c in Bones)
            {
                if (c.Humanoid == null || c.Parent < 0 || NearestHumanoidAncestor(c.Index) != anchor) continue;
                float d = SegmentDistance(c.Index, b.RestPosition);
                if (d < bestDist * 0.999f) { best = c.Index; bestDist = d; }
            }
            if (best != anchor && Bones[b.Parent].Humanoid != null) b.Follow = best;
        }
        foreach (var b in Bones)
        {
            if (b.Follow < 0) { b.RestFollowRotation = b.RestRotation; b.RestFollowPosition = b.RestPosition; continue; }
            var f = Bones[b.Follow];
            var inv = Quaternion.Inverse(f.RestRotation);
            b.RestFollowRotation = Quaternion.Normalize(Quaternion.Concatenate(b.RestRotation, inv));
            b.RestFollowPosition = Vector3.Transform(b.RestPosition - f.RestPosition, inv);
        }
        if (HipsBone >= 0 && HipsFunction >= 0)
        {
            _hipsRestHunter = HPos(HipsFunction);
            float aHip = Vector3.Dot(Bones[HipsBone].RestPosition - HFeet(), HunterUp);
            float hHip = Vector3.Dot(_hipsRestHunter - HFeet(), HunterUp);
            HipRatio = aHip > 1e-3f && hHip > 1e-3f ? Math.Clamp(aHip / hHip, 0.25f, 4f) : 1f;
            Notes.Add($"Hip height ratio {HipRatio:0.###}");
        }
    }

    private int NearestHumanoidAncestor(int bone)
    {
        for (int a = Bones[bone].Parent; a >= 0; a = Bones[a].Parent)
            if (Bones[a].Humanoid != null) return a;
        return -1;
    }

    private float SegmentDistance(int bone, Vector3 p)
    {
        var b = Bones[bone];
        var a = b.RestPosition;
        if (b.Humanoid == null || !Aim.TryGetValue(b.Humanoid, out var aim) || !VHas(aim) || NodeBone[Vrm.Bone(aim)] < 0)
            return Vector3.Distance(a, p);
        var e = Bones[NodeBone[Vrm.Bone(aim)]].RestPosition;
        var ab = e - a;
        float t = ab.LengthSquared() > 1e-12f ? Math.Clamp(Vector3.Dot(p - a, ab) / ab.LengthSquared(), 0, 1) : 0;
        return Vector3.Distance(a + ab * t, p);
    }

    /// <summary>Bone direction in the avatar's (model space) or hunter's rest pose.</summary>
    private Vector3? Direction(string bone, bool avatar)
    {
        Vector3? Pos(string name)
        {
            if (avatar)
            {
                int node = Vrm.Bone(name);
                return node >= 0 ? ToModel(Vrm.Nodes[node].WorldPosition) : null;
            }
            return Functions.TryGetValue(name, out var f) && HunterRest.Contains(f) ? HPos(f) : null;
        }
        float minLen = (avatar ? AvatarHeight * Scale : HunterHeight) * 0.01f;
        var p = Pos(bone);
        if (p is null) return null;
        if (Aim.TryGetValue(bone, out var aim) && Pos(aim) is { } q && (q - p.Value).Length() > minLen)
            return Vector3.Normalize(q - p.Value);
        if (LeafFrom(bone) is { } from && Pos(from) is { } o && (p.Value - o).Length() > minLen * 0.5f)
            return Vector3.Normalize(p.Value - o);
        return bone.EndsWith("Foot") || bone.EndsWith("Toes") ? HunterForward : HunterUp;
    }

    /// <summary>Orthonormal frame (rows) with x along the bone and z toward the body's front (or up).</summary>
    private Quaternion Frame(Vector3 dir)
    {
        var x = dir;
        var reference = MathF.Abs(Vector3.Dot(x, HunterForward)) > 0.9f ? HunterUp : HunterForward;
        var z = Orthogonal(reference, x);
        var y = Vector3.Cross(z, x);
        return Quaternion.Normalize(Quaternion.CreateFromRotationMatrix(Basis(x, y, z)));
    }

    private void ComputeCorrections()
    {
        foreach (var b in Bones)
        {
            if (b.Function < 0 || b.Humanoid == null) continue;
            var da = Direction(b.Humanoid, true);
            var dh = Direction(b.Humanoid, false);
            Quaternion align = Quaternion.Identity;
            if (da is { } a && dh is { } h)
            {
                // frame alignment: avatar rest frame -> hunter rest frame (both built the same way)
                var fa = Frame(a);
                var fh = Frame(h);
                align = Quaternion.Normalize(Quaternion.Concatenate(Quaternion.Inverse(fa), fh));
            }
            // live = restAvatar * align * inverse(restHunter) * liveHunter
            var hunterRest = HunterRest.Rotation[b.Function];
            b.Correction = Quaternion.Normalize(Quaternion.Concatenate(
                Quaternion.Concatenate(b.RestRotation, align), Quaternion.Inverse(hunterRest)));
        }
    }

    // ---- posing ----------------------------------------------------------------------------------

    /// <summary>Rest pose (model space) into the buffers.</summary>
    public void RestPose(Span<Quaternion> rotation, Span<Vector3> position)
    {
        for (int i = 0; i < Bones.Count; i++) { rotation[i] = Bones[i].RestRotation; position[i] = Bones[i].RestPosition; }
    }

    /// <summary>
    /// Poses the avatar from the hunter's live joints (model space). Bones whose hunter bone is missing from
    /// <paramref name="hunter"/> keep their rest relation to the bone they follow.
    /// </summary>
    public void Pose(HunterPose hunter, Span<Quaternion> rotation, Span<Vector3> position)
    {
        for (int i = 0; i < Bones.Count; i++)
        {
            var b = Bones[i];
            bool copies = b.Function >= 0 && hunter.Has[b.Function];
            Quaternion r;
            Vector3 p;
            if (b.Follow < 0)
            {
                r = b.RestRotation;
                p = b.RestPosition;
            }
            else
            {
                var fr = rotation[b.Follow];
                r = Quaternion.Concatenate(b.RestFollowRotation, fr);
                p = position[b.Follow] + Vector3.Transform(b.RestFollowPosition, fr);
            }
            if (copies) r = Quaternion.Normalize(Quaternion.Concatenate(b.Correction, hunter.Rotation[b.Function]));
            if (i == HipsBone && HipsFunction >= 0 && hunter.Has[HipsFunction])
                p = b.RestPosition + (hunter.Position[HipsFunction] - _hipsRestHunter) * HipRatio;
            rotation[i] = r;
            position[i] = p;
        }
    }

    /// <summary>World (model space) transforms -> transforms relative to each bone's VRM parent.</summary>
    public void ToLocal(ReadOnlySpan<Quaternion> rotation, ReadOnlySpan<Vector3> position, Span<Quaternion> localRotation, Span<Vector3> localPosition)
    {
        for (int i = 0; i < Bones.Count; i++)
        {
            int p = Bones[i].Parent;
            if (p < 0) { localRotation[i] = rotation[i]; localPosition[i] = position[i]; continue; }
            var inv = Quaternion.Inverse(rotation[p]);
            localRotation[i] = Quaternion.Normalize(Quaternion.Concatenate(rotation[i], inv));
            localPosition[i] = Vector3.Transform(position[i] - position[p], inv);
        }
    }

    public static Matrix4x4 Compose(Quaternion r, Vector3 p)
    {
        var m = Matrix4x4.CreateFromQuaternion(r);
        m.Translation = p;
        return m;
    }

    /// <summary>Inverse rest (bind) matrix of every bone.</summary>
    public Matrix4x4[] InverseBind()
    {
        var a = new Matrix4x4[Bones.Count];
        for (int i = 0; i < a.Length; i++)
            Matrix4x4.Invert(Compose(Bones[i].RestRotation, Bones[i].RestPosition), out a[i]);
        return a;
    }
}
