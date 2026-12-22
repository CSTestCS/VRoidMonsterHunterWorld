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
    public float Wind { get; set; } = 1f;
    /// <summary>Collide chains with the body (from the VRM's colliders).</summary>
    public bool Collision { get; set; } = true;
    /// <summary>Long chains are thinned to at most this many joints, to fit the game's bone budget.</summary>
    public int MaxChainLength { get; set; } = 6;
}

/// <summary>Everything the user can change. Stored as settings.json next to the plugin.</summary>
public sealed class AvatarSettings
{
    public bool Enabled { get; set; } = true;
    /// <summary>File name of the .vrm in the avatars folder.</summary>
    public string Avatar { get; set; } = "";
    /// <summary>Head size relative to a fit that matches the hunter's proportions.</summary>
    public float HeadScale { get; set; } = 1f;
    /// <summary>Scales the body across the bones (thickness), 1 = keep the avatar's proportions.</summary>
    public float Thickness { get; set; } = 1f;
    /// <summary>Moves the avatar along the hunter's up axis (game units, about centimetres).</summary>
    public float HeightOffset { get; set; }
    public int MaxTextureSize { get; set; } = 2048;

    /// <summary>Equipment slots replaced with an empty model so the armour does not show through.</summary>
    public bool HideHelm { get; set; } = true;
    public bool HideArms { get; set; } = true;
    public bool HideWaist { get; set; } = true;
    public bool HideLegs { get; set; } = true;
    /// <summary>Hide the hunter's own face and hair models. This affects every hunter that uses the same face or hair.</summary>
    public bool HideFace { get; set; } = true;
    public bool HideHair { get; set; } = true;
    /// <summary>Replace the armour of every hunter instead of only the player's detected equipment.</summary>
    public bool ReplaceAllHunters { get; set; }

    public PhysicsSettings Physics { get; set; } = new();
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
