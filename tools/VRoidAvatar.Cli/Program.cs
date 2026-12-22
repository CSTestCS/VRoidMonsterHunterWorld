using VRoidAvatar.Conversion;
using VRoidAvatar.Diagnostics;
using VRoidAvatar.Imaging;
using VRoidAvatar.MtFormats;

// Command line companion to the plugin: builds an avatar outside the game from captured templates,
// inspects game files and renders previews of a fit.
static int Usage()
{
    Console.WriteLine("""
        vroid-mhw build <avatar.vrm> --templates <folder> --out <nativePC folder> [--body <game path>] [--settings settings.json]
            Converts a VRM using templates the plugin captured (plugins\CSharp\VRoidAvatar\templates).
        vroid-mhw preview <avatar.vrm> [--templates <folder>] --png <file>
            Fits the VRM (to the captured hunter, or a stand-in skeleton without --templates) and renders it.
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
        case "preview":
        {
            var templates = Opt(args, "--templates");
            var store = templates != null ? new TemplateStore(templates) : SyntheticTemplates.Create();
            var settings = Opt(args, "--settings") is { } sp ? AvatarSettings.Load(sp) : new AvatarSettings();
            var parts = templates == null ? SyntheticTemplates.PlayerParts : new Dictionary<string, string>();
            if (Opt(args, "--body") is { } body) parts["body"] = TemplateStore.StripExtension(TemplateStore.Normalize(body));
            var req = new BuildRequest
            {
                Vrm = File.ReadAllBytes(args[1]), AvatarKey = Path.GetFileName(args[1]), Store = store, Settings = settings,
                PlayerParts = parts, Progress = m => Console.WriteLine("  " + m),
            };
            var res = AvatarBuilder.Build(req);
            foreach (var l in res.Log) Console.WriteLine(l);
            if (args[0] == "build")
            {
                var outDir = Opt(args, "--out") ?? throw new ArgumentException("--out is required");
                foreach (var (path, data) in res.Files)
                {
                    var full = Path.Combine(outDir, path.Replace('\\', Path.DirectorySeparatorChar));
                    Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                    File.WriteAllBytes(full, data);
                }
                Console.WriteLine($"Wrote {res.Files.Count} files to {outDir}");
            }
            else
            {
                var png = Opt(args, "--png") ?? "preview.png";
                var model = Mod3File.Read(res.Files.First(f => f.Key.EndsWith("body.mod3")).Value);
                File.WriteAllBytes(png, PngEncoder.Encode(Preview.Render(model)));
                Console.WriteLine($"Preview written to {png}");
            }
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
