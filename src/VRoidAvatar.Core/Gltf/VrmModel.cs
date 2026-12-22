using System.Numerics;
using System.Text.Json;

namespace VRoidAvatar.Gltf;

public sealed class VrmNode
{
    public int Index;
    public string Name = "";
    public int Parent = -1;
    public List<int> Children = new();
    public Matrix4x4 Local = Matrix4x4.Identity;
    public Matrix4x4 World = Matrix4x4.Identity;
    public Vector3 WorldPosition => World.Translation;
}

/// <summary>One drawable piece: a glTF primitive already posed into the model's rest (bind) pose in world space.</summary>
public sealed class VrmPrimitive
{
    public string MeshName = "";
    public int Material = -1;
    public Vector3[] Positions = Array.Empty<Vector3>();
    public Vector3[] Normals = Array.Empty<Vector3>();
    public Vector4[] Tangents = Array.Empty<Vector4>(); // may be empty
    public Vector2[] Uvs = Array.Empty<Vector2>();
    /// <summary>4 influences per vertex: node index (-1 = none) and weight.</summary>
    public int[] JointNodes = Array.Empty<int>();
    public float[] Weights = Array.Empty<float>();
    public int[] Indices = Array.Empty<int>();
}

public sealed class VrmMaterial
{
    public int Index;
    public string Name = "";
    public Vector4 BaseColor = Vector4.One;
    public int BaseColorTexture = -1;
    public int NormalTexture = -1;
    public float NormalScale = 1f;
    public Vector3 Emissive = Vector3.Zero;
    public int EmissiveTexture = -1;
    public float Metallic = 0f;
    public float Roughness = 1f;
    public string AlphaMode = "OPAQUE";
    public float AlphaCutoff = 0.5f;
    public bool DoubleSided;
    public bool Unlit;
    public string Shader = ""; // "MToon", "Unlit", "PBR"
}

public sealed class VrmImage
{
    public string Name = "";
    public string MimeType = "";
    public byte[] Data = Array.Empty<byte>();
}

public sealed class SpringChain
{
    public List<int> Nodes = new();
    public float Stiffness = 1f;
    public float GravityPower;
    public Vector3 GravityDir = new(0, -1, 0);
    public float Drag = 0.4f;
    public float HitRadius = 0.02f;
    public List<int> ColliderGroups = new();
    public string Comment = "";
}

public sealed class SpringCollider
{
    public int Node;
    public Vector3 Offset;
    public float Radius;
    public Vector3? Tail; // capsule end (VRM 1.0)
}

public sealed class VrmModel
{
    public int VrmVersion; // 0 or 1
    public string Title = "";
    public string Author = "";
    public List<VrmNode> Nodes = new();
    public List<VrmPrimitive> Primitives = new();
    public List<VrmMaterial> Materials = new();
    public List<VrmImage> Images = new();
    /// <summary>texture index -> image index</summary>
    public List<int> TextureImages = new();
    /// <summary>Canonical humanoid bone name -> node. Thumbs are thumb1/2/3 for both VRM versions.</summary>
    public Dictionary<string, int> Humanoid = new();
    public List<SpringChain> Springs = new();
    public List<List<SpringCollider>> ColliderGroups = new();
    public List<string> Notes = new();

    public int ImageOfTexture(int texture) =>
        texture >= 0 && texture < TextureImages.Count ? TextureImages[texture] : -1;

    public int Bone(string name) => Humanoid.TryGetValue(name, out var n) ? n : -1;

    // -------------------------------------------------------------------------------------------

