using System.Numerics;
using System.Text.RegularExpressions;
using VRoidAvatar.Animation;
using VRoidAvatar.Gltf;
using VRoidAvatar.MtFormats;

namespace VRoidAvatar.Conversion;

public sealed class NativeBuildRequest
{
    public byte[] Vrm = Array.Empty<byte>();
    /// <summary>The avatar's file name; used for per-avatar material settings and the output folder name.</summary>
    public string AvatarKey = "avatar.vrm";
    /// <summary>Hunter files the game loaded (captured in memory): materials, textures, skeleton.</summary>
    public TemplateStore Store = new();
    public AvatarSettings Settings = new();
    /// <summary>Game-relative folder the generated files go to (a new folder; no game file is replaced).</summary>
    public string OutputFolder = "vroid";
    public Action<string>? Progress;
    /// <summary>The model files the hunter is wearing right now (game paths, any extension); empty if not known yet.</summary>
    public List<string> HunterModels = new();
}

public sealed class NativeBuildResult
{
    /// <summary>Generated files: game-relative path with extension -> contents.</summary>
    public readonly Dictionary<string, byte[]> Files = new();
    /// <summary>Game-relative path of the avatar model, without extension.</summary>
    public string ModelPath = "";
    /// <summary>Where each material's colour and roughness values are, for the gradual wet look.</summary>
    public readonly List<WetParam> WetParams = new();
    public readonly List<string> Log = new();
    public string Title = "";
    public int Vertices, Triangles, Bones, PhysicsJoints;
    public AvatarRig? Rig;
}

/// <summary>
/// Builds the files for the native-model mod: a separate game model with the avatar's OWN skeleton
/// (uniformly scaled to the hunter's height), materials cloned from the hunter's materials (so the game's
/// shaders, lighting, wetness and snow apply) and the avatar's textures. The plugin loads it as an extra
/// model next to the hunter and drives its joints from the hunter's every frame.
/// </summary>
public static class NativeModelBuilder
{
    public const int MaxBones = 255;
    /// <summary>How far (game units, centimetres) back faces of double-sided surfaces are set inside.</summary>
    public const float BackFaceInset = 0.1f;

    public static NativeBuildResult Build(NativeBuildRequest req)
    {
        var res = new NativeBuildResult();
        var s = req.Settings;
        void Step(string m) { res.Log.Add(m); req.Progress?.Invoke(m); }

        Step("Reading VRM");
        var vrm = VrmModel.Load(req.Vrm);
        res.Title = vrm.Title;
        res.Log.AddRange(vrm.Notes);

        Step("Reading the hunter skeleton");
        var (hunter, template) = HunterRest(req.Store, req.HunterModels, res.Log);
        Step("Fitting the avatar's own skeleton to the hunter's height");
        var rig = new AvatarRig(vrm, HunterPose.FromSkeleton(hunter), new RigOptions
        {
            SizeScale = s.SizeScale, HeightOffset = s.HeightOffset, MaxBones = MaxBones, MaxChainLength = s.Physics.MaxChainLength,
        });
        res.Rig = rig;
        res.Log.AddRange(rig.Notes);

        Step("Building materials from the game's hunter materials");
        var formats = new FormatTable();
        foreach (var (path, data) in req.Store.WithExtension(".tex"))
        {
            var learned = TexFile.Learn(data, TemplateStore.StripExtension(path));
            if (learned is { } l) formats.Learn(l.Layout, l.Info);
        }
        res.Log.AddRange(formats.Notes.Take(20));
        string folder = $"{req.OutputFolder}\\{SafeName(Path.GetFileNameWithoutExtension(req.AvatarKey))}";
        var materials = new MaterialBuilder(req.Store, formats, null);
        var mats = materials.Build(vrm, s, req.AvatarKey, folder + "\\tex", req.Progress);
        res.Log.AddRange(materials.Notes.Distinct());
        res.WetParams.AddRange(mats.WetParams);
        res.Log.Add($"Wet look: {mats.WetParams.Count} of {mats.MaterialNames.Count} materials have their colour and roughness values located");

        Step("Converting meshes");
        var mesh = AvatarMesh.Build(rig, m => m < mats.Hidden.Count && mats.Hidden[m]);
        var model = NewModel(template);
        WriteSkeleton(rig, model);
        model.Materials.AddRange(mats.MaterialNames);
        var flags = template.MeshHeaders.FirstOrDefault()?.Flags ?? new Mod3MeshFlags();
        var (flip, windingNote) = GameWinding(template);
        res.Log.Add(windingNote);
        res.Log.Add($"Hunter template mesh: level of detail 0x{flags.Lod:X}, visible condition {flags.VisibleCondition} (the avatar uses every level)");
        var allParts = new List<Mod3MeshPart>();
        foreach (var sm in mesh.Submeshes)
        {
            int matIndex = sm.Material >= 0 && sm.Material < mats.MaterialNames.Count ? sm.Material : 0;
            foreach (var part in Split(sm, flip))
            {
                part.Material = matIndex;
                part.Flags = flags.Clone();
                // every level of detail: the hunter template's first mesh may belong to one level only, and the
                // avatar then vanished when the camera came close (looking up) and the game switched level
                part.Flags.Lod = 0xFFFF;
                part.Boxes = BoundingBoxes(part, model.Bones);
                allParts.Add(part);
                model.Meshes.Add(part);
                res.Vertices += part.Positions.Length;
                res.Triangles += part.Indices.Length / 3;
            }
        }
        if (model.Meshes.Count == 0) throw new InvalidDataException("The VRM has no visible meshes");
        // Each mesh's culling boxes are made as large as the whole avatar, around each bone. The avatar vanished
        // when the camera was low (looking up) while the weapon stayed: most likely its tight per-bone boxes were
        // placed differently than the game reads them and fell behind the ground. Large boxes keep every part
        // drawn whenever the avatar is anywhere near the view; one avatar's extra draw cost is negligible.
        var ext = Vector3.Zero;
        foreach (var part in allParts) foreach (var p in part.Positions) ext = Vector3.Max(ext, Vector3.Abs(p));
        float reach = MathF.Max(ext.X, MathF.Max(ext.Y, ext.Z)) * 1.25f;
        foreach (var part in allParts)
            foreach (var box in part.Boxes)
            {
                var half = new Vector3(reach);
                box.Center = Vector3.Zero; box.Radius = half.Length();
                box.Min = new Vector4(-half, 0); box.Max = new Vector4(half, 0);
                box.Obb = Matrix4x4.Identity; box.ObbExtent = new Vector4(half, 0);
            }
        SetBounds(model);
        res.Bones = rig.Bones.Count;
        res.PhysicsJoints = rig.Bones.Count(b => b.Spring);
        res.Log.Add($"{res.Vertices} vertices, {res.Triangles} triangles, {res.Bones} bones ({res.PhysicsJoints} physics), {model.Meshes.Count} mesh parts");

        Step("Writing files");
        res.ModelPath = $"{folder}\\avatar";
        res.Files[res.ModelPath + ".mod3"] = model.Write();
        res.Files[res.ModelPath + ".mrl3"] = mats.Mrl3;
        foreach (var (p, d) in mats.Textures) res.Files[p] = d;

        Step("Done");
        return res;
    }

