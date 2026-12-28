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
    /// <param name="devices">一覧に出しているデバイス。</param>
    /// <param name="selectedDeviceId">選択中のデバイスID（空文字は自動選択）。</param>
    /// <param name="defaults">「既定」「既定の通信」になっているデバイス。</param>
    /// <param name="turnedDefaultId">選んでいたのに既定になり、一覧から外れたデバイスのID。</param>
    public static string Build(
        IReadOnlyCollection<AudioEndpointInfo> devices,
        string? selectedDeviceId,
        IReadOnlyCollection<DefaultEndpointInfo> defaults,
        string? turnedDefaultId = null)
    {
        var turnedDefault = string.IsNullOrEmpty(turnedDefaultId)
            ? null
            : defaults.FirstOrDefault(d => d.Id.Equals(turnedDefaultId, StringComparison.OrdinalIgnoreCase));
        if (turnedDefault != null)
        {
            var roles = turnedDefault switch
            {
                { IsDefault: true, IsCommunications: true } => "「既定のデバイス」と「既定の通信デバイス」",
                { IsDefault: true } => "「既定のデバイス」",
                _ => "「既定の通信デバイス」"
            };
            var actions = turnedDefault switch
            {
                { IsDefault: true, IsCommunications: true } => "「既定のデバイスとして設定」を選ぶ。もう一度右クリックし、「既定の通信デバイスとして設定」も出ていれば選ぶ",
                { IsDefault: true } => "「既定のデバイスとして設定」を選ぶ",
                _ => "「既定の通信デバイスとして設定」を選ぶ"
            };
            return string.Join("\n",
                $"「{turnedDefault.FriendlyName}」は{roles}になっているため、退避先に使えません。既定を直接外す項目はないので、普段使うデバイスへ移してください。",
                "1. 下の「サウンド設定を開く」を押し、「再生」タブを開く",
                $"2. 普段音を聞いているデバイスを右クリックし、{actions}",
                "3. 「OK」を押して「サウンド」画面を閉じる",
                "4. この画面に戻り、下の「一覧を更新」を押す");
        }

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
                "※ 有効にしたデバイスが「既定のデバイス」や「既定の通信デバイス」になったときは、退避先に使えません。普段音を聞いているデバイスを右クリックし、「既定のデバイスとして設定」「既定の通信デバイスとして設定」を選ぶと、既定がそちらへ移って外れます。");
        }

        if (devices.Any(d => !d.IsDisabled)) return string.Empty;

        var enableText = devices.Count > 0
            ? "上の一覧から「（無効）」と付いたデバイスを選ぶと、サウンド設定が開き、ここに手順が出ます。"
            : "「サウンド設定を開く」で有効にしたあと、「一覧を更新」を押してください。";

        var main = defaults.FirstOrDefault(d => d.IsDefault);
        var comm = defaults.FirstOrDefault(d => d.IsCommunications);
        if (main == null || comm == null || main.Id.Equals(comm.Id, StringComparison.OrdinalIgnoreCase))
        {
            return NoActiveSinkText + "\n" + enableText;
        }

        return string.Join("\n",
            NoActiveSinkText,
            enableText,
            $"【別の方法】いまは「{main.FriendlyName}」が既定、「{comm.FriendlyName}」が既定の通信に分かれています。既定を普段使う1台にまとめると、もう1台を退避先に使えます（配信中、そのデバイスの音は消えます）。",
            "1. 下の「サウンド設定を開く」を押し、「再生」タブを開く",
            $"2. 「{main.FriendlyName}」を残すなら、それを右クリックして「既定の通信デバイスとして設定」を選ぶ。「{comm.FriendlyName}」を残すなら、それを右クリックして「既定のデバイスとして設定」を選ぶ",
            "3. 「OK」で閉じてこの画面に戻り、下の「一覧を更新」を押す");
    }

    /// <summary>
    /// 無効デバイスが選ばれたまま配信開始しようとしたときのメッセージ。
    /// </summary>
    public static string BuildStartBlockedMessage(AudioEndpointInfo disabled)
        => $"退避先「{disabled.FriendlyName}」は無効になっています。サウンド設定で有効にして「一覧を更新」を押すか、別の退避先を選んでください。";
}
