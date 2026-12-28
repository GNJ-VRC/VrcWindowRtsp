using System.Runtime.InteropServices;
using Windows.Graphics;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using VrcWindowRtsp.Native;

namespace VrcWindowRtsp.Services;

/// <summary>
/// クロップおよび出力解像度パラメータ。
/// </summary>
public readonly record struct VideoTransformConfig(
    int CropTop,
    int CropBottom,
    int CropLeft,
    int CropRight,
    int TitleBarOffsetTop,
    int TitleBarOffsetLeft,
    int TitleBarOffsetRight,
    int TitleBarOffsetBottom,
    bool ExcludeTitleBar,
    int OutputWidth,
    int OutputHeight,
    bool HideCursor);

/// <summary>
/// Windows Graphics Capture (WGC) と Direct3D 11 を用いて指定ウィンドウをキャプチャし、
/// クロップおよびアスペクト比維持の16:9黒帯パディングを施したBGRAフレームを生成する。
/// </summary>
public sealed class WgcVideoCapture : IDisposable
{
    private readonly IntPtr _hwnd;
    private readonly object _frameLock = new();
    private readonly object _d3dLock = new();

    private IntPtr _d3dDevice;
    private IntPtr _d3dContext;
    private IDirect3DDevice? _winRtDevice;
    private GraphicsCaptureItem? _item;
    private Direct3D11CaptureFramePool? _framePool;
    private GraphicsCaptureSession? _session;
    private IntPtr _stagingTexture;
    private uint _stagingWidth;
    private uint _stagingHeight;
    private SizeInt32 _lastContentSize;

    private VideoTransformConfig _config;
    private byte[] _latestFrame;
    private byte[] _workFrame;
    private int _latestWidth;
    private int _latestHeight;
    private long _frameCount;
    private long _lastPreviewTicks;
    private volatile bool _running;
    private bool _disposed;

    public int SourceWidth { get; private set; }
    public int SourceHeight { get; private set; }
    public long CapturedFrameCount => Interlocked.Read(ref _frameCount);

    /// <summary>対象ウィンドウが閉じられたときに発火。</summary>
    public event Action? TargetClosed;

    /// <summary>プレビュー表示用コールバック（BGRAバイト配列・幅・高さ）。最大約15fpsにスロットルされる。</summary>
    public event Action<byte[], int, int>? PreviewFrameReady;

    public WgcVideoCapture(IntPtr hwnd, VideoTransformConfig config)
    {
        _hwnd = hwnd;
        _config = config;
        _latestWidth = config.OutputWidth;
        _latestHeight = config.OutputHeight;
        _latestFrame = new byte[config.OutputWidth * config.OutputHeight * 4];
        _workFrame = new byte[config.OutputWidth * config.OutputHeight * 4];
        FillOpaqueBlack(_latestFrame);
    }

    public void UpdateConfig(VideoTransformConfig config)
    {
        lock (_frameLock)
        {
            var sizeChanged = config.OutputWidth != _config.OutputWidth ||
                              config.OutputHeight != _config.OutputHeight;
            _config = config;

            if (sizeChanged)
            {
                _latestWidth = config.OutputWidth;
                _latestHeight = config.OutputHeight;
                _latestFrame = new byte[config.OutputWidth * config.OutputHeight * 4];
                _workFrame = new byte[config.OutputWidth * config.OutputHeight * 4];
                FillOpaqueBlack(_latestFrame);
            }
        }

        if (_session != null)
        {
            try
            {
                _session.IsCursorCaptureEnabled = !config.HideCursor;
            }
            catch
            {
                // OSバージョン差異を無視
            }
        }
    }

