using System.Numerics;
using VRoidAvatar.Animation;
using VRoidAvatar.Conversion;
using VRoidAvatar.Diagnostics;
using VRoidAvatar.Gltf;
using VRoidAvatar.MtFormats;
using VRoidAvatar.Util;
using Xunit;

namespace VRoidAvatar.Tests;

/// <summary>A hunter skeleton that can be posed (forward kinematics by bone function id).</summary>
internal sealed class TestHunter
{
    public readonly HunterSkeleton Skeleton;
    public readonly HunterPose Rest;

    public TestHunter(Func<int, Quaternion>? frame = null)
    {
        Skeleton = HunterSkeleton.Merge(new[] { SyntheticTemplates.BodyModel() });
        if (frame != null)
            foreach (var b in Skeleton.Bones)
            {
                // the same positions with arbitrary joint orientations (the game's joints are not axis aligned)
                var m = Matrix4x4.CreateFromQuaternion(frame(b.Function));
                m.Translation = b.World.Translation;
                b.World = m;
            }
        Rest = HunterPose.FromSkeleton(Skeleton);
    }

    /// <summary>Rotates bones (world-space delta about their joint) and carries their descendants along.</summary>
    public HunterPose Pose(params (int Function, Quaternion Delta)[] rotations)
    {
        var pose = Rest.Clone();
        foreach (var (f, delta) in rotations)
        {
            var pivot = pose.Position[f];
            foreach (var b in Skeleton.Bones)
            {
                if (!IsSelfOrDescendant(b.Function, f)) continue;
                pose.Set(b.Function, Quaternion.Concatenate(pose.Rotation[b.Function], delta),
                    pivot + Vector3.Transform(pose.Position[b.Function] - pivot, delta));
            }
        }
        return pose;
    }

    public HunterPose Translate(int function, Vector3 by)
    {
        var pose = Rest.Clone();
        foreach (var b in Skeleton.Bones)
            if (IsSelfOrDescendant(b.Function, function)) pose.Set(b.Function, pose.Rotation[b.Function], pose.Position[b.Function] + by);
        return pose;
    }

    private bool IsSelfOrDescendant(int function, int ancestor)
    {
        int i = Skeleton.IndexOf(function);
        while (i >= 0)
        {
            if (Skeleton.Bones[i].Function == ancestor) return true;
            i = Skeleton.Bones[i].Parent;
        }
        return false;
    }
}

public class RigTests
{
    private static AvatarRig Rig(TestHunter? hunter = null, RigOptions? options = null, byte[]? vrm = null) =>
        new(VrmModel.Load(vrm ?? MiniVrm.Create()), (hunter ?? new TestHunter()).Rest, options);

    private static Vector3 BonePos(AvatarRig rig, Vector3[] pos, string humanoid) => pos[rig.Bones.First(b => b.Humanoid == humanoid).Index];

    private static (Quaternion[] R, Vector3[] P) Pose(AvatarRig rig, HunterPose pose)
    {
        var r = new Quaternion[rig.Bones.Count];
        var p = new Vector3[rig.Bones.Count];
        rig.Pose(pose, r, p);
        return (r, p);
    }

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
    public void ScaledUniformlyToTheHuntersHeight()
    {
        var hunter = new TestHunter();
        var rig = Rig(hunter);
        // head above the feet: the same as the hunter's
        var rest = rig.Bones.ToDictionary(b => b.Humanoid ?? b.Name, b => b.RestPosition);
        float avatarHead = rest["head"].Y - (rest["leftFoot"].Y + rest["rightFoot"].Y) / 2;
        float hunterHead = hunter.Rest.Position[4].Y - (hunter.Rest.Position[16].Y + hunter.Rest.Position[20].Y) / 2;
        Assert.Equal(hunterHead, avatarHead, 2);
        // one scale for everything: the avatar's arm/leg ratio is its own, not the hunter's
        var vrm = VrmModel.Load(MiniVrm.Create());
        float vrmArm = Vector3.Distance(vrm.Nodes[vrm.Bone("leftUpperArm")].WorldPosition, vrm.Nodes[vrm.Bone("leftLowerArm")].WorldPosition);
        float vrmLeg = Vector3.Distance(vrm.Nodes[vrm.Bone("leftUpperLeg")].WorldPosition, vrm.Nodes[vrm.Bone("leftLowerLeg")].WorldPosition);
        float arm = Vector3.Distance(rest["leftUpperArm"], rest["leftLowerArm"]);
        float leg = Vector3.Distance(rest["leftUpperLeg"], rest["leftLowerLeg"]);
        Assert.Equal(vrmArm * rig.Scale, arm, 2);
        Assert.Equal(vrmLeg * rig.Scale, leg, 2);
        Assert.Equal(vrmArm / vrmLeg, arm / leg, 3);
    }

