using System.Numerics;
using VRoidAvatar.Animation;
using VRoidAvatar.Conversion;

namespace VRoidAvatar.Diagnostics;

/// <summary>Poses a hunter skeleton outside the game (for previews and tests).</summary>
public static class PoseTools
{
    /// <summary>Rotates bones about their joints (world-space deltas), carrying their descendants along.</summary>
    public static HunterPose Rotate(HunterSkeleton skeleton, HunterPose rest, params (int Function, Quaternion Delta)[] rotations)
    {
        var pose = rest.Clone();
        foreach (var (f, delta) in rotations)
        {
            if (!pose.Contains(f)) continue;
            var pivot = pose.Position[f];
            foreach (var b in skeleton.Bones)
            {
                if (!Below(skeleton, b.Function, f)) continue;
                pose.Set(b.Function, Quaternion.Concatenate(pose.Rotation[b.Function], delta),
                    pivot + Vector3.Transform(pose.Position[b.Function] - pivot, delta));
            }
        }
        return pose;
    }

    private static bool Below(HunterSkeleton s, int function, int ancestor)
    {
        for (int i = s.IndexOf(function); i >= 0; i = s.Bones[i].Parent)
            if (s.Bones[i].Function == ancestor) return true;
        return false;
    }
}
