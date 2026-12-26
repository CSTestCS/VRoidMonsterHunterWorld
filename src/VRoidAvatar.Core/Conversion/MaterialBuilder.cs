using VRoidAvatar.Gltf;
using VRoidAvatar.Imaging;
using VRoidAvatar.MtFormats;
using VRoidAvatar.Util;

namespace VRoidAvatar.Conversion;

/// <summary>Kind of game material, recognised by the constant buffer its shader reads.</summary>
public enum TemplateKind { Equipment, Skin, Hair, Eye, Face }

public sealed class MaterialTemplate
{
    public string SourcePath = "";
    public Mrl3File File = null!;
    public Mrl3Material Material = null!;
    public TemplateKind Kind;
    public int Score;
}

/// <summary>Roughness, metalness, translucency and subsurface values written into the generated RMT map.</summary>
public readonly record struct SurfaceValues(float Roughness, float Metal, float Translucency, float Sss);

public static class SurfacePresets
{
    // The game treats the RMT texture's third channel as see-through (skin and hair at 0.3 showed the floor
    // through the avatar), so every preset keeps it at 0; soft skin comes from the subsurface channel (alpha).
    public static SurfaceValues Values(SurfacePreset p) => p switch
    {
        SurfacePreset.Skin => new(0.6f, 0f, 0f, 1f),
        SurfacePreset.Face => new(0.6f, 0f, 0f, 1f),
        SurfacePreset.Hair => new(0.5f, 0f, 0f, 0f),
        SurfacePreset.Cloth => new(0.85f, 0f, 0f, 0f),
        SurfacePreset.ThinCloth => new(0.8f, 0f, 0f, 0f),
        SurfacePreset.Leather => new(0.55f, 0f, 0f, 0f),
        SurfacePreset.Metal => new(0.3f, 1f, 0f, 0f),
        SurfacePreset.Glossy => new(0.15f, 0f, 0f, 0f),
        SurfacePreset.Eye => new(0.1f, 0f, 0f, 0f),
        SurfacePreset.Fur => new(0.95f, 0f, 0f, 0f),
        SurfacePreset.Unlit => new(1f, 0f, 0f, 0f),
        _ => new(0.8f, 0f, 0f, 0f),
    };

    /// <summary>Guesses a preset from VRoid Studio's material naming ("..._Body_00_SKIN", "..._HairBack_00_HAIR", ...).</summary>
    public static SurfacePreset Guess(VrmMaterial m)
    {
        string n = m.Name.ToUpperInvariant();
        if (m.Unlit && !n.Contains("SKIN") && !n.Contains("HAIR") && !n.Contains("EYE") && !n.Contains("FACE") && !n.Contains("CLOTH")) return SurfacePreset.Unlit;
        if (n.Contains("HAIR")) return SurfacePreset.Hair;
        if (n.Contains("EYE") && !n.Contains("EYEBROW") && !n.Contains("EYELINE") && !n.Contains("EYELASH")) return SurfacePreset.Eye;
        if (n.Contains("FACE") && !n.Contains("_SKIN")) return SurfacePreset.Face;
        if (n.Contains("SKIN") || n.Contains("BODY")) return SurfacePreset.Skin;
        if (n.Contains("SHOES") || n.Contains("BOOT") || n.Contains("GLOVE")) return SurfacePreset.Leather;
        if (n.Contains("ACCESSORY")) return SurfacePreset.Glossy;
        if (n.Contains("METAL")) return SurfacePreset.Metal;
        if (n.Contains("CLOTH") || n.Contains("TOPS") || n.Contains("BOTTOMS")) return SurfacePreset.Cloth;
        if (m.Metallic > 0.5f && !m.Unlit && m.Shader != "MToon") return SurfacePreset.Metal;
        return SurfacePreset.Cloth;
    }

