using System.Runtime.InteropServices;

namespace VRoidAvatar.Overlay.D3D;

// Minimal Direct3D 11 / DXGI interop: just the calls the renderer makes, through COM vtables.
// Vtable slots follow the declaration order in d3d11.h / dxgi.h.

[StructLayout(LayoutKind.Sequential)]
internal struct BufferDesc
{
    public uint ByteWidth, Usage, BindFlags, CPUAccessFlags, MiscFlags, StructureByteStride;
}

[StructLayout(LayoutKind.Sequential)]
internal struct SubresourceData
{
    public nint SysMem;
    public uint SysMemPitch, SysMemSlicePitch;
}

[StructLayout(LayoutKind.Sequential)]
internal struct Texture2DDesc
{
    public uint Width, Height, MipLevels, ArraySize, Format, SampleCount, SampleQuality, Usage, BindFlags, CPUAccessFlags, MiscFlags;
}

[StructLayout(LayoutKind.Sequential)]
internal struct InputElementDesc
{
    public nint SemanticName;
    public uint SemanticIndex, Format, InputSlot, AlignedByteOffset, InputSlotClass, InstanceDataStepRate;
}

[StructLayout(LayoutKind.Sequential)]
internal struct MappedSubresource
{
    public nint Data;
    public uint RowPitch, DepthPitch;
}

[StructLayout(LayoutKind.Sequential)]
internal struct Viewport
{
    public float TopLeftX, TopLeftY, Width, Height, MinDepth, MaxDepth;
}

[StructLayout(LayoutKind.Sequential)]
internal struct RasterizerDesc
{
    public uint FillMode, CullMode;
    public int FrontCounterClockwise, DepthBias;
    public float DepthBiasClamp, SlopeScaledDepthBias;
    public int DepthClipEnable, ScissorEnable, MultisampleEnable, AntialiasedLineEnable;
}

[StructLayout(LayoutKind.Sequential)]
internal struct RenderTargetBlendDesc
{
    public int BlendEnable;
    public uint SrcBlend, DestBlend, BlendOp, SrcBlendAlpha, DestBlendAlpha, BlendOpAlpha;
    public byte RenderTargetWriteMask;
    private byte _p0, _p1, _p2;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct BlendDesc
{
    public int AlphaToCoverageEnable, IndependentBlendEnable;
    public RenderTargetBlendDesc RT0, RT1, RT2, RT3, RT4, RT5, RT6, RT7;
}

[StructLayout(LayoutKind.Sequential)]
internal struct StencilOpDesc
{
    public uint StencilFailOp, StencilDepthFailOp, StencilPassOp, StencilFunc;
}

[StructLayout(LayoutKind.Sequential)]
internal struct DepthStencilDesc
{
    public int DepthEnable;
    public uint DepthWriteMask, DepthFunc;
    public int StencilEnable;
    public byte StencilReadMask, StencilWriteMask;
    private byte _p0, _p1;
    public StencilOpDesc FrontFace, BackFace;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct SamplerDesc
{
    public uint Filter, AddressU, AddressV, AddressW;
    public float MipLODBias;
    public uint MaxAnisotropy, ComparisonFunc;
    public fixed float BorderColor[4];
    public float MinLOD, MaxLOD;
}

[StructLayout(LayoutKind.Sequential)]
internal struct SwapChainDesc
{
    public uint Width, Height, RefreshNum, RefreshDen, Format, ScanlineOrdering, Scaling;
    public uint SampleCount, SampleQuality, BufferUsage, BufferCount;
    public nint OutputWindow;
    public int Windowed;
    public uint SwapEffect, Flags;
}

internal static class D3D
{
    public const uint FormatRgba32Float = 2, FormatRgba32Uint = 3, FormatRgb32Float = 6, FormatRg32Float = 16,
        FormatRgba8Unorm = 28, FormatRgba8Srgb = 29, FormatR32Uint = 42, FormatRgba16Uint = 12,
        FormatR8G8Unorm = 49, FormatD24S8 = 45, FormatD32Float = 40;
    public const uint UsageDefault = 0, UsageImmutable = 1, UsageDynamic = 2;
    public const uint BindVertex = 1, BindIndex = 2, BindConstant = 4, BindShaderResource = 8, BindDepthStencil = 0x40;
    public const uint CpuWrite = 0x10000, MiscStructured = 0x40, MapWriteDiscard = 4;
    public const uint TriangleList = 4;
    public const uint CullNone = 1, CullBack = 3, FillSolid = 3;
    public const uint BlendZero = 1, BlendOne = 2, BlendSrcAlpha = 5, BlendInvSrcAlpha = 6, BlendOpAdd = 1;
    public const uint DepthWriteZero = 0, DepthWriteAll = 1;
    public const uint CmpLessEqual = 4, CmpGreaterEqual = 7, CmpAlways = 8;
    public const uint StencilKeep = 1;
    public const uint FilterAnisotropic = 0x55, FilterLinear = 0x15, AddressWrap = 1, AddressClamp = 3;
    public const uint ClearDepth = 1;
    public const uint SdkVersion = 7, DriverHardware = 1;

