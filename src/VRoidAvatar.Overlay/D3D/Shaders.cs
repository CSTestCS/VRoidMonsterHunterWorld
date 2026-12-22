namespace VRoidAvatar.Overlay.D3D;

/// <summary>
/// The avatar's shaders: GPU skinning, the game's sun and sky light (hemisphere ambient), PBR specular, an
/// optional toon edge for MToon materials, rim light, and the hunter's wetness (darker, glossier, more so on
/// cloth than on metal) and snow (white on upward-facing surfaces).
/// </summary>
internal static class Shaders
{
    public const string Source = @"
cbuffer Frame : register(b0)
{
    row_major float4x4 ViewProj;
    float4 SunDir;      // xyz: direction towards the sun, w: intensity
    float4 SunColor;
    float4 SkyColor;
    float4 GroundColor;
    float4 CameraPos;
    float4 Weather;     // x wet, y snow, z toon, w rim
    float4 Look;        // x brightness, y ambient, z gamma out (1 = encode), w unused
};

cbuffer Material : register(b1)
{
    float4 Surface;     // roughness, metal, sss, porosity
    float4 Flags;       // alpha mode (0 opaque, 1 mask, 2 blend), cutoff, unlit, has normal map
    float4 Flags2;      // toon, has emissive, double sided, unused
};

StructuredBuffer<row_major float4x4> Skin : register(t0);
Texture2D Albedo : register(t1);
Texture2D NormalMap : register(t2);
Texture2D Emissive : register(t3);
SamplerState Linear : register(s0);

struct VSIn
{
    float3 pos : POSITION;
    float3 nrm : NORMAL;
    float4 tan : TANGENT;
    float2 uv : TEXCOORD0;
    uint4 bones : BLENDINDICES;
    float4 weights : BLENDWEIGHT;
};

struct PSIn
{
    float4 pos : SV_Position;
    float3 world : TEXCOORD0;
    float3 nrm : TEXCOORD1;
    float4 tan : TEXCOORD2;
    float2 uv : TEXCOORD3;
};

PSIn VSMain(VSIn v)
{
    float4x4 m = Skin[v.bones.x] * v.weights.x + Skin[v.bones.y] * v.weights.y
               + Skin[v.bones.z] * v.weights.z + Skin[v.bones.w] * v.weights.w;
    PSIn o;
    float4 w = mul(float4(v.pos, 1), m);
    o.world = w.xyz;
    o.pos = mul(w, ViewProj);
    o.nrm = normalize(mul(v.nrm, (float3x3)m));
    o.tan = float4(normalize(mul(v.tan.xyz, (float3x3)m)), v.tan.w);
    o.uv = v.uv;
    return o;
}

float D_GGX(float nh, float a) { float a2 = a * a; float d = nh * nh * (a2 - 1) + 1; return a2 / (3.14159 * d * d + 1e-5); }

float4 PSMain(PSIn i, bool front : SV_IsFrontFace) : SV_Target
{
    float4 albedo = Albedo.Sample(Linear, i.uv);
    if (Flags.x == 1 && albedo.a < Flags.y) discard;
    if (Flags.x == 0) albedo.a = 1;

    float3 N = normalize(i.nrm);
    if (!front) N = -N;
    if (Flags.w > 0)
    {
        float3 T = normalize(i.tan.xyz - N * dot(N, i.tan.xyz));
        float3 B = cross(N, T) * (i.tan.w < 0 ? -1 : 1);
        float2 t = NormalMap.Sample(Linear, i.uv).xy * 2 - 1;   // OpenGL style (+Y), as VRM stores it
        float3 n = float3(t, sqrt(saturate(1 - dot(t, t))));
        N = normalize(T * n.x + B * n.y + N * n.z);
    }

    float rough = Surface.x, metal = Surface.y, sss = Surface.z, porosity = Surface.w;
    float wet = Weather.x, snow = Weather.y;
    // water: soaked surfaces darken, every surface gets a glossy film
    albedo.rgb *= lerp(1.0, 0.5, wet * porosity);
    rough = lerp(rough, 0.07, saturate(wet * 0.9));
    // snow: settles on surfaces facing up
    float up = saturate((N.y - (1 - snow * 1.4)) * 3) * snow;
    albedo.rgb = lerp(albedo.rgb, float3(0.9, 0.92, 0.95), up);
    rough = lerp(rough, 0.75, up);
    metal *= 1 - up;

    if (Flags.z > 0)
    {
        float3 c = albedo.rgb * Look.x;
        if (Look.z > 0) c = pow(saturate(c), 1 / 2.2);
        return float4(c, albedo.a);
    }

    float3 L = normalize(SunDir.xyz);
    float3 V = normalize(CameraPos.xyz - i.world);
    float3 H = normalize(L + V);
    float ndl = dot(N, L);
    float toon = Flags2.x * Weather.z;
    float diff = lerp(saturate(ndl), smoothstep(-0.02, 0.06, ndl), toon);
    diff = lerp(diff, saturate((ndl + 0.5) / 1.5), sss * 0.5);       // soft wrap for skin
    float nh = saturate(dot(N, H)), nv = saturate(dot(N, V));
    float a = max(rough * rough, 0.002);
    float3 f0 = lerp(float3(0.04, 0.04, 0.04), albedo.rgb, metal);
    float3 F = f0 + (1 - f0) * pow(1 - saturate(dot(H, V)), 5);
    float3 spec = D_GGX(nh, a) * F * 0.25 * saturate(ndl) / max(nv, 0.1);
    float3 sun = SunColor.rgb * SunDir.w;
    float3 ambient = lerp(GroundColor.rgb, SkyColor.rgb, N.y * 0.5 + 0.5) * Look.y;
    float3 rim = pow(1 - nv, 4) * Weather.w * SkyColor.rgb;
    float3 c = albedo.rgb * (1 - metal) * (diff * sun + ambient) + spec * sun + rim + ambient * f0 * 0.5;
    if (Flags2.y > 0) c += Emissive.Sample(Linear, i.uv).rgb;
    c *= Look.x;
    if (Look.z > 0) c = pow(saturate(c), 1 / 2.2);
    return float4(c, albedo.a);
}
";
}
