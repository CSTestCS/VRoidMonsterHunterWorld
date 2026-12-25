using System.Numerics;

namespace VRoidAvatar.Animation;

public sealed class SpringSettings
{
    public bool Enabled = true;
    /// <summary>Multipliers on the VRM's own values.</summary>
    public float Stiffness = 1f, Gravity = 1f, Drag = 1f;
    public float Wind;
    public bool Collision = true;
    /// <summary>A jump of more than this many game units in one frame (teleport, cutscene) resets the chains.</summary>
    public float ResetDistance = 300f;
}

/// <summary>
/// VRM spring-bone physics (the same model as UniVRM: verlet tails pulled back to the rest direction by
/// stiffness, gravity, drag, sphere and capsule colliders), run in world space so the hunter's movement
/// swings hair and skirts. Works on the rig's model-space pose plus the model's world transform.
/// </summary>
public sealed class SpringBones
{
    private sealed class Joint
    {
        public int Bone, Tail;           // rig bones: this joint and the joint its tip points at
        public float Length;             // rest length head -> tail (model units)
        public Vector3 LocalAxis;        // rest direction to the tail in the bone's own frame
        public Vector3 CurrentTail, PrevTail;
        public float Stiffness, Gravity, Drag, Radius;
        public Vector3 GravityDir;
        public int[] Colliders = Array.Empty<int>();
    }

    private sealed class Collider
    {
        public int Bone;
        public Vector3 Offset;           // in the bone's frame (model units)
        public Vector3? Tail;
        public float Radius;
    }

    private readonly AvatarRig _rig;
    private readonly List<Joint> _joints = new();
    private readonly List<Collider> _colliders = new();
    private bool _initialised;
    private Vector3 _lastOrigin;

    public int JointCount => _joints.Count;
    /// <summary>Largest angle (degrees) a spring joint was swung away from its animated direction in the last step.</summary>
    public float LastSwingDegrees { get; private set; }
    /// <summary>Simulation steps run so far.</summary>
    public long Steps { get; private set; }
    public int ColliderCount => _colliders.Count;

    public SpringBones(AvatarRig rig)
    {
        _rig = rig;
        var vrm = rig.Vrm;
        // colliders, by group
        var groupColliders = new List<int[]>();
        foreach (var group in vrm.ColliderGroups)
        {
            var ids = new List<int>();
            foreach (var c in group)
            {
                if (c.Node < 0 || c.Node >= rig.NodeBone.Length) continue;
                int bone = rig.NodeBone[c.Node];
                if (bone < 0) continue;
                // offsets are in the collider node's frame; express them in the rig bone's frame (scaled)
                var nodeWorld = vrm.Nodes[c.Node].World;
                var center = rig.ToModel(Vector3.Transform(c.Offset, nodeWorld));
                Vector3? tail = c.Tail is { } t ? rig.ToModel(Vector3.Transform(t, nodeWorld)) : null;
                var b = rig.Bones[bone];
                var inv = Quaternion.Inverse(b.RestRotation);
                ids.Add(_colliders.Count);
                _colliders.Add(new Collider
                {
                    Bone = bone,
                    Offset = Vector3.Transform(center - b.RestPosition, inv),
                    Tail = tail is { } tt ? Vector3.Transform(tt - b.RestPosition, inv) : null,
                    Radius = c.Radius * rig.Scale,
                });
            }
            groupColliders.Add(ids.ToArray());
        }

        foreach (var chain in vrm.Springs)
        {
            var bones = chain.Nodes.Where(n => n >= 0 && n < rig.NodeBone.Length)
                .Select(n => rig.NodeBone[n]).Where(b => b >= 0 && rig.Bones[b].Spring).Distinct().ToList();
            var cols = chain.ColliderGroups.Where(g => g >= 0 && g < groupColliders.Count).SelectMany(g => groupColliders[g]).Distinct().ToArray();
            for (int k = 0; k + 1 < bones.Count; k++)
            {
                var head = rig.Bones[bones[k]];
                var tail = rig.Bones[bones[k + 1]];
                var d = tail.RestPosition - head.RestPosition;
                if (d.Length() < 1e-4f) continue;
                _joints.Add(new Joint
                {
                    Bone = head.Index, Tail = tail.Index, Length = d.Length(),
                    LocalAxis = Vector3.Normalize(Vector3.Transform(d, Quaternion.Inverse(head.RestRotation))),
                    Stiffness = chain.Stiffness, Gravity = chain.GravityPower, Drag = chain.Drag,
                    GravityDir = Vector3.Normalize(rig.ToModelDirection(chain.GravityDir)),
                    Radius = chain.HitRadius * rig.Scale,
                    Colliders = cols,
                });
            }
        }
    }