    public static VrmModel Load(byte[] file)
    {
        using var glb = Glb.Load(file);
        var m = new VrmModel();
        var root = glb.Root;
        var ext = Glb.Prop(root, "extensions");
        bool v1 = Glb.TryProp(ext, "VRMC_vrm", out var vrmc);
        bool v0 = Glb.TryProp(ext, "VRM", out var vrm0);
        if (!v0 && !v1) throw new InvalidDataException("This file has no VRM data (it is a plain glTF). Export it from VRoid Studio as VRM.");
        m.VrmVersion = v1 ? 1 : 0;

        m.ReadNodes(glb);
        m.ReadImages(glb);
        m.ReadMaterials(glb, v0 ? vrm0 : default);
        m.ReadMeshes(glb);

        if (v1)
        {
            var meta = Glb.Prop(vrmc, "meta");
            m.Title = Glb.Str(meta, "name");
            m.Author = string.Join(", ", Glb.Array_(meta, "authors").Select(a => a.GetString()));
            foreach (var hb in Glb.Prop(Glb.Prop(vrmc, "humanoid"), "humanBones").EnumerateObjectSafe())
            {
                int node = Glb.Int(hb.Value, "node");
                if (node >= 0) m.Humanoid[CanonicalBone(hb.Name, true)] = node;
            }
            if (Glb.TryProp(ext, "VRMC_springBone", out var sb)) m.ReadSpringsV1(sb);
        }
        else
        {
            var meta = Glb.Prop(vrm0, "meta");
            m.Title = Glb.Str(meta, "title");
            m.Author = Glb.Str(meta, "author");
            foreach (var hb in Glb.Array_(Glb.Prop(vrm0, "humanoid"), "humanBones"))
            {
                int node = Glb.Int(hb, "node");
                string bone = Glb.Str(hb, "bone");
                if (node >= 0 && bone.Length > 0) m.Humanoid[CanonicalBone(bone, false)] = node;
            }
            m.ReadSpringsV0(Glb.Prop(vrm0, "secondaryAnimation"));
        }

        foreach (var required in new[] { "hips", "spine", "head", "leftUpperArm", "leftLowerArm", "leftHand", "rightUpperArm", "rightLowerArm", "rightHand", "leftUpperLeg", "leftLowerLeg", "leftFoot", "rightUpperLeg", "rightLowerLeg", "rightFoot" })
            if (!m.Humanoid.ContainsKey(required))
                throw new InvalidDataException($"The VRM has no humanoid bone '{required}'");
        return m;
    }

    /// <summary>VRM 1.0 renamed the thumb bones; both versions are mapped to thumb1 (root) .. thumb3 (tip).</summary>
    public static string CanonicalBone(string name, bool vrm1)
    {
        foreach (var side in new[] { "left", "right" })
        {
            if (!name.StartsWith(side + "Thumb", StringComparison.Ordinal)) continue;
            string part = name[(side.Length + 5)..];
            int slot = vrm1
                ? part switch { "Metacarpal" => 1, "Proximal" => 2, "Distal" => 3, _ => 0 }
                : part switch { "Proximal" => 1, "Intermediate" => 2, "Distal" => 3, _ => 0 };
            if (slot > 0) return $"{side}Thumb{slot}";
        }
        return name;
    }

    private void ReadNodes(Glb glb)
    {
        int count = glb.Count("nodes");
        for (int i = 0; i < count; i++)
        {
            var n = glb.Item("nodes", i);
            var node = new VrmNode { Index = i, Name = Glb.Str(n, "name", $"node{i}") };
            var mat = Glb.Floats(n, "matrix");
            if (mat.Length == 16)
            {
                node.Local = new Matrix4x4(mat[0], mat[1], mat[2], mat[3], mat[4], mat[5], mat[6], mat[7],
                    mat[8], mat[9], mat[10], mat[11], mat[12], mat[13], mat[14], mat[15]);
            }
            else
            {
                var t = Glb.Floats(n, "translation");
                var r = Glb.Floats(n, "rotation");
                var s = Glb.Floats(n, "scale");
                var tv = t.Length == 3 ? new Vector3(t[0], t[1], t[2]) : Vector3.Zero;
                var rq = r.Length == 4 ? Quaternion.Normalize(new Quaternion(r[0], r[1], r[2], r[3])) : Quaternion.Identity;
                var sv = s.Length == 3 ? new Vector3(s[0], s[1], s[2]) : Vector3.One;
                node.Local = Matrix4x4.CreateScale(sv) * Matrix4x4.CreateFromQuaternion(rq) * Matrix4x4.CreateTranslation(tv);
            }
            foreach (var c in Glb.Array_(n, "children")) node.Children.Add(c.GetInt32());
            Nodes.Add(node);
        }
        foreach (var n in Nodes)
            foreach (var c in n.Children)
                if (c >= 0 && c < Nodes.Count) Nodes[c].Parent = n.Index;

        var done = new bool[Nodes.Count];
        void World(int i, int depth)
        {
            if (done[i]) return;
            if (depth > 512) throw new InvalidDataException("glTF node hierarchy has a cycle");
            var n = Nodes[i];
            if (n.Parent >= 0) { World(n.Parent, depth + 1); n.World = n.Local * Nodes[n.Parent].World; }
            else n.World = n.Local;
            done[i] = true;
        }
        for (int i = 0; i < Nodes.Count; i++) World(i, 0);
    }

