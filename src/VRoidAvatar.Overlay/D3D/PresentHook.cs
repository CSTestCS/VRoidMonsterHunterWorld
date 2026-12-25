using SharpPluginLoader.Core;
using SharpPluginLoader.Core.Memory;
using VRoidAvatar.Game;

namespace VRoidAvatar.Overlay.D3D;

/// <summary>
/// Hooks the swap chain's Present (to draw the avatar into the finished frame) and ResizeBuffers, found through
/// a throw-away swap chain on a hidden window. Optionally (experimental, off by default) it also hooks
/// ClearDepthStencilView to find the game's full-resolution depth buffer for scenery occlusion. Only drawing is
/// affected; no game data is read or written here.
/// </summary>
internal sealed unsafe class PresentHook : IDisposable
{
    private delegate int PresentDelegate(nint swapChain, uint syncInterval, uint flags);
    private delegate int ResizeBuffersDelegate(nint swapChain, uint count, uint width, uint height, uint format, uint flags);
    private delegate void ClearDepthDelegate(nint ctx, nint dsv, uint flags, float depth, byte stencil);

    private Hook<PresentDelegate>? _present;
    private Hook<ResizeBuffersDelegate>? _resize;
    private Hook<ClearDepthDelegate>? _clearDepth;
    private nint _clearDepthAddress;

    public readonly AvatarRenderer Renderer = new();
    public string Status = "not hooked";
    public bool IsD3D12 { get; private set; }
    public bool Ready => _device != 0;
    public Action<nint>? OnFrame;   // called inside Present with the swap chain (render thread)

    private nint _device;
    private bool _failed;
    private int _framesAfterInit;

    // depth tracking (experimental): the last full-resolution depth buffer the game cleared, with a reference held
    private readonly object _depthLock = new();
    private readonly Dictionary<nint, bool> _dsvFullRes = new();
    private nint _gameDsv;
    private float _gameClear = float.NaN;
    private volatile uint _width, _height;
    public bool TrackDepth;
    public string DepthStatus = "off";
    public float? GameDepthClear => float.IsNaN(_gameClear) ? null : _gameClear;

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
                _clearDepthAddress = Com.Slot(ctx, 53);
                GameLog.Step("hook Present");
                _present = Hook.Create<PresentDelegate>(presentAddr, PresentDetour);
                GameLog.Step("hook ResizeBuffers");
                _resize = Hook.Create<ResizeBuffersDelegate>(resizeAddr, ResizeDetour);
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
            Safe.Report("install drawing hooks", e);
            return false;
        }
    }

    /// <summary>Installs the depth-buffer hook (experimental) once the renderer runs. Called from the render thread.</summary>
    private void InstallDepthHook()
    {
        if (_clearDepth != null || _clearDepthAddress == 0) return;
        GameLog.Step("hook ClearDepthStencilView (scenery occlusion)");
        try
        {
            _clearDepth = Hook.Create<ClearDepthDelegate>(_clearDepthAddress, ClearDepthDetour);
            DepthStatus = "waiting for the game's depth buffer";
        }
        catch (Exception e)
        {
            DepthStatus = "depth hook failed: " + e.Message;
            Safe.Report("depth hook", e);
            _clearDepthAddress = 0;
        }
    }

    private int PresentDetour(nint swapChain, uint syncInterval, uint flags)
    {
        try { Frame(swapChain); }
        catch (Exception e) { Status = "frame error: " + e.Message; Safe.Report("frame", e); }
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
            bool ok = Renderer.Init(dev);
            Com.Release(dev); // the renderer holds its own reference
            if (!ok) { Status = Renderer.Status; _failed = true; return; }
            _device = dev;
            Status = "drawing with DirectX 11";
            Log.Info($"{GameLog.Tag} renderer ready (DirectX 11)");
            return;
        }
        if (_framesAfterInit++ == 1) GameLog.Step("second frame after renderer init");
        // the depth hook goes in only when asked for, and after the renderer has run for a while
        if (TrackDepth && _framesAfterInit > 120) InstallDepthHook();
        OnFrame?.Invoke(swapChain);
    }

    private int ResizeDetour(nint swapChain, uint count, uint width, uint height, uint format, uint flags)
    {
        try
        {
            Renderer.OnResize();
            lock (_depthLock)
            {
                _dsvFullRes.Clear();
                Com.SafeRelease(ref _gameDsv);
                _gameClear = float.NaN;
            }
            _width = width; _height = height;
        }
        catch (Exception e) { Safe.Report("resize", e); }
        return _resize!.Original(swapChain, count, width, height, format, flags);
    }

    /// <summary>
    /// Keeps a reference to the last full-resolution, single-sample depth buffer the game clears, and the value it
    /// clears it to (1 = normal depth, 0 = reversed).
    /// </summary>
    private void ClearDepthDetour(nint ctx, nint dsv, uint flags, float depth, byte stencil)
    {
        _clearDepth!.Original(ctx, dsv, flags, depth, stencil);
        if (!TrackDepth || dsv == 0 || (flags & D3D.ClearDepth) == 0) return;
        try
        {
            GameLog.Step("first depth clear seen");
            lock (_depthLock)
            {
                if (!_dsvFullRes.TryGetValue(dsv, out var full))
                {
                    full = IsFullResolution(dsv);
                    if (_dsvFullRes.Count > 64) _dsvFullRes.Clear();
                    _dsvFullRes[dsv] = full;
                }
                if (!full) return;
                _gameClear = depth;
                if (dsv == _gameDsv) return;
                Com.AddRef(dsv);
                Com.SafeRelease(ref _gameDsv);
                _gameDsv = dsv;
                DepthStatus = "using the game's depth buffer";
            }
        }
        catch (Exception e) { Safe.Report("depth clear", e); }
    }

    private bool IsFullResolution(nint dsv)
    {
        nint res = 0;
        ((delegate* unmanaged[Stdcall]<nint, nint*, void>)Com.Slot(dsv, 7))(dsv, &res); // ID3D11View::GetResource
        if (res == 0) return false;
        try
        {
            if (Com.QueryInterface(res, D3D.IID_ID3D11Texture2D, out var tex) < 0 || tex == 0) return false;
            Texture2DDesc d;
            ((delegate* unmanaged[Stdcall]<nint, Texture2DDesc*, void>)Com.Slot(tex, 10))(tex, &d);
            Com.Release(tex);
            if (d.SampleCount != 1 || d.ArraySize != 1) return false;
            uint w = _width, h = _height;
            if (w == 0) return d.Width >= 1280 && d.Height >= 720; // size unknown until the first frame: accept big buffers
            return d.Width == w && d.Height == h;
        }
        finally { Com.Release(res); }
    }

    /// <summary>The game's main depth buffer (with a reference added for the caller), or 0.</summary>
    public nint AcquireGameDepth(uint backBufferWidth, uint backBufferHeight)
    {
        _width = backBufferWidth; _height = backBufferHeight;
        lock (_depthLock)
        {
            if (_gameDsv == 0) return 0;
            Com.AddRef(_gameDsv);
            return _gameDsv;
        }
    }

    public void Dispose()
    {
        _present?.Dispose();
        _resize?.Dispose();
        _clearDepth?.Dispose();
        lock (_depthLock) Com.SafeRelease(ref _gameDsv);
        Renderer.Dispose();
    }
}
