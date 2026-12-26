using System.Text.Json;
using System.Text.Json.Serialization;

namespace VRoidAvatar.Conversion;

/// <summary>Surface types a VRM material can be rendered as. Each picks a game material to borrow.</summary>
public enum SurfacePreset
{
    Auto,
    Skin,
    Hair,
    Cloth,
    ThinCloth,
    Leather,
    Metal,
    Glossy,
    Fur,
    Face,
    Eye,
    Unlit,
    Hidden,
}

public sealed class MaterialSettings
{
    public SurfacePreset Preset { get; set; } = SurfacePreset.Auto;
    /// <summary>Multiplies the generated roughness (0..2).</summary>
    public float Roughness { get; set; } = 1f;
    /// <summary>Strength of the emissive map (0 = off).</summary>
    public float Emissive { get; set; } = 1f;
}

public sealed class PhysicsSettings
{
    public bool Enabled { get; set; } = true;
    /// <summary>Scales how strongly chains return to their rest shape.</summary>
    public float Stiffness { get; set; } = 1f;
    public float Gravity { get; set; } = 1f;
    public float Damping { get; set; } = 1f;
    public float Wind { get; set; } = 0f;
    /// <summary>Collide chains with the body (from the VRM's colliders).</summary>
    public bool Collision { get; set; } = true;
    /// <summary>Long chains are thinned to at most this many joints (0 = keep all). The native-model mod also has a 255-bone limit.</summary>
    public int MaxChainLength { get; set; } = 0;
}

/// <summary>Look settings of the custom renderer (the native-model mod uses the game's own lighting).</summary>
public sealed class LightingSettings
{
    /// <summary>Use the game's sun direction and colour when it can be found.</summary>
    public bool FollowGameSun { get; set; } = true;
    /// <summary>Sun direction used when the game's sun is not found (yaw / pitch in degrees).</summary>
    public float SunYaw { get; set; } = 35f;
    public float SunPitch { get; set; } = 50f;
    public float Brightness { get; set; } = 1f;
    public float Ambient { get; set; } = 0.45f;
    /// <summary>Toon-style shading of MToon materials (0 = smooth, 1 = hard edge).</summary>
    public float Toon { get; set; } = 0.5f;
    public float RimLight { get; set; } = 0.25f;
    /// <summary>Hide the avatar behind scenery using the game's depth buffer.</summary>
    /// <summary>Experimental: hide the avatar behind scenery using the game's depth buffer (hooks a D3D11 call).</summary>
    public bool HideBehindScenery { get; set; }
    /// <summary>Depth test direction of the game's depth buffer: Auto, Normal or Reversed.</summary>
    public string DepthMode { get; set; } = "Auto";
}

/// <summary>Water and snow on the avatar.</summary>
public sealed class WeatherSettings
{
    /// <summary>Follow the hunter's wetness as the game reports it.</summary>
    public bool FollowHunterWetness { get; set; } = true;
    /// <summary>Follow snow sticking to the hunter, where the game reports it.</summary>
    public bool FollowHunterSnow { get; set; } = true;
    /// <summary>Added on top (or used alone when following is off), 0..1.</summary>
    public float ExtraWetness { get; set; }
    public float ExtraSnow { get; set; }
    /// <summary>How quickly the avatar dries / sheds snow when the game gives no value (per second).</summary>
    public float DryingSpeed { get; set; } = 0.05f;
    /// <summary>Show the wet-looking copy of the avatar (darker, glossier) while she is wet.</summary>
    public bool WetLook { get; set; } = true;
}

/// <summary>Everything the user can change. Stored as settings.json next to the plugin.</summary>
public sealed class AvatarSettings
{
    public bool Enabled { get; set; } = true;
    /// <summary>File name of the .vrm in the avatars folder.</summary>
    public string Avatar { get; set; } = "";
    /// <summary>Size relative to the automatic match to the hunter's height.</summary>
    public float SizeScale { get; set; } = 1f;
    /// <summary>Moves the avatar along the hunter's up axis (game units, about centimetres).</summary>
    public float HeightOffset { get; set; }
    /// <summary>Moves the avatar forward / sideways relative to the hunter (game units).</summary>
    public float ForwardOffset { get; set; }
    public float SideOffset { get; set; }
    public int MaxTextureSize { get; set; } = 2048;

    /// <summary>Hunter parts hidden (only on this PC, only the player's own hunter).</summary>
    public bool HideHelm { get; set; } = true;
    public bool HideBody { get; set; } = true;
    public bool HideArms { get; set; } = true;
    public bool HideWaist { get; set; } = true;
    public bool HideLegs { get; set; } = true;
    public bool HideFace { get; set; } = true;
    public bool HideHair { get; set; } = true;
    public bool HideWeapon { get; set; }
    /// <summary>Fade the avatar out like the game fades the hunter when the camera comes close (off: always drawn).</summary>
    public bool FadeNearCamera { get; set; }

    public PhysicsSettings Physics { get; set; } = new();
    public LightingSettings Lighting { get; set; } = new();
    public WeatherSettings Weather { get; set; } = new();
    /// <summary>Per-avatar material overrides, keyed by "avatar file|material name".</summary>
    public Dictionary<string, MaterialSettings> Materials { get; set; } = new();

    public string ToggleKey { get; set; } = "F7";

    public MaterialSettings MaterialFor(string avatar, string material)
    {
        string key = avatar + "|" + material;
        if (!Materials.TryGetValue(key, out var m)) Materials[key] = m = new MaterialSettings();
        return m;
    }

    public static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public static AvatarSettings Load(string path)
    {
        try
        {
            if (File.Exists(path)) return JsonSerializer.Deserialize<AvatarSettings>(File.ReadAllText(path), Json) ?? new();
        }
        catch (Exception) { /* a broken file falls back to defaults */ }
        return new AvatarSettings();
    }

    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(this, Json));
    }

    public AvatarSettings Clone() => JsonSerializer.Deserialize<AvatarSettings>(JsonSerializer.Serialize(this, Json), Json)!;
}
