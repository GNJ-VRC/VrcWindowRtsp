using VrcWindowRtsp.Models;

namespace VrcWindowRtsp.Services;

/// <summary>
/// 退避先デバイスの選択状態から、画面に出す案内文と配信開始可否を判定する。
/// </summary>
public static class SinkDeviceGuidance
{
    private const string NoActiveSinkText =
        "退避先に使える再生デバイスがありません。既定・既定の通信デバイスは二重音声・通話消音防止のため除外されます。" +
        "使っていない再生デバイス（モニター音声等）を Windows のサウンド設定で1つ有効にしてください。";

    /// <summary>
    /// 一覧に出すデバイスを選ぶ。有効な退避先があればそれだけを、1件もないときに限り無効デバイスを返す。
    /// </summary>
    public static IReadOnlyList<AudioEndpointInfo> SelectVisibleDevices(
        IReadOnlyList<AudioEndpointInfo> active,
        IReadOnlyList<AudioEndpointInfo> disabled)
        => active.Count > 0 ? active : disabled;

    /// <summary>
    /// 選択中のデバイスが無効化されていればその情報を返す。自動選択・有効デバイス・未検出なら null。
    /// </summary>
    public static AudioEndpointInfo? FindDisabledSelection(IEnumerable<AudioEndpointInfo> devices, string? selectedDeviceId)
        => string.IsNullOrWhiteSpace(selectedDeviceId)
            ? null
            : devices.FirstOrDefault(d => d.IsDisabled && d.Id.Equals(selectedDeviceId, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// 案内文を組み立てる。有効な退避先があり、無効デバイスも選ばれていなければ空文字を返す。
    /// </summary>
    public static string Build(IReadOnlyCollection<AudioEndpointInfo> devices, string? selectedDeviceId)
    {
        var disabled = FindDisabledSelection(devices, selectedDeviceId);
        if (disabled != null)
        {
            return string.Join("\n",
                $"「{disabled.FriendlyName}」は今 Windows で無効になっています。開いた「サウンド」画面で、次の順に有効にしてください。",
                "（画面が出ていないときは、下の「サウンド設定を開く」を押す）",
                "1. 上の「再生」タブを開く",
                "2. デバイスが並ぶ枠の中を右クリックし、「無効なデバイスの表示」にチェックを付ける（付いていればそのまま）",
                $"3. 「無効」と書かれた「{disabled.FriendlyName}」を右クリックし、「有効」を押す（名前は2行に分かれて表示されます）",
                "4. 「OK」を押して「サウンド」画面を閉じる",
                "5. この画面に戻り、下の「一覧を更新」を押す。この案内が消えれば完了です",
                "※「既定のデバイス」「既定の通信デバイス」には設定しないでください。二重音声・通話消音防止のため、退避先に使えなくなります。");
        }

        if (devices.Any(d => !d.IsDisabled)) return string.Empty;

        return NoActiveSinkText + "\n" + (devices.Count > 0
            ? "上の一覧から「（無効）」と付いたデバイスを選ぶと、サウンド設定が開き、ここに手順が出ます。"
            : "「サウンド設定を開く」で有効にしたあと、「一覧を更新」を押してください。");
    }

    /// <summary>
    /// 無効デバイスが選ばれたまま配信開始しようとしたときのメッセージ。
    /// </summary>
    public static string BuildStartBlockedMessage(AudioEndpointInfo disabled)
        => $"退避先「{disabled.FriendlyName}」は無効になっています。サウンド設定で有効にして「一覧を更新」を押すか、別の退避先を選んでください。";
}
