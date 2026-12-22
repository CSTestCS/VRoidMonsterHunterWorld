using System.Numerics;
using VRoidAvatar.Gltf;

namespace VRoidAvatar.Conversion;

/// <summary>
/// Fits a VRM's rest-pose mesh onto the hunter skeleton. Every humanoid bone gets an affine transform that
/// moves the VRM bone's frame (joint position, direction to its child joint) onto the matching hunter bone's
/// frame, stretching along the bone to match its length. Vertices are moved by the weighted blend of the
/// transforms of the bones they are skinned to, then skinned to the hunter bones. The hunter skeleton itself
/// is never changed, so every game animation plays on the avatar unmodified.
/// </summary>
public sealed class Retargeter
{
    /// <summary>VRM humanoid bone -> hunter bone function id (left side; the right side is in <see cref="RightOf"/>).</summary>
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

    /// <summary>The joint each bone points at (for the bone's direction and length).</summary>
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

    /// <summary>Direction used when a bone has no usable aim joint: continue from this joint (or the global axis).</summary>
    private static string? LeafFrom(string bone)
    {
        if (bone.EndsWith("Hand")) return bone.Replace("Hand", "LowerArm");
        if (bone.EndsWith("Distal")) return bone.Replace("Distal", "Intermediate");
        if (bone.EndsWith("Thumb3")) return bone.Replace("Thumb3", "Thumb2");
        return null;
    }

    public sealed class Driver
    {
        public string Bone = "";
        public int Function;
        public int HunterIndex;
        public Matrix4x4 Transform = Matrix4x4.Identity;
        public Matrix4x4 NormalTransform = Matrix4x4.Identity;
    }

    private readonly VrmModel _vrm;
    private readonly HunterSkeleton _hunter;
    private readonly AvatarSettings _settings;
    public readonly Dictionary<string, Driver> Drivers = new();
    /// <summary>For every VRM node: the humanoid driver that moves it (nearest mapped ancestor).</summary>
    public readonly Driver?[] NodeDriver;
    public readonly Dictionary<string, int> Functions = new();
    public float GlobalScale { get; private set; } = 1;
    public Vector3 VrmUp, VrmForward, VrmLeft, HunterUp, HunterForward, HunterLeft;
    public bool Mirrored { get; private set; }
    public bool SidesSwapped { get; private set; }
    public readonly List<string> Notes = new();

    public Retargeter(VrmModel vrm, HunterSkeleton hunter, AvatarSettings settings)
    {
        _vrm = vrm; _hunter = hunter; _settings = settings;
        NodeDriver = new Driver?[vrm.Nodes.Count];
        Fit();
    }

    private Vector3 VPos(string bone) => _vrm.Nodes[_vrm.Bone(bone)].WorldPosition;
    private bool VHas(string bone) => _vrm.Bone(bone) >= 0;
    private Vector3 HPos(int function) => _hunter.ByFunction(function)!.Position;

    private void Fit()
    {
        // function per VRM bone, with the hunter's left/right checked against its feet
        foreach (var (bone, f) in Table) Functions[bone] = f;
        SetupAxes();

        // drivers: every VRM humanoid bone whose hunter bone exists
        foreach (var (bone, _) in Table)
        {
            if (!VHas(bone)) continue;
            int f = Functions[bone];
            if (bone == "hips" && !_hunter.Has(f)) f = 1;
            if (!_hunter.Has(f)) continue;
            Drivers[bone] = new Driver { Bone = bone, Function = f, HunterIndex = _hunter.IndexOf(f) };
        }
        if (!Drivers.ContainsKey("hips") && !Drivers.ContainsKey("spine"))
            throw new InvalidDataException("The captured hunter skeleton has no waist bone; is the template a player body model?");

        float vHeight = Vector3.Dot(VPos("head") - FeetMid(true), VrmUp);
        float hHeight = Vector3.Dot(HPos(Functions["head"]) - FeetMid(false), HunterUp);
        GlobalScale = vHeight > 1e-4f && hHeight > 1e-4f ? hHeight / vHeight : 100f;

        foreach (var d in Drivers.Values) d.Transform = BoneTransform(d);
        foreach (var d in Drivers.Values)
        {
            var t = d.Transform; t.Translation = Vector3.Zero;
            Matrix4x4.Invert(t, out var inv);
            d.NormalTransform = Matrix4x4.Transpose(inv);
        }
        float det = Drivers.TryGetValue("hips", out var hd) || Drivers.TryGetValue("spine", out hd) ? hd.Transform.GetDeterminant() : 1;
        Mirrored = det < 0;
        if (Mirrored) Notes.Add("The fit mirrors the mesh; triangle winding is flipped to compensate.");

        // every node is moved by its nearest humanoid ancestor
        var byNode = Drivers.Values.ToDictionary(d => _vrm.Bone(d.Bone));
        var root = Drivers.GetValueOrDefault("hips") ?? Drivers["spine"];
        for (int i = 0; i < _vrm.Nodes.Count; i++)
        {
            int n = i, guard = 0;
            Driver? found = null;
            while (n >= 0 && guard++ < 512)
            {
                if (byNode.TryGetValue(n, out found)) break;
                n = _vrm.Nodes[n].Parent;
            }
            NodeDriver[i] = found ?? root;
        }
        RefineHelperBones(byNode);
    }

