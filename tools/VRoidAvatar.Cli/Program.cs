using System.Numerics;
using VRoidAvatar.Animation;
using VRoidAvatar.Conversion;
using VRoidAvatar.Diagnostics;
using VRoidAvatar.Gltf;
using VRoidAvatar.Imaging;
using VRoidAvatar.MtFormats;

// Command line companion to the mods: builds the native-model files outside the game from captured hunter
// files, renders previews of the avatar posed by the hunter's skeleton, and inspects game files.
static int Usage()
{
    Console.WriteLine("""
        vroid-mhw build <avatar.vrm> --templates <folder> --out <nativePC folder> [--settings settings.json]
            Builds the native-model mod's files from hunter files the plugin captured
            (plugins\CSharp\VRoidAvatarNative\cache\templates).
        vroid-mhw preview <avatar.vrm> [--templates <folder>] [--pose rest|test] --png <file>
            Fits the VRM (its own proportions, scaled to the hunter's height) and renders it posed by the hunter
            (captured skeleton, or a stand-in without --templates). "test" raises the left arm and bends the right knee.
        vroid-mhw inspect <file.mod3|file.mrl3|file.tex|file.ctc|file.ccl>
        """);
    return 1;
}

string? Opt(string[] a, string name)
{
    int i = Array.IndexOf(a, name);
    return i >= 0 && i + 1 < a.Length ? a[i + 1] : null;
}

