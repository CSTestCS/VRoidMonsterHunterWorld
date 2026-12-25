using System.Collections.Concurrent;
using SharpPluginLoader.Core;
using SharpPluginLoader.Core.IO;
using SharpPluginLoader.Core.Memory;
using SharpPluginLoader.Core.Resources;
using VRoidAvatar.Conversion;

namespace VRoidAvatar.Game;

/// <summary>
/// Copies the raw bytes of the hunter's own game files (models, materials, a few textures, physics) as the game
/// loads them, by hooking the resource classes' LoadFrom(stream) virtual. Nothing is changed in what the game
/// loads; the bytes only become templates for the converter.
/// </summary>
internal sealed class ResourceCapture
{
    // MT's LoadFrom returns a C++ bool (one byte): declared as byte so no BOOL marshalling is involved
    private delegate byte LoadFromDelegate(nint resource, nint stream);

    public string[] Extensions = { "mod3", "mrl3" };

    private readonly TemplateStore _store;
    private readonly ConcurrentDictionary<uint, byte> _seenDti = new();
    private readonly Dictionary<nint, Hook<LoadFromDelegate>> _hooks = new();
    private readonly ConcurrentDictionary<string, byte> _textureKinds = new();
    private readonly object _lock = new();
    public int Captured;
    public volatile bool Enabled = true;
    public int HookCount { get { lock (_lock) return _hooks.Count; } }

    public ResourceCapture(TemplateStore store)
    {
        _store = store;
        foreach (var p in store.Paths.Where(p => p.EndsWith(".tex"))) _textureKinds[TextureKind(p)] = 0;
    }

    /// <summary>
    /// Called after the game loaded a resource (SharpPluginLoader's OnResourceLoad). The first time a class of
    /// interest is seen, its LoadFrom (virtual 10, as SharpPluginLoader's Resource.LoadFrom) is hooked, taken
    /// from the vtable of that real, game-created resource: no objects are created by the mod. Later loads of
    /// that class (the hunter's files load again on every area change) are captured.
    /// </summary>
    public void Observe(Resource? resource, MtDti dti)
    {
        if (resource == null || resource.Instance == 0 || !_seenDti.TryAdd(dti.Id, 0)) return;
        string ext;
        try { ext = resource.FileExtension.ToLowerInvariant(); }
        catch { return; }
        if (!Extensions.Contains(ext)) return;
        lock (_lock)
        {
            try
            {
                GameLog.Step($"hook loader of {dti.Name}");
                nint loadFrom = resource.GetVirtualFunction(10);
                if (loadFrom == 0 || _hooks.ContainsKey(loadFrom)) return;
                var box = new StrongBox<Hook<LoadFromDelegate>>();
                box.Value = Hook.Create<LoadFromDelegate>(loadFrom, (r, st) => LoadFromHook(box.Value!, r, st));
                _hooks[loadFrom] = box.Value;
                Log.Info($"{GameLog.Tag} capturing {dti.Name} (.{ext})");
            }
            catch (Exception e)
            {
                Log.Warn($"{GameLog.Tag} could not hook {dti.Name}: {e.Message}");
            }
        }
    }

