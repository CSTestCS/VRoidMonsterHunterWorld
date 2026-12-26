using System.Numerics;
using SharpPluginLoader.Core;

namespace VRoidAvatar.Game;

internal static class GameLog
{
    public static string Tag = "[VRoidAvatar]";
    private static string? _stepFile;
    private static readonly HashSet<string> _steps = new();
    private static readonly object _lock = new();

    /// <summary>Starts steps.log in the mod's folder (the previous run's log is kept as steps.prev.log).</summary>
    private static System.IO.MemoryMappedFiles.MemoryMappedViewAccessor? _phaseFile;
    private static string _phase = "";
    private static readonly byte[] _phaseBuffer = new byte[160];

    public static readonly string Build =
        (typeof(GameLog).Assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion ?? "?").Split('+')[0];

    /// <summary>
    /// startup.log: one line per milestone of the mod's own start-up, appended (never replaced), so that even a
    /// crash before the step log exists shows how far the mod got and which build ran.
    /// </summary>
    public static void Startup(string folder, string milestone)
    {
        try
        {
            Directory.CreateDirectory(folder);
            File.AppendAllText(Path.Combine(folder, "startup.log"), $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} build {Build}: {milestone}\n");
        }
        catch { }
    }

    public static void StartSteps(string folder)
    {
        // each file on its own: a failure with one must not switch off the others
        try { Directory.CreateDirectory(folder); } catch { }
        string steps = Path.Combine(folder, "steps.log");
        try { if (File.Exists(steps)) File.Copy(steps, Path.Combine(folder, "steps.prev.log"), true); } catch { }
        try
        {
            File.WriteAllText(steps, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} start (build {Build})\n");
            _stepFile = steps;
        }
        catch (Exception e) { Startup(folder, "could not write steps.log: " + e.Message); }
        try
        {
            // last-phase.txt: one line, overwritten in place on every phase change (unbuffered, so it is in
            // the OS file cache even if the game crashes right after)
            // a memory-mapped file: writing is a plain memory copy (no system call per phase), and Windows
            // still saves the contents if the game crashes
            using (var fs = new FileStream(Path.Combine(folder, "last-phase.txt"), FileMode.Create, FileAccess.ReadWrite, FileShare.ReadWrite))
            {
                fs.SetLength(_phaseBuffer.Length);
                var map = System.IO.MemoryMappedFiles.MemoryMappedFile.CreateFromFile(fs, null, _phaseBuffer.Length,
                    System.IO.MemoryMappedFiles.MemoryMappedFileAccess.ReadWrite, System.IO.HandleInheritability.None, true);
                _phaseFile = map.CreateViewAccessor(0, _phaseBuffer.Length);
            }
        }
        catch (Exception e) { Startup(folder, "could not write last-phase.txt: " + e.Message); }
    }

    /// <summary>What the mod is doing right now (repeated work included): written over the previous phase.</summary>
    public static void Phase(string phase)
    {
        var f = _phaseFile;
        if (f == null || ReferenceEquals(phase, _phase)) return;
        lock (_lock)
        {
            _phase = phase;
            try
            {
                Array.Fill(_phaseBuffer, (byte)' ');
                var text = $"{DateTime.Now:HH:mm:ss.fff} {phase}";
                int n = System.Text.Encoding.UTF8.GetBytes(text.Length > 150 ? text[..150] : text, _phaseBuffer);
                _phaseBuffer[^1] = (byte)'\n';
                f.WriteArray(0, _phaseBuffer, 0, _phaseBuffer.Length);
            }
            catch { }
        }
    }

    /// <summary>
    /// Records the first time each risky step is reached, written to disk before the step runs: if the game
    /// crashes, the last line of steps.log names the step that was running.
    /// </summary>
    public static void Step(string step)
    {
        if (_stepFile == null) return;
        lock (_lock)
        {
            if (!_steps.Add(step)) return;
            try { File.AppendAllText(_stepFile, $"{DateTime.Now:HH:mm:ss.fff} {step}\n"); } catch { }
        }
    }
}

/// <summary>One property of a game class as its type information describes it.</summary>
internal sealed class PropInfo
{
    public string Name = "";
    public PropType Type;
    public bool IsProperty, IsArray;
    /// <summary>Field offset for plain variables (-1 for getter/setter properties).</summary>
    public long Offset = -1;
    public nint Getter, Setter, GetCount;
}

/// <summary>
/// Reads and writes game objects through the engine's own run-time type information (the same names the
/// game's editor uses), instead of hard-coded offsets: a game patch that moves a field does not break it.
/// Property lists are built once per class and cached.
/// </summary>
internal static unsafe class Reflect
{
    private static readonly Dictionary<nint, Dictionary<string, PropInfo>> Cache = new();
    private static readonly object Lock = new();

    public static string ClassName(MtObject o)
    {
        try { return o.GetDti()?.Name ?? "?"; } catch { return "?"; }
    }

