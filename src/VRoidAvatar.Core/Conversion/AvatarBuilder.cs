using System.Numerics;
using System.Text.RegularExpressions;
using VRoidAvatar.Gltf;
using VRoidAvatar.MtFormats;

namespace VRoidAvatar.Conversion;

public sealed class BuildRequest
{
    public byte[] Vrm = Array.Empty<byte>();
    /// <summary>The avatar's file name; used for per-avatar material settings and the output folder name.</summary>
    public string AvatarKey = "avatar.vrm";
    public TemplateStore Store = new();
    public AvatarSettings Settings = new();
    /// <summary>The player's equipment models as the game loaded them: part ("helm", "body", ...) -> path without extension.</summary>
    public Dictionary<string, string> PlayerParts = new();
    /// <summary>Game-relative folder the generated files go to.</summary>
    public string OutputFolder = "vroid";
    public Action<string>? Progress;
}

public sealed class BuildResult
{
    /// <summary>Generated files: game-relative path with extension -> contents.</summary>
    public readonly Dictionary<string, byte[]> Files = new();
    /// <summary>Game-relative model paths (without extension) the plugin should load instead of the original part.</summary>
    public readonly Dictionary<string, string> PartModels = new();
    public readonly List<string> Log = new();
    public string Title = "";
    public int Vertices, Triangles, Bones, PhysicsChains;
}

/// <summary>Converts a VRM into game files: a body model on the hunter skeleton, its materials and textures, physics.</summary>
public static class AvatarBuilder
{
    public static readonly string[] Parts = { "helm", "body", "arm", "wst", "leg" };

