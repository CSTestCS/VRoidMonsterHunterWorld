using VRoidAvatar.Game;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using VRoidAvatar.Animation;
using VRoidAvatar.Imaging;

namespace VRoidAvatar.Overlay.D3D;

/// <summary>What the main thread hands the render thread each frame.</summary>
internal sealed class FrameData
{
    public bool Visible;
    public Matrix4x4[] Skin = Array.Empty<Matrix4x4>();
    public Matrix4x4 ViewProj;
    public Vector3 CameraPos;
    public Vector3 SunDir = Vector3.Normalize(new Vector3(0.3f, 0.8f, 0.4f));
    public float SunIntensity = 1;
    public Vector3 SunColor = Vector3.One, SkyColor = new(0.55f, 0.6f, 0.7f), GroundColor = new(0.3f, 0.27f, 0.24f);
    public float Wet, Snow, Toon = 0.5f, Rim = 0.25f, Brightness = 1, Ambient = 0.45f;
    public bool ReversedDepth;
    public bool UseGameDepth = true;
    /// <summary>Whether front faces are counter-clockwise on screen with the game's camera (measured by the plugin).</summary>
    public bool FrontCounterClockwise = true;
}

/// <summary>
/// Draws the skinned avatar with Direct3D 11 into the game's back buffer at Present, depth-tested against the
/// game's own depth buffer so scenery in front of the hunter hides the avatar. The game's render state is
/// saved before and restored after drawing.
/// </summary>
internal sealed unsafe class AvatarRenderer : IDisposable
{
    private const int VertexStride = 80;

    private sealed class Part
    {
        public uint IndexStart, IndexCount;
        public int Material;
    }

    private sealed class Mat
    {
        public nint Albedo, Normal, Emissive;
        public nint Cb;
        public OverlayMaterial Source = null!;
    }

    public string Status = "not started";
    public bool Ready { get; private set; }
    private Device _device;
    private Context _ctx;
    private nint _vs, _ps, _layout, _vb, _ib, _skinBuf, _skinSrv, _frameCb;
    private nint _rsCull, _rsNoCull, _rsCullCw, _rsNoCullCw, _blendOpaque, _blendAlpha, _dsWrite, _dsTest, _dsWriteRev, _dsTestRev, _sampler;
    private nint _ownDepthTex, _ownDepth;
    private uint _ownW, _ownH;
    private int _skinCapacity;
    private readonly List<Part> _parts = new();
    private readonly List<Mat> _mats = new();
    private nint _white, _flat, _black;

    public bool Init(nint device)
    {
        GameLog.Step("renderer init");
        try
        {
            Com.AddRef(device);
            _device = new Device(device);
            _ctx = new Context(_device.GetImmediateContext());
            GameLog.Step("renderer: compile shaders");
            Compile();
            GameLog.Step("renderer: create states");
            CreateStates();
            GameLog.Step("renderer: default textures");
            _frameCb = CreateConstantBuffer(Marshal.SizeOf<FrameCb>());
            _white = SolidTexture(255, 255, 255, 255, true);
            _flat = SolidTexture(128, 128, 255, 255, false);
            _black = SolidTexture(0, 0, 0, 255, true);
            Status = "ready";
            GameLog.Step("renderer ready");
            return true;
        }
        catch (Exception e)
        {
            Status = "renderer setup failed: " + e.Message;
            return false;
        }
    }

    // ---- setup ---------------------------------------------------------------------------------

