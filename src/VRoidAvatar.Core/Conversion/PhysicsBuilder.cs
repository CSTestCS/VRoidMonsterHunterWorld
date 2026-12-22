using System.Numerics;
using VRoidAvatar.Gltf;
using VRoidAvatar.MtFormats;

namespace VRoidAvatar.Conversion;

/// <summary>
/// Turns VRM spring bones into game physics: each chain joint becomes a new hunter bone (function id from the
/// range the game uses for physics bones) driven by a .ctc chain, and the VRM colliders become .ccl capsules
/// on the hunter's body bones.
/// </summary>
public sealed class PhysicsBuilder
{
    /// <summary>VRM node -> hunter skeleton index of the physics bone made for it.</summary>
    public readonly Dictionary<int, int> NodeBones = new();
    public readonly List<string> Notes = new();
    public CtcFile? Ctc;
    public CclFile? Ccl;

    public PhysicsBuilder(VrmModel vrm, HunterSkeleton hunter, Retargeter fit, AvatarSettings settings, HashSet<int> weightedNodes, CtcFile? templateCtc)
    {
        var ps = settings.Physics;
        if (vrm.Springs.Count == 0 || !ps.Enabled) return;
        float g = fit.GlobalScale;
        var ctc = new CtcFile();
        if (templateCtc != null) ctc.Header = templateCtc.Header.Clone();
        ctc.Header.WindScale *= ps.Wind; ctc.Header.WindMin *= ps.Wind; ctc.Header.WindMax *= ps.Wind;

        // mapped humanoid nodes must never become physics bones
        var humanoidNodes = new HashSet<int>(vrm.Humanoid.Values);
        int dropped = 0;
        foreach (var spring in vrm.Springs)
        {
            var nodes = spring.Nodes.Where(n => n >= 0 && n < vrm.Nodes.Count && !humanoidNodes.Contains(n) && !NodeBones.ContainsKey(n)).ToList();
            if (nodes.Count == 0) continue;
            // a tip bone lets the last weighted joint swing
            bool tip = weightedNodes.Contains(nodes[^1]) || nodes.Count == 1;
            var keep = Thin(nodes, Math.Max(2, ps.MaxChainLength) - (tip ? 1 : 0));
            int need = keep.Count + (tip ? 1 : 0);
            if (hunter.FreeFunctionCount() < need || hunter.Bones.Count + need > 255)
            {
                dropped++;
                continue;
            }

            int parentNode = vrm.Nodes[nodes[0]].Parent;
            int parentIndex = parentNode >= 0 && NodeBones.TryGetValue(parentNode, out var pb) ? pb
                : parentNode >= 0 ? fit.NodeDriver[parentNode]!.HunterIndex : fit.NodeDriver[nodes[0]]!.HunterIndex;
            var chain = new CtcChain
            {
                Collision = (byte)(ps.Collision && spring.ColliderGroups.Count > 0 ? 4 : 0),
                Tension = Math.Clamp(0.015f * MathF.Max(spring.Stiffness, 0.05f) * ps.Stiffness, 0.002f, 0.3f),
                Damping = Math.Clamp((0.05f + spring.Drag * 0.25f) * ps.Damping, 0.01f, 0.9f),
                ConeLimit = 0.3f,
                WindMultiplier = 0.3f * ps.Wind,
                Weightiness = 7,
            };
            var gdir = fit.MoveDirection(nodes[0], spring.GravityDir);
            gdir = gdir.LengthSquared() > 1e-12f ? Vector3.Normalize(gdir) : -fit.HunterUp;
            chain.Gravity = gdir * (300f + spring.GravityPower * 680f) * ps.Gravity;

            // positions follow the joint's humanoid driver rigidly
            var positions = keep.Select(n => fit.MovePoint(n, vrm.Nodes[n].WorldPosition)).ToList();
            if (tip)
            {
                Vector3 dir = positions.Count >= 2 ? positions[^1] - positions[^2]
                    : vrm.Nodes[nodes[^1]].Children.Count > 0 ? fit.MovePoint(nodes[^1], vrm.Nodes[vrm.Nodes[nodes[^1]].Children[0]].WorldPosition) - positions[^1]
                    : -fit.HunterUp * 5f;
                if (dir.Length() < 0.5f) dir = -fit.HunterUp * 5f;
                positions.Add(positions[^1] + dir);
            }

            int prev = parentIndex;
            for (int i = 0; i < positions.Count; i++)
            {
                int f = hunter.FreeFunction();
                var parentWorld = hunter.Bones[prev].World;
                // the bone keeps its parent's orientation; only its position is new
                var world = parentWorld;
                world.Translation = positions[i];
                int index = hunter.Add(new HunterBone { Function = f, Parent = prev, World = world, Added = true });
                if (i < keep.Count) NodeBones[keep[i]] = index;
                chain.Nodes.Add(new CtcNode
                {
                    BoneFunction = f,
                    FixedEnd = (byte)(i == 0 ? 1 : 0),
                    Radius = MathF.Max(spring.HitRadius * g, 0.5f),
                });
                prev = index;
            }
            // removed joints follow the kept joint before them
            foreach (var n in nodes)
                if (!NodeBones.ContainsKey(n))
                {
                    int k = keep.LastOrDefault(x => nodes.IndexOf(x) <= nodes.IndexOf(n), keep[0]);
                    NodeBones[n] = NodeBones[k];
                }
            ctc.Chains.Add(chain);
        }
        if (dropped > 0) Notes.Add($"{dropped} spring chain(s) were left rigid: the game's physics bone ids or the 255-bone limit ran out. Lower 'max chain length'.");
        if (ctc.Chains.Count == 0) return;
        Ctc = ctc;
        Ccl = BuildColliders(vrm, hunter, fit);
    }

    /// <summary>Keeps at most <paramref name="max"/> joints, evenly spaced, always the first and last.</summary>
    public static List<int> Thin(List<int> nodes, int max)
    {
        if (nodes.Count <= max) return new List<int>(nodes);
        var r = new List<int>();
        for (int i = 0; i < max; i++)
        {
            int idx = (int)MathF.Round(i * (nodes.Count - 1) / (float)(max - 1));
            if (r.Count == 0 || r[^1] != nodes[idx]) r.Add(nodes[idx]);
        }
        return r;
    }

    private CclFile? BuildColliders(VrmModel vrm, HunterSkeleton hunter, Retargeter fit)
    {
        var ccl = new CclFile();
        float g = fit.GlobalScale;
        foreach (var group in vrm.ColliderGroups)
            foreach (var c in group)
            {
                if (c.Node < 0 || c.Node >= vrm.Nodes.Count) continue;
                var driver = fit.NodeDriver[c.Node]!;
                var bone = hunter.Bones[driver.HunterIndex];
                Matrix4x4.Invert(bone.World, out var inv);
                var nodeWorld = vrm.Nodes[c.Node].World;
                var a = fit.MovePoint(c.Node, Vector3.Transform(c.Offset, nodeWorld));
                var b = c.Tail.HasValue ? fit.MovePoint(c.Node, Vector3.Transform(c.Tail.Value, nodeWorld)) : a;
                float r = MathF.Max(c.Radius * g, 0.5f);
                ccl.Capsules.Add(new CclCapsule
                {
                    BoneA = (short)bone.Function, BoneB = (short)bone.Function,
                    OffsetA = Vector3.Transform(a, inv), OffsetB = Vector3.Transform(b, inv),
                    RadiusA = r, RadiusB = r,
                });
            }
        if (ccl.Capsules.Count == 0) return null;
        return ccl;
    }
}
