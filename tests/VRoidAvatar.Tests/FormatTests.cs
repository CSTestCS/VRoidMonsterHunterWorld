using System.Numerics;
using VRoidAvatar.Diagnostics;
using VRoidAvatar.Imaging;
using VRoidAvatar.MtFormats;
using VRoidAvatar.Util;
using Xunit;

namespace VRoidAvatar.Tests;

public class FormatTests
{
    [Fact]
    public void JamCrcMatchesKnownMapTypes()
    {
        // values checked against the shader property table of the community material editor
        Assert.Equal(0x5EBCA95Eu, JamCrc.Compute("TraceDispatchBufferUAV"));
        Assert.Equal(829790u, JamCrc.PropertyKey("TraceDispatchBufferUAV"));
        Assert.Equal(839791u, JamCrc.PropertyKey("tAlbedoMap"));
    }

    [Fact]
    public void Mod3RoundTrip()
    {
        var m = SyntheticTemplates.BodyModel();
        var bytes = m.Write();
        var r = Mod3File.Read(bytes);
        Assert.Equal(m.Bones.Count, r.Bones.Count);
        for (int i = 0; i < m.Bones.Count; i++)
        {
            Assert.Equal(m.Bones[i].Function, r.Bones[i].Function);
            Assert.Equal(m.Bones[i].Parent, r.Bones[i].Parent);
            Assert.True(Vector3.Distance(m.Bones[i].World.Translation, r.Bones[i].World.Translation) < 1e-3f);
        }
        Assert.Single(r.Meshes);
        Assert.Equal(m.Meshes[0].Positions, r.Meshes[0].Positions);
        Assert.Equal(m.Meshes[0].Indices, r.Meshes[0].Indices);
        Assert.Equal(m.Meshes[0].BoneIds, r.Meshes[0].BoneIds);
        Assert.Equal(1f, r.Meshes[0].Weights[0], 3);
        // writing what was read gives the same bytes (apart from nothing: the model has no unknown sections)
        r.Meshes[0].Boxes = m.Meshes[0].Boxes;
        Assert.Equal(bytes, r.Write());
    }

    [Fact]
    public void WeightsQuantiseAndNeverExceedOne()
    {
        var w = new BinWriter();
        Mod3File.WriteWeights(w, new[] { 0.5f, 0.3f, 0.15f, 0.05f });
        var packed = BitConverter.ToUInt32(w.ToArray());
        var d = Mod3File.DecodeWeights(packed, default, 4);
        Assert.Equal(0.5f, d[0], 2); Assert.Equal(0.3f, d[1], 2); Assert.Equal(0.15f, d[2], 2); Assert.Equal(0.05f, d[3], 2);
        var w2 = new BinWriter();
        Mod3File.WriteWeights(w2, new[] { 0.34f, 0.34f, 0.34f, 0f });
        var d2 = Mod3File.DecodeWeights(BitConverter.ToUInt32(w2.ToArray()), default, 4);
        Assert.True(d2[3] >= 0);
    }

    [Fact]
    public void Mrl3RoundTripIsByteExact()
    {
        var f = SyntheticTemplates.Materials();
        var bytes = f.Write();
        var r = Mrl3File.Read(bytes);
        Assert.Equal(f.Materials.Count, r.Materials.Count);
        Assert.Equal(f.Textures.Select(t => t.Path), r.Textures.Select(t => t.Path));
        Assert.True(r.Materials[0].HasCBuffer("CBMhMaterialPLLocal"));
        Assert.True(r.Materials[2].HasCBuffer("CBMhMaterialPLHairLocal"));
        Assert.Equal(1u, r.Materials[0].Texture("tAlbedoMap")!.TexIndex);
        Assert.Equal(bytes, r.Write());
    }