    private void Compile()
    {
        var src = Encoding.ASCII.GetBytes(Shaders.Source);
        nint vsCode = CompileOne(src, "VSMain", "vs_5_0");
        nint psCode = CompileOne(src, "PSMain", "ps_5_0");
        try
        {
            _vs = _device.CreateVertexShader(Com.BlobPointer(vsCode), Com.BlobSize(vsCode));
            _ps = _device.CreatePixelShader(Com.BlobPointer(psCode), Com.BlobSize(psCode));
            var names = new[] { "POSITION", "NORMAL", "TANGENT", "TEXCOORD", "BLENDINDICES", "BLENDWEIGHT" };
            var handles = names.Select(n => Marshal.StringToHGlobalAnsi(n)).ToArray();
            try
            {
                var el = stackalloc InputElementDesc[6];
                el[0] = new InputElementDesc { SemanticName = handles[0], Format = D3D.FormatRgb32Float, AlignedByteOffset = 0 };
                el[1] = new InputElementDesc { SemanticName = handles[1], Format = D3D.FormatRgb32Float, AlignedByteOffset = 12 };
                el[2] = new InputElementDesc { SemanticName = handles[2], Format = D3D.FormatRgba32Float, AlignedByteOffset = 24 };
                el[3] = new InputElementDesc { SemanticName = handles[3], Format = D3D.FormatRg32Float, AlignedByteOffset = 40 };
                el[4] = new InputElementDesc { SemanticName = handles[4], Format = D3D.FormatRgba32Uint, AlignedByteOffset = 48 };
                el[5] = new InputElementDesc { SemanticName = handles[5], Format = D3D.FormatRgba32Float, AlignedByteOffset = 64 };
                _layout = _device.CreateInputLayout(el, 6, Com.BlobPointer(vsCode), Com.BlobSize(vsCode));
            }
            finally { foreach (var h in handles) Marshal.FreeHGlobal(h); }
        }
        finally { Com.Release(vsCode); Com.Release(psCode); }
    }

    private static nint CompileOne(byte[] src, string entry, string target)
    {
        nint code = 0, errors = 0;
        int hr;
        fixed (byte* p = src) hr = D3D.D3DCompile(p, src.Length, "VRoidAvatar", 0, 0, entry, target, 1u << 15 /* optimisation level 3 */, 0, &code, &errors);
        if (hr < 0)
        {
            string msg = errors != 0 ? Marshal.PtrToStringAnsi(Com.BlobPointer(errors)) ?? "" : "";
            Com.Release(errors);
            throw new InvalidOperationException($"shader {entry}: {msg}");
        }
        Com.Release(errors);
        return code;
    }

    private void CreateStates()
    {
        _rsCull = _device.CreateRasterizerState(new RasterizerDesc { FillMode = D3D.FillSolid, CullMode = D3D.CullBack, FrontCounterClockwise = 1, DepthClipEnable = 1 });
        _rsNoCull = _device.CreateRasterizerState(new RasterizerDesc { FillMode = D3D.FillSolid, CullMode = D3D.CullNone, FrontCounterClockwise = 1, DepthClipEnable = 1 });
        _rsCullCw = _device.CreateRasterizerState(new RasterizerDesc { FillMode = D3D.FillSolid, CullMode = D3D.CullBack, FrontCounterClockwise = 0, DepthClipEnable = 1 });
        _rsNoCullCw = _device.CreateRasterizerState(new RasterizerDesc { FillMode = D3D.FillSolid, CullMode = D3D.CullNone, FrontCounterClockwise = 0, DepthClipEnable = 1 });
        var opaque = new BlendDesc();
        opaque.RT0 = new RenderTargetBlendDesc { BlendEnable = 0, SrcBlend = D3D.BlendOne, DestBlend = D3D.BlendZero, BlendOp = D3D.BlendOpAdd, SrcBlendAlpha = D3D.BlendOne, DestBlendAlpha = D3D.BlendZero, BlendOpAlpha = D3D.BlendOpAdd, RenderTargetWriteMask = 0x7 };
        _blendOpaque = _device.CreateBlendState(opaque);
        var alpha = new BlendDesc();
        alpha.RT0 = new RenderTargetBlendDesc { BlendEnable = 1, SrcBlend = D3D.BlendSrcAlpha, DestBlend = D3D.BlendInvSrcAlpha, BlendOp = D3D.BlendOpAdd, SrcBlendAlpha = D3D.BlendZero, DestBlendAlpha = D3D.BlendOne, BlendOpAlpha = D3D.BlendOpAdd, RenderTargetWriteMask = 0x7 };
        _blendAlpha = _device.CreateBlendState(alpha);
        var keep = new StencilOpDesc { StencilFailOp = D3D.StencilKeep, StencilDepthFailOp = D3D.StencilKeep, StencilPassOp = D3D.StencilKeep, StencilFunc = D3D.CmpAlways };
        DepthStencilDesc Ds(bool write, uint func) => new() { DepthEnable = 1, DepthWriteMask = write ? D3D.DepthWriteAll : D3D.DepthWriteZero, DepthFunc = func, FrontFace = keep, BackFace = keep };
        _dsWrite = _device.CreateDepthStencilState(Ds(true, D3D.CmpLessEqual));
        _dsTest = _device.CreateDepthStencilState(Ds(false, D3D.CmpLessEqual));
        _dsWriteRev = _device.CreateDepthStencilState(Ds(true, D3D.CmpGreaterEqual));
        _dsTestRev = _device.CreateDepthStencilState(Ds(false, D3D.CmpGreaterEqual));
        _sampler = _device.CreateSamplerState(new SamplerDesc { Filter = D3D.FilterAnisotropic, AddressU = D3D.AddressWrap, AddressV = D3D.AddressWrap, AddressW = D3D.AddressWrap, MaxAnisotropy = 8, ComparisonFunc = D3D.CmpAlways, MaxLOD = float.MaxValue });
    }

