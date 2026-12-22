using System.Collections.Concurrent;
using System.Text.RegularExpressions;

namespace VRoidAvatar.Conversion;

/// <summary>
/// Game files captured while the game loads the player's own equipment. They are the source of the hunter
/// skeleton, of the materials that are borrowed, and of the texture header layout. Nothing from the game is
/// shipped with the mod; the store is filled at run time and cached on disk so a rebuild works offline.
/// Keys are game-relative paths with extension, backslash separated, lower case ("pl\f_equip\...\x.mod3").
/// </summary>
public sealed partial class TemplateStore
{
    private readonly ConcurrentDictionary<string, byte[]> _files = new();
    public string? Folder { get; }

    public TemplateStore(string? folder = null)
    {
        Folder = folder;
        if (folder is null || !Directory.Exists(folder)) return;
        foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
        {
            string rel = Path.GetRelativePath(folder, file);
            try { _files[Normalize(rel)] = File.ReadAllBytes(file); } catch (IOException) { }
        }
    }

    public static string Normalize(string path) => path.Replace('/', '\\').TrimStart('\\').ToLowerInvariant();

    public int Count => _files.Count;
    public IEnumerable<string> Paths => _files.Keys;

    /// <summary>Adds a file; returns true when it is new or changed.</summary>
    public bool Put(string path, byte[] data)
    {
        string key = Normalize(path);
        if (_files.TryGetValue(key, out var old) && old.AsSpan().SequenceEqual(data)) return false;
        _files[key] = data;
        if (Folder is not null)
        {
            try
            {
                string full = Path.Combine(Folder, key.Replace('\\', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                File.WriteAllBytes(full, data);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return true;
    }

    public byte[]? Get(string path) => _files.TryGetValue(Normalize(path), out var d) ? d : null;

    public IEnumerable<KeyValuePair<string, byte[]>> WithExtension(string ext) =>
        _files.Where(kv => kv.Key.EndsWith(ext, StringComparison.Ordinal)).OrderBy(kv => kv.Key, StringComparer.Ordinal);

    /// <summary>Player equipment model path pattern (without extension), see <see cref="EquipPart"/>.</summary>
    [GeneratedRegex(@"^pl\\([fm])_equip\\(pl\d{3}_\d{4})\\(helm|body|arm|wst|leg)\\mod\\[fm]_(?:helm|body|arm|wst|leg)\d{3}_\d{4}$", RegexOptions.IgnoreCase)]
    public static partial Regex EquipPattern();

    /// <summary>Returns the part ("helm", "body", ...) of an equipment model path, or null.</summary>
    public static string? EquipPart(string pathWithoutExtension)
    {
        var m = EquipPattern().Match(pathWithoutExtension);
        return m.Success ? m.Groups[3].Value.ToLowerInvariant() : null;
    }

    public static string StripExtension(string path)
    {
        int slash = path.LastIndexOf('\\');
        int dot = path.LastIndexOf('.');
        return dot > slash ? path[..dot] : path;
    }
}