    /// <summary>
    /// Helper bones that are not humanoid (twist bones, sleeve roots...) often hang off a parent bone while
    /// sitting on a child limb, e.g. an upper-arm twist bone parented to the shoulder. Such a bone follows
    /// whichever of its humanoid ancestor and that ancestor's humanoid children has the closest bone segment.
    /// Spring-bone joints then follow their nearest non-spring ancestor.
    /// </summary>
    private void RefineHelperBones(Dictionary<int, Driver> byNode)
    {
        var springNodes = new HashSet<int>(_vrm.Springs.SelectMany(c => c.Nodes));
        var parentDriver = new Dictionary<Driver, Driver?>();
        foreach (var d in Drivers.Values)
        {
            int pn = _vrm.Nodes[_vrm.Bone(d.Bone)].Parent;
            parentDriver[d] = pn >= 0 ? NodeDriver[pn] : null;
        }
        var refined = (Driver?[])NodeDriver.Clone();
        for (int i = 0; i < _vrm.Nodes.Count; i++)
        {
            if (byNode.ContainsKey(i) || springNodes.Contains(i)) continue;
            var a = NodeDriver[i]!;
            var p = _vrm.Nodes[i].WorldPosition;
            Driver best = a;
            float bestDist = SegmentDistance(a, p);
            foreach (var d in Drivers.Values)
            {
                if (parentDriver[d] != a) continue;
                float dist = SegmentDistance(d, p);
                if (dist < bestDist * 0.999f) { best = d; bestDist = dist; }
            }
            refined[i] = best;
        }
        // springs (and anything below them) follow their closest non-spring ancestor
        for (int i = 0; i < _vrm.Nodes.Count; i++)
        {
            if (!springNodes.Contains(i)) continue;
            int n = _vrm.Nodes[i].Parent, guard = 0;
            while (n >= 0 && springNodes.Contains(n) && guard++ < 512) n = _vrm.Nodes[n].Parent;
            if (n >= 0) refined[i] = refined[n];
        }
        Array.Copy(refined, NodeDriver, NodeDriver.Length);
    }

    private float SegmentDistance(Driver d, Vector3 p)
    {
        var a = VPos(d.Bone);
        if (!Aim.TryGetValue(d.Bone, out var aim) || !VHas(aim)) return Vector3.Distance(a, p);
        var b = VPos(aim);
        var ab = b - a;
        float t = ab.LengthSquared() > 1e-12f ? Math.Clamp(Vector3.Dot(p - a, ab) / ab.LengthSquared(), 0, 1) : 0;
        return Vector3.Distance(a + ab * t, p);
    }

    private Vector3 FeetMid(bool vrm) => vrm
        ? (VPos("leftFoot") + VPos("rightFoot")) * 0.5f
        : (HPos(Functions["leftFoot"]) + HPos(Functions["rightFoot"])) * 0.5f;