    private nint CreateConstantBuffer(int size) =>
        _device.CreateBuffer(new BufferDesc { ByteWidth = (uint)((size + 15) & ~15), Usage = D3D.UsageDynamic, BindFlags = D3D.BindConstant, CPUAccessFlags = D3D.CpuWrite }, null);

    private nint SolidTexture(byte r, byte g, byte b, byte a, bool srgb) => Texture(RgbaImage.Solid(4, 4, r, g, b, a), srgb);

    /// <summary>Immutable texture with a full mip chain (made on the CPU) and its view.</summary>
    private nint Texture(RgbaImage image, bool srgb)
    {
        var levels = new List<RgbaImage> { image };
        while (levels[^1].Width > 1 || levels[^1].Height > 1)
        {
            var l = levels[^1];
            if (l.Width < 2 || l.Height < 2) break;
            levels.Add(srgb ? l.HalfBox() : l.HalfBoxLinear());
        }
        var handles = levels.Select(l => GCHandle.Alloc(l.Pixels, GCHandleType.Pinned)).ToArray();
        try
        {
            var data = stackalloc SubresourceData[levels.Count];
            for (int i = 0; i < levels.Count; i++)
                data[i] = new SubresourceData { SysMem = handles[i].AddrOfPinnedObject(), SysMemPitch = (uint)(levels[i].Width * 4) };
            nint tex = _device.CreateTexture2D(new Texture2DDesc
            {
                Width = (uint)image.Width, Height = (uint)image.Height, MipLevels = (uint)levels.Count, ArraySize = 1,
                Format = srgb ? D3D.FormatRgba8Srgb : D3D.FormatRgba8Unorm, SampleCount = 1, Usage = D3D.UsageImmutable, BindFlags = D3D.BindShaderResource,
            }, data);
            try { return _device.CreateShaderResourceView(tex); }
            finally { Com.Release(tex); }
        }
        finally { foreach (var h in handles) h.Free(); }
    }