    // Only real hair uses the game's hair shader: it draws see-through (it fades its strands), which made
    // the whole avatar look transparent when every cut-out material (VRoid marks most of them as such) used
    // it. Other cut-out materials use an armour material that has an alpha map (cut-out, solid elsewhere).
    public static TemplateKind KindFor(SurfacePreset p, bool alpha) => p switch
    {
        SurfacePreset.Skin or SurfacePreset.Face => alpha ? TemplateKind.Equipment : TemplateKind.Skin,
        SurfacePreset.Hair => TemplateKind.Hair,
        _ => TemplateKind.Equipment,
    };
}

/// <summary>
/// Builds the avatar's materials (.mrl3) and textures (.tex). Instead of shipping its own shaders, the mod
/// copies materials the game uses for the hunter's own armour, skin and hair, and points them at textures
/// made from the VRM. Those game materials read the game's global wetness and snow parameters
/// (CBMhMaterialGlobal fMaterialWetBlend/fMaterialWetRoughness, CBMhMaterialPLLocal fSnowControl and the snow
/// blend values), so the avatar darkens and turns glossy in water and rain and collects snow exactly like armour.
/// </summary>
public sealed class MaterialBuilder
{
    public static readonly string[] AlbedoNames = { "tAlbedoMap" };
    public static readonly string[] NormalNames = { "tNormalMap" };
    public static readonly string[] RmtNames = { "tRMTMap" };
    public static readonly string[] EmissiveNames = { "tEmissiveMap" };
    public static readonly string[] AlphaNames = { "tAlphaMap" };

    private readonly List<MaterialTemplate> _templates = new();
    private readonly FormatTable _formats;
    public readonly List<string> Notes = new();
    public IReadOnlyList<MaterialTemplate> Templates => _templates;

    public MaterialBuilder(TemplateStore store, FormatTable formats, string? preferredMrl3 = null)
    {
        _formats = formats;
        foreach (var (path, data) in store.WithExtension(".mrl3"))
        {
            if (!path.StartsWith("pl\\")) continue;
            Mrl3File f;
            try { f = Mrl3File.Read(data); }
            catch (Exception e) { Notes.Add($"{path}: {e.Message}"); continue; }
            bool preferred = preferredMrl3 != null && TemplateStore.Normalize(preferredMrl3) == path;
            foreach (var m in f.Materials)
            {
                TemplateKind? kind =
                    m.HasCBuffer("CBMhMaterialPLSkinLocal") ? TemplateKind.Skin :
                    m.HasCBuffer("CBMhMaterialPLHairLocal") ? TemplateKind.Hair :
                    m.HasCBuffer("CBMhMaterialPLEyeLocal") ? TemplateKind.Eye :
                    m.HasCBuffer("CBMhMaterialPLEditFaceLocal") ? TemplateKind.Face :
                    m.HasCBuffer("CBMhMaterialPLLocal") ? TemplateKind.Equipment : null;
                if (kind is null) continue;
                int score = 0;
                if (m.Texture("tAlbedoMap") != null) score += 4;
                if (m.Texture("tNormalMap") != null) score += 2;
                if (m.Texture("tRMTMap") != null) score += 2;
                if (kind == TemplateKind.Equipment && m.Texture("tAlphaMap") != null) score -= 1;
                if (preferred) score += 1;
                // Textures the avatar does not replace keep the armour's own (fur, detail noise, ...); those
                // showed as grainy fur over the avatar's legs and back, so plain materials win.
                score -= 6 * ExtraTextures(m);
                _templates.Add(new MaterialTemplate { SourcePath = path, File = f, Material = m, Kind = kind.Value, Score = score });
            }
        }
        if (_templates.Count == 0)
            throw new InvalidDataException("No hunter materials have been captured yet. Load into a hub or area with the hunter visible once, then rebuild.");
    }

    private static readonly string[] Replaced = AlbedoNames.Concat(NormalNames).Concat(RmtNames).Concat(EmissiveNames).Concat(AlphaNames).ToArray();

    /// <summary>How many textures of a material the avatar would leave pointing at the armour's own files.</summary>
    public static int ExtraTextures(Mrl3Material m) =>
        m.Textures.Count(b => !Replaced.Any(n => b.Is(n) || b.Is(n + "__disclosure")));