    /// <summary>The hunter's rest skeleton from the captured player models (body first) and a template model.</summary>
    /// <summary>
    /// The hunter's rest skeleton and a template model. Only the models the hunter is wearing are used when
    /// known: the capture also holds other hunters' armour (other players, NPCs, male and female models) seen
    /// since the mod was installed, and merging those gave the avatar a wrong skeleton (stretched across the world).
    /// </summary>
    public static (HunterSkeleton Skeleton, Mod3File Template) HunterRest(TemplateStore store, IReadOnlyCollection<string>? wearing = null, List<string>? log = null)
    {
        var wanted = new HashSet<string>((wearing ?? Array.Empty<string>()).Select(p => TemplateStore.StripExtension(TemplateStore.Normalize(p))));
        var models = new List<(string Path, Mod3File Model)>();
        foreach (var (path, data) in store.WithExtension(".mod3"))
        {
            if (!path.StartsWith("pl\\")) continue;
            if (wanted.Count > 0 && !wanted.Contains(TemplateStore.StripExtension(path))) continue;
            try { models.Add((path, Mod3File.Read(data))); } catch (Exception) { }
        }
        if (models.Count == 0 && wanted.Count > 0) { log?.Add("None of the hunter's current models were captured; using every captured hunter model"); return HunterRest(store, null, log); }
        // body models first: they hold the spine and arms; then a fixed order, so every build picks the same
        models.Sort((a, b) => Rank(a.Path) != Rank(b.Path) ? Rank(a.Path).CompareTo(Rank(b.Path)) : string.CompareOrdinal(a.Path, b.Path));
        static int Rank(string p) => p.Contains("_body") ? 0 : p.Contains("_leg") ? 1 : p.Contains("_arm") ? 2 : 3;
        var usable = models.Where(m => m.Model.Bones.Count > 0).ToList();
        if (usable.Count == 0)
            throw new InvalidDataException("No hunter model has been captured yet. Load into a hub or area with your hunter once (with the mod installed), then build again.");
        log?.Add($"Hunter skeleton from {(wanted.Count > 0 ? "the hunter's own models" : "all captured hunter models")}: " + string.Join(", ", usable.Select(m => m.Path)));
        var skeleton = HunterSkeleton.Merge(usable.Select(m => m.Model));
        return (skeleton, usable[0].Model);
    }

    public static string SafeName(string name)
    {
        var s = Regex.Replace(name.ToLowerInvariant(), "[^a-z0-9_]+", "_").Trim('_');
        return s.Length == 0 ? "avatar" : s.Length > 40 ? s[..40] : s;
    }

    /// <summary>Bone function ids for the rig: the hunter's ids for bones that copy a hunter bone, free ids otherwise.</summary>
    public static int[] FunctionIds(AvatarRig rig)
    {
        var ids = new int[rig.Bones.Count];
        var used = new HashSet<int>();
        for (int i = 0; i < ids.Length; i++)
        {
            int f = rig.Bones[i].Function;
            ids[i] = f >= 0 && used.Add(f) ? f : -1;
        }
        int next = 300;
        for (int i = 0; i < ids.Length; i++)
        {
            if (ids[i] >= 0) continue;
            while (used.Contains(next) || next == 0) next = next + 1 >= Mod3File.BoneMapSize ? 64 : next + 1;
            ids[i] = next;
            used.Add(next);
        }
        return ids;
    }

    public static void WriteSkeleton(AvatarRig rig, Mod3File m)
    {
        if (rig.Bones.Count > MaxBones) throw new InvalidOperationException($"The rig has {rig.Bones.Count} bones; a model can hold {MaxBones}");
        var ids = FunctionIds(rig);
        m.Bones.Clear();
        var world = rig.Bones.Select(b => AvatarRig.Compose(b.RestRotation, b.RestPosition)).ToArray();
        for (int i = 0; i < rig.Bones.Count; i++)
        {
            var b = rig.Bones[i];
            var local = world[i];
            if (b.Parent >= 0)
            {
                Matrix4x4.Invert(world[b.Parent], out var invParent);
                local = world[i] * invParent;
            }
            Matrix4x4.Invert(world[i], out var inv);
            m.Bones.Add(new Mod3Bone
            {
                Function = (short)ids[i],
                Parent = b.Parent >= 0 ? (byte)b.Parent : (byte)255,
                Symmetry = 255,
                Length = local.Translation.Length(),
                Position = local.Translation,
                Local = local,
                InverseWorld = inv,
            });
        }
        m.RebuildBoneMap();
    }

    private static Mod3File NewModel(Mod3File template) => new()
    {
        FloatSegment = (byte[])template.FloatSegment.Clone(),
        ByteSegment = (byte[])template.ByteSegment.Clone(),
        VertexIds = template.VertexIds,
        CreationDate = (ulong)DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
        GroupData = (byte[])template.GroupData.Clone(),
        GroupCount = template.GroupCount,
        Trailing = (byte[])template.Trailing.Clone(),
    };

    /// <summary>
    /// Whether the game's models wind their front faces the other way from glTF, measured on the hunter's own
    /// model: for each triangle, does the face normal from the corner order agree with the vertex normals?
    /// </summary>
    public static (bool Flip, string Note) GameWinding(Mod3File template)
    {
        long agree = 0, disagree = 0;
        foreach (var m in template.Meshes)
        {
            for (int i = 0; i + 2 < m.Indices.Length && agree + disagree < 200000; i += 3)
            {
                int a = m.Indices[i], b = m.Indices[i + 1], c = m.Indices[i + 2];
                if (a >= m.Positions.Length || b >= m.Positions.Length || c >= m.Positions.Length) continue;
                var face = Vector3.Cross(m.Positions[b] - m.Positions[a], m.Positions[c] - m.Positions[a]);
                if (face.LengthSquared() < 1e-12f) continue;
                float d = Vector3.Dot(face, m.Normals[a] + m.Normals[b] + m.Normals[c]);
                if (d > 0) agree++; else if (d < 0) disagree++;
            }
        }
        if (agree + disagree < 100) return (false, "Triangle winding: hunter model has no readable geometry, glTF winding kept");
        bool flip = disagree > agree;
        return (flip, $"Triangle winding: {(flip ? "reversed to match" : "same as")} the hunter's model ({agree} agree, {disagree} disagree)");
    }

    /// <summary>Back faces for double-sided materials (set slightly inside), then parts of at most 65535 vertices.</summary>
    public static List<Mod3MeshPart> Split(AvatarSubmesh sm, bool flip = false)
    {
        int n = sm.Positions.Length;
        var tris = new List<int>(sm.Indices.Length * (sm.DoubleSided ? 2 : 1));
        for (int i = 0; i + 2 < sm.Indices.Length; i += 3)
        {
            tris.Add(sm.Indices[i]);
            tris.Add(sm.Indices[flip ? i + 2 : i + 1]);
            tris.Add(sm.Indices[flip ? i + 1 : i + 2]);
        }
        if (sm.DoubleSided)
        {
            int front = tris.Count;
            for (int i = 0; i < front; i += 3) { tris.Add(tris[i] + n); tris.Add(tris[i + 2] + n); tris.Add(tris[i + 1] + n); }
        }
        var parts = new List<Mod3MeshPart>();
        var map = new Dictionary<int, int>();
        var part = new List<int>();
        var order = new List<int>();
        for (int i = 0; i + 2 < tris.Count; i += 3)
        {
            int newVerts = 0;
            for (int k = 0; k < 3; k++) if (!map.ContainsKey(tris[i + k])) newVerts++;
            if (map.Count + newVerts > 65535)
            {
                parts.Add(MakePart(sm, order, part));
                map.Clear(); part.Clear(); order.Clear();
            }
            for (int k = 0; k < 3; k++)
            {
                int src = tris[i + k];
                if (!map.TryGetValue(src, out var dst)) { dst = map.Count; map[src] = dst; order.Add(src); }
                part.Add(dst);
            }
        }
        if (part.Count > 0) parts.Add(MakePart(sm, order, part));
        return parts;
    }

    private static Mod3MeshPart MakePart(AvatarSubmesh sm, List<int> order, List<int> indices)
    {
        int n = sm.Positions.Length, c = order.Count;
        var m = new Mod3MeshPart
        {
            Positions = new Vector3[c], Normals = new Vector3[c], Tangents = new Vector4[c], Uvs = new Vector2[c],
            BoneIds = new byte[c * 4], Weights = new float[c * 4], Indices = indices.Select(i => (ushort)i).ToArray(),
        };
        for (int i = 0; i < c; i++)
        {
            int src = order[i];
            bool back = src >= n;
            int s = back ? src - n : src;
            // back faces sit 1 mm inside: where the game draws both sides of a surface, the outside wins the
            // depth test instead of the back copy with its reversed normals (which looked hollow)
            m.Positions[i] = back ? sm.Positions[s] - sm.Normals[s] * BackFaceInset : sm.Positions[s];
            m.Normals[i] = back ? -sm.Normals[s] : sm.Normals[s];
            m.Tangents[i] = back ? new Vector4(sm.Tangents[s].X, sm.Tangents[s].Y, sm.Tangents[s].Z, -sm.Tangents[s].W) : sm.Tangents[s];
            m.Uvs[i] = sm.Uvs[s];
            for (int k = 0; k < 4; k++) { m.BoneIds[i * 4 + k] = (byte)sm.Bones[s * 4 + k]; m.Weights[i * 4 + k] = sm.Weights[s * 4 + k]; }
        }
        return m;
    }

    /// <summary>One box per bone the part is skinned to, in that bone's space (what the game culls with).</summary>
    public static List<Mod3BoundingBox> BoundingBoxes(Mod3MeshPart m, List<Mod3Bone> bones)
    {
        var groups = new Dictionary<int, (Vector3 Min, Vector3 Max)>();
        for (int v = 0; v < m.Positions.Length; v++)
            for (int k = 0; k < 4; k++)
            {
                if (m.Weights[v * 4 + k] <= 0) continue;
                int b = m.BoneIds[v * 4 + k];
                var lp = Vector3.Transform(m.Positions[v], bones[b].InverseWorld);
                groups[b] = groups.TryGetValue(b, out var g) ? (Vector3.Min(g.Min, lp), Vector3.Max(g.Max, lp)) : (lp, lp);
            }
        var list = new List<Mod3BoundingBox>();
        foreach (var (b, (rmin, rmax)) in groups.OrderBy(kv => kv.Key))
        {
            // tight boxes, as the game's own models have (2.13's enlarged ones did not stop the culling)
            var min = rmin; var max = rmax;
            var center = (min + max) * 0.5f;
            var half = (max - min) * 0.5f;
            if (list.Count >= 255) break;
            list.Add(new Mod3BoundingBox
            {
                Bone = b, Center = center, Radius = MathF.Max(half.Length(), 0.01f),
                Min = new Vector4(min, 0), Max = new Vector4(max, 0),
                Obb = Matrix4x4.CreateTranslation(center), ObbExtent = new Vector4(half, 0),
            });
        }
        return list;
    }

    public static void SetBounds(Mod3File m)
    {
        var min = new Vector3(float.MaxValue); var max = new Vector3(float.MinValue);
        foreach (var part in m.Meshes)
            foreach (var p in part.Positions) { min = Vector3.Min(min, p); max = Vector3.Max(max, p); }
        if (min.X > max.X) { min = max = Vector3.Zero; }
        m.BoundCenter = (min + max) * 0.5f;
        m.BoundRadius = (max - min).Length() * 0.5f;
        m.BoundMin = new Vector4(min, 0);
        m.BoundMax = new Vector4(max, 0);
    }
}
