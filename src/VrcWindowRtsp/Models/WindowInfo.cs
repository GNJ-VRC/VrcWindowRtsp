using System.Windows.Media;

namespace VrcWindowRtsp.Models;

/// <summary>
/// キャプチャ対象ウィンドウの情報。
/// </summary>
public sealed class WindowInfo
{
    public IntPtr Handle { get; init; }
    public uint ProcessId { get; init; }
    public uint RootProcessId { get; init; }
    public string Title { get; init; } = string.Empty;
    public string ProcessName { get; init; } = string.Empty;
    public ImageSource? Icon { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }

    /// <summary>タイトルバー・枠除外用のクライアント領域オフセット（px）。</summary>
    public int ClientTopOffset { get; init; }
    public int ClientLeftOffset { get; init; }
    public int ClientRightOffset { get; init; }
    public int ClientBottomOffset { get; init; }

    /// <summary>ドロップダウンに表示するラベル（例：[app] ウィンドウタイトル (PID: 1234)）。</summary>
    public string DisplayLabel =>
        $"[{ProcessName}] {Title} (PID: {ProcessId})";

    public override string ToString() => DisplayLabel;
}