    public static readonly Guid IID_ID3D11Device = new("db6f6ddb-ac77-4e88-8253-819df9bbf140");
    public static readonly Guid IID_ID3D11Texture2D = new("6f15aaf2-d208-4e89-9ab4-489535d34f9c");
    public static readonly Guid IID_ID3D12Device = new("189819f1-1db6-4b57-be54-1821339b85f7");

    [DllImport("d3d11.dll")]
    public static extern unsafe int D3D11CreateDeviceAndSwapChain(nint adapter, uint driverType, nint software, uint flags,
        uint* featureLevels, uint numLevels, uint sdk, SwapChainDesc* desc, nint* swapChain, nint* device, uint* level, nint* context);

    [DllImport("d3dcompiler_47.dll", CharSet = CharSet.Ansi)]
    public static extern unsafe int D3DCompile(byte* src, nint size, string? name, nint defines, nint include,
        string entry, string target, uint flags1, uint flags2, nint* code, nint* errors);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern nint CreateWindowExW(uint exStyle, string cls, string name, uint style, int x, int y, int w, int h,
        nint parent, nint menu, nint instance, nint param);

    [DllImport("user32.dll")]
    public static extern bool DestroyWindow(nint hwnd);
}

/// <summary>COM vtable calls.</summary>
internal static unsafe class Com
{
    public static nint Slot(nint obj, int index) => (*(nint**)obj)[index];

    public static uint Release(nint obj) => obj == 0 ? 0 : ((delegate* unmanaged[Stdcall]<nint, uint>)Slot(obj, 2))(obj);
    public static uint AddRef(nint obj) => obj == 0 ? 0 : ((delegate* unmanaged[Stdcall]<nint, uint>)Slot(obj, 1))(obj);

    public static int QueryInterface(nint obj, Guid iid, out nint result)
    {
        nint r = 0;
        int hr = ((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)Slot(obj, 0))(obj, &iid, &r);
        result = r;
        return hr;
    }

    public static void SafeRelease(ref nint obj)
    {
        if (obj != 0) Release(obj);
        obj = 0;
    }

    // ID3DBlob
    public static nint BlobPointer(nint blob) => ((delegate* unmanaged[Stdcall]<nint, nint>)Slot(blob, 3))(blob);
    public static nint BlobSize(nint blob) => ((delegate* unmanaged[Stdcall]<nint, nint>)Slot(blob, 4))(blob);

