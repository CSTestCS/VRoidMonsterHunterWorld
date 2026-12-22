using System.Text.Json;

namespace VRoidAvatar.Plugin;

/// <summary>What the plugin remembers between sessions (not user settings): detected gear and the last build.</summary>
internal sealed class PluginState
{
    public Dictionary<string, string> PlayerParts { get; set; } = new();
    public Dictionary<string, string> Built { get; set; } = new();
    public string Empty { get; set; } = "";
    public string Avatar { get; set; } = "";

    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    public static PluginState Load(string path)
    {
        try { if (File.Exists(path)) return JsonSerializer.Deserialize<PluginState>(File.ReadAllText(path), Options) ?? new(); }
        catch (Exception) { }
        return new PluginState();
    }

    public void Save(string path)
    {
        try { File.WriteAllText(path, JsonSerializer.Serialize(this, Options)); }
        catch (IOException) { }
    }
}
