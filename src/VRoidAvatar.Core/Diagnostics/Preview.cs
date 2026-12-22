using System.Numerics;
using VRoidAvatar.Imaging;
using VRoidAvatar.MtFormats;

namespace VRoidAvatar.Diagnostics;

/// <summary>Renders a model's rest pose from the front and the side (flat shaded, skeleton dots) to check a fit.</summary>
public static class Preview
{
    public static RgbaImage Render(Mod3File m, int size = 512) => Render(
        m.Meshes.Select(p => (p.Positions, p.Indices.Select(i => (int)i).ToArray())),
        m.Bones.Select(b => (b.World.Translation, b.Function >= 150 && b.Function <= 246)), size);

    /// <summary>Renders triangle meshes and bone dots (blue = physics bones) from the front and the left.</summary>
    public static RgbaImage Render(IEnumerable<(Vector3[] Positions, int[] Indices)> meshes, IEnumerable<(Vector3 Position, bool Physics)> bones, int size = 512)
    {
        var meshList = meshes.ToList();
        var boneList = bones.ToList();
        var img = new RgbaImage(size * 2, size);
        for (int i = 0; i < img.Pixels.Length; i += 4) { img.Pixels[i] = 40; img.Pixels[i + 1] = 44; img.Pixels[i + 2] = 52; img.Pixels[i + 3] = 255; }
        var depth = new float[size * 2 * size];
        Array.Fill(depth, float.MinValue);

        var min = new Vector3(float.MaxValue); var max = new Vector3(float.MinValue);
        foreach (var (pos, _) in meshList) foreach (var p in pos) { min = Vector3.Min(min, p); max = Vector3.Max(max, p); }
        foreach (var (p, _) in boneList) { min = Vector3.Min(min, p); max = Vector3.Max(max, p); }
        float extent = MathF.Max(max.Y - min.Y, MathF.Max(max.X - min.X, max.Z - min.Z)) * 1.1f;
        var center = (min + max) * 0.5f;
        var light = Vector3.Normalize(new Vector3(0.4f, 0.6f, 1f));

        for (int view = 0; view < 2; view++)
        {
            // view 0: looking at the front (camera on +Z); view 1: from the hunter's left (camera on +X)
            Vector2 Project(Vector3 p, out float d)
            {
                var q = p - center;
                float sx = view == 0 ? -q.X : q.Z;
                d = view == 0 ? q.Z : q.X;
                return new Vector2(view * size + size / 2f + sx / extent * size, size / 2f - q.Y / extent * size);
            }
            var viewDir = view == 0 ? Vector3.UnitZ : Vector3.UnitX;
            foreach (var (positions, indices) in meshList)
                for (int i = 0; i + 2 < indices.Length; i += 3)
                {
                    var a = positions[indices[i]]; var b = positions[indices[i + 1]]; var c = positions[indices[i + 2]];
                    var n = Vector3.Cross(b - a, c - a);
                    if (n.LengthSquared() < 1e-12f) continue;
                    n = Vector3.Normalize(n);
                    float shade = 0.25f + 0.75f * MathF.Abs(Vector3.Dot(n, light));
                    bool front = Vector3.Dot(n, viewDir) >= 0;
                    if (!front) continue; // back-face culling, as the game does for single-sided materials
                    var pa = Project(a, out var da); var pb = Project(b, out var db); var pc = Project(c, out var dc);
                    byte r = (byte)(220 * shade), g = (byte)(200 * shade), bl = (byte)(180 * shade);
                    Fill(img, depth, view * size, size, pa, pb, pc, da, db, dc, r, g, bl);
                }
            foreach (var (bp, physics) in boneList)
            {
                var p = Project(bp, out _);
                Dot(img, (int)p.X, (int)p.Y, physics ? (byte)80 : (byte)255, physics ? (byte)200 : (byte)60, physics ? (byte)255 : (byte)60);
            }
        }
        return img;
    }

    private static void Dot(RgbaImage img, int x, int y, byte r, byte g, byte b)
    {
        for (int dy = -1; dy <= 1; dy++)
            for (int dx = -1; dx <= 1; dx++)
            {
                int px = x + dx, py = y + dy;
                if (px < 0 || py < 0 || px >= img.Width || py >= img.Height) continue;
                int o = (py * img.Width + px) * 4;
                img.Pixels[o] = r; img.Pixels[o + 1] = g; img.Pixels[o + 2] = b;
            }
    }

    private static void Fill(RgbaImage img, float[] depth, int x0, int w, Vector2 a, Vector2 b, Vector2 c, float da, float db, float dc, byte r, byte g, byte bl)
    {
        int minX = Math.Max(x0, (int)MathF.Floor(MathF.Min(a.X, MathF.Min(b.X, c.X))));
        int maxX = Math.Min(x0 + w - 1, (int)MathF.Ceiling(MathF.Max(a.X, MathF.Max(b.X, c.X))));
        int minY = Math.Max(0, (int)MathF.Floor(MathF.Min(a.Y, MathF.Min(b.Y, c.Y))));
        int maxY = Math.Min(img.Height - 1, (int)MathF.Ceiling(MathF.Max(a.Y, MathF.Max(b.Y, c.Y))));
        float area = (b.X - a.X) * (c.Y - a.Y) - (b.Y - a.Y) * (c.X - a.X);
        if (MathF.Abs(area) < 1e-6f) return;
        for (int y = minY; y <= maxY; y++)
            for (int x = minX; x <= maxX; x++)
            {
                float px = x + 0.5f, py = y + 0.5f;
                float w0 = ((b.X - px) * (c.Y - py) - (b.Y - py) * (c.X - px)) / area;
                float w1 = ((c.X - px) * (a.Y - py) - (c.Y - py) * (a.X - px)) / area;
                float w2 = 1 - w0 - w1;
                if (w0 < 0 || w1 < 0 || w2 < 0) continue;
                float d = w0 * da + w1 * db + w2 * dc;
                int idx = y * img.Width + x;
                if (d <= depth[idx]) continue;
                depth[idx] = d;
                img.Pixels[idx * 4] = r; img.Pixels[idx * 4 + 1] = g; img.Pixels[idx * 4 + 2] = bl;
            }
    }
}