    [Fact]
    public void SizeOptionScalesTheWholeAvatar()
    {
        var a = Rig();
        var b = Rig(options: new RigOptions { SizeScale = 0.8f });
        Assert.Equal(a.Scale * 0.8f, b.Scale, 3);
    }

    [Fact]
    public void HunterRestPosePointsTheLimbsLikeTheHunter()
    {
        // the VRM is in a T pose, the hunter in an A pose: at the hunter's rest pose the avatar's arms hang the same way
        var hunter = new TestHunter();
        var rig = Rig(hunter);
        var (_, p) = Pose(rig, hunter.Rest);
        var avatarArm = Vector3.Normalize(BonePos(rig, p, "leftLowerArm") - BonePos(rig, p, "leftUpperArm"));
        var hunterArm = Vector3.Normalize(hunter.Rest.Position[7] - hunter.Rest.Position[6]);
        Assert.True(Vector3.Dot(avatarArm, hunterArm) > 0.999f, $"{avatarArm} vs {hunterArm}");
        // ...while keeping its own arm length
        float len = Vector3.Distance(BonePos(rig, p, "leftLowerArm"), BonePos(rig, p, "leftUpperArm"));
        float own = Vector3.Distance(rig.Bones.First(b => b.Humanoid == "leftLowerArm").RestPosition, rig.Bones.First(b => b.Humanoid == "leftUpperArm").RestPosition);
        Assert.Equal(own, len, 3);
    }

    [Fact]
    public void LeftStaysLeft()
    {
        var hunter = new TestHunter();
        var rig = Rig(hunter);
        var (_, p) = Pose(rig, hunter.Rest);
        Assert.True(BonePos(rig, p, "leftHand").X > 10, "the avatar's left hand is on the hunter's left (+X)");
        Assert.True(BonePos(rig, p, "rightHand").X < -10);
        Assert.False(rig.SidesSwapped);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void HunterRotationsTransfer(bool oddJointFrames)
    {
        // raise the hunter's left arm and bend its right knee; the avatar does the same
        var rnd = new Random(7);
        var hunter = oddJointFrames
            ? new TestHunter(_ => Quaternion.Normalize(new Quaternion((float)rnd.NextDouble() - 0.5f, (float)rnd.NextDouble() - 0.5f, (float)rnd.NextDouble() - 0.5f, (float)rnd.NextDouble())))
            : new TestHunter();
        var rig = Rig(hunter);
        var raise = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, 1.2f);
        var bend = Quaternion.CreateFromAxisAngle(Vector3.UnitX, 1.0f);
        var pose = hunter.Pose((6, raise), (19, bend));
        var (_, p) = Pose(rig, pose);
        foreach (var (a, b, fa, fb) in new[] { ("leftUpperArm", "leftLowerArm", 6, 7), ("leftLowerArm", "leftHand", 7, 8), ("rightLowerLeg", "rightFoot", 19, 20) })
        {
            var avatarDir = Vector3.Normalize(BonePos(rig, p, b) - BonePos(rig, p, a));
            var hunterDir = Vector3.Normalize(pose.Position[fb] - pose.Position[fa]);
            Assert.True(Vector3.Dot(avatarDir, hunterDir) > 0.999f, $"{a}: {avatarDir} vs {hunterDir}");
        }
    }