    /// <summary>The properties of an object's class (by name). Variables are described by offset.</summary>
    private static readonly List<MtPropertyList> KeptLists = new();

    public static Dictionary<string, PropInfo> Describe(MtObject o)
    {
        var dti = o.GetDti();
        nint key = dti?.Instance ?? *(nint*)o.Instance;
        lock (Lock)
        {
            if (Cache.TryGetValue(key, out var known)) return known;
            var map = new Dictionary<string, PropInfo>();
            try
            {
                var list = o.GetProperties();
                foreach (var p in list)
                {
                    var info = new PropInfo
                    {
                        Name = p.Name, Type = p.Type, IsProperty = p.IsProperty, IsArray = p.IsArray,
                        Getter = p.Get, Setter = p.Set, GetCount = p.GetCount,
                    };
                    if (!p.IsProperty)
                    {
                        // plain variables point straight at the field of this object
                        long off = p.Get - o.Instance;
                        info.Offset = off >= 0 && off < 0x100000 ? off : -1;
                    }
                    map.TryAdd(info.Name, info);
                }
                // SharpPluginLoader frees this list itself when the wrapper is finalized; freeing it here too
                // was a double free. The lists are kept alive instead (one per class, small), so the game's
                // allocator is never called from the .NET finalizer thread.
                KeptLists.Add(list);
            }
            catch (Exception e)
            {
                Log.Warn($"{GameLog.Tag} could not read the properties of {ClassName(o)}: {e.Message}");
            }
            Cache[key] = map;
            return map;
        }
    }

    public static PropInfo? Find(MtObject o, string name) => Describe(o).GetValueOrDefault(name);

    public static bool TryOffset(MtObject o, string name, out long offset)
    {
        offset = Find(o, name)?.Offset ?? -1;
        return offset >= 0;
    }

    public static bool TryGetFloat(MtObject o, string name, out float value)
    {
        value = 0;
        var p = Find(o, name);
        if (p == null || p.Type != PropType.F32) return false;
        if (p.Offset >= 0) { value = o.Get<float>((nint)p.Offset); return float.IsFinite(value); }
        if (p.IsProperty && !p.IsArray && p.Getter != 0)
        {
            value = ((delegate* unmanaged<nint, float>)p.Getter)(o.Instance);
            return float.IsFinite(value);
        }
        return false;
    }

    public static bool TrySetFloat(MtObject o, string name, float value)
    {
        var p = Find(o, name);
        if (p == null || p.Type != PropType.F32) return false;
        if (p.Offset >= 0) { o.Set((nint)p.Offset, value); return true; }
        if (p.IsProperty && !p.IsArray && p.Setter != 0)
        {
            ((delegate* unmanaged<nint, float, void>)p.Setter)(o.Instance, value);
            return true;
        }
        return false;
    }

    /// <summary>Pointer-valued property (classref / custom / class): getter(this) or field.</summary>
    public static nint GetPointer(MtObject o, string name)
    {
        var p = Find(o, name);
        if (p == null) return 0;
        if (p.Offset >= 0) return o.Get<nint>((nint)p.Offset);
        if (p.IsProperty && !p.IsArray && p.Getter != 0) return ((delegate* unmanaged<nint, nint>)p.Getter)(o.Instance);
        return 0;
    }

    public static bool SetPointer(MtObject o, string name, nint value)
    {
        var p = Find(o, name);
        if (p == null) return false;
        if (p.IsProperty && p.Setter != 0) { ((delegate* unmanaged<nint, nint, void>)p.Setter)(o.Instance, value); return true; }
        if (p.Offset >= 0) { o.Set((nint)p.Offset, value); return true; }
        return false;
    }

    public static uint GetU32(MtObject o, string name, uint fallback = uint.MaxValue)
    {
        var p = Find(o, name);
        if (p == null) return fallback;
        if (p.Offset >= 0) return o.Get<uint>((nint)p.Offset);
        if (p.IsProperty && !p.IsArray && p.Getter != 0) return ((delegate* unmanaged<nint, uint>)p.Getter)(o.Instance);
        return fallback;
    }

    /// <summary>Count and element getter of a dynamic array property.</summary>
    public static int ArrayCount(MtObject o, PropInfo p)
    {
        if (!p.IsArray || p.GetCount == 0) return 0;
        if (p.IsProperty) return (int)Math.Min(((delegate* unmanaged<nint, uint>)p.GetCount)(o.Instance), 4096u);
        return (int)Math.Min((ulong)p.GetCount, 4096ul);
    }

    public static nint ArrayPointer(MtObject o, PropInfo p, int index)
    {
        if (p.IsProperty && p.Getter != 0) return ((delegate* unmanaged<nint, uint, nint>)p.Getter)(o.Instance, (uint)index);
        return 0;
    }