    public void Start()
    {
        if (_running) return;

        if (!GraphicsCaptureSession.IsSupported())
        {
            throw new PlatformNotSupportedException("この環境では Windows Graphics Capture がサポートされていません（Windows 10 1903以降が必要です）。");
        }

        if (!Win32Native.IsWindow(_hwnd))
        {
            throw new InvalidOperationException("対象のウィンドウが見つかりません。既に閉じられている可能性があります。");
        }

        (_d3dDevice, _d3dContext, _winRtDevice) = WgcInterop.CreateD3D11Device();
        _item = WgcInterop.CreateCaptureItemForWindow(_hwnd);
        _item.Closed += OnItemClosed;

        _lastContentSize = _item.Size;
        SourceWidth = _lastContentSize.Width;
        SourceHeight = _lastContentSize.Height;

        var poolSize = new SizeInt32
        {
            Width = Math.Max(2, _lastContentSize.Width),
            Height = Math.Max(2, _lastContentSize.Height)
        };

        _framePool = Direct3D11CaptureFramePool.CreateFreeThreaded(
            _winRtDevice,
            DirectXPixelFormat.B8G8R8A8UIntNormalized,
            2,
            poolSize);
        _framePool.FrameArrived += OnFrameArrived;

        _session = _framePool.CreateCaptureSession(_item);
        try
        {
            _session.IsCursorCaptureEnabled = !_config.HideCursor;
        }
        catch
        {
            // 古いOSでは無視
        }

        WgcInterop.TrySetBorderRequired(_session, false);

        _running = true;
        _session.StartCapture();
    }

    /// <summary>
    /// 最新の整形済みBGRAフレーム（出力解像度固定）を指定バッファへコピーする。
    /// </summary>
    public bool CopyLatestFrame(byte[] destination, int expectedWidth, int expectedHeight)
    {
        lock (_frameLock)
        {
            if (_latestWidth != expectedWidth || _latestHeight != expectedHeight)
            {
                FillOpaqueBlack(destination);
                return false;
            }

            if (destination.Length < _latestFrame.Length)
            {
                return false;
            }

            Buffer.BlockCopy(_latestFrame, 0, destination, 0, _latestFrame.Length);
            return Interlocked.Read(ref _frameCount) > 0;
        }
    }

    private void OnItemClosed(GraphicsCaptureItem sender, object args)
    {
        _running = false;
        TargetClosed?.Invoke();
    }

