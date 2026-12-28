using System.Diagnostics;
using VrcWindowRtsp.Models;

namespace VrcWindowRtsp.Services;

/// <summary>
/// FFmpeg で利用可能な低遅延 H.264 エンコーダ（NVENC / QSV / AMF / libx264）を自動プローブする。
/// </summary>
public static class EncoderProbe
{
    public static readonly IReadOnlyList<EncoderCandidate> AllCandidates = new[]
    {
        new EncoderCandidate("h264_nvenc", "NVIDIA NVENC (GPU / 低遅延)", true),
        new EncoderCandidate("h264_qsv", "Intel QuickSync (GPU / 低遅延)", true),
        new EncoderCandidate("h264_amf", "AMD AMF (GPU / 低遅延)", true),
        new EncoderCandidate("libx264", "libx264 (CPU / ultrafast + zerolatency)", false)
    };

    /// <summary>
    /// 実際に2フレームだけエンコードテストし、動作するエンコーダ一覧を優先順で返す。
    /// </summary>
    public static async Task<List<EncoderCandidate>> ProbeAvailableAsync(
        string ffmpegPath,
        CancellationToken cancellationToken = default)
    {
        var available = new List<EncoderCandidate>();

        foreach (var candidate in AllCandidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (await TestEncoderAsync(ffmpegPath, candidate.Name, cancellationToken).ConfigureAwait(false))
            {
                available.Add(candidate);
            }
        }

        if (available.Count == 0)
        {
            // 最低限 libx264 をフォールバックとして残す
            available.Add(AllCandidates[^1]);
        }

        return available;
    }

    /// <summary>
    /// ユーザー設定と利用可能一覧から最終エンコーダを決定する。
    /// </summary>
    public static EncoderCandidate SelectBest(string preferred, IReadOnlyList<EncoderCandidate> available)
    {
        if (!string.IsNullOrWhiteSpace(preferred) &&
            !preferred.Equals("auto", StringComparison.OrdinalIgnoreCase))
        {
            var matched = available.FirstOrDefault(e => e.Name.Equals(preferred, StringComparison.OrdinalIgnoreCase));
            if (matched != null) return matched;
        }

        return available.FirstOrDefault(e => e.IsHardware)
            ?? available.FirstOrDefault()
            ?? AllCandidates[^1];
    }

    private static async Task<bool> TestEncoderAsync(
        string ffmpegPath,
        string encoderName,
        CancellationToken cancellationToken)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = ffmpegPath,
                Arguments = $"-hide_banner -loglevel error -f lavfi -i color=c=black:s=256x256:r=30:d=0.1 -frames:v 2 -c:v {encoderName} -pix_fmt yuv420p -f null -",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            using var process = Process.Start(psi);
            if (process == null) return false;

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(3));

            try
            {
                await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
                return process.ExitCode == 0;
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                return false;
            }
        }
        catch
        {
            return false;
        }
    }
}
