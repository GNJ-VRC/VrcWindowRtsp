using System.Windows;

namespace VrcWindowRtsp.Services;

/// <summary>元フレーム上の切り抜き矩形（実ピクセル座標）。</summary>
public readonly record struct CropRectPx(int X, int Y, int Width, int Height);

/// <summary>元フレーム各辺からのクロップ量（実ピクセル）。</summary>
public readonly record struct CropEdgesPx(int Left, int Top, int Right, int Bottom);

/// <summary>
/// Stretch="Uniform" で表示された元フレームのコントロール内（DIP座標）ビューポート。
/// </summary>
public readonly record struct UniformViewport(
    double OffsetX,
    double OffsetY,
    double RenderWidth,
    double RenderHeight,
    double Scale)
{
    public bool IsValid => RenderWidth > 0 && RenderHeight > 0 && Scale > 0;
}

/// <summary>
/// クロップ座標変換・境界クランプ・最小サイズ保証・偶数ピクセル丸めの純粋計算ヘルパー。
/// WPF の DIP 座標と元フレーム実ピクセル座標の間で、DPI スケーリングに依存しない正確な変換を行う。
/// </summary>
public static class CropGeometry
{
    public const int DefaultMinCropSize = 64;

    /// <summary>
    /// 指定コンテナ（DIP）内に元フレーム（実ピクセル）をアスペクト比維持（Uniform）で収めた際の描画領域を返す。
    /// </summary>
    public static UniformViewport ComputeUniformViewport(
        double containerWidth,
        double containerHeight,
        int sourceWidth,
        int sourceHeight)
    {
        if (containerWidth <= 0 || containerHeight <= 0 || sourceWidth <= 0 || sourceHeight <= 0)
        {
            return new UniformViewport(0, 0, 0, 0, 0);
        }

        var scale = Math.Min(containerWidth / sourceWidth, containerHeight / sourceHeight);
        var renderW = sourceWidth * scale;
        var renderH = sourceHeight * scale;
        var offsetX = (containerWidth - renderW) * 0.5;
        var offsetY = (containerHeight - renderH) * 0.5;

        return new UniformViewport(offsetX, offsetY, renderW, renderH, scale);
    }

    /// <summary>
    /// コントロール上の DIP 座標を、元フレーム境界内の実ピクセル座標へ変換する。
    /// </summary>
    public static (double X, double Y) DipToSourcePixel(
        double dipX,
        double dipY,
        UniformViewport vp,
        int sourceWidth,
        int sourceHeight)
    {
        if (!vp.IsValid || sourceWidth <= 0 || sourceHeight <= 0)
        {
            return (0, 0);
        }

        var px = (dipX - vp.OffsetX) / vp.Scale;
        var py = (dipY - vp.OffsetY) / vp.Scale;
        return (Math.Clamp(px, 0, sourceWidth), Math.Clamp(py, 0, sourceHeight));
    }

    /// <summary>
    /// 元フレーム実ピクセル矩形をコントロール上の DIP 矩形へ変換する。
    /// </summary>
    public static Rect SourceRectToDip(CropRectPx rect, UniformViewport vp)
    {
        if (!vp.IsValid) return Rect.Empty;

        return new Rect(
            vp.OffsetX + rect.X * vp.Scale,
            vp.OffsetY + rect.Y * vp.Scale,
            rect.Width * vp.Scale,
            rect.Height * vp.Scale);
    }

    /// <summary>
    /// 矩形を元フレーム境界内へクランプし、最小サイズ以上かつ幅・高さを必ず偶数ピクセルへ正規化する。
    /// </summary>
    public static CropRectPx NormalizeRect(
        double x,
        double y,
        double width,
        double height,
        int sourceWidth,
        int sourceHeight,
        int minSize = DefaultMinCropSize)
    {
        var safeSrcW = Math.Max(2, sourceWidth);
        var safeSrcH = Math.Max(2, sourceHeight);
        var maxEvenW = (safeSrcW / 2) * 2;
        var maxEvenH = (safeSrcH / 2) * 2;

        var safeMin = Math.Max(2, (minSize / 2) * 2);
        var minW = Math.Min(safeMin, maxEvenW);
        var minH = Math.Min(safeMin, maxEvenH);

        // 負の幅・高さ（逆方向ドラッグ）を正の矩形へ展開
        if (width < 0)
        {
            x += width;
            width = -width;
        }
        if (height < 0)
        {
            y += height;
            height = -height;
        }

        // 幅・高さを偶数に丸めて範囲内へクランプ
        var w = (int)Math.Round(width / 2.0) * 2;
        var h = (int)Math.Round(height / 2.0) * 2;
        w = Math.Clamp(w, minW, maxEvenW);
        h = Math.Clamp(h, minH, maxEvenH);

        // 位置を境界内へクランプ
        var maxX = Math.Max(0, safeSrcW - w);
        var maxY = Math.Max(0, safeSrcH - h);
        var rx = Math.Clamp((int)Math.Round(x), 0, maxX);
        var ry = Math.Clamp((int)Math.Round(y), 0, maxY);

        return new CropRectPx(rx, ry, w, h);
    }

    /// <summary>
    /// 切り抜き矩形を各辺のクロップ量（px）へ変換する。
    /// </summary>
    public static CropEdgesPx RectToEdges(CropRectPx rect, int sourceWidth, int sourceHeight)
    {
        var left = Math.Max(0, rect.X);
        var top = Math.Max(0, rect.Y);
        var right = Math.Max(0, sourceWidth - (rect.X + rect.Width));
        var bottom = Math.Max(0, sourceHeight - (rect.Y + rect.Height));
        return new CropEdgesPx(left, top, right, bottom);
    }

    /// <summary>
    /// 各辺のクロップ量から、境界内かつ偶数幅・偶数高の切り抜き矩形を算出する。
    /// </summary>
    public static CropRectPx EdgesToRect(
        int left,
        int top,
        int right,
        int bottom,
        int sourceWidth,
        int sourceHeight,
        int minSize = 2)
    {
        var safeSrcW = Math.Max(2, sourceWidth);
        var safeSrcH = Math.Max(2, sourceHeight);
        var maxEvenW = (safeSrcW / 2) * 2;
        var maxEvenH = (safeSrcH / 2) * 2;
        var minW = Math.Min(Math.Max(2, (minSize / 2) * 2), maxEvenW);
        var minH = Math.Min(Math.Max(2, (minSize / 2) * 2), maxEvenH);

        var l = Math.Clamp(left, 0, Math.Max(0, safeSrcW - minW));
        var t = Math.Clamp(top, 0, Math.Max(0, safeSrcH - minH));
        var maxR = Math.Max(0, safeSrcW - l - minW);
        var maxB = Math.Max(0, safeSrcH - t - minH);
        var r = Math.Clamp(right, 0, maxR);
        var b = Math.Clamp(bottom, 0, maxB);

        var w = safeSrcW - l - r;
        var h = safeSrcH - t - b;

        // 奇数になった場合は1px削って必ず偶数幅・偶数高にする（H.264 yuv420p互換）
        if ((w & 1) != 0) w = Math.Max(2, w - 1);
        if ((h & 1) != 0) h = Math.Max(2, h - 1);

        return new CropRectPx(l, t, w, h);
    }
}
