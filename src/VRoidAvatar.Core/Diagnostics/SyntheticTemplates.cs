using System.Numerics;
using VRoidAvatar.Conversion;
using VRoidAvatar.Imaging;
using VRoidAvatar.MtFormats;
using VRoidAvatar.Util;

namespace VRoidAvatar.Diagnostics;

/// <summary>
/// A stand-in for captured game files: a hunter-sized skeleton (game units, Y up, facing +Z) and materials
/// carrying the same constant buffer and texture slot names as the game's hunter materials. Used by the tests
/// and by the command line preview, never by the plugin. It is not game data; only the names and layout match.
/// </summary>
public static class SyntheticTemplates
{
    public const string BodyPath = @"pl\f_equip\pl001_0000\body\mod\f_body001_0000";

    public static TemplateStore Create(string? folder = null)
    {
        var store = new TemplateStore(folder);
        store.Put(BodyPath + ".mod3", BodyModel().Write());
        store.Put(BodyPath + ".mrl3", Materials().Write());
        var tex = TexFile.Write(RgbaImage.Solid(16, 16, 200, 200, 200, 255), PixelFormat.Bc7, TexFile.DefaultCodes[PixelFormat.Bc7].Srgb, false, TexLayout.Default, null);
        store.Put(@"pl\f_equip\pl001_0000\body\tex\f_body001_0000_BML.tex", tex);
        return store;
    }

    public static Dictionary<string, string> PlayerParts => new() { ["body"] = BodyPath };

    public static Mod3File BodyModel()
    {
        var m = new Mod3File();
        var bones = new List<(int F, int Parent, Vector3 Pos)>();
        void B(int f, int parentF, Vector3 world) => bones.Add((f, parentF, world));
        B(0, -1, Vector3.Zero);
        B(1, 0, new(0, 100, 0));
        B(13, 1, new(0, 97, 0));
        B(2, 1, new(0, 122, 0));
        B(3, 2, new(0, 143, 0));
        B(4, 3, new(0, 152, 0));
        foreach (var side in new[] { 1, -1 })
        {
            int o = side > 0 ? 0 : 4, lo = side > 0 ? 0 : 4, fo = side > 0 ? 0 : 17;
            float x = side;
            // A pose: arms 40 degrees below horizontal
            var sh = new Vector3(4 * x, 141, -1);
            var ua = new Vector3(15 * x, 140, -1);
            var dir = Vector3.Normalize(new Vector3(x * MathF.Cos(0.7f), -MathF.Sin(0.7f), 0));
            var fa = ua + dir * 27;
            var hand = fa + dir * 24;
            B(5 + o, 2, sh); B(6 + o, 5 + o, ua); B(7 + o, 6 + o, fa); B(8 + o, 7 + o, hand);
            var mid = hand + dir * 4;
            B(37 + fo, 8 + o, mid); B(38 + fo, 37 + fo, mid + dir * 4); B(39 + fo, 38 + fo, mid + dir * 7);
            B(34 + fo, 8 + o, mid + new Vector3(0, 0, 1.5f)); B(35 + fo, 34 + fo, mid + new Vector3(0, 0, 1.5f) + dir * 3.5f); B(36 + fo, 35 + fo, mid + new Vector3(0, 0, 1.5f) + dir * 6);
            B(31 + fo, 8 + o, hand + new Vector3(0, -1, 2.5f)); B(32 + fo, 31 + fo, hand + new Vector3(0, -1, 2.5f) + dir * 3); B(33 + fo, 32 + fo, hand + new Vector3(0, -1, 2.5f) + dir * 5.5f);
            B(14 + lo, 13, new(9 * x, 92, 0)); B(15 + lo, 14 + lo, new(9.5f * x, 50, 0)); B(16 + lo, 15 + lo, new(10 * x, 8, -1)); B(17 + lo, 16 + lo, new(10 * x, 1, 11));
        }
        B(150, 4, new(0, 160, -8)); // an armour physics bone (dropped by the converter)
        var index = new Dictionary<int, int>();
        foreach (var (f, pf, pos) in bones)
        {
            var parentPos = pf >= 0 ? bones.First(b => b.F == pf).Pos : Vector3.Zero;
            index[f] = m.Bones.Count;
            m.Bones.Add(new Mod3Bone
            {
                Function = (short)f,
                Parent = pf >= 0 ? (byte)index[pf] : (byte)255,
                Position = pos - parentPos,
                Length = (pos - parentPos).Length(),
                Local = Matrix4x4.CreateTranslation(pos - parentPos),
            });
        }
        m.RecomputeInverseWorld();
        m.RebuildBoneMap();
        m.Materials.Add("pl001_body");
        int waist = index[1];
        m.Meshes.Add(new Mod3MeshPart
        {
            Material = 0,
            Positions = new[] { new Vector3(0, 100, 5), new Vector3(5, 100, 5), new Vector3(0, 105, 5) },
            Normals = new[] { Vector3.UnitZ, Vector3.UnitZ, Vector3.UnitZ },
            Tangents = new[] { new Vector4(1, 0, 0, 1), new Vector4(1, 0, 0, 1), new Vector4(1, 0, 0, 1) },
            Uvs = new Vector2[3],
            BoneIds = Enumerable.Repeat((byte)waist, 12).ToArray(),
            Weights = new float[] { 1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0 },
            Indices = new ushort[] { 0, 1, 2 },
        });
        return m;
    }