    [Fact]
    public void HipsMoveByTheLegRatio()
    {
        var hunter = new TestHunter();
        var rig = Rig(hunter);
        var (_, rest) = Pose(rig, hunter.Rest);
        var (_, crouch) = Pose(rig, hunter.Translate(13, new Vector3(0, -20, 0)));
        float drop = BonePos(rig, rest, "hips").Y - BonePos(rig, crouch, "hips").Y;
        Assert.Equal(20 * rig.HipRatio, drop, 3);
        Assert.InRange(rig.HipRatio, 0.5f, 2f);
    }

    [Fact]
    public void SpringBonesSwingInTheWind()
    {
        var hunter = new TestHunter();
        var rig = Rig(hunter);
        var springs = new SpringBones(rig);
        Assert.Equal(2, springs.JointCount);
        var r = new Quaternion[rig.Bones.Count];
        var p = new Vector3[rig.Bones.Count];
        var tip = rig.Bones.First(b => b.Name == "hair3").Index;
        rig.Pose(hunter.Rest, r, p);
        float restTip = p[tip].X;
        // a steady wind towards the hunter's left, no stiffness: the hair swings to the left
        var s = new SpringSettings { Wind = 20, Stiffness = 0, Drag = 1 };
        for (int i = 0; i < 120; i++)
        {
            rig.Pose(hunter.Rest, r, p);
            springs.Update(r, p, Quaternion.Identity, Vector3.Zero, 1, 1 / 60f, s, Vector3.UnitX);
        }
        Assert.True(p[tip].X > restTip + 1, $"tip {p[tip].X} vs rest {restTip}");
        // chain lengths are kept
        var hair1 = rig.Bones.First(b => b.Name == "hair1").Index;
        var hair2 = rig.Bones.First(b => b.Name == "hair2").Index;
        float restLen = Vector3.Distance(rig.Bones[hair1].RestPosition, rig.Bones[hair2].RestPosition);
        Assert.Equal(restLen, Vector3.Distance(p[hair1], p[hair2]), 2);
    }

    [Fact]
    public void SpringChainsAreThinnedToFitTheBoneLimit()
    {
        var full = Rig();
        var thin = Rig(options: new RigOptions { MaxBones = full.Bones.Count - 1 });
        Assert.True(thin.Bones.Count < full.Bones.Count);
        // every node still skins to a bone
        Assert.All(thin.NodeBone, b => Assert.InRange(b, 0, thin.Bones.Count - 1));
    }

    [Fact]
    public void SkinningAtRestReproducesTheMesh()
    {
        var rig = Rig();
        var mesh = AvatarMesh.Build(rig);
        var inv = rig.InverseBind();
        var skin = new Matrix4x4[rig.Bones.Count];
        for (int i = 0; i < skin.Length; i++) skin[i] = inv[i] * AvatarRig.Compose(rig.Bones[i].RestRotation, rig.Bones[i].RestPosition);
        var sm = mesh.Submeshes[0];
        var p = new Vector3[sm.Positions.Length];
        var n = new Vector3[sm.Positions.Length];
        AvatarMesh.Skin(sm, skin, p, n);
        for (int v = 0; v < p.Length; v++) Assert.True(Vector3.Distance(p[v], sm.Positions[v]) < 1e-3f);
    }
}

public class NativeModelTests
{
    private static NativeBuildResult Build(AvatarSettings? settings = null, byte[]? vrm = null) => NativeModelBuilder.Build(new NativeBuildRequest
    {
        Vrm = vrm ?? MiniVrm.Create(),
        AvatarKey = "Mini Avatar.vrm",
        Store = SyntheticTemplates.Create(),
        Settings = settings ?? new AvatarSettings(),
    });