    private void ReadImages(Glb glb)
    {
        int count = glb.Count("images");
        for (int i = 0; i < count; i++)
        {
            var im = glb.Item("images", i);
            var img = new VrmImage { Name = Glb.Str(im, "name", $"image{i}"), MimeType = Glb.Str(im, "mimeType") };
            int bv = Glb.Int(im, "bufferView");
            if (bv >= 0) img.Data = glb.BufferView(bv, out _).ToArray();
            else Notes.Add($"Image '{img.Name}' is not embedded in the file and was skipped");
            Images.Add(img);
        }
        int tcount = glb.Count("textures");
        for (int i = 0; i < tcount; i++)
            TextureImages.Add(Glb.Int(glb.Item("textures", i), "source"));
    }

    private void ReadMaterials(Glb glb, JsonElement vrm0)
    {
        var props0 = Glb.Array_(vrm0, "materialProperties").ToList();
        int count = glb.Count("materials");
        for (int i = 0; i < count; i++)
        {
            var mj = glb.Item("materials", i);
            var mat = new VrmMaterial { Index = i, Name = Glb.Str(mj, "name", $"material{i}") };
            var pbr = Glb.Prop(mj, "pbrMetallicRoughness");
            var bc = Glb.Floats(pbr, "baseColorFactor");
            if (bc.Length == 4) mat.BaseColor = new Vector4(bc[0], bc[1], bc[2], bc[3]);
            mat.BaseColorTexture = Glb.Int(Glb.Prop(pbr, "baseColorTexture"), "index");
            mat.Metallic = Glb.Float(pbr, "metallicFactor", 1f);
            mat.Roughness = Glb.Float(pbr, "roughnessFactor", 1f);
            var nt = Glb.Prop(mj, "normalTexture");
            mat.NormalTexture = Glb.Int(nt, "index");
            mat.NormalScale = Glb.Float(nt, "scale", 1f);
            var em = Glb.Floats(mj, "emissiveFactor");
            if (em.Length == 3) mat.Emissive = new Vector3(em[0], em[1], em[2]);
            mat.EmissiveTexture = Glb.Int(Glb.Prop(mj, "emissiveTexture"), "index");
            mat.AlphaMode = Glb.Str(mj, "alphaMode", "OPAQUE");
            mat.AlphaCutoff = Glb.Float(mj, "alphaCutoff", 0.5f);
            mat.DoubleSided = Glb.Bool(mj, "doubleSided");
            var mext = Glb.Prop(mj, "extensions");
            if (Glb.TryProp(mext, "VRMC_materials_mtoon", out _)) mat.Shader = "MToon";
            if (Glb.TryProp(mext, "KHR_materials_unlit", out _)) { mat.Unlit = true; if (mat.Shader == "") mat.Shader = "Unlit"; }

            // VRM 0.x keeps the MToon settings (and sometimes the only texture references) here
            var p0 = props0.FirstOrDefault(p => Glb.Str(p, "name") == mat.Name);
            if (p0.ValueKind == JsonValueKind.Object)
            {
                string shader = Glb.Str(p0, "shader");
                if (shader.Contains("MToon", StringComparison.OrdinalIgnoreCase)) mat.Shader = "MToon";
                else if (shader.Contains("Unlit", StringComparison.OrdinalIgnoreCase)) { mat.Shader = "Unlit"; mat.Unlit = true; }
                var tex = Glb.Prop(p0, "textureProperties");
                if (mat.BaseColorTexture < 0) mat.BaseColorTexture = Glb.Int(tex, "_MainTex");
                if (mat.NormalTexture < 0) mat.NormalTexture = Glb.Int(tex, "_BumpMap");
                if (mat.EmissiveTexture < 0) mat.EmissiveTexture = Glb.Int(tex, "_EmissionMap");
                var fl = Glb.Prop(p0, "floatProperties");
                int blend = (int)Glb.Float(fl, "_BlendMode", -1);
                if (blend == 1 && mat.AlphaMode == "OPAQUE") { mat.AlphaMode = "MASK"; mat.AlphaCutoff = Glb.Float(fl, "_Cutoff", 0.5f); }
                if (blend >= 2 && mat.AlphaMode == "OPAQUE") mat.AlphaMode = "BLEND";
                if ((int)Glb.Float(fl, "_CullMode", -1) == 0) mat.DoubleSided = true;
                var vec = Glb.Prop(p0, "vectorProperties");
                var col = Glb.Floats(vec, "_Color");
                if (col.Length == 4 && bc.Length != 4) mat.BaseColor = new Vector4(col[0], col[1], col[2], col[3]);
            }
            if (mat.Shader == "") mat.Shader = "PBR";
            Materials.Add(mat);
        }
    }