    public static Mrl3Binding Bind(Mrl3ResourceKind kind, string name, uint tex = 0) => new()
    {
        KindByte = (byte)kind,
        MapType = (JamCrc.PropertyKey(name) << 12) | 0x123,
        TexIndex = tex,
    };

    public static Mrl3File Materials()
    {
        var f = new Mrl3File();
        string t = @"pl\f_equip\pl001_0000\body\tex\f_body001_0000";
        foreach (var s in new[] { "_BML", "_NM", "_RMT", "_EM", "_CMM" }) f.Textures.Add((Mrl3File.DefaultTextureType, new byte[12], t + s));
        f.Textures.Add((Mrl3File.DefaultTextureType, new byte[12], @"pl\hair\hair001\tex\hair001_A"));
        Mrl3Material Mat(string name, string cb, params Mrl3Binding[] tex)
        {
            var m = new Mrl3Material { NameHash = JamCrc.Compute(name), ShaderHash = 0x1234, Parameters = new byte[64] };
            m.Bindings.Add(Bind(Mrl3ResourceKind.CBuffer, "CBMhMaterialGlobal"));
            m.Bindings.Add(Bind(Mrl3ResourceKind.CBuffer, cb));
            m.Bindings.Add(Bind(Mrl3ResourceKind.Sampler, "SSEnvMap"));
            m.Bindings.AddRange(tex);
            return m;
        }
        var albedo = Bind(Mrl3ResourceKind.Texture, "tAlbedoMap", 1);
        f.Materials.Add(Mat("pl001_body", "CBMhMaterialPLLocal", albedo, Bind(Mrl3ResourceKind.Texture, "tNormalMap", 2),
            Bind(Mrl3ResourceKind.Texture, "tRMTMap", 3), Bind(Mrl3ResourceKind.Texture, "tEmissiveMap", 4)));
        f.Materials.Add(Mat("pl001_skin", "CBMhMaterialPLSkinLocal", albedo.Clone(), Bind(Mrl3ResourceKind.Texture, "tNormalMap", 2), Bind(Mrl3ResourceKind.Texture, "tRMTMap", 3)));
        f.Materials.Add(Mat("pl001_hair", "CBMhMaterialPLHairLocal__disclosure", albedo.Clone(), Bind(Mrl3ResourceKind.Texture, "tNormalMap", 2),
            Bind(Mrl3ResourceKind.Texture, "tAlphaMap", 6)));
        return f;
    }
}