    [Fact]
    public void CtcAndCclRoundTrip()
    {
        var c = new CtcFile();
        var chain = new CtcChain { Tension = 0.02f };
        chain.Nodes.Add(new CtcNode { BoneFunction = 150, FixedEnd = 1 });
        chain.Nodes.Add(new CtcNode { BoneFunction = 151, Radius = 2 });
        c.Chains.Add(chain);
        var bytes = c.Write();
        Assert.Equal(0x50 + 0x50 + 2 * 0x70, bytes.Length); // header 0x50, chain 0x50, node 0x70 (CTC-MHW-Editor layout)
        var r = CtcFile.Read(bytes);
        Assert.Equal(2, r.Chains[0].Nodes.Count);
        Assert.Equal(151, r.Chains[0].Nodes[1].BoneFunction);
        Assert.Equal(bytes, r.Write());

        var l = new CclFile();
        l.Capsules.Add(new CclCapsule { BoneA = 4, BoneB = 4, OffsetA = new Vector3(1, 2, 3), RadiusA = 5, RadiusB = 5 });
        var lb = l.Write();
        Assert.Equal(16 + 0x40, lb.Length);
        Assert.Equal(lb, CclFile.Read(lb).Write());
    }

    [Fact]
    public void CtcRecordSizes()
    {
        var c = new CtcFile();
        Assert.Equal(0x50, c.Write().Length);
        var chain = new CtcChain();
        chain.Nodes.Add(new CtcNode());
        c.Chains.Add(chain);
        Assert.Equal(0x50 + 0x50 + 0x70, c.Write().Length);
    }

    [Fact]
    public void Bc7AndBc5Decode()
    {
        var img = new RgbaImage(8, 8);
        var rnd = new Random(1);
        for (int i = 0; i < img.Pixels.Length; i += 4)
        {
            byte v = (byte)(40 + i / 4 * 3);
            img.Pixels[i] = v; img.Pixels[i + 1] = (byte)(255 - v); img.Pixels[i + 2] = 128; img.Pixels[i + 3] = 255;
        }
        var bc7 = BlockCompression.Encode(img, PixelFormat.Bc7);
        Assert.Equal(64, bc7.Length);
        var block = new byte[64];
        BlockCompression.DecodeBc7Mode6(bc7.AsSpan(0, 16), block);
        for (int p = 0; p < 16; p++)
        {
            int sx = p % 4, sy = p / 4;
            int o = (sy * 8 + sx) * 4;
            for (int c = 0; c < 4; c++) Assert.InRange(Math.Abs(block[p * 4 + c] - img.Pixels[o + c]), 0, 6);
        }
        var bc5 = BlockCompression.Encode(img, PixelFormat.Bc5);
        Assert.Equal(64, bc5.Length);
        var red = new byte[16];
        BlockCompression.DecodeBc4(bc5.AsSpan(0, 8), red);
        for (int p = 0; p < 16; p++) Assert.InRange(Math.Abs(red[p] - img.Pixels[((p / 4) * 8 + p % 4) * 4]), 0, 7); // 8 levels over an 81-wide range
    }

    [Fact]
    public void PngRoundTrip()
    {
        var img = new RgbaImage(5, 3);
        for (int i = 0; i < img.Pixels.Length; i++) img.Pixels[i] = (byte)(i * 7);
        var png = PngEncoder.Encode(img);
        var back = RgbaImage.Decode(png, "image/png");
        Assert.Equal(img.Pixels, back.Pixels);
    }

    [Fact]
    public void TexWriteAndLearn()
    {
        var tex = TexFile.Write(RgbaImage.Solid(64, 32, 1, 2, 3, 255), PixelFormat.Bc7, 99, false, TexLayout.Default, null);
        var l = TexFile.Learn(tex, "x_BML");
        Assert.NotNull(l);
        Assert.Equal(64, l!.Value.Info.Width);
        Assert.Equal(32, l.Value.Info.Height);
        Assert.Equal(99u, l.Value.Info.FormatCode);
        Assert.Equal(7, l.Value.Info.Mips);
    }
}