    private void SetupAxes()
    {
        // VRM: data driven, works for both VRM 0 (faces -Z) and VRM 1 (faces +Z)
        VrmUp = Vector3.Normalize(VPos("head") - VPos("hips"));
        VrmLeft = Orthogonal(VPos("leftUpperArm") - VPos("rightUpperArm"), VrmUp);
        VrmForward = Vector3.Cross(VrmLeft, VrmUp);
        if (VHas("leftToes") && VHas("rightToes"))
        {
            var toes = (VPos("leftToes") - VPos("leftFoot")) + (VPos("rightToes") - VPos("rightFoot"));
            if (Vector3.Dot(toes, VrmForward) < 0) Notes.Add("Warning: the VRM's toes point backwards relative to its arms.");
        }

        foreach (var need in new[] { "head", "leftUpperArm", "rightUpperArm", "leftFoot", "rightFoot" })
            if (!_hunter.Has(Functions[need]))
                throw new InvalidDataException($"The captured hunter skeleton has no bone {Functions[need]} ({need}); capture a body model first");
        int waist = _hunter.Has(13) ? 13 : 1;
        HunterUp = Vector3.Normalize(HPos(Functions["head"]) - HPos(waist));
        HunterLeft = Orthogonal(HPos(Functions["leftUpperArm"]) - HPos(Functions["rightUpperArm"]), HunterUp);
        HunterForward = Vector3.Cross(HunterLeft, HunterUp);

        // the hunter's feet tell which way it faces; if the "left" table is actually the right side, swap
        int lf = Functions["leftFoot"], lt = Functions["leftToes"], rf = Functions["rightFoot"], rt = Functions["rightToes"];
        if (_hunter.Has(lt) && _hunter.Has(rt))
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

    private static Vector3 Orthogonal(Vector3 v, Vector3 axis)
    {
        var o = v - axis * Vector3.Dot(v, axis);
        return o.LengthSquared() < 1e-12f ? Vector3.UnitX : Vector3.Normalize(o);
    }

    private (Vector3 Dir, float Length, bool Valid) Segment(string bone, bool vrm, float height)
    {
        if (Aim.TryGetValue(bone, out var aim) && VHas(aim) && Functions.ContainsKey(aim) && _hunter.Has(Functions[aim]) && _hunter.Has(Functions[bone]))
        {
            var d = vrm ? VPos(aim) - VPos(bone) : HPos(Functions[aim]) - HPos(Functions[bone]);
            float len = d.Length();
            // joints at (almost) the same place give no direction (e.g. waist and pelvis)
            if (len > height * 0.02f) return (d / len, len, true);
        }
        var from = LeafFrom(bone);
        if (from is not null && VHas(from) && _hunter.Has(Functions[from]) && _hunter.Has(Functions[bone]))
        {
            var d = vrm ? VPos(bone) - VPos(from) : HPos(Functions[bone]) - HPos(Functions[from]);
            if (d.Length() > height * 0.005f) return (Vector3.Normalize(d), 0, false);
        }
        bool foot = bone.EndsWith("Foot") || bone.EndsWith("Toes");
        return (foot ? (vrm ? VrmForward : HunterForward) : (vrm ? VrmUp : HunterUp), 0, false);
    }

    /// <summary>Orthonormal frame with x along the bone, z toward the body's forward (or up for bones that point forward).</summary>
    private static Matrix4x4 Frame(Vector3 dir, Vector3 forward, Vector3 up)
    {
        var x = dir;
        var reference = MathF.Abs(Vector3.Dot(x, forward)) > 0.9f ? up : forward;
        var z = Orthogonal(reference, x);
        var y = Vector3.Cross(z, x);
        return new Matrix4x4(x.X, x.Y, x.Z, 0, y.X, y.Y, y.Z, 0, z.X, z.Y, z.Z, 0, 0, 0, 0, 1);
    }

    private Matrix4x4 BoneTransform(Driver d)
    {
        float vH = Vector3.Dot(VPos("head") - FeetMid(true), VrmUp);
        float hH = vH * GlobalScale;
        var (vDir, vLen, vOk) = Segment(d.Bone, true, vH);
        var (hDir, hLen, hOk) = Segment(d.Bone, false, hH);
        float g = GlobalScale;
        float along = vOk && hOk ? Math.Clamp(hLen / vLen, g * 0.25f, g * 4f) : g;
        float across = g * _settings.Thickness;
        if (d.Bone == "head") { along = across = g * _settings.HeadScale; }

        var fv = Frame(vDir, VrmForward, VrmUp);   // rows: VRM bone axes
        var fh = Frame(hDir, HunterForward, HunterUp);
        // p' = oh + ((p - ov) * fv^T * S) * fh
        var toLocal = Matrix4x4.CreateTranslation(-VPos(d.Bone)) * Matrix4x4.Transpose(fv);
        var scale = Matrix4x4.CreateScale(along, across, across);
        var toHunter = fh * Matrix4x4.CreateTranslation(HPos(d.Function) + HunterUp * _settings.HeightOffset);
        return toLocal * scale * toHunter;
    }

    /// <summary>Moves a VRM rest-pose point that is attached to a node (rigidly with the node's driver).</summary>
    public Vector3 MovePoint(int node, Vector3 p) => Vector3.Transform(p, NodeDriver[node]!.Transform);

    public Vector3 MoveDirection(int node, Vector3 v) => Vector3.TransformNormal(v, NodeDriver[node]!.Transform);
}
