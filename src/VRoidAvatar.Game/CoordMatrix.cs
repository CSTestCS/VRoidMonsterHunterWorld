using System.Numerics;
using SharpPluginLoader.Core;

namespace VRoidAvatar.Game;

/// <summary>
/// Locates a model's own world matrix (uCoord, computed by the game from mPos / mQuat / mScale during the
/// update) by checking candidate offsets on the hunter, whose transform is known. Needed only when the
/// avatar model is driven without the game's update.
/// </summary>
internal static unsafe class CoordMatrix
{
    public static long Offset { get; private set; } = -2;

    public static void Probe(MtObject model, Vector3 position, Quaternion rotation, float scale)
    {
        GameLog.Step("model matrix probe");
        if (Offset != -2 || position.Length() < 100f) return;
        var expect = Matrix4x4.CreateScale(scale) * Matrix4x4.CreateFromQuaternion(rotation) * Matrix4x4.CreateTranslation(position);
        for (long off = 0x190; off <= 0x230; off += 0x10)
        {
            var m = *(Matrix4x4*)(model.Instance + off);
            if (!Reflect.Finite(m)) continue;
            if (Vector3.Distance(m.Translation, position) > 1f) continue;
            if (Vector3.Distance(new Vector3(m.M11, m.M12, m.M13), new Vector3(expect.M11, expect.M12, expect.M13)) > 0.05f * scale) continue;
            if (Vector3.Distance(new Vector3(m.M31, m.M32, m.M33), new Vector3(expect.M31, expect.M32, expect.M33)) > 0.05f * scale) continue;
            Offset = off;
            Log.Info($"{GameLog.Tag} model world matrix at 0x{off:X}");
            return;
        }
        Offset = -1;
        Log.Warn($"{GameLog.Tag} model world matrix not found");
    }

    public static void Write(MtObject model, Matrix4x4 world)
    {
        if (Offset >= 0) *(Matrix4x4*)(model.Instance + Offset) = world;
    }
}
