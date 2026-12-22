using System.Numerics;
using System.Text;
using System.Text.Json.Nodes;

namespace VRoidAvatar.Tests;

/// <summary>
/// Writes a tiny VRM 1.0 (GLB) for tests: a T-posed humanoid skeleton in metres facing +Z, a strip of quads
/// along every bone (each vertex fully weighted to its bone), a two-joint hair spring with a head collider.
/// </summary>
public static class MiniVrm
{
    public static byte[] Create(bool withSpring = true)
    {
        var nodes = new List<(string Name, int Parent, Vector3 World)>();
        int N(string name, int parent, Vector3 w) { nodes.Add((name, parent, w)); return nodes.Count - 1; }
        int hips = N("hips", -1, new(0, 0.9f, 0));
        int spine = N("spine", hips, new(0, 1.0f, 0));
        int chest = N("chest", spine, new(0, 1.15f, 0));
        int neck = N("neck", chest, new(0, 1.35f, 0));
        int head = N("head", neck, new(0, 1.42f, 0));
        var human = new Dictionary<string, int> { ["hips"] = hips, ["spine"] = spine, ["chest"] = chest, ["neck"] = neck, ["head"] = head };
        foreach (var (side, x) in new[] { ("left", 1f), ("right", -1f) })
        {
            int sh = N(side + "Shoulder", chest, new(0.03f * x, 1.32f, 0));
            int ua = N(side + "UpperArm", sh, new(0.1f * x, 1.32f, 0));
            int la = N(side + "LowerArm", ua, new(0.35f * x, 1.32f, 0));
            int hand = N(side + "Hand", la, new(0.58f * x, 1.32f, 0));
            int ul = N(side + "UpperLeg", hips, new(0.08f * x, 0.85f, 0));
            int ll = N(side + "LowerLeg", ul, new(0.08f * x, 0.48f, 0));
            int ft = N(side + "Foot", ll, new(0.08f * x, 0.08f, 0));
            int toe = N(side + "Toes", ft, new(0.08f * x, 0.01f, 0.1f));
            foreach (var (n, i) in new[] { ("Shoulder", sh), ("UpperArm", ua), ("LowerArm", la), ("Hand", hand), ("UpperLeg", ul), ("LowerLeg", ll), ("Foot", ft), ("Toes", toe) })
                human[side + n] = i;
        }
        int hair1 = N("hair1", head, new(0, 1.55f, -0.08f));
        int hair2 = N("hair2", hair1, new(0, 1.4f, -0.1f));
        int hair3 = N("hair3", hair2, new(0, 1.25f, -0.11f));

        // geometry: a quad around each bone segment
        var pos = new List<Vector3>(); var nrm = new List<Vector3>(); var uv = new List<Vector2>();
        var joints = new List<ushort>(); var weights = new List<float>(); var idx = new List<uint>();
        var skinJoints = Enumerable.Range(0, nodes.Count).ToList();
        for (int i = 0; i < nodes.Count; i++)
        {
            var (_, parent, w) = nodes[i];
            if (parent < 0) continue;
            var a = nodes[parent].World; var b = w;
            var d = b - a;
            if (d.Length() < 1e-4f) continue;
            var side = Vector3.Normalize(Vector3.Cross(Vector3.Normalize(d), Math.Abs(d.Z) > 0.9f * d.Length() ? Vector3.UnitY : Vector3.UnitZ)) * 0.03f;
            uint baseIndex = (uint)pos.Count;
            foreach (var (p, owner) in new[] { (a - side, parent), (a + side, parent), (b + side, i), (b - side, i) })
            {
                pos.Add(p); nrm.Add(Vector3.UnitZ); uv.Add(new Vector2(owner / (float)nodes.Count, 0.5f));
                joints.AddRange(new ushort[] { (ushort)owner, 0, 0, 0 });
                weights.AddRange(new[] { 1f, 0, 0, 0 });
            }
            idx.AddRange(new[] { baseIndex, baseIndex + 1, baseIndex + 2, baseIndex, baseIndex + 2, baseIndex + 3 });
        }

        var bin = new MemoryStream();
        var views = new JsonArray(); var accessors = new JsonArray();
        int View(byte[] data)
        {
            while (bin.Length % 4 != 0) bin.WriteByte(0);
            views.Add(new JsonObject { ["buffer"] = 0, ["byteOffset"] = bin.Length, ["byteLength"] = data.Length });
            bin.Write(data);
            return views.Count - 1;
        }
        int Acc(byte[] data, int componentType, string type, int count)
        {
            accessors.Add(new JsonObject { ["bufferView"] = View(data), ["componentType"] = componentType, ["type"] = type, ["count"] = count });
            return accessors.Count - 1;
        }
        byte[] F(IEnumerable<float> f) => f.SelectMany(BitConverter.GetBytes).ToArray();
        int aPos = Acc(F(pos.SelectMany(p => new[] { p.X, p.Y, p.Z })), 5126, "VEC3", pos.Count);
        accessors[aPos]!["min"] = new JsonArray(pos.Min(p => p.X), pos.Min(p => p.Y), pos.Min(p => p.Z));
        accessors[aPos]!["max"] = new JsonArray(pos.Max(p => p.X), pos.Max(p => p.Y), pos.Max(p => p.Z));
        int aNrm = Acc(F(nrm.SelectMany(p => new[] { p.X, p.Y, p.Z })), 5126, "VEC3", nrm.Count);
        int aUv = Acc(F(uv.SelectMany(p => new[] { p.X, p.Y })), 5126, "VEC2", uv.Count);
        int aJ = Acc(joints.SelectMany(BitConverter.GetBytes).ToArray(), 5123, "VEC4", pos.Count);
        int aW = Acc(F(weights), 5126, "VEC4", pos.Count);
        int aI = Acc(idx.SelectMany(BitConverter.GetBytes).ToArray(), 5125, "SCALAR", idx.Count);
        // inverse bind matrices: joints are untransformed translations, so IBM = translate(-world)
        int aIbm = Acc(F(skinJoints.SelectMany(j =>
        {
            var m = Matrix4x4.CreateTranslation(-nodes[j].World);
            return new[] { m.M11, m.M12, m.M13, m.M14, m.M21, m.M22, m.M23, m.M24, m.M31, m.M32, m.M33, m.M34, m.M41, m.M42, m.M43, m.M44 };
        })), 5126, "MAT4", skinJoints.Count);

        var jsonNodes = new JsonArray();
        for (int i = 0; i < nodes.Count; i++)
        {
            var (name, parent, w) = nodes[i];
            var local = parent >= 0 ? w - nodes[parent].World : w;
            var children = new JsonArray();
            for (int c = 0; c < nodes.Count; c++) if (nodes[c].Parent == i) children.Add(c);
            var o = new JsonObject { ["name"] = name, ["translation"] = new JsonArray(local.X, local.Y, local.Z) };
            if (children.Count > 0) o["children"] = children;
            jsonNodes.Add(o);
        }
        jsonNodes.Add(new JsonObject { ["name"] = "body", ["mesh"] = 0, ["skin"] = 0 });
        int meshNode = jsonNodes.Count - 1;

        var humanBones = new JsonObject();
        foreach (var (k, v) in human) humanBones[k] = new JsonObject { ["node"] = v };
        var root = new JsonObject
        {
            ["asset"] = new JsonObject { ["version"] = "2.0" },
            ["scene"] = 0,
            ["scenes"] = new JsonArray(new JsonObject { ["nodes"] = new JsonArray(hips, meshNode) }),
            ["nodes"] = jsonNodes,
            ["meshes"] = new JsonArray(new JsonObject
            {
                ["name"] = "Body",
                ["primitives"] = new JsonArray(new JsonObject
                {
                    ["attributes"] = new JsonObject { ["POSITION"] = aPos, ["NORMAL"] = aNrm, ["TEXCOORD_0"] = aUv, ["JOINTS_0"] = aJ, ["WEIGHTS_0"] = aW },
                    ["indices"] = aI, ["material"] = 0,
                }),
            }),
            ["skins"] = new JsonArray(new JsonObject { ["joints"] = new JsonArray(skinJoints.Select(j => (JsonNode)j).ToArray()), ["inverseBindMatrices"] = aIbm }),
            ["materials"] = new JsonArray(new JsonObject
            {
                ["name"] = "N00_000_00_Body_00_SKIN",
                ["pbrMetallicRoughness"] = new JsonObject { ["baseColorFactor"] = new JsonArray(1.0, 0.8, 0.7, 1.0) },
            }),
            ["accessors"] = accessors,
            ["bufferViews"] = views,
            ["buffers"] = new JsonArray(new JsonObject { ["byteLength"] = bin.Length }),
            ["extensionsUsed"] = new JsonArray("VRMC_vrm", "VRMC_springBone"),
            ["extensions"] = new JsonObject
            {
                ["VRMC_vrm"] = new JsonObject
                {
                    ["specVersion"] = "1.0",
                    ["meta"] = new JsonObject { ["name"] = "Mini", ["authors"] = new JsonArray("tests") },
                    ["humanoid"] = new JsonObject { ["humanBones"] = humanBones },
                },
                ["VRMC_springBone"] = new JsonObject
                {
                    ["specVersion"] = "1.0",
                    ["colliders"] = new JsonArray(new JsonObject { ["node"] = head, ["shape"] = new JsonObject { ["sphere"] = new JsonObject { ["offset"] = new JsonArray(0, 0.08, 0), ["radius"] = 0.1 } } }),
                    ["colliderGroups"] = new JsonArray(new JsonObject { ["colliders"] = new JsonArray(0) }),
                    ["springs"] = withSpring
                        ? new JsonArray(new JsonObject
                        {
                            ["name"] = "hair",
                            ["joints"] = new JsonArray(
                                new JsonObject { ["node"] = hair1, ["stiffness"] = 1.0, ["dragForce"] = 0.4, ["hitRadius"] = 0.02 },
                                new JsonObject { ["node"] = hair2, ["stiffness"] = 1.0, ["dragForce"] = 0.4, ["hitRadius"] = 0.02 },
                                new JsonObject { ["node"] = hair3 }),
                            ["colliderGroups"] = new JsonArray(0),
                        })
                        : new JsonArray(),
                },
            },
        };
        while (bin.Length % 4 != 0) bin.WriteByte(0);
        var json = Encoding.UTF8.GetBytes(root.ToJsonString());
        int jsonLen = (json.Length + 3) / 4 * 4;
        var glb = new MemoryStream();
        var bw = new BinaryWriter(glb);
        bw.Write(0x46546C67u); bw.Write(2u); bw.Write((uint)(12 + 8 + jsonLen + 8 + bin.Length));
        bw.Write((uint)jsonLen); bw.Write(0x4E4F534Au); bw.Write(json);
        for (int i = json.Length; i < jsonLen; i++) bw.Write((byte)0x20);
        bw.Write((uint)bin.Length); bw.Write(0x004E4942u); bw.Write(bin.ToArray());
        return glb.ToArray();
    }
}
