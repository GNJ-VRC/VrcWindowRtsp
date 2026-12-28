using System.Globalization;
using System.Windows;
using System.Windows.Media;
using VrcWindowRtsp.Services;
using WpfBrushes = System.Windows.Media.Brushes;
using WpfColor = System.Windows.Media.Color;
using WpfCursors = System.Windows.Input.Cursors;
using WpfFlowDirection = System.Windows.FlowDirection;
using WpfFontFamily = System.Windows.Media.FontFamily;
using WpfMouseButtonEventArgs = System.Windows.Input.MouseButtonEventArgs;
using WpfMouseEventArgs = System.Windows.Input.MouseEventArgs;
using WpfPen = System.Windows.Media.Pen;
using WpfPoint = System.Windows.Point;
using WpfSize = System.Windows.Size;
using WpfSolidColorBrush = System.Windows.Media.SolidColorBrush;

namespace VrcWindowRtsp.Views;

/// <summary>
/// 元画面ライブプレビュー上に重なって、マウスドラッグによる
/// 新規矩形選択・四隅/四辺リサイズ・枠移動を行うインタラクティブ・クロップコントロール。
/// DPIスケーリングと Stretch="Uniform" の余白を考慮し、元フレーム実ピクセル座標と完全一致させる。
/// </summary>
public sealed class CropOverlayControl : FrameworkElement
{
    private const double HandleVisualSize = 9.0;
    private const double HandleHitRadius = 8.0;
    private const double NewSelectThresholdDip = 4.0;

    private enum DragMode
    {
        None,
        NewSelect,
        Move,
        ResizeL,
        ResizeR,
        ResizeT,
        ResizeB,
        ResizeTL,
        ResizeTR,
        ResizeBL,
        ResizeBR
    }