    /// <summary>Uploads the avatar's meshes and textures (replacing any previous avatar).</summary>
    public void Upload(AvatarMesh mesh, IReadOnlyList<OverlayMaterial> materials, int boneCount)
    {
        GameLog.Step("upload avatar to GPU");
        ReleaseAvatar();
        int vertexCount = mesh.VertexCount;
        var vertices = new byte[vertexCount * VertexStride];
        var indices = new List<uint>();
        uint baseVertex = 0;
        foreach (var sm in mesh.Submeshes)
        {
            var span = vertices.AsSpan((int)baseVertex * VertexStride);
            for (int v = 0; v < sm.Positions.Length; v++)
            {
                var o = span.Slice(v * VertexStride, VertexStride);
                MemoryMarshal.Write(o, sm.Positions[v]);
                MemoryMarshal.Write(o[12..], sm.Normals[v]);
                MemoryMarshal.Write(o[24..], sm.Tangents[v]);
                MemoryMarshal.Write(o[40..], sm.Uvs[v]);
                for (int k = 0; k < 4; k++)
                {
                    MemoryMarshal.Write(o[(48 + k * 4)..], (uint)sm.Bones[v * 4 + k]);
                    MemoryMarshal.Write(o[(64 + k * 4)..], sm.Weights[v * 4 + k]);
                }
            }
            var part = new Part { IndexStart = (uint)indices.Count, Material = sm.Material };
            foreach (var i in sm.Indices) indices.Add((uint)i + baseVertex);
            part.IndexCount = (uint)indices.Count - part.IndexStart;
            if (part.IndexCount > 0) _parts.Add(part);
            baseVertex += (uint)sm.Positions.Length;
        }
        fixed (byte* pv = vertices)
        {
            var d = new SubresourceData { SysMem = (nint)pv };
            _vb = _device.CreateBuffer(new BufferDesc { ByteWidth = (uint)Math.Max(vertices.Length, 16), Usage = D3D.UsageImmutable, BindFlags = D3D.BindVertex }, &d);
        }
        var ia = indices.ToArray();
        fixed (uint* pi = ia)
        {
            var d = new SubresourceData { SysMem = (nint)pi };
            _ib = _device.CreateBuffer(new BufferDesc { ByteWidth = (uint)Math.Max(ia.Length * 4, 16), Usage = D3D.UsageImmutable, BindFlags = D3D.BindIndex }, &d);
        }
        EnsureSkin(boneCount);
        foreach (var m in materials)
        {
            var mat = new Mat { Source = m, Cb = CreateConstantBuffer(Marshal.SizeOf<MaterialCb>()) };
            if (!m.Hidden)
            {
                mat.Albedo = Texture(m.Albedo, true);
                if (m.Normal != null) mat.Normal = Texture(m.Normal, false);
                if (m.Emissive != null) mat.Emissive = Texture(m.Emissive, true);
            }
            var cb = new MaterialCb
            {
                Surface = new Vector4(m.Roughness, m.Metal, m.Sss, m.Porosity),
                Flags = new Vector4((float)m.Alpha, m.AlphaCutoff, m.Unlit ? 1 : 0, m.Normal != null ? 1 : 0),
                Flags2 = new Vector4(m.Toon ? 1 : 0, m.Emissive != null ? 1 : 0, m.DoubleSided ? 1 : 0, 0),
            };
            var map = _ctx.Map(mat.Cb);
            *(MaterialCb*)map.Data = cb;
            _ctx.Unmap(mat.Cb);
            _mats.Add(mat);
        }
        // opaque first, then blended parts
        _parts.Sort((a, b) => IsBlend(a).CompareTo(IsBlend(b)));
        Ready = true;
        Status = $"avatar uploaded: {vertexCount} vertices, {ia.Length / 3} triangles, {_mats.Count} materials";
    }

    private int IsBlend(Part p) => p.Material >= 0 && p.Material < _mats.Count && _mats[p.Material].Source.Alpha == OverlayAlpha.Blend ? 1 : 0;

    private void EnsureSkin(int bones)
    {
        if (bones <= _skinCapacity) return;
        Com.SafeRelease(ref _skinSrv);
        Com.SafeRelease(ref _skinBuf);
        _skinCapacity = Math.Max(bones, 64);
        _skinBuf = _device.CreateBuffer(new BufferDesc
        {
            ByteWidth = (uint)(_skinCapacity * 64), Usage = D3D.UsageDynamic, BindFlags = D3D.BindShaderResource,
            CPUAccessFlags = D3D.CpuWrite, MiscFlags = D3D.MiscStructured, StructureByteStride = 64,
        }, null);
        _skinSrv = _device.CreateShaderResourceView(_skinBuf);
    }

    // ---- drawing -------------------------------------------------------------------------------

    [StructLayout(LayoutKind.Sequential)]
    private struct FrameCb
    {
        public Matrix4x4 ViewProj;
        public Vector4 SunDir, SunColor, SkyColor, GroundColor, CameraPos, Weather, Look;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MaterialCb
    {
        public Vector4 Surface, Flags, Flags2;
    }