    public static void Check(int hr, string what)
    {
        if (hr < 0) throw new InvalidOperationException($"{what} failed (0x{hr:X8})");
    }
}

/// <summary>ID3D11Device calls.</summary>
internal readonly unsafe struct Device(nint ptr)
{
    public readonly nint Ptr = ptr;

    public nint CreateBuffer(BufferDesc desc, SubresourceData* data)
    {
        nint r = 0;
        Com.Check(((delegate* unmanaged[Stdcall]<nint, BufferDesc*, SubresourceData*, nint*, int>)Com.Slot(Ptr, 3))(Ptr, &desc, data, &r), "CreateBuffer");
        return r;
    }

    public nint CreateTexture2D(Texture2DDesc desc, SubresourceData* data)
    {
        nint r = 0;
        Com.Check(((delegate* unmanaged[Stdcall]<nint, Texture2DDesc*, SubresourceData*, nint*, int>)Com.Slot(Ptr, 5))(Ptr, &desc, data, &r), "CreateTexture2D");
        return r;
    }

    public nint CreateShaderResourceView(nint resource)
    {
        nint r = 0;
        Com.Check(((delegate* unmanaged[Stdcall]<nint, nint, void*, nint*, int>)Com.Slot(Ptr, 7))(Ptr, resource, null, &r), "CreateShaderResourceView");
        return r;
    }

    public nint CreateRenderTargetView(nint resource)
    {
        nint r = 0;
        Com.Check(((delegate* unmanaged[Stdcall]<nint, nint, void*, nint*, int>)Com.Slot(Ptr, 9))(Ptr, resource, null, &r), "CreateRenderTargetView");
        return r;
    }

    public nint CreateDepthStencilView(nint resource)
    {
        nint r = 0;
        Com.Check(((delegate* unmanaged[Stdcall]<nint, nint, void*, nint*, int>)Com.Slot(Ptr, 10))(Ptr, resource, null, &r), "CreateDepthStencilView");
        return r;
    }

    public nint CreateInputLayout(InputElementDesc* elements, uint count, nint code, nint size)
    {
        nint r = 0;
        Com.Check(((delegate* unmanaged[Stdcall]<nint, InputElementDesc*, uint, nint, nint, nint*, int>)Com.Slot(Ptr, 11))(Ptr, elements, count, code, size, &r), "CreateInputLayout");
        return r;
    }

    public nint CreateVertexShader(nint code, nint size)
    {
        nint r = 0;
        Com.Check(((delegate* unmanaged[Stdcall]<nint, nint, nint, nint, nint*, int>)Com.Slot(Ptr, 12))(Ptr, code, size, 0, &r), "CreateVertexShader");
        return r;
    }

    public nint CreatePixelShader(nint code, nint size)
    {
        nint r = 0;
        Com.Check(((delegate* unmanaged[Stdcall]<nint, nint, nint, nint, nint*, int>)Com.Slot(Ptr, 15))(Ptr, code, size, 0, &r), "CreatePixelShader");
        return r;
    }

    public nint CreateBlendState(BlendDesc desc)
    {
        nint r = 0;
        Com.Check(((delegate* unmanaged[Stdcall]<nint, BlendDesc*, nint*, int>)Com.Slot(Ptr, 20))(Ptr, &desc, &r), "CreateBlendState");
        return r;
    }

    public nint CreateDepthStencilState(DepthStencilDesc desc)
    {
        nint r = 0;
        Com.Check(((delegate* unmanaged[Stdcall]<nint, DepthStencilDesc*, nint*, int>)Com.Slot(Ptr, 21))(Ptr, &desc, &r), "CreateDepthStencilState");
        return r;
    }

    public nint CreateRasterizerState(RasterizerDesc desc)
    {
        nint r = 0;
        Com.Check(((delegate* unmanaged[Stdcall]<nint, RasterizerDesc*, nint*, int>)Com.Slot(Ptr, 22))(Ptr, &desc, &r), "CreateRasterizerState");
        return r;
    }

    public nint CreateSamplerState(SamplerDesc desc)
    {
        nint r = 0;
        Com.Check(((delegate* unmanaged[Stdcall]<nint, SamplerDesc*, nint*, int>)Com.Slot(Ptr, 23))(Ptr, &desc, &r), "CreateSamplerState");
        return r;
    }

    public nint GetImmediateContext()
    {
        nint r = 0;
        ((delegate* unmanaged[Stdcall]<nint, nint*, void>)Com.Slot(Ptr, 40))(Ptr, &r);
        return r;
    }
}

/// <summary>ID3D11DeviceContext calls.</summary>
internal readonly unsafe struct Context(nint ptr)
{
    public readonly nint Ptr = ptr;
    private nint S(int i) => Com.Slot(Ptr, i);

    public void VSSetConstantBuffers(uint slot, nint buffer) => ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)S(7))(Ptr, slot, 1, &buffer);
    public void PSSetShaderResources(uint slot, uint count, nint* views) => ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)S(8))(Ptr, slot, count, views);
    public void PSSetShader(nint shader) => ((delegate* unmanaged[Stdcall]<nint, nint, nint*, uint, void>)S(9))(Ptr, shader, null, 0);
    public void PSSetSamplers(uint slot, nint sampler) => ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)S(10))(Ptr, slot, 1, &sampler);
    public void VSSetShader(nint shader) => ((delegate* unmanaged[Stdcall]<nint, nint, nint*, uint, void>)S(11))(Ptr, shader, null, 0);
    public void DrawIndexed(uint count, uint start, int baseVertex) => ((delegate* unmanaged[Stdcall]<nint, uint, uint, int, void>)S(12))(Ptr, count, start, baseVertex);

    public MappedSubresource Map(nint resource)
    {
        MappedSubresource m;
        Com.Check(((delegate* unmanaged[Stdcall]<nint, nint, uint, uint, uint, MappedSubresource*, int>)S(14))(Ptr, resource, 0, D3D.MapWriteDiscard, 0, &m), "Map");
        return m;
    }

    public void Unmap(nint resource) => ((delegate* unmanaged[Stdcall]<nint, nint, uint, void>)S(15))(Ptr, resource, 0);
    public void PSSetConstantBuffers(uint slot, nint buffer) => ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)S(16))(Ptr, slot, 1, &buffer);
    public void IASetInputLayout(nint layout) => ((delegate* unmanaged[Stdcall]<nint, nint, void>)S(17))(Ptr, layout);
    public void IASetVertexBuffers(uint slot, uint count, nint* buffers, uint* strides, uint* offsets) =>
        ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, uint*, uint*, void>)S(18))(Ptr, slot, count, buffers, strides, offsets);
    public void IASetIndexBuffer(nint buffer, uint format, uint offset) => ((delegate* unmanaged[Stdcall]<nint, nint, uint, uint, void>)S(19))(Ptr, buffer, format, offset);
    public void IASetPrimitiveTopology(uint t) => ((delegate* unmanaged[Stdcall]<nint, uint, void>)S(24))(Ptr, t);
    public void VSSetShaderResources(uint slot, uint count, nint* views) => ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)S(25))(Ptr, slot, count, views);
    public void OMSetRenderTargets(uint count, nint* rtvs, nint dsv) => ((delegate* unmanaged[Stdcall]<nint, uint, nint*, nint, void>)S(33))(Ptr, count, rtvs, dsv);
    public void OMSetBlendState(nint state, float* factor, uint mask) => ((delegate* unmanaged[Stdcall]<nint, nint, float*, uint, void>)S(35))(Ptr, state, factor, mask);
    public void OMSetDepthStencilState(nint state, uint stencilRef) => ((delegate* unmanaged[Stdcall]<nint, nint, uint, void>)S(36))(Ptr, state, stencilRef);
    public void RSSetState(nint state) => ((delegate* unmanaged[Stdcall]<nint, nint, void>)S(43))(Ptr, state);
    public void RSSetViewports(uint count, Viewport* vp) => ((delegate* unmanaged[Stdcall]<nint, uint, Viewport*, void>)S(44))(Ptr, count, vp);
    public void RSSetScissorRects(uint count, void* rects) => ((delegate* unmanaged[Stdcall]<nint, uint, void*, void>)S(45))(Ptr, count, rects);
    public void ClearDepthStencilView(nint dsv, uint flags, float depth, byte stencil) => ((delegate* unmanaged[Stdcall]<nint, nint, uint, float, byte, void>)S(53))(Ptr, dsv, flags, depth, stencil);

    // getters used to save and restore the game's state
    public void VSGetConstantBuffers(uint slot, uint count, nint* b) => ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)S(72))(Ptr, slot, count, b);
    public void PSGetShaderResources(uint slot, uint count, nint* v) => ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)S(73))(Ptr, slot, count, v);
    public void PSGetShader(nint* s, nint* inst, uint* count) => ((delegate* unmanaged[Stdcall]<nint, nint*, nint*, uint*, void>)S(74))(Ptr, s, inst, count);
    public void PSGetSamplers(uint slot, uint count, nint* s) => ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)S(75))(Ptr, slot, count, s);
    public void VSGetShader(nint* s, nint* inst, uint* count) => ((delegate* unmanaged[Stdcall]<nint, nint*, nint*, uint*, void>)S(76))(Ptr, s, inst, count);
    public void PSGetConstantBuffers(uint slot, uint count, nint* b) => ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)S(77))(Ptr, slot, count, b);
    public void IAGetInputLayout(nint* l) => ((delegate* unmanaged[Stdcall]<nint, nint*, void>)S(78))(Ptr, l);
    public void IAGetVertexBuffers(uint slot, uint count, nint* b, uint* strides, uint* offsets) =>
        ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, uint*, uint*, void>)S(79))(Ptr, slot, count, b, strides, offsets);
    public void IAGetIndexBuffer(nint* b, uint* format, uint* offset) => ((delegate* unmanaged[Stdcall]<nint, nint*, uint*, uint*, void>)S(80))(Ptr, b, format, offset);
    public void IAGetPrimitiveTopology(uint* t) => ((delegate* unmanaged[Stdcall]<nint, uint*, void>)S(83))(Ptr, t);
    public void VSGetShaderResources(uint slot, uint count, nint* v) => ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)S(84))(Ptr, slot, count, v);
    public void OMGetRenderTargets(uint count, nint* rtvs, nint* dsv) => ((delegate* unmanaged[Stdcall]<nint, uint, nint*, nint*, void>)S(89))(Ptr, count, rtvs, dsv);
    public void OMGetBlendState(nint* state, float* factor, uint* mask) => ((delegate* unmanaged[Stdcall]<nint, nint*, float*, uint*, void>)S(91))(Ptr, state, factor, mask);
    public void OMGetDepthStencilState(nint* state, uint* stencilRef) => ((delegate* unmanaged[Stdcall]<nint, nint*, uint*, void>)S(92))(Ptr, state, stencilRef);
    public void RSGetState(nint* state) => ((delegate* unmanaged[Stdcall]<nint, nint*, void>)S(94))(Ptr, state);
    public void RSGetViewports(uint* count, Viewport* vp) => ((delegate* unmanaged[Stdcall]<nint, uint*, Viewport*, void>)S(95))(Ptr, count, vp);
}
