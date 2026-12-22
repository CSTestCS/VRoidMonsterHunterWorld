using SharpPluginLoader.Core;
using SharpPluginLoader.Core.Memory;
using VRoidAvatar.Game;

namespace VRoidAvatar.Overlay.D3D;

/// <summary>
/// Hooks the swap chain's Present (to draw the avatar into the finished frame) and ResizeBuffers, found
/// through a throw-away swap chain on a hidden window. When the occlusion option is on, it also watches
/// which depth buffer the game binds at full resolution, and the value it clears it to (which tells normal
/// from reversed depth). Only drawing is affected; no game data is read or written here.
/// </summary>
internal sealed unsafe class PresentHook : IDisposable
{
    private delegate int PresentDelegate(nint swapChain, uint syncInterval, uint flags);
    private delegate int ResizeBuffersDelegate(nint swapChain, uint count, uint width, uint height, uint format, uint flags);
    private delegate void SetTargetsDelegate(nint ctx, uint count, nint* rtvs, nint dsv);
    private delegate void ClearDepthDelegate(nint ctx, nint dsv, uint flags, float depth, byte stencil);

    private Hook<PresentDelegate>? _present;
    private Hook<ResizeBuffersDelegate>? _resize;
    private Hook<SetTargetsDelegate>? _setTargets;
    private Hook<ClearDepthDelegate>? _clearDepth;

    public readonly AvatarRenderer Renderer = new();
    public string Status = "not hooked";
    public bool IsD3D12 { get; private set; }
    public Action<nint>? OnFrame;   // called inside Present with the swap chain (render thread)

    private nint _device;
    private bool _failed;
    private uint _width, _height;

    // depth tracking
    private nint _candidateDsv, _frameDsv;
    private readonly Dictionary<nint, bool> _dsvFullRes = new();
    private readonly Dictionary<nint, float> _clearValue = new();
    public bool TrackDepth = true;
    public float? GameDepthClear { get; private set; }

    public bool Install()
    {
        GameLog.Step("install drawing hooks");
        try
        {
            nint hwnd = D3D.CreateWindowExW(0, "STATIC", "VRoidAvatarProbe", 0x00CF0000 /* WS_OVERLAPPEDWINDOW */, 0, 0, 64, 64, 0, 0, 0, 0);
            if (hwnd == 0) { Status = "could not create the probe window"; return false; }
            nint sc = 0, dev = 0, ctx = 0;
            try
            {
                var desc = new SwapChainDesc
                {
                    Width = 64, Height = 64, RefreshNum = 60, RefreshDen = 1, Format = D3D.FormatRgba8Unorm,
                    SampleCount = 1, BufferUsage = 0x20, BufferCount = 1, OutputWindow = hwnd, Windowed = 1,
                };
                uint level = 0;
                uint fl = 0xB000; // D3D_FEATURE_LEVEL_11_0
                int hr = D3D.D3D11CreateDeviceAndSwapChain(0, D3D.DriverHardware, 0, 0, &fl, 1, D3D.SdkVersion, &desc, &sc, &dev, &level, &ctx);
                if (hr < 0 || sc == 0) { Status = $"probe swap chain failed (0x{hr:X8})"; return false; }
                nint presentAddr = Com.Slot(sc, 8), resizeAddr = Com.Slot(sc, 13);
                nint setTargetsAddr = Com.Slot(ctx, 33), clearDepthAddr = Com.Slot(ctx, 53);
                _present = Hook.Create<PresentDelegate>(presentAddr, PresentDetour);
                _resize = Hook.Create<ResizeBuffersDelegate>(resizeAddr, ResizeDetour);
                _setTargets = Hook.Create<SetTargetsDelegate>(setTargetsAddr, SetTargetsDetour);
                _clearDepth = Hook.Create<ClearDepthDelegate>(clearDepthAddr, ClearDepthDetour);
                Status = "hooked; waiting for the first frame";
                return true;
            }
            finally
            {
                Com.Release(ctx); Com.Release(dev); Com.Release(sc);
                D3D.DestroyWindow(hwnd);
            }
        }
        catch (Exception e)
        {
            Status = "hooking failed: " + e.Message;
            Log.Error($"{GameLog.Tag} {Status}");
            return false;
        }
    }

    private int PresentDetour(nint swapChain, uint syncInterval, uint flags)
    {
        try { Frame(swapChain); }
        catch (Exception e) { Status = "frame error: " + e.Message; Safe.Report("frame", e); }
        _candidateDsv = _frameDsv;
        _frameDsv = 0;
        return _present!.Original(swapChain, syncInterval, flags);
    }

