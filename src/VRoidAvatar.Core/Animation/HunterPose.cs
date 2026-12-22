using System.Numerics;
using VRoidAvatar.Conversion;

namespace VRoidAvatar.Animation;

/// <summary>
/// Hunter joint transforms by bone function id, in the hunter model's space (game units, no model
/// position, rotation or scale applied). Used both for the rest pose (from the hunter's mod3 skeleton)
/// and for the live pose read from the game every frame.
/// </summary>
public sealed class HunterPose
{
    public const int MaxFunction = 512;
    public readonly bool[] Has = new bool[MaxFunction];
    public readonly Quaternion[] Rotation = new Quaternion[MaxFunction];
    public readonly Vector3[] Position = new Vector3[MaxFunction];

    public bool Contains(int function) => function >= 0 && function < MaxFunction && Has[function];

    public void Set(int function, Quaternion rotation, Vector3 position)
    {
        if (function < 0 || function >= MaxFunction) return;
        Has[function] = true;
        Rotation[function] = Quaternion.Normalize(rotation);
        Position[function] = position;
    }

    public void Set(int function, Matrix4x4 world)
    {
        if (!Decompose(world, out var r, out var p)) return;
        Set(function, r, p);
    }

    public void Clear() => Array.Clear(Has);

    public int Count => Has.Count(h => h);

    /// <summary>Rotation and translation of a matrix that may also carry scale.</summary>
    public static bool Decompose(Matrix4x4 m, out Quaternion rotation, out Vector3 position)
    {
        position = m.Translation;
        if (Matrix4x4.Decompose(m, out _, out rotation, out _) && float.IsFinite(rotation.X)
            && rotation.LengthSquared() > 0.5f)
        {
            rotation = Quaternion.Normalize(rotation);
            return true;
        }
        // fall back to an orthonormalised basis
        var x = Vector3.Normalize(new Vector3(m.M11, m.M12, m.M13));
        var y = new Vector3(m.M21, m.M22, m.M23);
        y = Vector3.Normalize(y - x * Vector3.Dot(x, y));
        var z = Vector3.Cross(x, y);
        if (!float.IsFinite(x.X) || !float.IsFinite(y.X)) { rotation = Quaternion.Identity; return false; }
        rotation = Quaternion.Normalize(Quaternion.CreateFromRotationMatrix(new Matrix4x4(
            x.X, x.Y, x.Z, 0, y.X, y.Y, y.Z, 0, z.X, z.Y, z.Z, 0, 0, 0, 0, 1)));
        return true;
    }

    public static HunterPose FromSkeleton(HunterSkeleton skeleton)
    {
        var p = new HunterPose();
        foreach (var b in skeleton.Bones) p.Set(b.Function, b.World);
        return p;
    }

    public HunterPose Clone()
    {
        var c = new HunterPose();
        Array.Copy(Has, c.Has, MaxFunction);
        Array.Copy(Rotation, c.Rotation, MaxFunction);
        Array.Copy(Position, c.Position, MaxFunction);
        return c;
    }
}