    public void Reset() => _initialised = false;

    /// <summary>
    /// Simulates one step and rewrites the rotation (and the positions below) of every spring joint.
    /// <paramref name="rotation"/> and <paramref name="position"/> hold the model-space pose from
    /// <see cref="AvatarRig.Pose"/>; <paramref name="modelToWorld"/> places the model in the world.
    /// </summary>
    public void Update(Span<Quaternion> rotation, Span<Vector3> position, Quaternion modelRotation, Vector3 modelPosition,
        float modelScale, float dt, SpringSettings s, Vector3 wind = default)
    {
        if (!s.Enabled || _joints.Count == 0) return;
        dt = Math.Clamp(dt, 1f / 240f, 1f / 15f);
        modelScale = modelScale > 1e-4f ? modelScale : 1f;
        Steps++;
        float maxSwing = 0;
        Vector3 ToWorld(Vector3 p) => Vector3.Transform(p * modelScale, modelRotation) + modelPosition;
        var invRot = Quaternion.Inverse(modelRotation);

        if (!_initialised || Vector3.Distance(_lastOrigin, modelPosition) > s.ResetDistance)
        {
            foreach (var j in _joints)
            {
                var tail = ToWorld(position[j.Bone] + Vector3.Transform(j.LocalAxis * j.Length, rotation[j.Bone]));
                j.CurrentTail = j.PrevTail = tail;
            }
            _initialised = true;
        }
        _lastOrigin = modelPosition;

        // colliders in world space, from the animated (non-spring) pose
        Span<Vector3> colA = _colliders.Count <= 256 ? stackalloc Vector3[_colliders.Count] : new Vector3[_colliders.Count];
        Span<Vector3> colB = _colliders.Count <= 256 ? stackalloc Vector3[_colliders.Count] : new Vector3[_colliders.Count];
        for (int i = 0; i < _colliders.Count; i++)
        {
            var c = _colliders[i];
            colA[i] = ToWorld(position[c.Bone] + Vector3.Transform(c.Offset, rotation[c.Bone]));
            colB[i] = c.Tail is { } t ? ToWorld(position[c.Bone] + Vector3.Transform(t, rotation[c.Bone])) : colA[i];
        }

        foreach (var j in _joints)
        {
            // the joint's parent may itself have been swung by an earlier joint of the chain
            var b = _rig.Bones[j.Bone];
            if (b.Follow >= 0)
            {
                var fr = rotation[b.Follow];
                position[j.Bone] = position[b.Follow] + Vector3.Transform(b.RestFollowPosition, fr);
                rotation[j.Bone] = Quaternion.Concatenate(b.RestFollowRotation, fr);
            }
            var headW = ToWorld(position[j.Bone]);
            var restRot = Quaternion.Concatenate(rotation[j.Bone], modelRotation);   // bone frame -> world
            var restDir = Vector3.Transform(j.LocalAxis, restRot);
            float len = j.Length * modelScale;

            // UniVRM works in metres: the pulls are scaled into game units
            float metre = _rig.Scale * modelScale;
            float stiffness = j.Stiffness * s.Stiffness;
            float drag = Math.Clamp(j.Drag * s.Drag, 0f, 1f);
            var external = (j.GravityDir * (j.Gravity * s.Gravity) + wind * s.Wind) * (dt * metre);
            var next = j.CurrentTail
                       + (j.CurrentTail - j.PrevTail) * (1f - drag)
                       + restDir * (stiffness * dt * metre)
                       + external;
            next = headW + SafeNormalize(next - headW, restDir) * len;

            if (s.Collision)
                foreach (var ci in j.Colliders)
                {
                    var c = _colliders[ci];
                    float r = c.Radius * modelScale + j.Radius * modelScale;
                    var center = ClosestOnSegment(colA[ci], colB[ci], next);
                    var d = next - center;
                    float dl = d.Length();
                    if (dl < r && dl > 1e-6f)
                    {
                        next = center + d / dl * r;
                        next = headW + SafeNormalize(next - headW, restDir) * len;
                    }
                }

            j.PrevTail = j.CurrentTail;
            j.CurrentTail = next;

            // rotate the joint so its rest axis points at the new tail
            var target = SafeNormalize(next - headW, restDir);
            var swing = FromTo(restDir, target);
            maxSwing = Math.Max(maxSwing, MathF.Acos(Math.Clamp(Vector3.Dot(Vector3.Normalize(restDir), target), -1f, 1f)));
            var worldRot = Quaternion.Concatenate(restRot, swing);
            rotation[j.Bone] = Quaternion.Normalize(Quaternion.Concatenate(worldRot, invRot));
        }

        LastSwingDegrees = maxSwing * (180f / MathF.PI);

        // bones hanging below spring joints (tips, accessories) follow their parents again
        for (int i = 0; i < _rig.Bones.Count; i++)
        {
            var b = _rig.Bones[i];
            if (b.Follow < 0 || !NeedsRefresh(i)) continue;
            var fr = rotation[b.Follow];
            position[i] = position[b.Follow] + Vector3.Transform(b.RestFollowPosition, fr);
            if (!IsJoint(i)) rotation[i] = Quaternion.Concatenate(b.RestFollowRotation, fr);
        }
    }

