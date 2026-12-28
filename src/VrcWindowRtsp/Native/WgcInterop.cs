using System.Runtime.InteropServices;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX.Direct3D11;

namespace VrcWindowRtsp.Native;

/// <summary>
/// Direct3D 11 および Windows Graphics Capture (WGC) の低レベルCOM相互運用定義。
/// 外部NuGetパッケージに依存せず、正確なvtableスロット経由で操作する。
/// </summary>
public static unsafe class WgcInterop
{
    public const int D3D_DRIVER_TYPE_HARDWARE = 1;
    public const int D3D_DRIVER_TYPE_WARP = 5;
    public const uint D3D11_SDK_VERSION = 7;
    public const uint D3D11_CREATE_DEVICE_BGRA_SUPPORT = 0x20;

    public const uint DXGI_FORMAT_B8G8R8A8_UNORM = 87;
    public const uint D3D11_USAGE_STAGING = 3;
    public const uint D3D11_CPU_ACCESS_READ = 0x20000;
    public const uint D3D11_MAP_READ = 1;

    public static readonly Guid IID_IDXGIDevice = new("54ec77fa-1377-44e6-8c32-88fd5f44c84c");
    public static readonly Guid IID_ID3D11Texture2D = new("6f15aaf2-d208-4e89-9ab4-489535d34f9c");
    public static readonly Guid IID_IDirect3DDxgiInterfaceAccess = new("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1");
    public static readonly Guid IID_IGraphicsCaptureItemInterop = new("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356");
    public static readonly Guid IID_IGraphicsCaptureItem = new("79C3F95B-31F7-4EC2-A464-632EF5D30760");
    public static readonly Guid IID_IGraphicsCaptureSession3 = new("F2CDD966-22AE-5EA1-9596-3A289344C3BE");