    private void ReadMeshes(Glb glb)
    {
        // which node uses which mesh / skin
        for (int ni = 0; ni < Nodes.Count; ni++)
        {
            var nj = glb.Item("nodes", ni);
            int meshIndex = Glb.Int(nj, "mesh");
            if (meshIndex < 0) continue;
            int skinIndex = Glb.Int(nj, "skin");
            var mj = glb.Item("meshes", meshIndex);
            string meshName = Glb.Str(mj, "name", Nodes[ni].Name);

            int[] joints = Array.Empty<int>();
            Matrix4x4[] ibm = Array.Empty<Matrix4x4>();
            if (skinIndex >= 0)
            {
                var sk = glb.Item("skins", skinIndex);
                joints = Glb.Array_(sk, "joints").Select(j => j.GetInt32()).ToArray();
                int ibmAcc = Glb.Int(sk, "inverseBindMatrices");
                ibm = ibmAcc >= 0 ? glb.ReadMatrices(ibmAcc) : joints.Select(j => Matrix4x4.Identity).ToArray();
                if (ibm.Length < joints.Length) throw new InvalidDataException($"Skin {skinIndex} has fewer inverse bind matrices than joints");
            }
            // skinning matrix per joint: vertex (mesh space) -> world at rest = IBM * JointWorld
            var jointMats = new Matrix4x4[joints.Length];
            for (int j = 0; j < joints.Length; j++) jointMats[j] = ibm[j] * Nodes[joints[j]].World;

            foreach (var pj in Glb.Array_(mj, "primitives"))
            {
                int mode = Glb.Int(pj, "mode", 4);
                if (mode != 4) { Notes.Add($"Mesh '{meshName}': a non-triangle primitive was skipped"); continue; }
                var attrs = Glb.Prop(pj, "attributes");
                int posAcc = Glb.Int(attrs, "POSITION");
                if (posAcc < 0) continue;
                var pos = glb.ReadFloats(posAcc, out _);
                int vcount = pos.Length / 3;
                var prim = new VrmPrimitive { MeshName = meshName, Material = Glb.Int(pj, "material") };

                var nrm = Glb.Int(attrs, "NORMAL") >= 0 ? glb.ReadFloats(Glb.Int(attrs, "NORMAL"), out _) : null;
                var tan = Glb.Int(attrs, "TANGENT") >= 0 ? glb.ReadFloats(Glb.Int(attrs, "TANGENT"), out _) : null;
                var uv = Glb.Int(attrs, "TEXCOORD_0") >= 0 ? glb.ReadFloats(Glb.Int(attrs, "TEXCOORD_0"), out _) : null;
                int[]? jnt = Glb.Int(attrs, "JOINTS_0") >= 0 ? glb.ReadInts(Glb.Int(attrs, "JOINTS_0"), out _) : null;
                float[]? wgt = Glb.Int(attrs, "WEIGHTS_0") >= 0 ? glb.ReadFloats(Glb.Int(attrs, "WEIGHTS_0"), out _) : null;
                bool skinned = skinIndex >= 0 && jnt != null && wgt != null && jnt.Length >= vcount * 4 && wgt.Length >= vcount * 4;
                if (Glb.Int(attrs, "JOINTS_1") >= 0)
                    Notes.Add($"Mesh '{meshName}' uses more than 4 bone weights per vertex; only the 4 strongest are kept");

                prim.Positions = new Vector3[vcount];
                prim.Normals = new Vector3[vcount];
                prim.Uvs = new Vector2[vcount];
                if (tan != null) prim.Tangents = new Vector4[vcount];
                prim.JointNodes = new int[vcount * 4];
                prim.Weights = new float[vcount * 4];

                for (int v = 0; v < vcount; v++)
                {
                    var p = new Vector3(pos[v * 3], pos[v * 3 + 1], pos[v * 3 + 2]);
                    var n = nrm != null ? new Vector3(nrm[v * 3], nrm[v * 3 + 1], nrm[v * 3 + 2]) : Vector3.UnitY;
                    Matrix4x4 skin;
                    if (skinned)
                    {
                        skin = default;
                        float sum = 0;
                        for (int k = 0; k < 4; k++)
                        {
                            float w = wgt![v * 4 + k];
                            int ji = jnt![v * 4 + k];
                            if (w <= 0 || ji < 0 || ji >= joints.Length) { prim.JointNodes[v * 4 + k] = -1; continue; }
                            prim.JointNodes[v * 4 + k] = joints[ji];
                            prim.Weights[v * 4 + k] = w;
                            skin += jointMats[ji] * w;
                            sum += w;
                        }
                        if (sum <= 1e-6f)
                        {
                            skin = Nodes[ni].World;
                            prim.JointNodes[v * 4] = ni; prim.Weights[v * 4] = 1;
                        }
                        else if (Math.Abs(sum - 1) > 1e-4f)
                        {
                            skin = skin * (1f / sum);
                            for (int k = 0; k < 4; k++) prim.Weights[v * 4 + k] /= sum;
                        }
                    }
                    else
                    {
                        // a static mesh hanging off a node: follow that node rigidly
                        skin = Nodes[ni].World;
                        prim.JointNodes[v * 4] = ni; prim.Weights[v * 4] = 1;
                        for (int k = 1; k < 4; k++) prim.JointNodes[v * 4 + k] = -1;
                    }
                    prim.Positions[v] = Vector3.Transform(p, skin);
                    var nn = Vector3.TransformNormal(n, skin);
                    prim.Normals[v] = nn.LengthSquared() > 1e-12f ? Vector3.Normalize(nn) : Vector3.UnitY;
                    if (tan != null)
                    {
                        var t3 = Vector3.TransformNormal(new Vector3(tan[v * 4], tan[v * 4 + 1], tan[v * 4 + 2]), skin);
                        t3 = t3.LengthSquared() > 1e-12f ? Vector3.Normalize(t3) : Vector3.UnitX;
                        prim.Tangents[v] = new Vector4(t3, tan[v * 4 + 3] < 0 ? -1 : 1);
                    }
                    if (uv != null) prim.Uvs[v] = new Vector2(uv[v * 2], uv[v * 2 + 1]);
                }

                int idxAcc = Glb.Int(pj, "indices");
                prim.Indices = idxAcc >= 0 ? glb.ReadInts(idxAcc, out _) : Enumerable.Range(0, vcount).ToArray();
                if (prim.Indices.Length % 3 != 0) prim.Indices = prim.Indices[..(prim.Indices.Length / 3 * 3)];
                foreach (var ix in prim.Indices)
                    if (ix < 0 || ix >= vcount) throw new InvalidDataException($"Mesh '{meshName}' has an index outside its vertices");
                Primitives.Add(prim);
            }
        }
    }

