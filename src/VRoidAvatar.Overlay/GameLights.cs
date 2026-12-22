using System.Numerics;
using SharpPluginLoader.Core;
using VRoidAvatar.Game;

namespace VRoidAvatar.Overlay;

/// <summary>
/// The game's sun (the primary InfiniteLight unit: InfiniteData mDir / mColor / mIntensity) and sky light
/// (HemiSphereLight: HemiSphereData sky colour mColor, ground colour mRevColor), read through the engine's
/// type information. Read-only.
/// </summary>
internal sealed class GameLights
{
    public bool SunFound { get; private set; }
    public bool SkyFound { get; private set; }
    public Vector3 SunDir = Vector3.Normalize(new Vector3(0.3f, 0.8f, 0.4f));
    public Vector3 SunColor = Vector3.One;
    public float SunIntensity = 1;
    public Vector3 SkyColor = new(0.55f, 0.6f, 0.7f), GroundColor = new(0.3f, 0.27f, 0.24f);
    public string Status = "not searched";
    private Unit? _sun, _sky;
    private DateTime _nextScan = DateTime.MinValue;

    public void Update()
    {
        if (DateTime.Now >= _nextScan) { _nextScan = DateTime.Now.AddSeconds(3); Scan(); }
        SunFound = _sun != null && ReadSun(_sun);
        SkyFound = _sky != null && ReadSky(_sky);
        Status = $"sun {(SunFound ? "found" : "not found")}, sky light {(SkyFound ? "found" : "not found")}";
    }

    private void Scan()
    {
        Unit? sun = null, sky = null;
        int sunPriority = int.MinValue;
        try
        {
            for (int line = 0; line < UnitManager.LineCount; line++)
            {
                var ml = UnitManager.GetLine(line);
                if (ml == null) continue;
                int guard = 0;
                foreach (var u in ml.Units)
                {
                    if (guard++ > 4096) break;
                    string cls = Reflect.ClassName(u);
                    if (cls.EndsWith("InfiniteLight"))
                    {
                        if (!u.Draw && !u.Move) continue;
                        int prio = (Reflect.Find(u, "mPrimary") is { Offset: >= 0 } pp && u.Get<bool>((nint)pp.Offset) ? 1000 : 0)
                                   + (Reflect.Find(u, "mPriority") is { Offset: >= 0 } pr ? u.Get<ushort>((nint)pr.Offset) : 0);
                        if (prio > sunPriority) { sun = u; sunPriority = prio; }
                    }
                    else if (cls == "HemiSphereLight" && sky == null) sky = u;
                }
            }
        }
        catch (Exception e) { Status = "light search failed: " + e.Message; }
        _sun = sun;
        _sky = sky;
    }

    private static bool ReadVector(MtObject o, string name, out Vector3 v)
    {
        v = default;
        var p = Reflect.Find(o, name);
        if (p == null || p.Offset < 0) return false;
        v = o.Get<Vector3>((nint)p.Offset);
        return float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);
    }

    private bool ReadSun(Unit light)
    {
        try
        {
            nint data = Reflect.GetPointer(light, "InfiniteData");
            if (!Reflect.IsReadable(data)) return false;
            var d = new MtObject(data);
            if (!ReadVector(d, "mDir", out var dir) || dir.LengthSquared() < 1e-6f) return false;
            dir = Vector3.Normalize(dir);
            // stored as the direction the light travels or the direction to the light: the sun is above
            SunDir = dir.Y >= 0 ? dir : -dir;
            if (ReadVector(d, "mColor", out var c)) SunColor = Vector3.Clamp(c, Vector3.Zero, new Vector3(4));
            if (Reflect.TryGetFloat(d, "mIntensity", out var i)) SunIntensity = Math.Clamp(i / (i + 1f) * 2f, 0f, 2f);
            return true;
        }
        catch { return false; }
    }

    private bool ReadSky(Unit light)
    {
        try
        {
            nint data = Reflect.GetPointer(light, "HemiSphereLight");
            if (!Reflect.IsReadable(data)) return false;
            var d = new MtObject(data);
            float si = Reflect.TryGetFloat(d, "mIntensity", out var a) ? a : 1f;
            float gi = Reflect.TryGetFloat(d, "mRevIntensity", out var b) ? b : 1f;
            if (ReadVector(d, "mColor", out var sky)) SkyColor = Vector3.Clamp(sky * Math.Clamp(si, 0f, 4f), Vector3.Zero, new Vector3(4));
            if (ReadVector(d, "mRevColor", out var ground)) GroundColor = Vector3.Clamp(ground * Math.Clamp(gi, 0f, 4f), Vector3.Zero, new Vector3(4));
            return true;
        }
        catch { return false; }
    }
}