    private void Frame(nint swapChain)
    {
        GameLog.Step("first frame in Present");
        if (_failed) return;
        if (_device == 0)
        {
            // which API does the game use? (DirectX 12 swap chains are hooked too, but not drawn into)
            nint dev = 0;
            var get = (delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)Com.Slot(swapChain, 7);
            var iid11 = D3D.IID_ID3D11Device;
            if (get(swapChain, &iid11, &dev) < 0 || dev == 0)
            {
                var iid12 = D3D.IID_ID3D12Device;
                nint d12 = 0;
                if (get(swapChain, &iid12, &d12) >= 0 && d12 != 0) { Com.Release(d12); IsD3D12 = true; }
                Status = IsD3D12
                    ? "the game runs in DirectX 12 mode; this mod draws with DirectX 11 (switch the game to DirectX 11 in its options)"
                    : "the game's device is not DirectX 11";
                _failed = true;
                return;
            }
            if (!Renderer.Init(dev)) { Status = Renderer.Status; Com.Release(dev); _failed = true; return; }
            Com.Release(dev); // the renderer holds its own reference
            _device = dev;
            Status = "drawing with DirectX 11";
            Log.Info($"{GameLog.Tag} renderer ready (DirectX 11)");
        }
        OnFrame?.Invoke(swapChain);
    }

    private int ResizeDetour(nint swapChain, uint count, uint width, uint height, uint format, uint flags)
    {
        try
        {
            Renderer.OnResize();
            lock (_dsvFullRes) { _dsvFullRes.Clear(); _clearValue.Clear(); }
            _candidateDsv = _frameDsv = 0;
            _width = width; _height = height;
        }
        catch (Exception e) { Safe.Report("resize", e); }
        return _resize!.Original(swapChain, count, width, height, format, flags);
    }

    /// <summary>Remembers the last full-resolution, single-sample depth buffer the game bound this frame.</summary>
    private void SetTargetsDetour(nint ctx, uint count, nint* rtvs, nint dsv)
    {
        _setTargets!.Original(ctx, count, rtvs, dsv);
        if (!TrackDepth || dsv == 0 || _device == 0) return;
        try
        {
            bool full;
            lock (_dsvFullRes)
            {
                if (!_dsvFullRes.TryGetValue(dsv, out full))
                {
                    full = IsFullResolution(dsv);
                    if (_dsvFullRes.Count > 256) _dsvFullRes.Clear();
                    _dsvFullRes[dsv] = full;
                }
            }
            if (full) _frameDsv = dsv;
        }
        catch (Exception e) { Safe.Report("depth tracking", e); }
    }

    private void ClearDepthDetour(nint ctx, nint dsv, uint flags, float depth, byte stencil)
    {
        _clearDepth!.Original(ctx, dsv, flags, depth, stencil);
        if ((flags & D3D.ClearDepth) != 0 && TrackDepth)
            try { lock (_dsvFullRes) _clearValue[dsv] = depth; } catch (Exception e) { Safe.Report("depth clear", e); }
    }

    private bool IsFullResolution(nint dsv)
    {
        nint res = 0;
        ((delegate* unmanaged[Stdcall]<nint, nint*, void>)Com.Slot(dsv, 7))(dsv, &res);
        if (res == 0) return false;
        try
        {
            if (Com.QueryInterface(res, D3D.IID_ID3D11Texture2D, out var tex) < 0 || tex == 0) return false;
            Texture2DDesc d;
            ((delegate* unmanaged[Stdcall]<nint, Texture2DDesc*, void>)Com.Slot(tex, 10))(tex, &d);
            Com.Release(tex);
            if (d.SampleCount != 1 || d.ArraySize != 1) return false;
            if (_width == 0) return d.Width >= 1280 && d.Height >= 720; // size unknown until the first resize: accept big buffers
            return d.Width == _width && d.Height == _height;
        }
        finally { Com.Release(res); }
    }

    /// <summary>The game's main depth buffer of the frame being presented (with a reference added), or 0.</summary>
    public nint AcquireGameDepth(uint backBufferWidth, uint backBufferHeight)
    {
        _width = backBufferWidth; _height = backBufferHeight;
        nint dsv = _frameDsv != 0 ? _frameDsv : _candidateDsv;
        if (dsv == 0) { GameDepthClear = null; return 0; }
        lock (_dsvFullRes)
        {
            if (!_dsvFullRes.TryGetValue(dsv, out var full) || !full) return 0;
            GameDepthClear = _clearValue.TryGetValue(dsv, out var c) ? c : null;
        }
        Com.AddRef(dsv);
        return dsv;
    }

    public void Dispose()
    {
        _present?.Dispose();
        _resize?.Dispose();
        _setTargets?.Dispose();
        _clearDepth?.Dispose();
        Renderer.Dispose();
    }
}