    public static BuildResult Build(BuildRequest req)
    {
        var res = new BuildResult();
        var s = req.Settings;
        void Step(string m) { res.Log.Add(m); req.Progress?.Invoke(m); }

        Step("Reading VRM");
        var vrm = VrmModel.Load(req.Vrm);
        res.Title = vrm.Title;
        res.Log.AddRange(vrm.Notes);

        // ---- templates from the game -----------------------------------------------------------
        Step("Collecting captured hunter models");
        var models = new List<(string Part, string Path, Mod3File Model)>();
        string? gender = null;
        foreach (var part in new[] { "body", "helm", "arm", "wst", "leg" })
        {
            if (!req.PlayerParts.TryGetValue(part, out var p)) continue;
            var data = req.Store.Get(p + ".mod3");
            if (data == null) continue;
            try { models.Add((part, p, Mod3File.Read(data))); }
            catch (Exception e) { res.Log.Add($"{p}: {e.Message}"); }
            gender ??= TemplateStore.EquipPattern().Match(p) is { Success: true } m ? m.Groups[1].Value : null;
        }
        if (models.All(m => m.Part != "body"))
        {
            // any captured player body of the same gender
            foreach (var (path, data) in req.Store.WithExtension(".mod3"))
            {
                var p = TemplateStore.StripExtension(path);
                var m = TemplateStore.EquipPattern().Match(p);
                if (!m.Success || m.Groups[3].Value != "body" || (gender != null && m.Groups[1].Value != gender)) continue;
                try { models.Insert(0, ("body", p, Mod3File.Read(data))); gender ??= m.Groups[1].Value; break; }
                catch (Exception) { }
            }
        }
        if (models.Count == 0)
            throw new InvalidDataException("No hunter body model has been captured yet. Enter a hub or area with your hunter once (with the mod installed), then build again.");
        var bodyTemplate = models[0].Model;
        Step($"Skeleton from {string.Join(", ", models.Select(m => m.Path))}");

        var hunter = HunterSkeleton.Merge(models.Select(m => m.Model));
        int baseBones = hunter.Bones.Count;

        // ---- fit -----------------------------------------------------------------------------------
        Step("Fitting the avatar to the hunter skeleton");
        var fit = new Retargeter(vrm, hunter, s);
        res.Log.AddRange(fit.Notes);
        res.Log.Add($"Scale VRM -> game units: {fit.GlobalScale:0.###}");

        var weighted = new HashSet<int>();
        foreach (var prim in vrm.Primitives)
            for (int i = 0; i < prim.JointNodes.Length; i++)
                if (prim.JointNodes[i] >= 0 && prim.Weights[i] > 0) weighted.Add(prim.JointNodes[i]);

        // ---- physics -------------------------------------------------------------------------------
        Step("Building physics chains");
        CtcFile? templateCtc = null;
        foreach (var m in models)
        {
            var data = req.Store.Get(m.Path + ".ctc");
            if (data == null) continue;
            try { templateCtc = CtcFile.Read(data); break; } catch (Exception) { }
        }
        var physics = new PhysicsBuilder(vrm, hunter, fit, s, weighted, templateCtc);
        res.Log.AddRange(physics.Notes);
        res.PhysicsChains = physics.Ctc?.Chains.Count ?? 0;

        // ---- materials -----------------------------------------------------------------------------
        Step("Building materials from the game's hunter materials");
        var formats = new FormatTable();
        foreach (var (path, data) in req.Store.WithExtension(".tex"))
        {
            var learned = TexFile.Learn(data, TemplateStore.StripExtension(path));
            if (learned is { } l) formats.Learn(l.Layout, l.Info);
        }
        res.Log.AddRange(formats.Notes.Take(20));
        string avatarId = SafeName(Path.GetFileNameWithoutExtension(req.AvatarKey));
        string folder = $"{req.OutputFolder}\\{avatarId}";
        var materials = new MaterialBuilder(req.Store, formats, req.PlayerParts.TryGetValue("body", out var bp) ? bp + ".mrl3" : null);
        var mats = materials.Build(vrm, s, req.AvatarKey, folder + "\\tex", req.Progress);
        res.Log.AddRange(materials.Notes.Distinct());

        // ---- meshes --------------------------------------------------------------------------------
        Step("Converting meshes");
        var body = NewModel(bodyTemplate);
        hunter.WriteTo(body);
        body.Materials.AddRange(mats.MaterialNames);
        var flags = bodyTemplate.MeshHeaders.FirstOrDefault()?.Flags ?? new Mod3MeshFlags();
        foreach (var prim in vrm.Primitives)
        {
            if (prim.Material >= 0 && prim.Material < mats.Hidden.Count && mats.Hidden[prim.Material]) continue;
            int matIndex = prim.Material >= 0 && prim.Material < mats.MaterialNames.Count ? prim.Material : 0;
            bool twoSided = prim.Material >= 0 && prim.Material < vrm.Materials.Count && vrm.Materials[prim.Material].DoubleSided;
            foreach (var part in ConvertPrimitive(prim, fit, physics, hunter, twoSided))
            {
                part.Material = matIndex;
                part.Flags = flags.Clone();
                part.Boxes = BoundingBoxes(part, body.Bones);
                body.Meshes.Add(part);
                res.Vertices += part.Positions.Length;
                res.Triangles += part.Indices.Length / 3;
            }
        }
        if (body.Meshes.Count == 0) throw new InvalidDataException("The VRM has no visible meshes");
        SetBounds(body);
        res.Bones = hunter.Bones.Count;
        res.Log.Add($"{res.Vertices} vertices, {res.Triangles} triangles, {hunter.Bones.Count} bones ({hunter.Bones.Count - baseBones} physics), {body.Meshes.Count} mesh parts");

        // ---- files ---------------------------------------------------------------------------------
        Step("Writing files");
        string bodyPath = $"{folder}\\body";
        res.Files[bodyPath + ".mod3"] = body.Write();
        res.Files[bodyPath + ".mrl3"] = mats.Mrl3;
        foreach (var (p, d) in mats.Textures) res.Files[p] = d;
        // physics files are always written: the original armour's own chains must never be paired with the
        // avatar's skeleton (an empty chain list simply means no physics)
        var emptyCtc = new CtcFile();
        if (templateCtc != null) emptyCtc.Header = templateCtc.Header.Clone();
        res.Files[bodyPath + ".ctc"] = (physics.Ctc ?? emptyCtc).Write();
        res.Files[bodyPath + ".ccl"] = (physics.Ccl ?? new CclFile()).Write();
        res.PartModels["body"] = bodyPath;

        // the other slots get a model with nothing visible, so no armour shows through
        string emptyPath = $"{folder}\\empty";
        res.Files[emptyPath + ".mod3"] = EmptyModel(bodyTemplate, hunter, mats.MaterialNames[0]);
        res.Files[emptyPath + ".mrl3"] = mats.Mrl3;
        res.Files[emptyPath + ".ctc"] = emptyCtc.Write();
        res.Files[emptyPath + ".ccl"] = new CclFile().Write();
        if (s.HideHelm) res.PartModels["helm"] = emptyPath;
        if (s.HideArms) res.PartModels["arm"] = emptyPath;
        if (s.HideWaist) res.PartModels["wst"] = emptyPath;
        if (s.HideLegs) res.PartModels["leg"] = emptyPath;
        Step("Done");
        return res;
    }

