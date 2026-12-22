using System.Numerics;
using VRoidAvatar.Conversion;
using VRoidAvatar.Diagnostics;
using VRoidAvatar.Gltf;
using VRoidAvatar.MtFormats;
using VRoidAvatar.Util;
using Xunit;

namespace VRoidAvatar.Tests;

public class PipelineTests
{
    private static BuildResult Build(AvatarSettings? settings = null, byte[]? vrm = null) => AvatarBuilder.Build(new BuildRequest
    {
        Vrm = vrm ?? MiniVrm.Create(),
        AvatarKey = "Mini Avatar.vrm",
        Store = SyntheticTemplates.Create(),
        Settings = settings ?? new AvatarSettings(),
        PlayerParts = SyntheticTemplates.PlayerParts,
    });

    [Fact]
    public void MiniVrmLoads()
    {
        var vrm = VrmModel.Load(MiniVrm.Create());
        Assert.Equal(1, vrm.VrmVersion);
        Assert.Equal("Mini", vrm.Title);
        Assert.Single(vrm.Springs);
        Assert.Equal(3, vrm.Springs[0].Nodes.Count);
        Assert.True(vrm.Primitives[0].Positions.Length > 0);
    }

    [Fact]
    public void BuildsAllFiles()
    {
        var r = Build();
        Assert.Contains(@"vroid\mini_avatar\body.mod3", r.Files.Keys);
        Assert.Contains(@"vroid\mini_avatar\body.mrl3", r.Files.Keys);
        Assert.Contains(@"vroid\mini_avatar\body.ctc", r.Files.Keys);
        Assert.Contains(@"vroid\mini_avatar\body.ccl", r.Files.Keys);
        Assert.Contains(@"vroid\mini_avatar\empty.mod3", r.Files.Keys);
        Assert.Contains(@"vroid\mini_avatar\tex\vroid_00_BML.tex", r.Files.Keys);
        Assert.Equal(@"vroid\mini_avatar\body", r.PartModels["body"]);
        Assert.Equal(@"vroid\mini_avatar\empty", r.PartModels["helm"]);
        Assert.Equal(1, r.PhysicsChains);
    }

    [Fact]
    public void ModelKeepsTheHunterSkeleton()
    {
        var r = Build();
        var hunter = SyntheticTemplates.BodyModel();
        var m = Mod3File.Read(r.Files[@"vroid\mini_avatar\body.mod3"]);
        foreach (var hb in hunter.Bones.Where(b => b.Function < 150))
        {
            var b = m.ByFunction(hb.Function);
            Assert.NotNull(b);
            Assert.True(Vector3.Distance(hb.World.Translation, b!.World.Translation) < 1e-3f, $"bone {hb.Function} moved");
        }
        // the armour's own physics bone is gone, the avatar's hair bones were added in the physics range
        Assert.DoesNotContain(m.Bones, b => b.Function == 150 && Vector3.Distance(b.World.Translation, new Vector3(0, 160, -8)) < 1e-3f);
        Assert.Contains(m.Bones, b => b.Function >= 150 && b.Function <= 246);
        // every function id is unique and the bone map points at it
        Assert.Equal(m.Bones.Count, m.Bones.Select(b => b.Function).Distinct().Count());
        for (int i = 0; i < m.Bones.Count; i++) Assert.Equal(i, m.BoneMap[m.Bones[i].Function]);
    }

    [Fact]
    public void VerticesLandOnTheirHunterBones()
    {
        var r = Build();
        var m = Mod3File.Read(r.Files[@"vroid\mini_avatar\body.mod3"]);
        Assert.NotEmpty(m.Meshes);
        // each strip vertex sits on a joint; after the fit it must be near the hunter bone it is skinned to
        // (a joint quad is 3 cm wide in the VRM; the scale is about 1.1, so allow a few units)
        int checkedCount = 0;
        foreach (var part in m.Meshes)
            for (int v = 0; v < part.Positions.Length; v++)
            {
                var bone = m.Bones[part.BoneIds[v * 4]];
                if (bone.Function >= 150) continue;
                if (bone.Function is 1 or 13 or 2 or 0) continue; // torso joints share positions loosely
                float d = Vector3.Distance(part.Positions[v], bone.World.Translation);
                Assert.True(d < 6f, $"vertex {v} is {d} units from bone {bone.Function}");
                checkedCount++;
            }
        Assert.True(checkedCount > 20);
    }

    [Fact]
    public void LeftStaysLeft()
    {
        var r = Build();
        var m = Mod3File.Read(r.Files[@"vroid\mini_avatar\body.mod3"]);
        // vertices skinned to the hunter's left hand (function 8) must be on the hunter's left (+X here)
        var hand = m.Meshes.SelectMany(p => Enumerable.Range(0, p.Positions.Length).Where(v => m.Bones[p.BoneIds[v * 4]].Function == 8).Select(v => p.Positions[v])).ToList();
        Assert.NotEmpty(hand);
        Assert.All(hand, p => Assert.True(p.X > 20));
    }