    [StructLayout(LayoutKind.Sequential)]
    public struct DXGI_SAMPLE_DESC
    {
        public uint Count;
        public uint Quality;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D3D11_TEXTURE2D_DESC
    {
        public uint Width;
        public uint Height;
        public uint MipLevels;
        public uint ArraySize;
        public uint Format;
        public DXGI_SAMPLE_DESC SampleDesc;
        public uint Usage;
        public uint BindFlags;
        public uint CPUAccessFlags;
        public uint MiscFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D3D11_MAPPED_SUBRESOURCE
    {
        public IntPtr pData;
        public uint RowPitch;
        public uint DepthPitch;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D3D11_BOX
    {
        public uint left;
        public uint top;
        public uint front;
        public uint right;
        public uint bottom;
        public uint back;
    }

    [DllImport("d3d11.dll")]
    public static extern int D3D11CreateDevice(
        IntPtr pAdapter,
        int driverType,
        IntPtr software,
        uint flags,
        IntPtr pFeatureLevels,
        uint featureLevels,
        uint sdkVersion,
        out IntPtr ppDevice,
        out int pFeatureLevel,
        out IntPtr ppImmediateContext);

    [DllImport("d3d11.dll")]
    public static extern int CreateDirect3D11DeviceFromDXGIDevice(
        IntPtr dxgiDevice,
        out IntPtr graphicsDevice);

    [DllImport("combase.dll", CharSet = CharSet.Unicode)]
    private static extern int WindowsCreateString(string sourceString, int length, out IntPtr hstring);

    [DllImport("combase.dll")]
    private static extern int WindowsDeleteString(IntPtr hstring);

    [DllImport("combase.dll")]
    private static extern int RoGetActivationFactory(IntPtr activatableClassId, in Guid iid, out IntPtr factory);

    /// <summary>
    /// D3D11 デバイス・コンテキスト・WinRT IDirect3DDevice をまとめて作成する。
    /// Hardware優先、失敗時はWARPへフォールバック。
    /// </summary>
    public static (IntPtr D3DDevice, IntPtr D3DContext, IDirect3DDevice WinRtDevice) CreateD3D11Device()
    {
        var hr = D3D11CreateDevice(
            IntPtr.Zero,
            D3D_DRIVER_TYPE_HARDWARE,
            IntPtr.Zero,
            D3D11_CREATE_DEVICE_BGRA_SUPPORT,
            IntPtr.Zero,
            0,
            D3D11_SDK_VERSION,
            out var pDevice,
            out _,
            out var pContext);

        if (hr < 0)
        {
            hr = D3D11CreateDevice(
                IntPtr.Zero,
                D3D_DRIVER_TYPE_WARP,
                IntPtr.Zero,
                D3D11_CREATE_DEVICE_BGRA_SUPPORT,
                IntPtr.Zero,
                0,
                D3D11_SDK_VERSION,
                out pDevice,
                out _,
                out pContext);
        }

        Marshal.ThrowExceptionForHR(hr);

        IntPtr pDxgiDevice = IntPtr.Zero;
        IntPtr pInspectable = IntPtr.Zero;
        try
        {
            hr = Marshal.QueryInterface(pDevice, ref UnsafeAsRef(IID_IDXGIDevice), out pDxgiDevice);
            Marshal.ThrowExceptionForHR(hr);

            hr = CreateDirect3D11DeviceFromDXGIDevice(pDxgiDevice, out pInspectable);
            Marshal.ThrowExceptionForHR(hr);

            var winRtDevice = WinRT.MarshalInterface<IDirect3DDevice>.FromAbi(pInspectable);
            return (pDevice, pContext, winRtDevice);
        }
        catch
        {
            if (pContext != IntPtr.Zero) Marshal.Release(pContext);
            if (pDevice != IntPtr.Zero) Marshal.Release(pDevice);
            throw;
        }
        finally
        {
            if (pInspectable != IntPtr.Zero) Marshal.Release(pInspectable);
            if (pDxgiDevice != IntPtr.Zero) Marshal.Release(pDxgiDevice);
        }
    }

    /// <summary>
    /// 指定 HWND から Windows Graphics Capture の GraphicsCaptureItem を作成する。
    /// </summary>
    public static GraphicsCaptureItem CreateCaptureItemForWindow(IntPtr hwnd)
    {
        const string className = "Windows.Graphics.Capture.GraphicsCaptureItem";
        var hr = WindowsCreateString(className, className.Length, out var hstring);
        Marshal.ThrowExceptionForHR(hr);

        IntPtr pInterop = IntPtr.Zero;
        IntPtr pItem = IntPtr.Zero;
        try
        {
            hr = RoGetActivationFactory(hstring, in IID_IGraphicsCaptureItemInterop, out pInterop);
            Marshal.ThrowExceptionForHR(hr);

            // IGraphicsCaptureItemInterop::CreateForWindow は vtable Slot 3
            var vtable = *(nint**)pInterop;
            var createForWindow = (delegate* unmanaged[Stdcall]<nint, nint, Guid*, nint*, int>)vtable[3];
            var itemIid = IID_IGraphicsCaptureItem;
            hr = createForWindow(pInterop, hwnd, &itemIid, &pItem);
            Marshal.ThrowExceptionForHR(hr);

            return WinRT.MarshalInterface<GraphicsCaptureItem>.FromAbi(pItem);
        }
        finally
        {
            if (pItem != IntPtr.Zero) Marshal.Release(pItem);
            if (pInterop != IntPtr.Zero) Marshal.Release(pInterop);
            WindowsDeleteString(hstring);
        }
    }

    /// <summary>
    /// Windows 11 以降でキャプチャ対象の黄枠（ボーダー）を非表示にする（非対応OSでは無視）。
    /// </summary>
    public static void TrySetBorderRequired(GraphicsCaptureSession session, bool isRequired)
    {
        IntPtr pSession = IntPtr.Zero;
        IntPtr pSession3 = IntPtr.Zero;
        try
        {
            pSession = WinRT.MarshalInspectable<GraphicsCaptureSession>.FromManaged(session);
            if (pSession == IntPtr.Zero) return;

            var hr = Marshal.QueryInterface(pSession, ref UnsafeAsRef(IID_IGraphicsCaptureSession3), out pSession3);
            if (hr < 0 || pSession3 == IntPtr.Zero) return;

            // IGraphicsCaptureSession3: IUnknown(0-2), IInspectable(3-5), get_IsBorderRequired(6), put_IsBorderRequired(7)
            var vtable = *(nint**)pSession3;
            var putIsBorderRequired = (delegate* unmanaged[Stdcall]<nint, byte, int>)vtable[7];
            putIsBorderRequired(pSession3, isRequired ? (byte)1 : (byte)0);
        }
        catch
        {
            // 古いWindows 10ビルドでは黄枠制御非対応のため無視
        }
        finally
        {
            if (pSession3 != IntPtr.Zero) Marshal.Release(pSession3);
            if (pSession != IntPtr.Zero) Marshal.Release(pSession);
        }
    }

    /// <summary>
    /// WinRT の IDirect3DSurface からネイティブ ID3D11Texture2D ポインタを取得する（呼び出し側でRelease）。
    /// </summary>
    public static IntPtr GetTextureFromSurface(IDirect3DSurface surface)
    {
        IntPtr pSurface = IntPtr.Zero;
        IntPtr pAccess = IntPtr.Zero;
        try
        {
            pSurface = WinRT.MarshalInterface<IDirect3DSurface>.FromManaged(surface);
            var hr = Marshal.QueryInterface(pSurface, ref UnsafeAsRef(IID_IDirect3DDxgiInterfaceAccess), out pAccess);
            Marshal.ThrowExceptionForHR(hr);

            // IDirect3DDxgiInterfaceAccess::GetInterface は vtable Slot 3
            var vtable = *(nint**)pAccess;
            var getInterface = (delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)vtable[3];
            var iidTex = IID_ID3D11Texture2D;
            IntPtr pTexture = IntPtr.Zero;
            hr = getInterface(pAccess, &iidTex, &pTexture);
            Marshal.ThrowExceptionForHR(hr);
            return pTexture;
        }
        finally
        {
            if (pAccess != IntPtr.Zero) Marshal.Release(pAccess);
            if (pSurface != IntPtr.Zero) Marshal.Release(pSurface);
        }
    }

    /// <summary>ID3D11Texture2D::GetDesc (Slot 10)</summary>
    public static void GetTextureDesc(IntPtr pTexture, out D3D11_TEXTURE2D_DESC desc)
    {
        desc = default;
        var vtable = *(nint**)pTexture;
        var fn = (delegate* unmanaged[Stdcall]<nint, D3D11_TEXTURE2D_DESC*, void>)vtable[10];
        fixed (D3D11_TEXTURE2D_DESC* pDesc = &desc)
        {
            fn(pTexture, pDesc);
        }
    }

    /// <summary>ID3D11Device::CreateTexture2D (Slot 5)</summary>
    public static IntPtr CreateStagingTexture(IntPtr pDevice, uint width, uint height)
    {
        var desc = new D3D11_TEXTURE2D_DESC
        {
            Width = width,
            Height = height,
            MipLevels = 1,
            ArraySize = 1,
            Format = DXGI_FORMAT_B8G8R8A8_UNORM,
            SampleDesc = new DXGI_SAMPLE_DESC { Count = 1, Quality = 0 },
            Usage = D3D11_USAGE_STAGING,
            BindFlags = 0,
            CPUAccessFlags = D3D11_CPU_ACCESS_READ,
            MiscFlags = 0
        };

        var vtable = *(nint**)pDevice;
        var fn = (delegate* unmanaged[Stdcall]<nint, D3D11_TEXTURE2D_DESC*, nint, nint*, int>)vtable[5];
        IntPtr pTex = IntPtr.Zero;
        var hr = fn(pDevice, &desc, IntPtr.Zero, &pTex);
        Marshal.ThrowExceptionForHR(hr);
        return pTex;
    }

    /// <summary>ID3D11DeviceContext::CopySubresourceRegion (Slot 46)</summary>
    public static void CopySubresourceRegion(
        IntPtr pContext,
        IntPtr pDstResource,
        uint dstX,
        uint dstY,
        IntPtr pSrcResource,
        in D3D11_BOX srcBox)
    {
        var vtable = *(nint**)pContext;
        var fn = (delegate* unmanaged[Stdcall]<nint, nint, uint, uint, uint, uint, nint, uint, D3D11_BOX*, void>)vtable[46];
        fixed (D3D11_BOX* pBox = &srcBox)
        {
            fn(pContext, pDstResource, 0, dstX, dstY, 0, pSrcResource, 0, pBox);
        }
    }

    /// <summary>ID3D11DeviceContext::Map (Slot 14)</summary>
    public static int MapRead(IntPtr pContext, IntPtr pResource, out D3D11_MAPPED_SUBRESOURCE mapped)
    {
        mapped = default;
        var vtable = *(nint**)pContext;
        var fn = (delegate* unmanaged[Stdcall]<nint, nint, uint, uint, uint, D3D11_MAPPED_SUBRESOURCE*, int>)vtable[14];
        fixed (D3D11_MAPPED_SUBRESOURCE* pMapped = &mapped)
        {
            return fn(pContext, pResource, 0, D3D11_MAP_READ, 0, pMapped);
        }
    }

    /// <summary>ID3D11DeviceContext::Unmap (Slot 15)</summary>
    public static void Unmap(IntPtr pContext, IntPtr pResource)
    {
        var vtable = *(nint**)pContext;
        var fn = (delegate* unmanaged[Stdcall]<nint, nint, uint, void>)vtable[15];
        fn(pContext, pResource, 0);
    }

    private static ref Guid UnsafeAsRef(in Guid guid)
        => ref System.Runtime.CompilerServices.Unsafe.AsRef(in guid);
}