    public static string SafeName(string name)
    {
        var s = Regex.Replace(name.ToLowerInvariant(), "[^a-z0-9_]+", "_").Trim('_');
        return s.Length == 0 ? "avatar" : s.Length > 40 ? s[..40] : s;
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

    /// <summary>One degenerate triangle (a model with no mesh at all is avoided in case the game expects one).</summary>
    public static byte[] EmptyModel(Mod3File template, HunterSkeleton hunter, string material)
    {
        var m = NewModel(template);
        hunter.WriteTo(m);
        m.Materials.Add(material);
        int root = Math.Max(0, hunter.IndexOf(1));
        var p = hunter.Bones[root].Position;
        m.Meshes.Add(new Mod3MeshPart
        {
            Material = 0,
            Flags = template.MeshHeaders.FirstOrDefault()?.Flags.Clone() ?? new Mod3MeshFlags(),
            Positions = new[] { p, p, p },
            Normals = new[] { Vector3.UnitY, Vector3.UnitY, Vector3.UnitY },
            Tangents = new[] { new Vector4(1, 0, 0, 1), new Vector4(1, 0, 0, 1), new Vector4(1, 0, 0, 1) },
            Uvs = new Vector2[3],
            BoneIds = Enumerable.Repeat((byte)root, 12).ToArray(),
            Weights = new float[] { 1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0 },
            Indices = new ushort[] { 0, 1, 2 },
        });
        SetBounds(m);
        return m.Write();
    }

    // ---- mesh conversion ---------------------------------------------------------------------------

    private static List<Mod3MeshPart> ConvertPrimitive(VrmPrimitive prim, Retargeter fit, PhysicsBuilder physics, HunterSkeleton hunter, bool twoSided)
    {
        int n = prim.Positions.Length;
        var pos = new Vector3[n];
        var nrm = new Vector3[n];
        var tan = new Vector4[n];
        var ids = new byte[n * 4];
        var wts = new float[n * 4];
        var srcTangents = prim.Tangents.Length == n ? prim.Tangents : ComputeTangents(prim);

        Span<int> bone = stackalloc int[4];
        Span<float> weight = stackalloc float[4];
        for (int v = 0; v < n; v++)
        {
            Vector3 p = Vector3.Zero, no = Vector3.Zero, t = Vector3.Zero;
            float total = 0;
            int count = 0;
            for (int k = 0; k < 4; k++)
            {
                int node = prim.JointNodes[v * 4 + k];
                float w = prim.Weights[v * 4 + k];
                if (node < 0 || node >= fit.NodeDriver.Length || w <= 0) continue;
                var d = fit.NodeDriver[node]!;
                p += Vector3.Transform(prim.Positions[v], d.Transform) * w;
                no += Vector3.TransformNormal(prim.Normals.Length == n ? prim.Normals[v] : Vector3.UnitY, d.NormalTransform) * w;
                t += Vector3.TransformNormal(new Vector3(srcTangents[v].X, srcTangents[v].Y, srcTangents[v].Z), d.Transform) * w;
                total += w;
                int hb = physics.NodeBones.TryGetValue(node, out var pb) ? pb : d.HunterIndex;
                // merge influences that land on the same hunter bone
                int at = -1;
                for (int j = 0; j < count; j++) if (bone[j] == hb) at = j;
                if (at >= 0) weight[at] += w;
                else { bone[count] = hb; weight[count] = w; count++; }
            }
            if (total <= 0)
            {
                var d = fit.NodeDriver[0] ?? fit.Drivers.Values.First();
                p = Vector3.Transform(prim.Positions[v], d.Transform);
                no = Vector3.UnitY; t = Vector3.UnitX; total = 1;
                bone[0] = d.HunterIndex; weight[0] = 1; count = 1;
            }
            pos[v] = p / total;
            nrm[v] = no.LengthSquared() > 1e-12f ? Vector3.Normalize(no) : Vector3.UnitY;
            var tt = t - nrm[v] * Vector3.Dot(t, nrm[v]);
            tt = tt.LengthSquared() > 1e-12f ? Vector3.Normalize(tt) : Perpendicular(nrm[v]);
            tan[v] = new Vector4(tt, (srcTangents[v].W < 0) ^ fit.Mirrored ? -1 : 1);

            // strongest first (the last weight is stored implicitly), normalised
            for (int a = 0; a < count; a++)
                for (int b = a + 1; b < count; b++)
                    if (weight[b] > weight[a]) { (weight[a], weight[b]) = (weight[b], weight[a]); (bone[a], bone[b]) = (bone[b], bone[a]); }
            float sum = 0;
            for (int k = 0; k < count; k++) sum += weight[k];
            for (int k = 0; k < 4; k++)
            {
                ids[v * 4 + k] = (byte)(k < count ? bone[k] : bone[0]);
                wts[v * 4 + k] = k < count ? weight[k] / sum : 0;
            }
        }

        // triangles (flip winding when the fit mirrors), plus back faces for double-sided materials
        var tris = new List<int>(prim.Indices.Length * (twoSided ? 2 : 1));
        for (int i = 0; i + 2 < prim.Indices.Length; i += 3)
        {
            int a = prim.Indices[i], b = prim.Indices[i + 1], c = prim.Indices[i + 2];
            if (a == b || b == c || a == c) continue;
            if (fit.Mirrored) (b, c) = (c, b);
            tris.Add(a); tris.Add(b); tris.Add(c);
        }
        int front = tris.Count;
        if (twoSided)
        {
            for (int i = 0; i < front; i += 3) { tris.Add(tris[i] + n); tris.Add(tris[i + 2] + n); tris.Add(tris[i + 1] + n); }
        }

        // split into parts of at most 65535 vertices
        var parts = new List<Mod3MeshPart>();
        var map = new Dictionary<int, int>();
        var part = new List<int>();
        var order = new List<int>();
        for (int i = 0; i < tris.Count; i += 3)
        {
            int newVerts = 0;
            for (int k = 0; k < 3; k++) if (!map.ContainsKey(tris[i + k])) newVerts++;
            if (map.Count + newVerts > 65535)
            {
                parts.Add(MakePart(order, part, pos, nrm, tan, prim.Uvs, ids, wts, n));
                map.Clear(); part.Clear(); order.Clear();
            }
            for (int k = 0; k < 3; k++)
            {
                int src = tris[i + k];
                if (!map.TryGetValue(src, out var dst)) { dst = map.Count; map[src] = dst; order.Add(src); }
                part.Add(dst);
            }
        }
        if (part.Count > 0) parts.Add(MakePart(order, part, pos, nrm, tan, prim.Uvs, ids, wts, n));
        return parts;
    }

    /// <summary>Builds a part; source indices >= n are the back-face copies of vertex (index - n).</summary>
    private static Mod3MeshPart MakePart(List<int> order, List<int> indices, Vector3[] pos, Vector3[] nrm, Vector4[] tan, Vector2[] uvs, byte[] ids, float[] wts, int n)
    {
        int c = order.Count;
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
            m.Positions[i] = pos[s];
            m.Normals[i] = back ? -nrm[s] : nrm[s];
            m.Tangents[i] = back ? new Vector4(tan[s].X, tan[s].Y, tan[s].Z, -tan[s].W) : tan[s];
            m.Uvs[i] = uvs.Length > s ? uvs[s] : Vector2.Zero;
            for (int k = 0; k < 4; k++) { m.BoneIds[i * 4 + k] = ids[s * 4 + k]; m.Weights[i * 4 + k] = wts[s * 4 + k]; }
        }
        return m;
    }

    private static Vector3 Perpendicular(Vector3 n)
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
        for (int i = 0; i + 2 < p.Indices.Length; i += 3)
        {
            int a = p.Indices[i], b = p.Indices[i + 1], c = p.Indices[i + 2];
            if (p.Uvs.Length < n) break;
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
            if (t.LengthSquared() < 1e-12f) t = Perpendicular(no);
            t = Vector3.Normalize(t);
            float w = Vector3.Dot(Vector3.Cross(no, t), t2[v]) < 0 ? -1 : 1;
            result[v] = new Vector4(t, w);
        }
        return result;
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
        foreach (var (b, (min, max)) in groups.OrderBy(kv => kv.Key))
        {
            var center = (min + max) * 0.5f;
            var half = (max - min) * 0.5f;
            if (list.Count >= 255) break;
            list.Add(new Mod3BoundingBox
            {
                Bone = b,
                Center = center,
                Radius = MathF.Max(half.Length(), 0.01f),
                Min = new Vector4(min, 0), Max = new Vector4(max, 0),
                Obb = Matrix4x4.CreateTranslation(center),
                ObbExtent = new Vector4(half, 0),
            });
        }
        return list;
    }

    private static void SetBounds(Mod3File m)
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