    private void OnFrameArrived(Direct3D11CaptureFramePool sender, object args)
    {
        if (!_running || _disposed) return;

        Direct3D11CaptureFrame? frame = null;
        IntPtr pSrcTexture = IntPtr.Zero;

        try
        {
            frame = sender.TryGetNextFrame();
            if (frame == null) return;

            var contentSize = frame.ContentSize;
            if (contentSize.Width <= 0 || contentSize.Height <= 0) return;

            SourceWidth = contentSize.Width;
            SourceHeight = contentSize.Height;

            if (contentSize.Width != _lastContentSize.Width || contentSize.Height != _lastContentSize.Height)
            {
                _lastContentSize = contentSize;
                lock (_d3dLock)
                {
                    if (_winRtDevice != null && _framePool != null && _running)
                    {
                        _framePool.Recreate(
                            _winRtDevice,
                            DirectXPixelFormat.B8G8R8A8UIntNormalized,
                            2,
                            contentSize);
                    }
                }
            }

            pSrcTexture = WgcInterop.GetTextureFromSurface(frame.Surface);
            WgcInterop.GetTextureDesc(pSrcTexture, out var texDesc);

            VideoTransformConfig cfg;
            int outW, outH;
            lock (_frameLock)
            {
                cfg = _config;
                outW = _latestWidth;
                outH = _latestHeight;
            }

            // クロップ範囲をテクスチャ実サイズ内に安全にクランプ
            var srcW = (int)Math.Min(texDesc.Width, (uint)contentSize.Width);
            var srcH = (int)Math.Min(texDesc.Height, (uint)contentSize.Height);

            var effLeft = cfg.CropLeft + (cfg.ExcludeTitleBar ? cfg.TitleBarOffsetLeft : 0);
            var effTop = cfg.CropTop + (cfg.ExcludeTitleBar ? cfg.TitleBarOffsetTop : 0);
            var effRight = cfg.CropRight + (cfg.ExcludeTitleBar ? cfg.TitleBarOffsetRight : 0);
            var effBottom = cfg.CropBottom + (cfg.ExcludeTitleBar ? cfg.TitleBarOffsetBottom : 0);

            var (cropX, cropY, cropW, cropH) = ClampCropRect(srcW, srcH, effLeft, effTop, effRight, effBottom);

            lock (_d3dLock)
            {
                if (_d3dDevice == IntPtr.Zero || _d3dContext == IntPtr.Zero || !_running) return;

                if (_stagingTexture == IntPtr.Zero || _stagingWidth < (uint)cropW || _stagingHeight < (uint)cropH)
                {
                    if (_stagingTexture != IntPtr.Zero)
                    {
                        Marshal.Release(_stagingTexture);
                        _stagingTexture = IntPtr.Zero;
                    }

                    _stagingWidth = (uint)cropW;
                    _stagingHeight = (uint)cropH;
                    _stagingTexture = WgcInterop.CreateStagingTexture(_d3dDevice, _stagingWidth, _stagingHeight);
                }

                var box = new WgcInterop.D3D11_BOX
                {
                    left = (uint)cropX,
                    top = (uint)cropY,
                    front = 0,
                    right = (uint)(cropX + cropW),
                    bottom = (uint)(cropY + cropH),
                    back = 1
                };

                WgcInterop.CopySubresourceRegion(_d3dContext, _stagingTexture, 0, 0, pSrcTexture, in box);

                var hr = WgcInterop.MapRead(_d3dContext, _stagingTexture, out var mapped);
                if (hr < 0 || mapped.pData == IntPtr.Zero) return;

                try
                {
                    byte[] dstBuffer;
                    lock (_frameLock)
                    {
                        if (_workFrame.Length != outW * outH * 4)
                        {
                            _workFrame = new byte[outW * outH * 4];
                        }
                        dstBuffer = _workFrame;
                    }

                    unsafe
                    {
                        CropAndLetterboxBgra(
                            (byte*)mapped.pData,
                            (int)mapped.RowPitch,
                            cropW,
                            cropH,
                            dstBuffer,
                            outW,
                            outH);
                    }

                    byte[]? previewCopy = null;
                    lock (_frameLock)
                    {
                        if (_latestWidth == outW && _latestHeight == outH && _latestFrame.Length == dstBuffer.Length)
                        {
                            (_latestFrame, _workFrame) = (_workFrame, _latestFrame);
                            Interlocked.Increment(ref _frameCount);

                            // プレビューは最大15fpsに間引いてUI負荷を抑える
                            var handler = PreviewFrameReady;
                            if (handler != null)
                            {
                                var now = Environment.TickCount64;
                                if (now - Interlocked.Read(ref _lastPreviewTicks) >= 66)
                                {
                                    Interlocked.Exchange(ref _lastPreviewTicks, now);
                                    previewCopy = new byte[_latestFrame.Length];
                                    Buffer.BlockCopy(_latestFrame, 0, previewCopy, 0, _latestFrame.Length);
                                }
                            }
                        }
                    }

                    if (previewCopy != null)
                    {
                        PreviewFrameReady?.Invoke(previewCopy, outW, outH);
                    }
                }
                finally
                {
                    WgcInterop.Unmap(_d3dContext, _stagingTexture);
                }
            }
        }
        catch
        {
            // フレーム単位の一時的エラー（最小化直後・リサイズ遷移中など）は安全に無視して継続
        }
        finally
        {
            if (pSrcTexture != IntPtr.Zero) Marshal.Release(pSrcTexture);
            frame?.Dispose();
        }
    }

    /// <summary>
    /// クロップ量をソースサイズ内に安全にクランプし、有効な矩形を返す。
    /// </summary>
    public static (int X, int Y, int Width, int Height) ClampCropRect(
        int sourceWidth,
        int sourceHeight,
        int left,
        int top,
        int right,
        int bottom)
    {
        var safeW = Math.Max(2, sourceWidth);
        var safeH = Math.Max(2, sourceHeight);

        var x = Math.Clamp(left, 0, safeW - 2);
        var y = Math.Clamp(top, 0, safeH - 2);
        var maxRight = Math.Max(0, safeW - x - 2);
        var maxBottom = Math.Max(0, safeH - y - 2);
        var r = Math.Clamp(right, 0, maxRight);
        var b = Math.Clamp(bottom, 0, maxBottom);

        return (x, y, safeW - x - r, safeH - y - b);
    }