if (args.Length < 2) return Usage();
try
{
    switch (args[0])
    {
        case "build":
        {
            var templates = Opt(args, "--templates");
            var store = templates != null ? new TemplateStore(templates) : SyntheticTemplates.Create();
            var settings = Opt(args, "--settings") is { } sp ? AvatarSettings.Load(sp) : new AvatarSettings();
            var res = NativeModelBuilder.Build(new NativeBuildRequest
            {
                Vrm = File.ReadAllBytes(args[1]), AvatarKey = Path.GetFileName(args[1]), Store = store, Settings = settings,
                Progress = m => Console.WriteLine("  " + m),
            });
            foreach (var l in res.Log) Console.WriteLine(l);
            var outDir = Opt(args, "--out") ?? throw new ArgumentException("--out is required");
            foreach (var (path, data) in res.Files)
            {
                var full = Path.Combine(outDir, path.Replace('\\', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                File.WriteAllBytes(full, data);
            }
            Console.WriteLine($"Wrote {res.Files.Count} files to {outDir}");
            return 0;
        }
        case "preview":
        {
            var templates = Opt(args, "--templates");
            var store = templates != null ? new TemplateStore(templates) : SyntheticTemplates.Create();
            var settings = Opt(args, "--settings") is { } sp ? AvatarSettings.Load(sp) : new AvatarSettings();
            var (skeleton, _) = NativeModelBuilder.HunterRest(store);
            var rest = HunterPose.FromSkeleton(skeleton);
            var vrm = VrmModel.Load(File.ReadAllBytes(args[1]));
            var rig = new AvatarRig(vrm, rest, new RigOptions { SizeScale = settings.SizeScale, HeightOffset = settings.HeightOffset });
            foreach (var l in rig.Notes) Console.WriteLine(l);
            var pose = Opt(args, "--pose") == "test"
                ? PoseTools.Rotate(skeleton, rest, (6, Quaternion.CreateFromAxisAngle(rig.HunterForward, 1.2f)), (19, Quaternion.CreateFromAxisAngle(rig.HunterLeft, 1.0f)))
                : rest;
            var r = new Quaternion[rig.Bones.Count];
            var p = new Vector3[rig.Bones.Count];
            rig.Pose(pose, r, p);
            var inv = rig.InverseBind();
            var skin = new Matrix4x4[rig.Bones.Count];
            for (int i = 0; i < skin.Length; i++) skin[i] = inv[i] * AvatarRig.Compose(r[i], p[i]);
            var mesh = AvatarMesh.Build(rig);
            var meshes = new List<(Vector3[], int[])>();
            foreach (var sm in mesh.Submeshes)
            {
                var pos = new Vector3[sm.Positions.Length];
                var nrm = new Vector3[sm.Positions.Length];
                AvatarMesh.Skin(sm, skin, pos, nrm);
                meshes.Add((pos, sm.Indices));
            }
            // avatar bones (white / blue for physics) and the hunter's joints next to it, for comparison
            var dots = rig.Bones.Select(b => (p[b.Index], b.Spring)).ToList();
            var png = Opt(args, "--png") ?? "preview.png";
            File.WriteAllBytes(png, PngEncoder.Encode(Preview.Render(meshes, dots)));
            Console.WriteLine($"{mesh.VertexCount} vertices, {mesh.TriangleCount} triangles, {rig.Bones.Count} bones, scale {rig.Scale:0.###}, hip ratio {rig.HipRatio:0.###}");
            Console.WriteLine($"Preview written to {png}");
            return 0;
        }
        case "inspect":
            Inspect(args[1]);
            return 0;
        default:
            return Usage();
    }
}
catch (Exception e)
{
    Console.Error.WriteLine("Error: " + e.Message);
    return 2;
}

static void Inspect(string file)
{
    var data = File.ReadAllBytes(file);
    switch (Path.GetExtension(file).ToLowerInvariant())
    {
        case ".mod3":
        {
            var m = Mod3File.Read(data);
            Console.WriteLine($"bones {m.Bones.Count}, materials {m.Materials.Count}, meshes {m.MeshHeaders.Count}, groups {m.GroupCount}");
            foreach (var b in m.Bones) Console.WriteLine($"  bone fn {b.Function,4} parent {b.Parent,3} pos {b.World.Translation}");
            foreach (var n in m.Materials) Console.WriteLine($"  material {n}");
            foreach (var h in m.MeshHeaders) Console.WriteLine($"  mesh mat {h.Material} verts {h.VertexCount} block {h.BlockType:X8} shadow {h.Flags.ShadowCast:X} vis {h.Flags.VisibleCondition} wd {h.Flags.WeightDynamics}");
            break;
        }
        case ".mrl3":
        {
            var f = Mrl3File.Read(data);
            for (int i = 0; i < f.Textures.Count; i++) Console.WriteLine($"  tex {i + 1}: {f.Textures[i].Path}");
            foreach (var m in f.Materials)
            {
                Console.WriteLine($"  material {m.NameHash:X8} shader {m.ShaderHash:X8} params {m.Parameters.Length} bytes");
                foreach (var b in m.Bindings) Console.WriteLine($"    {b.Kind,-8} key {b.NameKey,7} tex {b.TexIndex}");
            }
            break;
        }
        case ".tex":
        {
            var l = TexFile.Learn(data, file);
            Console.WriteLine(l is { } x ? $"  {x.Info.Width}x{x.Info.Height} mips {x.Info.Mips} format {x.Info.FormatCode} {x.Info.BytesPerPixel:0.##} B/px header {x.Layout.HeaderSize:X}" : "  unrecognised layout");
            break;
        }
        case ".ctc":
        {
            var c = CtcFile.Read(data);
            Console.WriteLine($"  chains {c.Chains.Count}, nodes {c.Chains.Sum(x => x.Nodes.Count)}");
            foreach (var ch in c.Chains)
                Console.WriteLine($"    {ch.Nodes.Count} nodes, tension {ch.Tension}, damping {ch.Damping}, gravity {ch.Gravity}, bones {string.Join(",", ch.Nodes.Select(n => n.BoneFunction))}");
            break;
        }
        case ".ccl":
        {
            var c = CclFile.Read(data);
            foreach (var x in c.Capsules) Console.WriteLine($"    bones {x.BoneA}/{x.BoneB} {x.OffsetA} r{x.RadiusA} -> {x.OffsetB} r{x.RadiusB}");
            break;
        }
    }
}