    /// <summary>Draws into the swap chain's current back buffer. Render thread, inside Present.</summary>
    public void Draw(nint swapChain, FrameData f, Func<uint, uint, nint> acquireGameDepth)
    {
        GameLog.Step("draw avatar");
        if (!Ready || !f.Visible || f.Skin.Length == 0) return;
        nint backBuffer = 0, rtv = 0, gameDepth = 0;
        var state = new StateBackup();
        try
        {
            var iid = D3D.IID_ID3D11Texture2D;
            int hr = ((delegate* unmanaged[Stdcall]<nint, uint, Guid*, nint*, int>)Com.Slot(swapChain, 9))(swapChain, 0, &iid, &backBuffer);
            if (hr < 0 || backBuffer == 0) return;
            Texture2DDesc bd;
            ((delegate* unmanaged[Stdcall]<nint, Texture2DDesc*, void>)Com.Slot(backBuffer, 10))(backBuffer, &bd);
            rtv = _device.CreateRenderTargetView(backBuffer);

            if (f.UseGameDepth) gameDepth = acquireGameDepth(bd.Width, bd.Height);
            nint dsv = gameDepth;
            bool own = dsv == 0;
            if (own) dsv = OwnDepth(bd.Width, bd.Height, f.ReversedDepth);

            state.Save(_ctx);
            EnsureSkin(f.Skin.Length);
            var map = _ctx.Map(_skinBuf);
            fixed (Matrix4x4* src = f.Skin) Buffer.MemoryCopy(src, (void*)map.Data, (long)_skinCapacity * 64, (long)f.Skin.Length * 64);
            _ctx.Unmap(_skinBuf);

            var cb = new FrameCb
            {
                ViewProj = f.ViewProj,
                SunDir = new Vector4(f.SunDir, f.SunIntensity),
                SunColor = new Vector4(f.SunColor, 1), SkyColor = new Vector4(f.SkyColor, 1), GroundColor = new Vector4(f.GroundColor, 1),
                CameraPos = new Vector4(f.CameraPos, 1),
                Weather = new Vector4(f.Wet, f.Snow, f.Toon, f.Rim),
                Look = new Vector4(f.Brightness, f.Ambient, IsSrgb(bd.Format) ? 0 : 1, 0),
            };
            map = _ctx.Map(_frameCb);
            *(FrameCb*)map.Data = cb;
            _ctx.Unmap(_frameCb);

            var vp = new Viewport { Width = bd.Width, Height = bd.Height, MinDepth = 0, MaxDepth = 1 };
            _ctx.RSSetViewports(1, &vp);
            _ctx.OMSetRenderTargets(1, &rtv, dsv);
            _ctx.IASetInputLayout(_layout);
            uint stride = VertexStride, offset = 0;
            nint vb = _vb;
            _ctx.IASetVertexBuffers(0, 1, &vb, &stride, &offset);
            _ctx.IASetIndexBuffer(_ib, D3D.FormatR32Uint, 0);
            _ctx.IASetPrimitiveTopology(D3D.TriangleList);
            _ctx.VSSetShader(_vs);
            _ctx.PSSetShader(_ps);
            _ctx.VSSetConstantBuffers(0, _frameCb);
            _ctx.PSSetConstantBuffers(0, _frameCb);
            nint skin = _skinSrv;
            _ctx.VSSetShaderResources(0, 1, &skin);
            _ctx.PSSetSamplers(0, _sampler);

            float* factor = stackalloc float[4];
            var views = stackalloc nint[3];
            foreach (var part in _parts)
            {
                var mat = part.Material >= 0 && part.Material < _mats.Count ? _mats[part.Material] : _mats.FirstOrDefault();
                if (mat == null || mat.Source.Hidden) continue;
                bool blend = mat.Source.Alpha == OverlayAlpha.Blend;
                _ctx.OMSetBlendState(blend ? _blendAlpha : _blendOpaque, factor, 0xFFFFFFFF);
                _ctx.OMSetDepthStencilState(f.ReversedDepth ? (blend ? _dsTestRev : _dsWriteRev) : (blend ? _dsTest : _dsWrite), 0);
                _ctx.RSSetState(f.FrontCounterClockwise
                    ? (mat.Source.DoubleSided ? _rsNoCull : _rsCull)
                    : (mat.Source.DoubleSided ? _rsNoCullCw : _rsCullCw));
                _ctx.PSSetConstantBuffers(1, mat.Cb);
                views[0] = mat.Albedo != 0 ? mat.Albedo : _white;
                views[1] = mat.Normal != 0 ? mat.Normal : _flat;
                views[2] = mat.Emissive != 0 ? mat.Emissive : _black;
                _ctx.PSSetShaderResources(1, 3, views);
                _ctx.DrawIndexed(part.IndexCount, part.IndexStart, 0);
            }
            Status = $"drawing ({(own ? "own depth" : "game depth")}, {(f.ReversedDepth ? "reversed" : "normal")} depth, back buffer {bd.Width}x{bd.Height})";
        }
        catch (Exception e)
        {
            Status = "draw failed: " + e.Message;
        }
        finally
        {
            state.Restore(_ctx);
            Com.Release(gameDepth);
            Com.Release(rtv);
            Com.Release(backBuffer);
        }
    }