    /// <summary>True for a texture stored with the armour piece the material came from (painted for its UVs).</summary>
    public static bool ArmourOwn(string texPath, string mrl3Path)
    {
        string t = TemplateStore.Normalize(texPath), m = TemplateStore.Normalize(mrl3Path);
        int cut = m.LastIndexOf("\\mod\\", StringComparison.Ordinal);
        string folder = cut > 0 ? m[..(cut + 1)] : m[..(m.LastIndexOf('\\') + 1)];
        return folder.Length > 0 && t.StartsWith(folder, StringComparison.OrdinalIgnoreCase);
    }

    public MaterialTemplate Pick(TemplateKind kind, bool cutout = false)
    {
        var order = kind switch
        {
            TemplateKind.Skin => new[] { TemplateKind.Skin, TemplateKind.Equipment },
            TemplateKind.Hair => new[] { TemplateKind.Hair, TemplateKind.Equipment },
            _ => new[] { kind, TemplateKind.Equipment },
        };
        foreach (var k in order)
        {
            var best = _templates.Where(t => t.Kind == k)
                .OrderByDescending(t => t.Score + (k == TemplateKind.Equipment && (t.Material.Texture("tAlphaMap") != null) == cutout ? 8 : 0))
                .FirstOrDefault();
            if (best != null)
            {
                if (k != kind) Notes.Add($"No {kind} material captured; using a {k} material instead");
                return best;
            }
        }
        return _templates.OrderByDescending(t => t.Score).First();
    }

    public sealed class Output
    {
        public byte[] Mrl3 = Array.Empty<byte>();
        public readonly Dictionary<string, byte[]> Textures = new(); // game path with .tex
        public readonly List<string> MaterialNames = new();
        public readonly List<bool> Hidden = new();
    }

    /// <summary>
    /// Creates one game material per VRM material, named <c>vroid_&lt;index&gt;</c> (the mod3 refers to materials by
    /// the JAMCRC of their name). Textures go to <paramref name="texFolder"/> (game path, e.g. "vroid\avatar\tex").
    /// </summary>
    /// <summary>How the wet copy of the avatar looks: colours darkened, surfaces glossier (as wet cloth and skin).</summary>
    public const float WetDarken = 0.62f, WetSkinDarken = 0.85f, WetRoughness = 0.3f;

    /// <param name="wetFolder">
    /// When set, builds the wet copy: darker colour and glossier surface maps go to this folder, and every other
    /// texture (normals, glow, alpha) is shared with the dry copy built before into <paramref name="texFolder"/>.
    /// </param>
    public Output Build(VrmModel vrm, AvatarSettings settings, string avatarKey, string texFolder, Action<string>? progress = null, string? wetFolder = null)
    {
        bool wet = wetFolder != null;
        int notesBefore = Notes.Count;
        try { return BuildSet(vrm, settings, avatarKey, texFolder, progress, wetFolder); }
        finally { if (wet && Notes.Count > notesBefore) Notes.RemoveRange(notesBefore, Notes.Count - notesBefore); }
    }

    private Output BuildSet(VrmModel vrm, AvatarSettings settings, string avatarKey, string texFolder, Action<string>? progress, string? wetFolder)
    {
        bool wet = wetFolder != null;
        var o = new Output();
        var file = new Mrl3File();
        var texIndex = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase);
        uint AddTexture(string path, uint typeHash, byte[] unknown)
        {
            if (texIndex.TryGetValue(path, out var i)) return i;
            file.Textures.Add((typeHash, unknown, path));
            return texIndex[path] = (uint)file.Textures.Count;
        }

        var decoded = new Dictionary<int, RgbaImage?>();
        RgbaImage? Image(int texture)
        {
            int img = vrm.ImageOfTexture(texture);
            if (img < 0) return null;
            if (decoded.TryGetValue(img, out var cached)) return cached;
            RgbaImage? r = null;
            try { r = RgbaImage.Decode(vrm.Images[img].Data, vrm.Images[img].MimeType); }
            catch (Exception e) { Notes.Add($"Image {vrm.Images[img].Name}: {e.Message}"); }
            return decoded[img] = r;
        }