    private static readonly WpfSolidColorBrush MaskBrush = CreateFrozenBrush(WpfColor.FromArgb(135, 0, 0, 0));
    private static readonly WpfSolidColorBrush AccentBrush = CreateFrozenBrush(WpfColor.FromRgb(0x4F, 0x8C, 0xFF));
    private static readonly WpfSolidColorBrush BadgeBgBrush = CreateFrozenBrush(WpfColor.FromArgb(200, 0x18, 0x1A, 0x20));
    private static readonly WpfPen OuterBorderPen = CreateFrozenPen(AccentBrush, 2.0);
    private static readonly WpfPen InnerBorderPen = CreateFrozenPen(CreateFrozenBrush(WpfColor.FromArgb(170, 255, 255, 255)), 1.0);
    private static readonly WpfPen HandlePen = CreateFrozenPen(AccentBrush, 1.5);
    private static readonly Typeface BadgeTypeface = new(new WpfFontFamily("Consolas, Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);

    public static readonly DependencyProperty SourceWidthProperty = DependencyProperty.Register(
        nameof(SourceWidth), typeof(int), typeof(CropOverlayControl),
        new FrameworkPropertyMetadata(0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty SourceHeightProperty = DependencyProperty.Register(
        nameof(SourceHeight), typeof(int), typeof(CropOverlayControl),
        new FrameworkPropertyMetadata(0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty CropLeftProperty = DependencyProperty.Register(
        nameof(CropLeft), typeof(int), typeof(CropOverlayControl),
        new FrameworkPropertyMetadata(0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty CropTopProperty = DependencyProperty.Register(
        nameof(CropTop), typeof(int), typeof(CropOverlayControl),
        new FrameworkPropertyMetadata(0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty CropRightProperty = DependencyProperty.Register(
        nameof(CropRight), typeof(int), typeof(CropOverlayControl),
        new FrameworkPropertyMetadata(0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty CropBottomProperty = DependencyProperty.Register(
        nameof(CropBottom), typeof(int), typeof(CropOverlayControl),
        new FrameworkPropertyMetadata(0, FrameworkPropertyMetadataOptions.AffectsRender));

    private DragMode _dragMode = DragMode.None;
    private (double X, double Y) _dragStartPx;
    private CropRectPx _dragStartRect;
    private bool _newSelectCommitted;

    /// <summary>ドラッグ操作によりクロップ4辺（Left, Top, Right, Bottom）が変更されたときに発火する。</summary>
    public event Action<int, int, int, int>? CropEdited;

    public int SourceWidth
    {
        get => (int)GetValue(SourceWidthProperty);
        set => SetValue(SourceWidthProperty, value);
    }

    public int SourceHeight
    {
        get => (int)GetValue(SourceHeightProperty);
        set => SetValue(SourceHeightProperty, value);
    }

    public int CropLeft
    {
        get => (int)GetValue(CropLeftProperty);
        set => SetValue(CropLeftProperty, value);
    }

    public int CropTop
    {
        get => (int)GetValue(CropTopProperty);
        set => SetValue(CropTopProperty, value);
    }

    public int CropRight
    {
        get => (int)GetValue(CropRightProperty);
        set => SetValue(CropRightProperty, value);
    }

    public int CropBottom
    {
        get => (int)GetValue(CropBottomProperty);
        set => SetValue(CropBottomProperty, value);
    }

    public CropOverlayControl()
    {
        ClipToBounds = true;
        Focusable = false;
    }

    private UniformViewport GetViewport()
        => CropGeometry.ComputeUniformViewport(ActualWidth, ActualHeight, SourceWidth, SourceHeight);

    private CropRectPx GetCurrentCropRect()
        => CropGeometry.EdgesToRect(CropLeft, CropTop, CropRight, CropBottom, SourceWidth, SourceHeight);

    protected override HitTestResult HitTestCore(PointHitTestParameters hitTestParameters)
        => new PointHitTestResult(this, hitTestParameters.HitPoint);

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);

        // 背景全体へのヒットテストを有効にするため完全透明で塗る
        dc.DrawRectangle(WpfBrushes.Transparent, null, new Rect(0, 0, ActualWidth, ActualHeight));

        var vp = GetViewport();
        if (!vp.IsValid || SourceWidth <= 0 || SourceHeight <= 0) return;

        var cropRectPx = GetCurrentCropRect();
        var cropDip = CropGeometry.SourceRectToDip(cropRectPx, vp);
        var imageDip = new Rect(vp.OffsetX, vp.OffsetY, vp.RenderWidth, vp.RenderHeight);

        // 1. 選択範囲の外側を半透明の暗いマスクで覆う（上・下・左・右の4領域）
        var topH = Math.Max(0, cropDip.Top - imageDip.Top);
        if (topH > 0)
            dc.DrawRectangle(MaskBrush, null, new Rect(imageDip.Left, imageDip.Top, imageDip.Width, topH));

        var bottomY = cropDip.Bottom;
        var bottomH = Math.Max(0, imageDip.Bottom - bottomY);
        if (bottomH > 0)
            dc.DrawRectangle(MaskBrush, null, new Rect(imageDip.Left, bottomY, imageDip.Width, bottomH));

        var leftW = Math.Max(0, cropDip.Left - imageDip.Left);
        if (leftW > 0 && cropDip.Height > 0)
            dc.DrawRectangle(MaskBrush, null, new Rect(imageDip.Left, cropDip.Top, leftW, cropDip.Height));

        var rightX = cropDip.Right;
        var rightW = Math.Max(0, imageDip.Right - rightX);
        if (rightW > 0 && cropDip.Height > 0)
            dc.DrawRectangle(MaskBrush, null, new Rect(rightX, cropDip.Top, rightW, cropDip.Height));

        // 2. 選択枠を描画
        dc.DrawRectangle(null, OuterBorderPen, cropDip);
        if (cropDip.Width > 6 && cropDip.Height > 6)
        {
            dc.DrawRectangle(null, InnerBorderPen, new Rect(cropDip.Left + 1, cropDip.Top + 1, cropDip.Width - 2, cropDip.Height - 2));
        }

        // 3. 四隅・四辺中央のハンドルを描画
        foreach (var (_, pt) in GetHandles(cropDip))
        {
            var r = new Rect(pt.X - HandleVisualSize * 0.5, pt.Y - HandleVisualSize * 0.5, HandleVisualSize, HandleVisualSize);
            dc.DrawRectangle(WpfBrushes.White, HandlePen, r);
        }

        // 4. 実解像度ラベルを枠の近くに小さく表示
        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var label = $"{cropRectPx.Width} × {cropRectPx.Height}";
        var formatted = new FormattedText(
            label,
            CultureInfo.InvariantCulture,
            WpfFlowDirection.LeftToRight,
            BadgeTypeface,
            11.5,
            WpfBrushes.White,
            dpi);

        var padX = 6.0;
        var padY = 2.0;
        var badgeW = formatted.Width + padX * 2;
        var badgeH = formatted.Height + padY * 2;
        var bx = Math.Clamp(cropDip.Left, 2, Math.Max(2, ActualWidth - badgeW - 2));
        var by = cropDip.Top >= badgeH + 6 ? cropDip.Top - badgeH - 4 : cropDip.Top + 6;
        by = Math.Clamp(by, 2, Math.Max(2, ActualHeight - badgeH - 2));

        dc.DrawRoundedRectangle(BadgeBgBrush, OuterBorderPen, new Rect(bx, by, badgeW, badgeH), 4, 4);
        dc.DrawText(formatted, new WpfPoint(bx + padX, by + padY));
    }

    protected override void OnMouseLeftButtonDown(WpfMouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);

        var vp = GetViewport();
        if (!vp.IsValid || SourceWidth <= 0 || SourceHeight <= 0) return;

        var pos = e.GetPosition(this);
        var mode = HitTestMode(pos, vp);
        if (mode == DragMode.None) return;

        _dragMode = mode;
        _dragStartPx = CropGeometry.DipToSourcePixel(pos.X, pos.Y, vp, SourceWidth, SourceHeight);
        _dragStartRect = GetCurrentCropRect();
        _newSelectCommitted = false;
        CaptureMouse();
        e.Handled = true;
    }

    protected override void OnMouseMove(WpfMouseEventArgs e)
    {
        base.OnMouseMove(e);

        var vp = GetViewport();
        if (!vp.IsValid || SourceWidth <= 0 || SourceHeight <= 0)
        {
            Cursor = WpfCursors.Arrow;
            return;
        }

        var pos = e.GetPosition(this);
        if (_dragMode == DragMode.None)
        {
            Cursor = GetCursorForMode(HitTestMode(pos, vp));
            return;
        }

        var currPx = CropGeometry.DipToSourcePixel(pos.X, pos.Y, vp, SourceWidth, SourceHeight);
        var dx = currPx.X - _dragStartPx.X;
        var dy = currPx.Y - _dragStartPx.Y;

        CropRectPx nextRect;
        switch (_dragMode)
        {
            case DragMode.NewSelect:
                if (!_newSelectCommitted &&
                    Math.Abs(dx) * vp.Scale < NewSelectThresholdDip &&
                    Math.Abs(dy) * vp.Scale < NewSelectThresholdDip)
                {
                    return;
                }
                _newSelectCommitted = true;
                nextRect = CropGeometry.NormalizeRect(_dragStartPx.X, _dragStartPx.Y, dx, dy, SourceWidth, SourceHeight);
                break;

            case DragMode.Move:
                nextRect = CropGeometry.NormalizeRect(
                    _dragStartRect.X + dx,
                    _dragStartRect.Y + dy,
                    _dragStartRect.Width,
                    _dragStartRect.Height,
                    SourceWidth,
                    SourceHeight);
                break;

            default:
                nextRect = ComputeResizedRect(_dragMode, _dragStartRect, dx, dy);
                break;
        }

        var edges = CropGeometry.RectToEdges(nextRect, SourceWidth, SourceHeight);
        CropEdited?.Invoke(edges.Left, edges.Top, edges.Right, edges.Bottom);
        e.Handled = true;
    }

    protected override void OnMouseLeftButtonUp(WpfMouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (_dragMode != DragMode.None)
        {
            _dragMode = DragMode.None;
            ReleaseMouseCapture();
            e.Handled = true;
        }
    }

    protected override void OnLostMouseCapture(WpfMouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        _dragMode = DragMode.None;
    }

    private CropRectPx ComputeResizedRect(DragMode mode, CropRectPx start, double dx, double dy)
    {
        double left = start.X;
        double top = start.Y;
        double right = start.X + start.Width;
        double bottom = start.Y + start.Height;
        var minSize = Math.Min(CropGeometry.DefaultMinCropSize, Math.Min((SourceWidth / 2) * 2, (SourceHeight / 2) * 2));

        if (mode is DragMode.ResizeL or DragMode.ResizeTL or DragMode.ResizeBL)
        {
            left = Math.Clamp(start.X + dx, 0, Math.Max(0, right - minSize));
        }
        if (mode is DragMode.ResizeR or DragMode.ResizeTR or DragMode.ResizeBR)
        {
            right = Math.Clamp(start.X + start.Width + dx, Math.Min(SourceWidth, left + minSize), SourceWidth);
        }
        if (mode is DragMode.ResizeT or DragMode.ResizeTL or DragMode.ResizeTR)
        {
            top = Math.Clamp(start.Y + dy, 0, Math.Max(0, bottom - minSize));
        }
        if (mode is DragMode.ResizeB or DragMode.ResizeBL or DragMode.ResizeBR)
        {
            bottom = Math.Clamp(start.Y + start.Height + dy, Math.Min(SourceHeight, top + minSize), SourceHeight);
        }

        // 幅・高さが必ず偶数かつ境界内になるように、動かした辺側で丸める
        var w = (int)Math.Round((right - left) / 2.0) * 2;
        var h = (int)Math.Round((bottom - top) / 2.0) * 2;
        w = Math.Clamp(w, Math.Max(2, minSize), (SourceWidth / 2) * 2);
        h = Math.Clamp(h, Math.Max(2, minSize), (SourceHeight / 2) * 2);

        if (mode is DragMode.ResizeL or DragMode.ResizeTL or DragMode.ResizeBL)
        {
            left = right - w;
        }
        if (mode is DragMode.ResizeT or DragMode.ResizeTL or DragMode.ResizeTR)
        {
            top = bottom - h;
        }

        return CropGeometry.NormalizeRect(left, top, w, h, SourceWidth, SourceHeight, minSize);
    }

    private DragMode HitTestMode(WpfPoint pos, UniformViewport vp)
    {
        var cropDip = CropGeometry.SourceRectToDip(GetCurrentCropRect(), vp);

        foreach (var (mode, pt) in GetHandles(cropDip))
        {
            if (Math.Abs(pos.X - pt.X) <= HandleHitRadius && Math.Abs(pos.Y - pt.Y) <= HandleHitRadius)
            {
                return mode;
            }
        }

        if (cropDip.Contains(pos))
        {
            return DragMode.Move;
        }

        var imageDip = new Rect(vp.OffsetX, vp.OffsetY, vp.RenderWidth, vp.RenderHeight);
        return imageDip.Contains(pos) ? DragMode.NewSelect : DragMode.None;
    }

    private static (DragMode Mode, WpfPoint Point)[] GetHandles(Rect r) => new[]
    {
        (DragMode.ResizeTL, new WpfPoint(r.Left, r.Top)),
        (DragMode.ResizeT,  new WpfPoint(r.Left + r.Width * 0.5, r.Top)),
        (DragMode.ResizeTR, new WpfPoint(r.Right, r.Top)),
        (DragMode.ResizeL,  new WpfPoint(r.Left, r.Top + r.Height * 0.5)),
        (DragMode.ResizeR,  new WpfPoint(r.Right, r.Top + r.Height * 0.5)),
        (DragMode.ResizeBL, new WpfPoint(r.Left, r.Bottom)),
        (DragMode.ResizeB,  new WpfPoint(r.Left + r.Width * 0.5, r.Bottom)),
        (DragMode.ResizeBR, new WpfPoint(r.Right, r.Bottom))
    };

    private static System.Windows.Input.Cursor GetCursorForMode(DragMode mode) => mode switch
    {
        DragMode.ResizeTL or DragMode.ResizeBR => WpfCursors.SizeNWSE,
        DragMode.ResizeTR or DragMode.ResizeBL => WpfCursors.SizeNESW,
        DragMode.ResizeL or DragMode.ResizeR => WpfCursors.SizeWE,
        DragMode.ResizeT or DragMode.ResizeB => WpfCursors.SizeNS,
        DragMode.Move => WpfCursors.SizeAll,
        DragMode.NewSelect => WpfCursors.Cross,
        _ => WpfCursors.Arrow
    };

    private static WpfSolidColorBrush CreateFrozenBrush(WpfColor color)
    {
        var b = new WpfSolidColorBrush(color);
        b.Freeze();
        return b;
    }

    private static WpfPen CreateFrozenPen(System.Windows.Media.Brush brush, double thickness)
    {
        var p = new WpfPen(brush, thickness);
        p.Freeze();
        return p;
    }
}
