using System.Text.Json.Serialization;

namespace VrcWindowRtsp.Models;

/// <summary>
/// ローカルJSON設定ファイルに保存・復元するアプリケーション設定。
/// </summary>
public sealed class AppSettings
{
    public int CropTop { get; set; }
    public int CropBottom { get; set; }
    public int CropLeft { get; set; }
    public int CropRight { get; set; }

    public bool ExcludeTitleBar { get; set; } = true;
    public bool HideCursor { get; set; } = true;
    public bool AutoMuteProcess { get; set; } = true;

    /// <summary>ローカル出力退避先の再生デバイスID（空文字 = 非既定デバイスを自動選択）。</summary>
    public string PreferredSinkDeviceId { get; set; } = string.Empty;

    public int OutputWidth { get; set; } = 1280;
    public int OutputHeight { get; set; } = 720;
    public int Fps { get; set; } = 30;
    public int VideoBitrateKbps { get; set; } = 4500;
    public int AudioBitrateKbps { get; set; } = 128;

    /// <summary>エンコーダ選択（auto / h264_nvenc / h264_qsv / h264_amf / libx264）。</summary>
    public string PreferredEncoder { get; set; } = "auto";

    public int RtspPort { get; set; } = 8554;
    public string StreamPath { get; set; } = "live";

    public bool EnableLivePreview { get; set; } = true;
    public bool PreviewEditMode { get; set; } = true;
    public bool MinimizeToTray { get; set; } = true;

    public string LastProcessName { get; set; } = string.Empty;
    public string LastWindowTitle { get; set; } = string.Empty;

    [JsonIgnore]
    public string NormalizedPath
    {
        get
        {
            var raw = (StreamPath ?? "live").Trim().Trim('/');
            var safe = new string(raw
                .Where(c => (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '-' || c == '_' || c == '/')
                .ToArray())
                .Trim('/');
            return string.IsNullOrEmpty(safe) ? "live" : safe;
        }
    }

    /// <summary>VRChat等のローカル動画プレイヤーへ入力する再生URL（127.0.0.1限定・RTSP over TCP）。</summary>
    [JsonIgnore]
    public string RtspPlayUrl => $"rtspt://127.0.0.1:{RtspPort}/{NormalizedPath}";

    /// <summary>FFmpeg が MediaMTX へ配信する内部URL（127.0.0.1固定）。</summary>
    [JsonIgnore]
    public string RtspPublishUrl => $"rtsp://127.0.0.1:{RtspPort}/{NormalizedPath}";

    /// <summary>不正値を安全な範囲に正規化する。</summary>
    public void Normalize()
    {
        CropTop = Math.Max(0, CropTop);
        CropBottom = Math.Max(0, CropBottom);
        CropLeft = Math.Max(0, CropLeft);
        CropRight = Math.Max(0, CropRight);

        if (OutputWidth < 320 || OutputWidth > 3840) OutputWidth = 1280;
        if (OutputHeight < 180 || OutputHeight > 2160) OutputHeight = 720;
        OutputWidth = (OutputWidth / 2) * 2;
        OutputHeight = (OutputHeight / 2) * 2;

        if (Fps < 15 || Fps > 60) Fps = 30;
        if (VideoBitrateKbps < 500 || VideoBitrateKbps > 25000) VideoBitrateKbps = 4500;
        if (AudioBitrateKbps < 64 || AudioBitrateKbps > 320) AudioBitrateKbps = 128;

        if (RtspPort < 1024 || RtspPort > 65535) RtspPort = 8554;
        StreamPath = NormalizedPath;

        if (string.IsNullOrWhiteSpace(PreferredEncoder)) PreferredEncoder = "auto";
    }
}