    private static bool IsSrgb(uint format) => format is 29 or 91 or 93; // R8G8B8A8_UNORM_SRGB, B8G8R8A8_UNORM_SRGB, B8G8R8X8_UNORM_SRGB

    private nint OwnDepth(uint w, uint h, bool reversed)
    {
        if (_ownDepth == 0 || w != _ownW || h != _ownH)
        {
            Com.SafeRelease(ref _ownDepth);
            Com.SafeRelease(ref _ownDepthTex);
            _ownDepthTex = _device.CreateTexture2D(new Texture2DDesc
            {
                Width = w, Height = h, MipLevels = 1, ArraySize = 1, Format = D3D.FormatD32Float, SampleCount = 1,
                Usage = D3D.UsageDefault, BindFlags = D3D.BindDepthStencil,
            }, null);
            _ownDepth = _device.CreateDepthStencilView(_ownDepthTex);
            _ownW = w; _ownH = h;
        }
        _ctx.ClearDepthStencilView(_ownDepth, D3D.ClearDepth, reversed ? 0f : 1f, 0);
        return _ownDepth;
    }

    /// <summary>Back buffer size changes: drop size-dependent resources.</summary>
    public void OnResize()
    {
        Com.SafeRelease(ref _ownDepth);
        Com.SafeRelease(ref _ownDepthTex);
    }

    private void ReleaseAvatar()
    {
        Ready = false;
        Com.SafeRelease(ref _vb);
        Com.SafeRelease(ref _ib);
        foreach (var m in _mats) { Com.Release(m.Albedo); Com.Release(m.Normal); Com.Release(m.Emissive); Com.Release(m.Cb); }
        _mats.Clear();
        _parts.Clear();
    }

    public void Dispose()
    {
        ReleaseAvatar();
        foreach (var p in new[] { _vs, _ps, _layout, _skinBuf, _skinSrv, _frameCb, _rsCull, _rsNoCull, _rsCullCw, _rsNoCullCw, _blendOpaque, _blendAlpha,
                     _dsWrite, _dsTest, _dsWriteRev, _dsTestRev, _sampler, _ownDepthTex, _ownDepth, _white, _flat, _black })
            Com.Release(p);
        Com.Release(_ctx.Ptr);
        Com.Release(_device.Ptr);
    }

    /// <summary>The game's pipeline state that drawing touches, saved and restored around the avatar.</summary>
    private struct StateBackup
    {
        private nint _rs, _blend, _ds, _vsShader, _psShader, _layout, _ib, _vb, _rtv, _dsv, _sampler, _vsSrv, _vsCb0, _psCb0, _psCb1;
        private nint _psSrv0, _psSrv1, _psSrv2, _psSrv3;
        private uint _stencilRef, _mask, _ibFormat, _ibOffset, _vbStride, _vbOffset, _topology, _vpCount;
        private Vector4 _factor;
        private Viewport _vp0;
        private bool _saved;

