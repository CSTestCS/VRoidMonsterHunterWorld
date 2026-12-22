using System.Numerics;
using VRoidAvatar.Gltf;

namespace VRoidAvatar.Animation;

/// <summary>One VRM primitive in the rig's rest pose (hunter model space), skinned to rig bones.</summary>
public sealed class AvatarSubmesh
{
    public int Material = -1;
    public bool DoubleSided;
    public Vector3[] Positions = Array.Empty<Vector3>();
    public Vector3[] Normals = Array.Empty<Vector3>();
    public Vector4[] Tangents = Array.Empty<Vector4>();
    public Vector2[] Uvs = Array.Empty<Vector2>();
    /// <summary>4 rig bones per vertex, strongest first.</summary>
    public int[] Bones = Array.Empty<int>();
    /// <summary>4 weights per vertex, normalised.</summary>
    public float[] Weights = Array.Empty<float>();
    public int[] Indices = Array.Empty<int>();
}

/// <summary>The avatar's meshes moved into the rig's space (uniform scale only, so proportions are kept).</summary>
public sealed class AvatarMesh
{
    public readonly List<AvatarSubmesh> Submeshes = new();
    public int VertexCount => Submeshes.Sum(s => s.Positions.Length);
    public int TriangleCount => Submeshes.Sum(s => s.Indices.Length / 3);
    public Vector3 Min = new(float.MaxValue), Max = new(float.MinValue);

    public static AvatarMesh Build(AvatarRig rig, Func<int, bool>? hiddenMaterial = null)
    {
        var mesh = new AvatarMesh();
        var vrm = rig.Vrm;
        Span<int> bone = stackalloc int[8];
        Span<float> weight = stackalloc float[8];
        foreach (var prim in vrm.Primitives)
        {
            if (prim.Material >= 0 && hiddenMaterial?.Invoke(prim.Material) == true) continue;
            int n = prim.Positions.Length;
            if (n == 0 || prim.Indices.Length < 3) continue;
            var sm = new AvatarSubmesh
            {
                Material = prim.Material,
                DoubleSided = prim.Material >= 0 && prim.Material < vrm.Materials.Count && vrm.Materials[prim.Material].DoubleSided,
                Positions = new Vector3[n], Normals = new Vector3[n], Tangents = new Vector4[n], Uvs = new Vector2[n],
                Bones = new int[n * 4], Weights = new float[n * 4],
            };
            var tangents = prim.Tangents.Length == n ? prim.Tangents : ComputeTangents(prim);
            for (int v = 0; v < n; v++)
            {
                sm.Positions[v] = rig.ToModel(prim.Positions[v]);
                mesh.Min = Vector3.Min(mesh.Min, sm.Positions[v]);
                mesh.Max = Vector3.Max(mesh.Max, sm.Positions[v]);
                var no = prim.Normals.Length == n ? prim.Normals[v] : Vector3.UnitY;
                sm.Normals[v] = SafeNormalize(rig.ToModelDirection(no), Vector3.UnitY);
                var t = rig.ToModelDirection(new Vector3(tangents[v].X, tangents[v].Y, tangents[v].Z));
                t -= sm.Normals[v] * Vector3.Dot(t, sm.Normals[v]);
                sm.Tangents[v] = new Vector4(SafeNormalize(t, Perpendicular(sm.Normals[v])), tangents[v].W < 0 ? -1 : 1);
                sm.Uvs[v] = prim.Uvs.Length == n ? prim.Uvs[v] : Vector2.Zero;

                // merge influences that land on the same rig bone (thinned joints)
                int count = 0;
                for (int k = 0; k < 4; k++)
                {
                    int node = prim.JointNodes.Length >= (v + 1) * 4 ? prim.JointNodes[v * 4 + k] : -1;
                    float w = prim.Weights.Length >= (v + 1) * 4 ? prim.Weights[v * 4 + k] : 0;
                    if (node < 0 || node >= rig.NodeBone.Length || w <= 0) continue;
                    int b = rig.NodeBone[node];
                    int at = -1;
                    for (int j = 0; j < count; j++) if (bone[j] == b) at = j;
                    if (at >= 0) weight[at] += w;
                    else { bone[count] = b; weight[count] = w; count++; }
                }
                if (count == 0) { bone[0] = Math.Max(rig.HipsBone, 0); weight[0] = 1; count = 1; }
                for (int a = 0; a < count; a++)
                    for (int b = a + 1; b < count; b++)
                        if (weight[b] > weight[a]) { (weight[a], weight[b]) = (weight[b], weight[a]); (bone[a], bone[b]) = (bone[b], bone[a]); }
                float sum = 0;
                for (int k = 0; k < count; k++) sum += weight[k];
                for (int k = 0; k < 4; k++)
                {
                    sm.Bones[v * 4 + k] = k < count ? bone[k] : bone[0];
                    sm.Weights[v * 4 + k] = k < count ? weight[k] / sum : 0;
                }
            }
            var tris = new List<int>(prim.Indices.Length);
            for (int i = 0; i + 2 < prim.Indices.Length; i += 3)
            {
                int a = prim.Indices[i], b = prim.Indices[i + 1], c = prim.Indices[i + 2];
                if (a == b || b == c || a == c || a >= n || b >= n || c >= n) continue;
                tris.Add(a); tris.Add(b); tris.Add(c);
            }
            sm.Indices = tris.ToArray();
            mesh.Submeshes.Add(sm);
        }
        if (mesh.Min.X > mesh.Max.X) mesh.Min = mesh.Max = Vector3.Zero;
        return mesh;
    }