    private void ReadSpringsV1(JsonElement sb)
    {
        foreach (var cj in Glb.Array_(sb, "colliders"))
        {
            var col = new SpringCollider { Node = Glb.Int(cj, "node") };
            var shape = Glb.Prop(cj, "shape");
            if (Glb.TryProp(shape, "sphere", out var sp))
            {
                var o = Glb.Floats(sp, "offset");
                col.Offset = o.Length == 3 ? new Vector3(o[0], o[1], o[2]) : Vector3.Zero;
                col.Radius = Glb.Float(sp, "radius", 0f);
            }
            else if (Glb.TryProp(shape, "capsule", out var cp))
            {
                var o = Glb.Floats(cp, "offset");
                var t = Glb.Floats(cp, "tail");
                col.Offset = o.Length == 3 ? new Vector3(o[0], o[1], o[2]) : Vector3.Zero;
                col.Tail = t.Length == 3 ? new Vector3(t[0], t[1], t[2]) : col.Offset;
                col.Radius = Glb.Float(cp, "radius", 0f);
            }
            _collidersV1.Add(col);
        }
        foreach (var gj in Glb.Array_(sb, "colliderGroups"))
        {
            var group = new List<SpringCollider>();
            foreach (var ci in Glb.Array_(gj, "colliders"))
            {
                int i = ci.GetInt32();
                if (i >= 0 && i < _collidersV1.Count && _collidersV1[i].Node >= 0) group.Add(_collidersV1[i]);
            }
            ColliderGroups.Add(group);
        }
        foreach (var sj in Glb.Array_(sb, "springs"))
        {
            var joints = Glb.Array_(sj, "joints").ToList();
            if (joints.Count == 0) continue;
            var groups = Glb.Array_(sj, "colliderGroups").Select(g => g.GetInt32()).ToList();
            // VRM 1.0 has per-joint settings; a chain here uses the average of its joints
            var chain = new SpringChain { ColliderGroups = groups, Comment = Glb.Str(sj, "name") };
            float st = 0, gp = 0, dr = 0, hr = 0; var gd = Vector3.Zero;
            foreach (var j in joints)
            {
                int node = Glb.Int(j, "node");
                if (node < 0) continue;
                chain.Nodes.Add(node);
                st += Glb.Float(j, "stiffness", 1f);
                gp += Glb.Float(j, "gravityPower", 0f);
                dr += Glb.Float(j, "dragForce", 0.5f);
                hr += Glb.Float(j, "hitRadius", 0f);
                var d = Glb.Floats(j, "gravityDir");
                gd += d.Length == 3 ? new Vector3(d[0], d[1], d[2]) : new Vector3(0, -1, 0);
            }
            int c = Math.Max(chain.Nodes.Count, 1);
            chain.Stiffness = st / c; chain.GravityPower = gp / c; chain.Drag = dr / c; chain.HitRadius = hr / c;
            chain.GravityDir = gd.LengthSquared() > 1e-8f ? Vector3.Normalize(gd) : new Vector3(0, -1, 0);
            if (chain.Nodes.Count > 0) Springs.Add(chain);
        }
    }