    /// <summary>
    /// BGRA画像を指定出力解像度の16:9枠へアスペクト比を維持してフィット（黒帯パディング）する。
    /// テストからも直接呼び出せる純粋変換ロジック。
    /// </summary>
    public static unsafe void CropAndLetterboxBgra(
        byte* srcPtr,
        int srcStride,
        int srcW,
        int srcH,
        byte[] dstBgra,
        int dstW,
        int dstH)
    {
        if (srcW <= 0 || srcH <= 0 || dstW <= 0 || dstH <= 0)
        {
            FillOpaqueBlack(dstBgra);
            return;
        }

        // フィット領域の計算（アスペクト比維持）
        var scale = Math.Min((double)dstW / srcW, (double)dstH / srcH);
        var fitW = Math.Clamp((int)Math.Round(srcW * scale), 1, dstW);
        var fitH = Math.Clamp((int)Math.Round(srcH * scale), 1, dstH);
        var offsetX = (dstW - fitW) / 2;
        var offsetY = (dstH - fitH) / 2;

        // まず黒（A=255）で塗りつぶす
        FillOpaqueBlack(dstBgra);

        var dstStride = dstW * 4;
        var xRatioFp = (srcW << 16) / fitW;
        var yRatioFp = (srcH << 16) / fitH;
        var maxSrcX = srcW - 1;
        var maxSrcY = srcH - 1;

        fixed (byte* dstBase = dstBgra)
        {
            byte* pDstBase = dstBase;
            Parallel.For(0, fitH, y =>
            {
                var srcYFp = y * yRatioFp;
                var sy0 = Math.Min(srcYFp >> 16, maxSrcY);
                var sy1 = Math.Min(sy0 + 1, maxSrcY);
                var wy = (srcYFp & 0xFFFF) >> 8; // 0..255
                var invWy = 256 - wy;

                var row0 = srcPtr + sy0 * srcStride;
                var row1 = srcPtr + sy1 * srcStride;
                var dstRow = (uint*)(pDstBase + (offsetY + y) * dstStride + offsetX * 4);

                for (var x = 0; x < fitW; x++)
                {
                    var srcXFp = x * xRatioFp;
                    var sx0 = Math.Min(srcXFp >> 16, maxSrcX);
                    var sx1 = Math.Min(sx0 + 1, maxSrcX);
                    var wx = (srcXFp & 0xFFFF) >> 8;
                    var invWx = 256 - wx;

                    var p00 = row0 + sx0 * 4;
                    var p01 = row0 + sx1 * 4;
                    var p10 = row1 + sx0 * 4;
                    var p11 = row1 + sx1 * 4;

                    var w00 = invWx * invWy;
                    var w01 = wx * invWy;
                    var w10 = invWx * wy;
                    var w11 = wx * wy;

                    var b = (p00[0] * w00 + p01[0] * w01 + p10[0] * w10 + p11[0] * w11) >> 16;
                    var g = (p00[1] * w00 + p01[1] * w01 + p10[1] * w10 + p11[1] * w11) >> 16;
                    var r = (p00[2] * w00 + p01[2] * w01 + p10[2] * w10 + p11[2] * w11) >> 16;

                    // BGRA（リトルエンディアン uint32: 0xAARRGGBB）
                    dstRow[x] = 0xFF000000u | ((uint)r << 16) | ((uint)g << 8) | (uint)b;
                }
            });
        }
    }

    public static void FillOpaqueBlack(byte[] bgra)
    {
        var pixels = MemoryMarshal.Cast<byte, uint>(bgra.AsSpan());
        pixels.Fill(0xFF000000u);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _running = false;

        try
        {
            if (_item != null)
            {
                _item.Closed -= OnItemClosed;
            }
            if (_framePool != null)
            {
                _framePool.FrameArrived -= OnFrameArrived;
            }
            _session?.Dispose();
            _framePool?.Dispose();
        }
        catch
        {
            // 破棄時例外は無視
        }

        lock (_d3dLock)
        {
            if (_stagingTexture != IntPtr.Zero)
            {
                Marshal.Release(_stagingTexture);
                _stagingTexture = IntPtr.Zero;
            }
            if (_d3dContext != IntPtr.Zero)
            {
                Marshal.Release(_d3dContext);
                _d3dContext = IntPtr.Zero;
            }
            if (_d3dDevice != IntPtr.Zero)
            {
                Marshal.Release(_d3dDevice);
                _d3dDevice = IntPtr.Zero;
            }
            _winRtDevice = null;
        }
    }
}