    private byte LoadFromHook(Hook<LoadFromDelegate> hook, nint resource, nint stream)
    {
        if (!Enabled || resource == 0 || stream == 0) return hook.Original(resource, stream);
        string path, ext;
        try
        {
            var res = new Resource(resource, true);
            path = TemplateStore.Normalize(res.FilePath);
            ext = res.FileExtension.ToLowerInvariant();
            if (path.EndsWith("." + ext)) path = path[..^(ext.Length + 1)];
            if (!ShouldCapture(path, ext)) return hook.Original(resource, stream);
        }
        catch { return hook.Original(resource, stream); }

        // The game's stream is never handed back after being read (MT streams number their seek origins
        // differently, and archive streams may not rewind at all). Instead the file is read once into a pinned
        // buffer and the game loads from an in-memory stream over exactly those bytes.
        byte[] buffer;
        MtMemoryStream? mem;
        try
        {
            GameLog.Step($"first capture of a .{ext} file");
            var s = new MtStream(stream);
            if (!s.IsReadable) { Skip($"stream not readable (flags 0x{s.Flags:X})"); return hook.Original(resource, stream); }
            long total = s.Length;
            if (total <= 0 || total > (ext == "tex" ? 48L << 20 : 256L << 20)) { Skip($"unusable stream size ({total}, flags 0x{s.Flags:X})"); return hook.Original(resource, stream); }
            // The position the stream reports is not usable for the game's file streams (it is the same
            // unrelated number for every file), so the file is simply read until it ends: a freshly opened
            // stream is at its start, and if it was not, the game still gets exactly the bytes it would have read.
            var read = GC.AllocateUninitializedArray<byte>((int)total);
            long got = 0;
            bool readFailed = false;
            try
            {
                while (got < total)
                {
                    long n = s.Read(read.AsSpan((int)got), total - got);
                    if (n <= 0) break;
                    got += n;
                }
            }
            catch (Exception e) { Safe.Report($"reading {path}", e); readFailed = true; }
            if (got == 0 && !readFailed)
            {
                Skip("the stream gave no bytes");
                return hook.Original(resource, stream);   // nothing was consumed
            }
            // from here on the game's stream is consumed: the game must get the copy, whatever happens
            buffer = GC.AllocateArray<byte>((int)Math.Max(got, 1), pinned: true);   // never moves while the game reads it
            read.AsSpan(0, (int)got).CopyTo(buffer);
            mem = MtMemoryStream.Create(buffer);
            if (mem == null || mem.Instance == 0)
            {
                Log.Error($"{GameLog.Tag} {path}: no memory stream after reading; the game may fail to load this file");
                Enabled = false;
                return hook.Original(resource, stream);
            }
            bool complete = got == total && !readFailed && LooksValid(ext, buffer);
            if (!complete) Skip($"partial or unrecognised file (read {got} of {total} bytes)");
            GameLog.Step($"game loads a .{ext} file from the copy");
            byte result = hook.Original(resource, mem.Instance);
            GameLog.Step($"game loaded a .{ext} file from the copy");
            if (result != 0 && complete) { var copy = buffer; _ = Task.Run(() => Store(path, ext, copy)); }
            if (ext == "tex")
            {
                // textures may keep reading their stream after LoadFrom returns (mip streaming): the copy is
                // never freed. Only one texture of each kind is ever captured, then saved to disk.
                lock (_kept) _kept.Add((mem, buffer));
            }
            else
            {
                mem.Dispose();   // the game has finished reading (LoadFrom is synchronous for models and materials)
                GC.KeepAlive(buffer);
            }
            return result;
        }
        catch (Exception e)
        {
            Safe.Report($"capture of {path}", e);
            Enabled = false;
            return hook.Original(resource, stream);
        }
    }

    public string LastSkip = "";
    private static readonly List<(MtMemoryStream, byte[])> _kept = new();

    private static bool LooksValid(string ext, byte[] data)
    {
        if (data.Length < 16) return false;
        uint magic = BitConverter.ToUInt32(data, 0) & 0xFFFFFF;
        return ext switch
        {
            "mod3" => magic == 0x444F4D,          // "MOD"
            "mrl3" => magic == 0x4C524D,          // "MRL"
            _ => true,
        };
    }

    private void Skip(string reason)
    {
        LastSkip = reason;
        GameLog.Step("capture skipped: " + reason);
    }

    private bool ShouldCapture(string path, string ext)
    {
        if (!path.StartsWith("pl\\") || !Extensions.Contains(ext)) return false;
        if (path.StartsWith("vroid\\")) return false;
        // textures are only needed to learn the texture header and format codes: one of each kind is enough
        if (ext == "tex")
        {
            var kind = TextureKind(path);
            return kind is "_BML" or "_NM" or "_RMT" && !_textureKinds.ContainsKey(kind);
        }
        return true;
    }

    private static string TextureKind(string path)
    {
        var name = Path.GetFileNameWithoutExtension(path.Replace('\\', '/')).ToUpperInvariant();
        int us = name.LastIndexOf('_');
        return us >= 0 ? name[us..] : name;
    }

    private void Store(string path, string ext, byte[] data)
    {
        if (ext == "tex" && !_textureKinds.TryAdd(TextureKind(path), 0)) return;
        if (_store.Put(path + "." + ext, data)) Interlocked.Increment(ref Captured);
    }

    public void Dispose()
    {
        lock (_lock)
        {
            foreach (var h in _hooks.Values) h?.Dispose();
            _hooks.Clear();
        }
    }

    private sealed class StrongBox<T> { public T? Value; }
}