    /// <summary>
    /// Skins one submesh on the CPU with the given model-space bone matrices (skin = inverseBind * pose).
    /// </summary>
    public static void Skin(AvatarSubmesh sm, ReadOnlySpan<Matrix4x4> skin, Span<Vector3> positions, Span<Vector3> normals)
    {
        for (int v = 0; v < sm.Positions.Length; v++)
        {
            Vector3 p = Vector3.Zero, no = Vector3.Zero;
            for (int k = 0; k < 4; k++)
            {
                float w = sm.Weights[v * 4 + k];
                if (w <= 0) continue;
                ref readonly var m = ref skin[sm.Bones[v * 4 + k]];
                p += Vector3.Transform(sm.Positions[v], m) * w;
                no += Vector3.TransformNormal(sm.Normals[v], m) * w;
            }
            positions[v] = p;
            normals[v] = SafeNormalize(no, Vector3.UnitY);
        }
    }

    public static Vector3 SafeNormalize(Vector3 v, Vector3 fallback) =>
        v.LengthSquared() > 1e-12f ? Vector3.Normalize(v) : fallback;

    public static Vector3 Perpendicular(Vector3 n)
    {
        var a = MathF.Abs(n.X) < 0.9f ? Vector3.UnitX : Vector3.UnitY;
        return Vector3.Normalize(Vector3.Cross(n, a));
    }

    /// <summary>Per-vertex tangents from UVs, for VRMs exported without them.</summary>
    public static Vector4[] ComputeTangents(VrmPrimitive p)
    {
        int n = p.Positions.Length;
        var t1 = new Vector3[n];
        var t2 = new Vector3[n];
        if (p.Uvs.Length >= n)
            for (int i = 0; i + 2 < p.Indices.Length; i += 3)
            {
                int a = p.Indices[i], b = p.Indices[i + 1], c = p.Indices[i + 2];
                if (a >= n || b >= n || c >= n) continue;
                var e1 = p.Positions[b] - p.Positions[a];
                var e2 = p.Positions[c] - p.Positions[a];
                var d1 = p.Uvs[b] - p.Uvs[a];
                var d2 = p.Uvs[c] - p.Uvs[a];
                float r = d1.X * d2.Y - d2.X * d1.Y;
                if (MathF.Abs(r) < 1e-12f) continue;
                r = 1f / r;
                var sdir = (e1 * d2.Y - e2 * d1.Y) * r;
                var tdir = (e2 * d1.X - e1 * d2.X) * r;
                t1[a] += sdir; t1[b] += sdir; t1[c] += sdir;
                t2[a] += tdir; t2[b] += tdir; t2[c] += tdir;
            }
        var result = new Vector4[n];
        for (int v = 0; v < n; v++)
        {
            var no = p.Normals.Length == n ? p.Normals[v] : Vector3.UnitY;
            var t = t1[v] - no * Vector3.Dot(no, t1[v]);
            t = SafeNormalize(t, Perpendicular(no));
            float w = Vector3.Dot(Vector3.Cross(no, t), t2[v]) < 0 ? -1 : 1;
            result[v] = new Vector4(t, w);
        }
        return result;
    }
}
