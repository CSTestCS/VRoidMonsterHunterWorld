using System.Numerics;
using VRoidAvatar.Conversion;
using VRoidAvatar.Gltf;
using VRoidAvatar.Imaging;

namespace VRoidAvatar.Animation;

public enum OverlayAlpha { Opaque = 0, Mask = 1, Blend = 2 }

/// <summary>A VRM material prepared for the custom renderer.</summary>
public sealed class OverlayMaterial
{
    public string Name = "";
    public SurfacePreset Preset;
    public bool Hidden;
    /// <summary>Base colour (factor applied) with alpha.</summary>
    public RgbaImage Albedo = RgbaImage.Solid(4, 4, 255, 255, 255, 255);
    /// <summary>Tangent-space normal map as stored in the VRM (OpenGL style, +Y), or null.</summary>
    public RgbaImage? Normal;
    /// <summary>Emissive colour (factor and strength applied), or null.</summary>
    public RgbaImage? Emissive;
    public float Roughness = 0.8f, Metal, Sss, Translucency;
    public OverlayAlpha Alpha;
    public float AlphaCutoff = 0.5f;
    public bool DoubleSided;
    public bool Unlit;
    public bool Toon;
    /// <summary>How much water soaks in (darkens): cloth and skin a lot, metal and glossy surfaces not at all.</summary>
    public float Porosity = 0.5f;
}

public static class OverlayMaterials
{
    public static List<OverlayMaterial> Build(VrmModel vrm, AvatarSettings settings, string avatarKey, List<string>? notes = null)
    {
        var decoded = new Dictionary<int, RgbaImage?>();
        RgbaImage? Image(int texture)
        {
            int img = vrm.ImageOfTexture(texture);
            if (img < 0) return null;
            if (decoded.TryGetValue(img, out var cached)) return cached;
            RgbaImage? r = null;
            try { r = RgbaImage.Decode(vrm.Images[img].Data, vrm.Images[img].MimeType); }
            catch (Exception e) { notes?.Add($"Image {vrm.Images[img].Name}: {e.Message}"); }
            return decoded[img] = r;
        }

        var list = new List<OverlayMaterial>();
        foreach (var vm in vrm.Materials)
        {
            var ms = settings.MaterialFor(avatarKey, vm.Name);
            var preset = ms.Preset == SurfacePreset.Auto ? SurfacePresets.Guess(vm) : ms.Preset;
            var sv = SurfacePresets.Values(preset);
            var om = new OverlayMaterial
            {
                Name = vm.Name, Preset = preset, Hidden = preset == SurfacePreset.Hidden,
                Roughness = Math.Clamp(sv.Roughness * ms.Roughness, 0.03f, 1f), Metal = sv.Metal, Sss = sv.Sss, Translucency = sv.Translucency,
                Alpha = vm.AlphaMode switch { "MASK" => OverlayAlpha.Mask, "BLEND" => OverlayAlpha.Blend, _ => OverlayAlpha.Opaque },
                AlphaCutoff = vm.AlphaCutoff, DoubleSided = vm.DoubleSided,
                Unlit = preset == SurfacePreset.Unlit, Toon = vm.Shader == "MToon",
                Porosity = preset switch
                {
                    SurfacePreset.Metal or SurfacePreset.Glossy or SurfacePreset.Eye => 0f,
                    SurfacePreset.Leather => 0.35f,
                    SurfacePreset.Skin or SurfacePreset.Face => 0.4f,
                    SurfacePreset.Hair => 0.7f,
                    _ => 0.8f,
                },
            };
            if (om.Hidden) { list.Add(om); continue; }
            int max = Math.Clamp(settings.MaxTextureSize, 64, 8192);
            var tex = Image(vm.BaseColorTexture);
            var albedo = tex != null ? MaterialBuilder.Fit(tex, max) : RgbaImage.Solid(4, 4, 255, 255, 255, 255);
            var p = albedo.Pixels;
            var f = vm.BaseColor;
            for (int i = 0; i < p.Length; i += 4)
            {
                p[i] = ToByte(p[i] / 255f * f.X);
                p[i + 1] = ToByte(p[i + 1] / 255f * f.Y);
                p[i + 2] = ToByte(p[i + 2] / 255f * f.Z);
                p[i + 3] = ToByte(p[i + 3] / 255f * f.W);
            }
            om.Albedo = albedo;
            if (Image(vm.NormalTexture) is { } n) om.Normal = MaterialBuilder.Fit(n, max);
            var emissiveTex = om.Unlit ? null : Image(vm.EmissiveTexture);
            if (!om.Unlit && ms.Emissive > 0 && vm.Emissive != Vector3.Zero)
            {
                var e = emissiveTex != null ? MaterialBuilder.Fit(emissiveTex, max) : RgbaImage.Solid(4, 4, 255, 255, 255, 255);
                var ep = e.Pixels;
                for (int i = 0; i < ep.Length; i += 4)
                {
                    ep[i] = ToByte(ep[i] / 255f * vm.Emissive.X * ms.Emissive);
                    ep[i + 1] = ToByte(ep[i + 1] / 255f * vm.Emissive.Y * ms.Emissive);
                    ep[i + 2] = ToByte(ep[i + 2] / 255f * vm.Emissive.Z * ms.Emissive);
                    ep[i + 3] = 255;
                }
                om.Emissive = e;
            }
            list.Add(om);
        }
        if (list.Count == 0) list.Add(new OverlayMaterial { Name = "default" });
        return list;
    }

    private static byte ToByte(float v) => (byte)Math.Clamp((int)MathF.Round(v * 255f), 0, 255);
}