        public void Save(Context c)
        {
            fixed (nint* p = &_rs) c.RSGetState(p);
            float* f = stackalloc float[4];
            nint b, d; uint m, sr;
            c.OMGetBlendState(&b, f, &m); _blend = b; _mask = m; _factor = new Vector4(f[0], f[1], f[2], f[3]);
            c.OMGetDepthStencilState(&d, &sr); _ds = d; _stencilRef = sr;
            nint s; uint n = 0;
            c.VSGetShader(&s, null, &n); _vsShader = s;
            n = 0; c.PSGetShader(&s, null, &n); _psShader = s;
            nint l; c.IAGetInputLayout(&l); _layout = l;
            nint ib; uint fmt, off; c.IAGetIndexBuffer(&ib, &fmt, &off); _ib = ib; _ibFormat = fmt; _ibOffset = off;
            nint vb; uint st, vo; c.IAGetVertexBuffers(0, 1, &vb, &st, &vo); _vb = vb; _vbStride = st; _vbOffset = vo;
            uint t; c.IAGetPrimitiveTopology(&t); _topology = t;
            nint rtv, dsv; c.OMGetRenderTargets(1, &rtv, &dsv); _rtv = rtv; _dsv = dsv;
            nint smp; c.PSGetSamplers(0, 1, &smp); _sampler = smp;
            nint vsrv; c.VSGetShaderResources(0, 1, &vsrv); _vsSrv = vsrv;
            nint* srvs = stackalloc nint[4]; c.PSGetShaderResources(0, 4, srvs); _psSrv0 = srvs[0]; _psSrv1 = srvs[1]; _psSrv2 = srvs[2]; _psSrv3 = srvs[3];
            nint cb; c.VSGetConstantBuffers(0, 1, &cb); _vsCb0 = cb;
            nint* pcb = stackalloc nint[2]; c.PSGetConstantBuffers(0, 2, pcb); _psCb0 = pcb[0]; _psCb1 = pcb[1];
            uint count = 1; Viewport vp; c.RSGetViewports(&count, &vp); _vpCount = count; _vp0 = vp;
            _saved = true;
        }

        public void Restore(Context c)
        {
            if (!_saved) return;
            c.RSSetState(_rs);
            var f = _factor;
            c.OMSetBlendState(_blend, (float*)&f, _mask);
            c.OMSetDepthStencilState(_ds, _stencilRef);
            c.VSSetShader(_vsShader);
            c.PSSetShader(_psShader);
            c.IASetInputLayout(_layout);
            c.IASetIndexBuffer(_ib, _ibFormat, _ibOffset);
            nint vb = _vb; uint st = _vbStride, vo = _vbOffset;
            c.IASetVertexBuffers(0, 1, &vb, &st, &vo);
            c.IASetPrimitiveTopology(_topology);
            nint rtv = _rtv;
            c.OMSetRenderTargets(1, &rtv, _dsv);
            c.PSSetSamplers(0, _sampler);
            nint vsrv = _vsSrv; c.VSSetShaderResources(0, 1, &vsrv);
            nint* srvs = stackalloc nint[4]; srvs[0] = _psSrv0; srvs[1] = _psSrv1; srvs[2] = _psSrv2; srvs[3] = _psSrv3;
            c.PSSetShaderResources(0, 4, srvs);
            c.VSSetConstantBuffers(0, _vsCb0);
            c.PSSetConstantBuffers(0, _psCb0);
            c.PSSetConstantBuffers(1, _psCb1);
            if (_vpCount > 0) { var vp = _vp0; c.RSSetViewports(1, &vp); }
            foreach (var p in new[] { _rs, _blend, _ds, _vsShader, _psShader, _layout, _ib, _vb, _rtv, _dsv, _sampler, _vsSrv, _psSrv0, _psSrv1, _psSrv2, _psSrv3, _vsCb0, _psCb0, _psCb1 })
                Com.Release(p);
            _saved = false;
        }
    }
}