    [Fact]
    public void MaterialsAreBorrowedFromTheGame()
    {
        var r = Build();
        var mrl = Mrl3File.Read(r.Files[@"vroid\mini_avatar\body.mrl3"]);
        var model = Mod3File.Read(r.Files[@"vroid\mini_avatar\body.mod3"]);
        Assert.Equal(model.Materials.Count, mrl.Materials.Count);
        var mat = mrl.Materials[0];
        Assert.Equal(JamCrc.Compute(model.Materials[0]), mat.NameHash);
        // a skin material: the game's PL skin shader (which reads the global wet/snow parameters)
        Assert.True(mat.HasCBuffer("CBMhMaterialPLSkinLocal"));
        Assert.True(mat.HasCBuffer("CBMhMaterialGlobal"));
        Assert.Equal(@"vroid\mini_avatar\tex\vroid_00_BML", mrl.TexturePath(mat.Texture("tAlbedoMap")!.TexIndex));
        Assert.Equal(@"vroid\mini_avatar\tex\vroid_00_NM", mrl.TexturePath(mat.Texture("tNormalMap")!.TexIndex));
        Assert.Equal(@"vroid\mini_avatar\tex\vroid_00_RMT", mrl.TexturePath(mat.Texture("tRMTMap")!.TexIndex));
    }

    [Fact]
    public void PresetOverrideChangesTemplate()
    {
        var s = new AvatarSettings();
        s.MaterialFor("Mini Avatar.vrm", "N00_000_00_Body_00_SKIN").Preset = SurfacePreset.Leather;
        var r = Build(s);
        var mrl = Mrl3File.Read(r.Files[@"vroid\mini_avatar\body.mrl3"]);
        Assert.True(mrl.Materials[0].HasCBuffer("CBMhMaterialPLLocal"));
        Assert.NotNull(mrl.Materials[0].Texture("tEmissiveMap"));
    }

    [Fact]
    public void PhysicsChainUsesNewBones()
    {
        var r = Build();
        var ctc = CtcFile.Read(r.Files[@"vroid\mini_avatar\body.ctc"]);
        var model = Mod3File.Read(r.Files[@"vroid\mini_avatar\body.mod3"]);
        var chain = Assert.Single(ctc.Chains);
        Assert.Equal(1, chain.Nodes[0].FixedEnd);
        Assert.All(chain.Nodes, n => Assert.NotNull(model.ByFunction(n.BoneFunction)));
        Assert.All(chain.Nodes, n => Assert.InRange(n.BoneFunction, 150, 246));
        // the chain hangs from the head
        var first = model.ByFunction(chain.Nodes[0].BoneFunction)!;
        Assert.Equal(4, model.Bones[first.Parent].Function);
        var ccl = CclFile.Read(r.Files[@"vroid\mini_avatar\body.ccl"]);
        Assert.Equal(4, Assert.Single(ccl.Capsules).BoneA);
    }

    [Fact]
    public void PhysicsCanBeDisabled()
    {
        var s = new AvatarSettings();
        s.Physics.Enabled = false;
        var r = Build(s);
        Assert.Empty(CtcFile.Read(r.Files[@"vroid\mini_avatar\body.ctc"]).Chains);
        var model = Mod3File.Read(r.Files[@"vroid\mini_avatar\body.mod3"]);
        Assert.DoesNotContain(model.Bones, b => b.Function >= 150 && b.Function <= 246);
    }

    [Fact]
    public void EmptyModelIsValid()
    {
        var r = Build();
        var m = Mod3File.Read(r.Files[@"vroid\mini_avatar\empty.mod3"]);
        var part = Assert.Single(m.Meshes);
        Assert.Equal(3, part.Indices.Length);
    }

    [Fact]
    public void SettingsRoundTrip()
    {
        var s = new AvatarSettings { Avatar = "a.vrm", HeadScale = 0.9f };
        s.MaterialFor("a.vrm", "Hair").Preset = SurfacePreset.Fur;
        var path = Path.Combine(Path.GetTempPath(), $"vroid-settings-{Guid.NewGuid():N}.json");
        try
        {
            s.Save(path);
            var back = AvatarSettings.Load(path);
            Assert.Equal("a.vrm", back.Avatar);
            Assert.Equal(0.9f, back.HeadScale);
            Assert.Equal(SurfacePreset.Fur, back.Materials["a.vrm|Hair"].Preset);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void EquipPathsAreRecognised()
    {
        Assert.Equal("body", TemplateStore.EquipPart(@"pl\f_equip\pl001_0000\body\mod\f_body001_0000"));
        Assert.Equal("helm", TemplateStore.EquipPart(@"pl\m_equip\pl123_0001\helm\mod\m_helm123_0001"));
        Assert.Null(TemplateStore.EquipPart(@"pl\f_face\face001\mod\f_face001"));
    }

    [Fact]
    public void RealVrmSampleIfAvailable()
    {
        var path = Environment.GetEnvironmentVariable("VRM_SAMPLE");
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;
        var r = Build(vrm: File.ReadAllBytes(path));
        Assert.True(r.Vertices > 1000);
        var m = Mod3File.Read(r.Files.First(f => f.Key.EndsWith("body.mod3")).Value);
        Assert.Equal(r.Vertices, m.Meshes.Sum(p => p.Positions.Length));
    }
}