    private HashSet<int>? _jointSet;
    private bool IsJoint(int bone) => (_jointSet ??= _joints.Select(j => j.Bone).ToHashSet()).Contains(bone);

    private bool[]? _refresh;
    /// <summary>True for bones at or below a spring joint (their transforms depend on the simulation).</summary>
    private bool NeedsRefresh(int bone)
    {
        if (_refresh == null)
        {
            _refresh = new bool[_rig.Bones.Count];
            var joints = _joints.Select(j => j.Bone).ToHashSet();
            for (int i = 0; i < _rig.Bones.Count; i++)
            {
                var b = _rig.Bones[i];
                if (b.Function >= 0) continue;
                for (int a = b.Follow; a >= 0; a = _rig.Bones[a].Follow)
                {
                    if (joints.Contains(a)) { _refresh[i] = true; break; }
                    if (_rig.Bones[a].Function >= 0) break;
                }
            }
        }
        return _refresh[bone];
    }

    private static Vector3 SafeNormalize(Vector3 v, Vector3 fallback) =>
        v.LengthSquared() > 1e-12f ? Vector3.Normalize(v) : fallback;

    private static Vector3 ClosestOnSegment(Vector3 a, Vector3 b, Vector3 p)
    {
        var ab = b - a;
        float l = ab.LengthSquared();
        if (l < 1e-10f) return a;
        return a + ab * Math.Clamp(Vector3.Dot(p - a, ab) / l, 0f, 1f);
    }

    /// <summary>Shortest rotation taking direction a to direction b (row-vector order: v * q).</summary>
    public static Quaternion FromTo(Vector3 a, Vector3 b)
    {
        float d = Vector3.Dot(a, b);
        if (d > 0.999999f) return Quaternion.Identity;
        if (d < -0.999999f)
        {
            var axis = Vector3.Cross(Vector3.UnitX, a);
            if (axis.LengthSquared() < 1e-6f) axis = Vector3.Cross(Vector3.UnitY, a);
            return Quaternion.CreateFromAxisAngle(Vector3.Normalize(axis), MathF.PI);
        }
        var c = Vector3.Cross(a, b);
        return Quaternion.Normalize(new Quaternion(c, 1f + d));
    }
}