        for (int mi = 0; mi < vrm.Materials.Count; mi++)
        {
            var vm = vrm.Materials[mi];
            var ms = settings.MaterialFor(avatarKey, vm.Name);
            var preset = ms.Preset == SurfacePreset.Auto ? SurfacePresets.Guess(vm) : ms.Preset;
            string name = $"vroid_{mi:D2}";
            o.MaterialNames.Add(name);
            o.Hidden.Add(preset == SurfacePreset.Hidden);
            progress?.Invoke($"Material {mi + 1}/{vrm.Materials.Count}: {vm.Name} ({preset})");
            if (preset == SurfacePreset.Hidden) preset = SurfacePreset.Cloth;

            bool alpha = vm.AlphaMode != "OPAQUE";
            var tpl = Pick(SurfacePresets.KindFor(preset, alpha), alpha);
            Notes.Add($"{vm.Name}: {preset}, {vm.AlphaMode.ToLowerInvariant()}, uses {tpl.Kind} material from {tpl.SourcePath}{(tpl.Material.Texture("tAlphaMap") != null ? " (with alpha map)" : "")}, {ExtraTextures(tpl.Material)} other textures");
            var mat = tpl.Material.Clone();
            mat.NameHash = JamCrc.Compute(name);

            // carry over the template's texture references, then repoint the avatar-specific ones
            foreach (var b in mat.Bindings.Where(b => b.Kind == Mrl3ResourceKind.Texture))
            {
                var src = tpl.File.TexturePath(b.TexIndex);
                if (src == null) { b.TexIndex = 0; continue; }
                var entry = tpl.File.Textures[(int)b.TexIndex - 1];
                // The armour's own masks (fur, dye, detail ...) are painted for the armour's UV layout; read
                // with the avatar's UVs they laid random patches of fur grain over its legs and back. They are
                // pointed at a black (off) texture. Shared textures from elsewhere (wetness, snow, detail
                // tiles) stay, so the game's weather effects keep working.
                if (!Replaced.Any(n => b.Is(n) || b.Is(n + "__disclosure")) && ArmourOwn(src, tpl.SourcePath))
                {
                    string neutral = $"{texFolder}\\vroid_off";
                    if (!wet && !o.Textures.ContainsKey(neutral + ".tex"))
                        o.Textures[neutral + ".tex"] = TexFile.Write(RgbaImage.Solid(8, 8, 0, 0, 0, 0), PixelFormat.Bc7, _formats.Code(PixelFormat.Bc7, false), true, _formats.Layout, _formats.Header(PixelFormat.Bc7, false));
                    Notes.Add($"Armour texture switched off on the avatar: {src}");
                    b.TexIndex = AddTexture(neutral, entry.TypeHash, entry.Unknown);
                    continue;
                }
                if (!Replaced.Any(n => b.Is(n) || b.Is(n + "__disclosure"))) Notes.Add($"Shared texture kept: {src}");
                b.TexIndex = AddTexture(src, entry.TypeHash, entry.Unknown);
            }

            var sv = SurfacePresets.Values(preset);
            sv = sv with { Roughness = Math.Clamp(sv.Roughness * ms.Roughness, 0.02f, 1f) };
            string baseName = $"{texFolder}\\{name}";
            var (typeHash, unk) = file.Textures.Count > 0 ? (file.Textures[0].TypeHash, file.Textures[0].Unknown) : (Mrl3File.DefaultTextureType, new byte[12]);

            var albedo = MakeAlbedo(vm, Image(vm.BaseColorTexture), settings.MaxTextureSize, tpl.Kind, sv);
            string wetBase = wet ? $"{wetFolder}\\{name}" : baseName;
            if (wet) Darken(albedo, preset is SurfacePreset.Skin or SurfacePreset.Face ? WetSkinDarken : WetDarken);
            Repoint(mat, AlbedoNames, AddTexture(wetBase + "_BML", typeHash, unk));
            o.Textures[wetBase + "_BML.tex"] = TexFile.Write(albedo, PixelFormat.Bc7, _formats.Code(PixelFormat.Bc7, true), false, _formats.Layout, _formats.Header(PixelFormat.Bc7, true));

            Repoint(mat, NormalNames, AddTexture(baseName + "_NM", typeHash, unk));
            if (!wet)
            {
                var normal = MakeNormal(Image(vm.NormalTexture), settings.MaxTextureSize);
                o.Textures[baseName + "_NM.tex"] = TexFile.Write(normal, PixelFormat.Bc5, _formats.Code(PixelFormat.Bc5, false), true, _formats.Layout, _formats.Header(PixelFormat.Bc5, false));
            }

            var rmt = MakeRmt(vm, wet ? sv with { Roughness = sv.Roughness * WetRoughness } : sv);
            Repoint(mat, RmtNames, AddTexture(wetBase + "_RMT", typeHash, unk));
            o.Textures[wetBase + "_RMT.tex"] = TexFile.Write(rmt, PixelFormat.Bc7, _formats.Code(PixelFormat.Bc7, false), true, _formats.Layout, _formats.Header(PixelFormat.Bc7, false));

            if (mat.Bindings.Any(b => b.Kind == Mrl3ResourceKind.Texture && EmissiveNames.Any(n => b.Is(n) || b.Is(n + "__disclosure"))))
            {
                Repoint(mat, EmissiveNames, AddTexture(baseName + "_EM", typeHash, unk));
                if (!wet)
                {
                    var em = MakeEmissive(vm, preset == SurfacePreset.Unlit ? albedo : Image(vm.EmissiveTexture), preset == SurfacePreset.Unlit, ms.Emissive, settings.MaxTextureSize);
                    o.Textures[baseName + "_EM.tex"] = TexFile.Write(em, PixelFormat.Bc7, _formats.Code(PixelFormat.Bc7, true), false, _formats.Layout, _formats.Header(PixelFormat.Bc7, true));
                }
            }
            if (alpha && mat.Bindings.Any(b => b.Kind == Mrl3ResourceKind.Texture && AlphaNames.Any(n => b.Is(n) || b.Is(n + "__disclosure"))))
            {
                Repoint(mat, AlphaNames, AddTexture(baseName + "_A", typeHash, unk));
                if (!wet)
                {
                    var a = AlphaOnly(albedo, vm);
                    o.Textures[baseName + "_A.tex"] = TexFile.Write(a, PixelFormat.Bc7, _formats.Code(PixelFormat.Bc7, false), true, _formats.Layout, _formats.Header(PixelFormat.Bc7, false));
                }
            }
            file.Materials.Add(mat);
        }
        o.Mrl3 = file.Write();
        return o;
    }

    /// <summary>Darkens the colour channels (wet look); alpha is kept.</summary>
    public static void Darken(RgbaImage img, float factor)
    {
        var p = img.Pixels;
        for (int i = 0; i < p.Length; i += 4)
        {
            p[i] = (byte)(p[i] * factor); p[i + 1] = (byte)(p[i + 1] * factor); p[i + 2] = (byte)(p[i + 2] * factor);
        }
    }

    private static void Repoint(Mrl3Material m, string[] names, uint texIndex)
    {
        foreach (var b in m.Bindings)
            if (b.Kind == Mrl3ResourceKind.Texture && names.Any(n => b.Is(n) || b.Is(n + "__disclosure")))
                b.TexIndex = texIndex;
    }

    // ---- texture generation ------------------------------------------------------------------

    public static RgbaImage Fit(RgbaImage img, int maxSize)
    {
        int w = Math.Min(FloorPow2(img.Width), maxSize), h = Math.Min(FloorPow2(img.Height), maxSize);
        w = Math.Max(w, 4); h = Math.Max(h, 4);
        return w == img.Width && h == img.Height ? img.Clone() : img.Resize(w, h);
    }

    private static int FloorPow2(int v)
    {
        int p = 1;
        while (p * 2 <= v) p *= 2;
        return p;
    }

    private static byte ToByte(float v) => (byte)Math.Clamp((int)MathF.Round(v * 255f), 0, 255);

    /// <summary>Base colour with the VRM factor applied. The alpha channel carries what the borrowed shader expects there.</summary>
    public static RgbaImage MakeAlbedo(VrmMaterial vm, RgbaImage? tex, int maxSize, TemplateKind kind, SurfaceValues sv)
    {
        var img = tex != null ? Fit(tex, maxSize) : RgbaImage.Solid(8, 8, 255, 255, 255, 255);
        var p = img.Pixels;
        var f = vm.BaseColor;
        bool alpha = vm.AlphaMode != "OPAQUE";
        for (int i = 0; i < p.Length; i += 4)
        {
            p[i] = ToByte(p[i] / 255f * f.X);
            p[i + 1] = ToByte(p[i + 1] / 255f * f.Y);
            p[i + 2] = ToByte(p[i + 2] / 255f * f.Z);
            float a = p[i + 3] / 255f * f.W;
            // The game draws part-transparent pixels as a dither (grain), so edges are cut hard instead.
            if (vm.AlphaMode == "MASK") a = a >= vm.AlphaCutoff ? 1f : 0f;
            else if (alpha) a = a >= 0.5f ? 1f : 0f;
            // opaque materials keep a full alpha: the game's skin shader also fades by it (0.6 made skin see-through)
            p[i + 3] = alpha ? ToByte(a) : (byte)255;
        }
        return img;
    }

    /// <summary>VRM normal maps are OpenGL style (+Y); the game's are DirectX style, so green is flipped. BC5 keeps red/green.</summary>
    public static RgbaImage MakeNormal(RgbaImage? tex, int maxSize)
    {
        if (tex == null) return RgbaImage.Solid(8, 8, 128, 128, 255, 255);
        var img = Fit(tex, maxSize);
        var p = img.Pixels;
        for (int i = 0; i < p.Length; i += 4) { p[i + 1] = (byte)(255 - p[i + 1]); p[i + 2] = 0; p[i + 3] = 255; }
        return img;
    }

    public static RgbaImage MakeRmt(VrmMaterial vm, SurfaceValues sv) =>
        RgbaImage.Solid(8, 8, ToByte(sv.Roughness), ToByte(sv.Metal), ToByte(sv.Translucency), ToByte(sv.Sss));

    public static RgbaImage MakeEmissive(VrmMaterial vm, RgbaImage? tex, bool unlit, float strength, int maxSize)
    {
        var factor = unlit ? System.Numerics.Vector3.One : vm.Emissive;
        if (strength <= 0 || (tex == null && factor == System.Numerics.Vector3.Zero) || (!unlit && factor == System.Numerics.Vector3.Zero))
            return RgbaImage.Solid(8, 8, 0, 0, 0, 255);
        var img = tex != null ? Fit(tex, maxSize) : RgbaImage.Solid(8, 8, 255, 255, 255, 255);
        var p = img.Pixels;
        for (int i = 0; i < p.Length; i += 4)
        {
            p[i] = ToByte(p[i] / 255f * factor.X * strength);
            p[i + 1] = ToByte(p[i + 1] / 255f * factor.Y * strength);
            p[i + 2] = ToByte(p[i + 2] / 255f * factor.Z * strength);
            p[i + 3] = 255;
        }
        return img;
    }

    private static RgbaImage AlphaOnly(RgbaImage albedo, VrmMaterial vm)
    {
        var img = albedo.Clone();
        var p = img.Pixels;
        for (int i = 0; i < p.Length; i += 4) { byte a = p[i + 3]; p[i] = p[i + 1] = p[i + 2] = a; p[i + 3] = 255; }
        return img;
    }
}
