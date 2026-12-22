using System.Collections.Concurrent;
using SharpPluginLoader.Core;
using SharpPluginLoader.Core.IO;
using SharpPluginLoader.Core.Memory;
using SharpPluginLoader.Core.Resources;
using VRoidAvatar.Conversion;

namespace VRoidAvatar.Plugin;

/// <summary>
/// Copies the raw bytes of the hunter's own game files (models, materials, a few textures, physics) as the game
/// loads them, by hooking the resource classes' LoadFrom(stream) virtual. Nothing is changed in what the game
/// loads; the bytes only become templates for the converter.
/// </summary>
internal sealed unsafe class ResourceCapture
{
    private delegate bool LoadFromDelegate(nint resource, nint stream);

    public static readonly string[] Extensions = { "mod3", "mrl3", "tex", "ctc", "ccl" };

    private readonly TemplateStore _store;
    private readonly ConcurrentDictionary<uint, string> _extensionOfDti = new();
    private readonly Dictionary<nint, Hook<LoadFromDelegate>> _hooks = new();
    private readonly ConcurrentDictionary<string, byte> _textureKinds = new();
    private readonly object _lock = new();
    public int Captured;
    public volatile bool Enabled = true;

    public ResourceCapture(TemplateStore store)
    {
        _store = store;
        foreach (var p in store.Paths.Where(p => p.EndsWith(".tex"))) _textureKinds[TextureKind(p)] = 0;
    }

    /// <summary>File extension of a resource class ("mod3", ...), learned once per class.</summary>
    public string? ExtensionOf(MtDti dti) => _extensionOfDti.TryGetValue(dti.Id, out var e) ? e : null;

    /// <summary>Called before every resource load: makes sure the class's loader is hooked before the file is read.</summary>
    public void Prepare(MtDti dti)
    {
        if (_extensionOfDti.ContainsKey(dti.Id)) return;
        lock (_lock)
        {
            if (_extensionOfDti.ContainsKey(dti.Id)) return;
            string ext = "";
            try
            {
                if (!dti.InheritsFrom("cResource")) { _extensionOfDti[dti.Id] = ""; return; }
                var probe = dti.CreateInstance<Resource>();
                if (probe.Instance == 0) { _extensionOfDti[dti.Id] = ""; return; }
                ext = probe.FileExtension.ToLowerInvariant();
                if (Extensions.Contains(ext))
                {
                    nint loadFrom = probe.GetVirtualFunction(10);
                    if (!_hooks.ContainsKey(loadFrom))
                    {
                        _hooks[loadFrom] = null!;
                        var hookRef = new StrongBox<Hook<LoadFromDelegate>>();
                        hookRef.Value = Hook.Create<LoadFromDelegate>(loadFrom, (r, s) => LoadFromHook(hookRef.Value!, r, s));
                        _hooks[loadFrom] = hookRef.Value;
                        Log.Info($"[VRoidAvatar] capturing {dti.Name} (.{ext})");
                    }
                }
                probe.Destroy(true);
            }
            catch (Exception e)
            {
                Log.Warn($"[VRoidAvatar] could not inspect resource class {dti.Name}: {e.Message}");
            }
            _extensionOfDti[dti.Id] = ext;
        }
    }

    private bool LoadFromHook(Hook<LoadFromDelegate> hook, nint resource, nint stream)
    {
        if (!Enabled || resource == 0 || stream == 0) return hook.Original(resource, stream);
        string path, ext;
        try
        {
            var res = new Resource(resource, true);
            path = TemplateStore.Normalize(res.FilePath);
            ext = res.FileExtension.ToLowerInvariant();
            if (path.EndsWith("." + ext)) path = path[..^(ext.Length + 1)];
        }
        catch { return hook.Original(resource, stream); }
        if (!ShouldCapture(path, ext)) return hook.Original(resource, stream);

        byte[]? data = null;
        try
        {
            var s = new MtStream(stream);
            var vt = *(nint**)stream;
            long start = ((delegate* unmanaged<nint, long>)vt[5])(stream);
            data = ReadAll(stream, vt);
            if (s.IsSeekable)
            {
                ((delegate* unmanaged<nint, long, int, long>)vt[12])(stream, start, 0);
            }
            else
            {
                // the stream cannot be rewound: hand the game an in-memory copy of what was read
                var pinned = GC.AllocateArray<byte>(data.Length, pinned: true);
                data.CopyTo(pinned, 0);
                var mem = MtMemoryStream.Create(pinned);
                if (mem == null) { Log.Error("[VRoidAvatar] MtMemoryStream unavailable; capture disabled"); Enabled = false; return false; }
                bool ok = hook.Original(resource, mem.Instance);
                _ = Task.Run(() => Store(path, ext, data));
                GC.KeepAlive(pinned);
                return ok;
            }
        }
        catch (Exception e)
        {
            Log.Warn($"[VRoidAvatar] capture of {path} failed: {e.Message}");
            data = null;
        }
        bool result = hook.Original(resource, stream);
        if (data != null && result) _ = Task.Run(() => Store(path, ext, data));
        return result;
    }

    private static byte[] ReadAll(nint stream, nint* vt)
    {
        var read = (delegate* unmanaged<nint, nint, long, long>)vt[8];
        using var ms = new MemoryStream();
        var buffer = new byte[1 << 16];
        fixed (byte* b = buffer)
        {
            while (true)
            {
                long n = read(stream, (nint)b, buffer.Length);
                if (n <= 0) break;
                ms.Write(buffer, 0, (int)n);
                if (ms.Length > 256 << 20) throw new IOException("file too large");
            }
        }
        return ms.ToArray();
    }

    private bool ShouldCapture(string path, string ext)
    {
        if (!path.StartsWith("pl\\") || !Extensions.Contains(ext)) return false;
        if (path.StartsWith("vroid\\")) return false;
        // textures are only needed to learn the texture header and format codes: one of each kind is enough
        if (ext == "tex") return !_textureKinds.ContainsKey(TextureKind(path));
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
