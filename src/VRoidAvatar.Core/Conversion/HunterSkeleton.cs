using System.Numerics;
using VRoidAvatar.MtFormats;

namespace VRoidAvatar.Conversion;

public sealed class HunterBone
{
    public int Function;
    public int Parent = -1;            // index in HunterSkeleton.Bones
    public int SymmetryFunction = -1;
    public float Unknown;
    public Matrix4x4 World = Matrix4x4.Identity;
    public Vector3 Position => World.Translation;
    /// <summary>True for bones the converter added (physics chains).</summary>
    public bool Added;
}

/// <summary>
/// The hunter's rest skeleton, merged from the captured equipment models of the player (by bone function id).
/// The avatar is fitted onto this skeleton and keeps its matrices, so the game's animations (which address
/// bones by function id) move the avatar exactly like armour.
/// </summary>
public sealed class HunterSkeleton
{
    public readonly List<HunterBone> Bones = new();
    private readonly Dictionary<int, int> _byFunction = new();

    /// <summary>Function ids the game uses for physics (ctc) bones; they belong to the armour, not the body.</summary>
    public const int PhysicsFirst = 150, PhysicsLast = 246;

    public int IndexOf(int function) => _byFunction.TryGetValue(function, out var i) ? i : -1;
    public bool Has(int function) => _byFunction.ContainsKey(function);
    public HunterBone? ByFunction(int function) => _byFunction.TryGetValue(function, out var i) ? Bones[i] : null;

    /// <summary>
    /// Merges skeletons. The first model wins for a function id that appears in several. Armour physics
    /// bones (function 150..246) are dropped: they would stay frozen without the armour's own ctc.
    /// </summary>
    public static HunterSkeleton Merge(IEnumerable<Mod3File> models)
    {
        var s = new HunterSkeleton();
        var pending = new List<(int Function, int ParentFunction, int SymFunction, float Unknown, Matrix4x4 World)>();
        var seen = new HashSet<int>();
        foreach (var m in models)
        {
            for (int i = 0; i < m.Bones.Count; i++)
            {
                var b = m.Bones[i];
                int f = b.Function;
                if (f is >= PhysicsFirst and <= PhysicsLast) continue;
                if (!seen.Add(f)) continue;
                int pf = b.Parent != 255 && b.Parent < m.Bones.Count ? m.Bones[b.Parent].Function : -1;
                // a parent that was dropped: climb to the first kept ancestor
                int p = b.Parent;
                while (p != 255 && p < m.Bones.Count && m.Bones[p].Function is >= PhysicsFirst and <= PhysicsLast)
                    p = m.Bones[p].Parent;
                pf = p != 255 && p < m.Bones.Count ? m.Bones[p].Function : -1;
                int sf = b.Symmetry != 255 && b.Symmetry < m.Bones.Count ? m.Bones[b.Symmetry].Function : -1;
                pending.Add((f, pf, sf, b.Unknown, b.World));
            }
        }
        // order parents first
        var placed = new HashSet<int>();
        int guard = 0;
        while (pending.Count > 0 && guard++ < 1000)
        {
            for (int i = 0; i < pending.Count; i++)
            {
                var e = pending[i];
                bool rootLike = e.ParentFunction < 0 || !seen.Contains(e.ParentFunction) || e.ParentFunction == e.Function;
                if (!rootLike && !placed.Contains(e.ParentFunction)) continue;
                s.Add(new HunterBone
                {
                    Function = e.Function,
                    Parent = rootLike ? -1 : s.IndexOf(e.ParentFunction),
                    SymmetryFunction = e.SymFunction,
                    Unknown = e.Unknown,
                    World = e.World,
                });
                placed.Add(e.Function);
                pending.RemoveAt(i--);
            }
        }
        if (s.Bones.Count == 0) throw new InvalidDataException("The captured models have no skeleton");
        return s;
    }

    public int Add(HunterBone b)
    {
        Bones.Add(b);
        _byFunction[b.Function] = Bones.Count - 1;
        return Bones.Count - 1;
    }

    public int FreeFunction(int from = PhysicsFirst, int to = PhysicsLast)
    {
        for (int f = from; f <= to; f++) if (!_byFunction.ContainsKey(f)) return f;
        return -1;
    }

    public int FreeFunctionCount(int from = PhysicsFirst, int to = PhysicsLast)
    {
        int n = 0;
        for (int f = from; f <= to; f++) if (!_byFunction.ContainsKey(f)) n++;
        return n;
    }

    /// <summary>Writes the skeleton into a mod3 (local and inverse world matrices, bone map).</summary>
    public void WriteTo(Mod3File m)
    {
        if (Bones.Count > 255) throw new InvalidOperationException($"The skeleton has {Bones.Count} bones; a model can hold 255");
        m.Bones.Clear();
        for (int i = 0; i < Bones.Count; i++)
        {
            var b = Bones[i];
            Matrix4x4 local = b.World;
            if (b.Parent >= 0)
            {
                Matrix4x4.Invert(Bones[b.Parent].World, out var invParent);
                local = b.World * invParent;
            }
            Matrix4x4.Invert(b.World, out var inv);
            int sym = b.SymmetryFunction >= 0 ? IndexOf(b.SymmetryFunction) : -1;
            m.Bones.Add(new Mod3Bone
            {
                Function = (short)b.Function,
                Parent = b.Parent >= 0 ? (byte)b.Parent : (byte)255,
                Symmetry = sym >= 0 ? (byte)sym : (byte)255,
                Unknown = b.Unknown,
                Length = local.Translation.Length(),
                Position = local.Translation,
                Local = local,
                InverseWorld = inv,
            });
        }
        m.RebuildBoneMap();
    }
}