    [Fact]
    public void BuildsModelMaterialsAndTextures()
    {
        var r = Build();
        Assert.Equal(@"vroid\mini_avatar\avatar", r.ModelPath);
        Assert.Contains(@"vroid\mini_avatar\avatar.mod3", r.Files.Keys);
        Assert.Contains(@"vroid\mini_avatar\avatar.mrl3", r.Files.Keys);
        Assert.Contains(@"vroid\mini_avatar\tex\vroid_00_BML.tex", r.Files.Keys);
        // no file of the game is replaced: everything is under the mod's own folder
        Assert.All(r.Files.Keys, k => Assert.StartsWith(@"vroid\", k));
    }

    [Fact]
    public void ModelHasTheAvatarsOwnSkeleton()
    {
        var r = Build();
        var m = Mod3File.Read(r.Files[@"vroid\mini_avatar\avatar.mod3"]);
        var rig = r.Rig!;
        Assert.Equal(rig.Bones.Count, m.Bones.Count);
        for (int i = 0; i < m.Bones.Count; i++)
        {
            Assert.True(Vector3.Distance(m.Bones[i].World.Translation, rig.Bones[i].RestPosition) < 1e-2f, $"bone {i}");
            Assert.Equal(rig.Bones[i].Parent, m.Bones[i].Parent == 255 ? -1 : m.Bones[i].Parent);
        }
        // humanoid bones carry the hunter's bone ids, all ids unique and mapped
        Assert.Equal(6, m.Bones[rig.Bones.First(b => b.Humanoid == "leftUpperArm").Index].Function);
        Assert.Equal(m.Bones.Count, m.Bones.Select(b => b.Function).Distinct().Count());
        for (int i = 0; i < m.Bones.Count; i++) Assert.Equal(i, m.BoneMap[m.Bones[i].Function]);
    }

    [Fact]
    public void VerticesAreSkinnedToTheirOwnBones()
    {
        var r = Build();
        var m = Mod3File.Read(r.Files[@"vroid\mini_avatar\avatar.mod3"]);
        var rig = r.Rig!;
        int checkedCount = 0;
        foreach (var part in m.Meshes)
            for (int v = 0; v < part.Positions.Length; v++)
            {
                // each strip vertex of the mini VRM sits on the joint it is weighted to
                var bone = rig.Bones[part.BoneIds[v * 4]];
                float d = Vector3.Distance(part.Positions[v], bone.RestPosition);
                Assert.True(d < 4f, $"vertex {v} is {d} units from {bone.Name}");
                checkedCount++;
            }
        Assert.True(checkedCount > 20);
    }

    [Fact]
    public void MaterialsAreBorrowedFromTheGame()
    {
        var r = Build();
        var mrl = Mrl3File.Read(r.Files[@"vroid\mini_avatar\avatar.mrl3"]);
        var model = Mod3File.Read(r.Files[@"vroid\mini_avatar\avatar.mod3"]);
        Assert.Equal(model.Materials.Count, mrl.Materials.Count);
        var mat = mrl.Materials[0];
        Assert.Equal(JamCrc.Compute(model.Materials[0]), mat.NameHash);
        // a skin material: the game's PL skin shader (which reads the global wet/snow parameters)
        Assert.True(mat.HasCBuffer("CBMhMaterialPLSkinLocal"));
        Assert.True(mat.HasCBuffer("CBMhMaterialGlobal"));
        Assert.Equal(@"vroid\mini_avatar\tex\vroid_00_BML", mrl.TexturePath(mat.Texture("tAlbedoMap")!.TexIndex));
        Assert.Equal(@"vroid\mini_avatar\tex\vroid_00_NM", mrl.TexturePath(mat.Texture("tNormalMap")!.TexIndex));
    }

    [Fact]
    public void PresetOverrideChangesTemplate()
    {
        var s = new AvatarSettings();
        s.MaterialFor("Mini Avatar.vrm", "N00_000_00_Body_00_SKIN").Preset = SurfacePreset.Leather;
        var r = Build(s);
        var mrl = Mrl3File.Read(r.Files[@"vroid\mini_avatar\avatar.mrl3"]);
        Assert.True(mrl.Materials[0].HasCBuffer("CBMhMaterialPLLocal"));
    }

    [Fact]
    public void FailsClearlyWithoutCapturedHunterFiles()
    {
        var e = Assert.Throws<InvalidDataException>(() => NativeModelBuilder.Build(new NativeBuildRequest { Vrm = MiniVrm.Create(), Store = new TemplateStore() }));
        Assert.Contains("captured", e.Message);
    }
}

public class OverlayTests
{
    [Fact]
    public void MaterialsArePrepared()
    {
        var vrm = VrmModel.Load(MiniVrm.Create());
        var mats = OverlayMaterials.Build(vrm, new AvatarSettings(), "Mini Avatar.vrm");
        Assert.Equal(vrm.Materials.Count, mats.Count);
        var m = mats[0];
        Assert.Equal(SurfacePreset.Skin, m.Preset);
        Assert.True(m.Albedo.Width >= 4);
        Assert.InRange(m.Porosity, 0.01f, 1f);
    }

    [Fact]
    public void HiddenPresetDropsTheMesh()
    {
        var vrm = VrmModel.Load(MiniVrm.Create());
        var s = new AvatarSettings();
        s.MaterialFor("Mini Avatar.vrm", vrm.Materials[0].Name).Preset = SurfacePreset.Hidden;
        var mats = OverlayMaterials.Build(vrm, s, "Mini Avatar.vrm");
        var rig = new AvatarRig(vrm, new TestHunter().Rest);
        var mesh = AvatarMesh.Build(rig, i => mats[i].Hidden);
        Assert.Empty(mesh.Submeshes);
    }
}

public class SettingsTests
{
    [Fact]
    public void SettingsRoundTrip()
    {
        var s = new AvatarSettings { Avatar = "a.vrm", SizeScale = 0.9f };
        s.MaterialFor("a.vrm", "Hair").Preset = SurfacePreset.Fur;
        s.Lighting.DepthMode = "Reversed";
        s.Weather.ExtraSnow = 0.5f;
        var path = Path.Combine(Path.GetTempPath(), $"vroid-settings-{Guid.NewGuid():N}.json");
        try
        {
            s.Save(path);
            var back = AvatarSettings.Load(path);
            Assert.Equal("a.vrm", back.Avatar);
            Assert.Equal(0.9f, back.SizeScale);
            Assert.Equal(SurfacePreset.Fur, back.Materials["a.vrm|Hair"].Preset);
            Assert.Equal("Reversed", back.Lighting.DepthMode);
            Assert.Equal(0.5f, back.Weather.ExtraSnow);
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
        var data = File.ReadAllBytes(path);
        var r = NativeModelBuilder.Build(new NativeBuildRequest { Vrm = data, AvatarKey = "sample.vrm", Store = SyntheticTemplates.Create(), Settings = new AvatarSettings() });
        Assert.True(r.Vertices > 1000);
        Assert.True(r.Bones <= NativeModelBuilder.MaxBones);
        var m = Mod3File.Read(r.Files.First(f => f.Key.EndsWith("avatar.mod3")).Value);
        Assert.Equal(r.Vertices, m.Meshes.Sum(p => p.Positions.Length));
        // the custom renderer has no bone limit
        var vrm = VrmModel.Load(data);
        var rig = new AvatarRig(vrm, new TestHunter().Rest);
        Assert.True(rig.Bones.Count >= r.Bones);
        var springs = new SpringBones(rig);
        Assert.True(springs.JointCount > 0);
    }
}

public class WindingTests
{
    private static Mod3File Grid(bool reversed)
    {
        // a 12x12 grid in the XY plane, normals +Z, wound counter-clockwise seen from +Z unless reversed
        var part = new Mod3MeshPart();
        var pos = new List<Vector3>(); var idx = new List<ushort>();
        for (int y = 0; y < 12; y++) for (int x = 0; x < 12; x++) pos.Add(new Vector3(x, y, 0));
        for (int y = 0; y < 11; y++) for (int x = 0; x < 11; x++)
        {
            ushort a = (ushort)(y * 12 + x), b = (ushort)(a + 1), c = (ushort)(a + 12);
            if (reversed) { idx.Add(a); idx.Add(c); idx.Add(b); } else { idx.Add(a); idx.Add(b); idx.Add(c); }
        }
        part.Positions = pos.ToArray();
        part.Normals = pos.Select(_ => Vector3.UnitZ).ToArray();
        part.Indices = idx.ToArray();
        var m = new Mod3File();
        m.Meshes.Add(part);
        return m;
    }

    [Fact]
    public void WindingIsTakenFromTheHuntersModel()
    {
        Assert.False(NativeModelBuilder.GameWinding(Grid(false)).Flip);
        Assert.True(NativeModelBuilder.GameWinding(Grid(true)).Flip);
        Assert.False(NativeModelBuilder.GameWinding(new Mod3File()).Flip);
    }

    [Fact]
    public void BackFacesSitInsideAndFaceInward()
    {
        var sm = new AvatarSubmesh
        {
            DoubleSided = true,
            Positions = new[] { Vector3.Zero, Vector3.UnitX, Vector3.UnitY },
            Normals = new[] { Vector3.UnitZ, Vector3.UnitZ, Vector3.UnitZ },
            Tangents = new[] { new Vector4(1, 0, 0, 1), new Vector4(1, 0, 0, 1), new Vector4(1, 0, 0, 1) },
            Uvs = new Vector2[3], Bones = new int[12], Weights = Enumerable.Repeat(0.25f, 12).ToArray(),
            Indices = new[] { 0, 1, 2 },
        };
        foreach (bool flip in new[] { false, true })
        {
            var part = NativeModelBuilder.Split(sm, flip).Single();
            Assert.Equal(6, part.Positions.Length);
            Assert.Equal(6, part.Indices.Length);
            for (int t = 0; t < 2; t++)
            {
                var p = part.Indices.Skip(t * 3).Take(3).Select(i => part.Positions[i]).ToArray();
                var n = part.Normals[part.Indices[t * 3]];
                var face = Vector3.Cross(p[1] - p[0], p[2] - p[0]);
                // the corner order agrees with the normal unless flipped, for front and back alike
                Assert.Equal(!flip, Vector3.Dot(face, n) > 0);
                if (n.Z < 0) Assert.All(p, q => Assert.Equal(-NativeModelBuilder.BackFaceInset, q.Z, 4));
            }
        }
    }
}

public class ArmourTextureTests
{
    [Xunit.Fact]
    public void ArmourOwnTexturesAreRecognised()
    {
        const string mrl = @"pl\f_equip\pl002_0000\body\mod\f_body002_0000.mrl3";
        Xunit.Assert.True(VRoidAvatar.Conversion.MaterialBuilder.ArmourOwn(@"pl\f_equip\pl002_0000\body\tex\f_body002_0000_FM", mrl));
        Xunit.Assert.False(VRoidAvatar.Conversion.MaterialBuilder.ArmourOwn(@"pl\common_tex\wet_NM", mrl));
        Xunit.Assert.False(VRoidAvatar.Conversion.MaterialBuilder.ArmourOwn(@"pl\f_equip\pl003_0000\body\tex\f_body003_0000_FM", mrl));
    }
}

public class WetParamTests
{
    [Xunit.Fact]
    public void FindsTheArmourBufferAfterTheGlobalOne()
    {
        var p = new byte[32 + 336];
        void F(int at, float v) => System.Buffers.Binary.BinaryPrimitives.WriteSingleLittleEndian(p.AsSpan(at), v);
        void U(int at, uint v) => System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(at), v);
        // CBMhMaterialGlobal: wet blend, wet roughness, custom lighting, mask, hidden surface intensity
        F(0, 0.5f); F(4, 0.2f); U(8, 0); U(12, 0xFFFFFFFF); F(16, 1f);
        int b = 32;
        for (int i = 0; i < 4; i++) F(b + i * 4, 1f);
        F(b + 32, 0.8f); F(b + 36, 0.5f); F(b + 160, 1f);
        Xunit.Assert.Equal(32, VRoidAvatar.Conversion.WetParam.FindBlock(p, false));
    }
}