    /// <summary>Every float property whose name contains one of the words (for wetness / snow probing).</summary>
    public static IEnumerable<(string Name, float Value)> FloatsNamed(MtObject o, params string[] words)
    {
        foreach (var p in Describe(o).Values)
        {
            if (p.Type != PropType.F32 || p.IsArray) continue;
            if (!words.Any(w => p.Name.Contains(w, StringComparison.OrdinalIgnoreCase))) continue;
            if (TryGetFloat(o, p.Name, out var v)) yield return (p.Name, v);
        }
    }

    /// <summary>Float fields (plain variables, read from memory; no getter calls) whose names contain one of the words.</summary>
    public static IEnumerable<(string Name, float Value)> FloatFieldsNamed(MtObject o, params string[] words)
    {
        foreach (var p in Describe(o).Values)
        {
            if (p.Type != PropType.F32 || p.IsArray || p.Offset < 0) continue;
            if (!words.Any(w => p.Name.Contains(w, StringComparison.OrdinalIgnoreCase))) continue;
            float v = o.Get<float>((nint)p.Offset);
            if (float.IsFinite(v)) yield return (p.Name, v);
        }
    }

    private static bool InGameCode(nint f) => f >= 0x140001000 && f < 0x150000000;

    /// <summary>Reads a getter/setter property (bool or s32) through the game's own getter; null if not available.</summary>
    public static int? GetPseudo(MtObject o, string name)
    {
        var p = Find(o, name);
        if (p == null || !p.IsProperty || p.IsArray || p.Getter == 0 || !InGameCode(p.Getter)) return null;
        if (p.Type == PropType.Bool) return ((delegate* unmanaged<nint, byte>)p.Getter)(o.Instance) != 0 ? 1 : 0;
        if (p.Type is PropType.S32 or PropType.U32) return ((delegate* unmanaged<nint, int>)p.Getter)(o.Instance);
        if (p.Type is PropType.U8 or PropType.S8) return ((delegate* unmanaged<nint, byte>)p.Getter)(o.Instance);
        return null;
    }

    /// <summary>Writes a getter/setter property (bool or s32) through the game's own setter.</summary>
    public static bool SetPseudo(MtObject o, string name, int value)
    {
        var p = Find(o, name);
        if (p == null || !p.IsProperty || p.IsArray || p.Setter == 0 || !InGameCode(p.Setter)) return false;
        if (p.Type == PropType.Bool) ((delegate* unmanaged<nint, byte, void>)p.Setter)(o.Instance, (byte)(value != 0 ? 1 : 0));
        else if (p.Type == PropType.S32) ((delegate* unmanaged<nint, int, void>)p.Setter)(o.Instance, value);
        else return false;
        return true;
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern nuint VirtualQuery(nint address, out MemoryInfo info, nuint length);

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct MemoryInfo
    {
        public nint BaseAddress, AllocationBase;
        public uint AllocationProtect;
        public ushort PartitionId;
        public nint RegionSize;
        public uint State, Protect, Type;
    }

    /// <summary>True if [p, p+length) is committed, readable memory (asks Windows; for following unknown pointers).</summary>
    public static bool IsMapped(nint p, long length)
    {
        if (!IsReadable(p)) return false;
        nint at = p, end = p + (nint)length;
        while (at < end)
        {
            if (VirtualQuery(at, out var mi, (nuint)sizeof(MemoryInfo)) == 0) return false;
            const uint Commit = 0x1000, Guard = 0x100, NoAccess = 0x01;
            const uint Readable = 0x02 | 0x04 | 0x08 | 0x20 | 0x40 | 0x80;
            if (mi.State != Commit || (mi.Protect & Guard) != 0 || (mi.Protect & NoAccess) != 0 || (mi.Protect & Readable) == 0) return false;
            at = mi.BaseAddress + mi.RegionSize;
        }
        return true;
    }

    /// <summary>The objects of an array property (e.g. a model's mpMaterials), through the game's getter.</summary>
    public static List<nint> Objects(MtObject o, string name)
    {
        var list = new List<nint>();
        var p = Find(o, name);
        if (p == null || !p.IsArray || !p.IsProperty || p.Getter == 0 || !InGameCode(p.Getter) || p.GetCount == 0 || !InGameCode(p.GetCount)) return list;
        int n = Math.Min(ArrayCount(o, p), 256);
        for (int i = 0; i < n; i++)
        {
            nint m = ArrayPointer(o, p, i);
            if (m != 0 && IsMapped(m, 8)) list.Add(m);
        }
        return list;
    }

    public static bool IsReadable(nint p) => p > 0x10000 && p < 0x7FFF_FFFF_FFFF && (p & 7) == 0;

    public static bool Finite(Matrix4x4 m) =>
        float.IsFinite(m.M11) && float.IsFinite(m.M22) && float.IsFinite(m.M33) && float.IsFinite(m.M41) && float.IsFinite(m.M42) && float.IsFinite(m.M43);
}
