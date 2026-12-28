namespace VrcWindowRtsp.Models;

/// <summary>
/// 配信パイプラインの稼働状態。
/// </summary>
public enum StreamStatus
{
    Idle,
    Starting,
    Streaming,
    Stopping,
    Error
}

/// <summary>
/// 利用可能なH.264エンコーダ候補。
/// </summary>
public sealed record EncoderCandidate(string Name, string DisplayName, bool IsHardware);

/// <summary>
/// 旧バージョン互換：クラッシュ時の自動復元用に永続化するミュート状態エントリ。
/// </summary>
public sealed record MuteGuardEntry(
    string SessionInstanceId,
    uint ProcessId,
    string ProcessName,
    bool OriginalMuted);

/// <summary>
/// 出力退避先として利用可能な再生オーディオエンドポイント情報。
/// </summary>
public sealed record AudioEndpointInfo(
    string Id,
    string FriendlyName,
    bool IsPreferredVirtualSink,
    bool IsDisabled = false)
{
    /// <summary>ドロップダウン表示名。Windows 側で無効化されているデバイスは「（無効）」を付けて区別する。</summary>
    public string DisplayName => IsDisabled ? $"（無効）{FriendlyName}" : FriendlyName;

    public override string ToString() => DisplayName;
}

/// <summary>
/// 「既定」または「既定の通信」になっている再生デバイス情報（案内表示用）。
/// </summary>
public sealed record DefaultEndpointInfo(
    string Id,
    string FriendlyName,
    bool IsDefault,
    bool IsCommunications);

/// <summary>
/// 出力退避したプロセスの元のルーティング情報（復元用）。
/// </summary>
public sealed record RoutedProcessEntry(
    uint ProcessId,
    int Role,
    string? OriginalDeviceInterfaceId);

/// <summary>
/// 異常終了後の次回起動時復元用に永続化する出力退避ガード状態。
/// </summary>
public sealed record AudioRouteGuardState(
    string SinkDeviceId,
    string SinkFriendlyName,
    bool OriginalSinkMuted,
    List<RoutedProcessEntry> RoutedProcesses);