    private readonly List<SpringCollider> _collidersV1 = new();

    private void ReadSpringsV0(JsonElement sa)
    {
        // VRM 0.x stores collider offsets in Unity's space: z is mirrored compared to glTF.
        foreach (var gj in Glb.Array_(sa, "colliderGroups"))
        {
            int node = Glb.Int(gj, "node");
            var group = new List<SpringCollider>();
            foreach (var cj in Glb.Array_(gj, "colliders"))
            {
                var o = Glb.Prop(cj, "offset");
                group.Add(new SpringCollider
                {
                    Node = node,
                    Offset = new Vector3(Glb.Float(o, "x", 0), Glb.Float(o, "y", 0), -Glb.Float(o, "z", 0)),
                    Radius = Glb.Float(cj, "radius", 0)
                });
            }
            ColliderGroups.Add(node >= 0 ? group : new List<SpringCollider>());
        }
        var claimed = new HashSet<int>();
        foreach (var bg in Glb.Array_(sa, "boneGroups"))
        {
            var gdir = Glb.Prop(bg, "gravityDir");
            var template = new SpringChain
            {
                Stiffness = Glb.Float(bg, "stiffiness", Glb.Float(bg, "stiffness", 1f)),
                GravityPower = Glb.Float(bg, "gravityPower", 0f),
                GravityDir = new Vector3(Glb.Float(gdir, "x", 0), Glb.Float(gdir, "y", -1), -Glb.Float(gdir, "z", 0)),
                Drag = Glb.Float(bg, "dragForce", 0.4f),
                HitRadius = Glb.Float(bg, "hitRadius", 0.02f),
                ColliderGroups = Glb.Array_(bg, "colliderGroups").Select(g => g.GetInt32()).ToList(),
                Comment = Glb.Str(bg, "comment")
            };
            if (template.GravityDir.LengthSquared() < 1e-8f) template.GravityDir = new Vector3(0, -1, 0);
            foreach (var b in Glb.Array_(bg, "bones"))
            {
                int rootNode = b.GetInt32();
                if (rootNode < 0 || rootNode >= Nodes.Count) continue;
                // every node under a VRM 0.x spring root swings; split forks into straight chains
                var starts = new Stack<int>();
                starts.Push(rootNode);
                while (starts.Count > 0)
                {
                    int n = starts.Pop();
                    var chain = new SpringChain
                    {
                        Stiffness = template.Stiffness, GravityPower = template.GravityPower, GravityDir = template.GravityDir,
                        Drag = template.Drag, HitRadius = template.HitRadius, ColliderGroups = template.ColliderGroups, Comment = template.Comment
                    };
                    while (n >= 0 && claimed.Add(n))
                    {
                        chain.Nodes.Add(n);
                        var kids = Nodes[n].Children;
                        for (int k = kids.Count - 1; k >= 1; k--) starts.Push(kids[k]);
                        n = kids.Count > 0 ? kids[0] : -1;
                    }
                    if (chain.Nodes.Count > 0) Springs.Add(chain);
                }
            }
        }
    }
}

internal static class JsonExt
{
    public static IEnumerable<JsonProperty> EnumerateObjectSafe(this JsonElement e) =>
        e.ValueKind == JsonValueKind.Object ? e.EnumerateObject() : Enumerable.Empty<JsonProperty>();
}
