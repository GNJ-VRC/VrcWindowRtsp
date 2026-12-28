using System.Diagnostics;
using System.IO;
using System.Text;
using VrcWindowRtsp.Models;
using VrcWindowRtsp.Native;

namespace VrcWindowRtsp.Services;

/// <summary>
/// FFmpeg 子プロセスを起動・監視し、低遅延 H.264 + AAC を単一 RTSP over TCP ストリームとして送出する。
/// </summary>
public sealed class FfmpegHost : IDisposable
{
    private Process? _process;
    private readonly StringBuilder _recentErrors = new();
    private readonly object _logLock = new();
    private volatile bool _stopping;
    private bool _disposed;

    public bool IsRunning => _process != null && !_process.HasExited;
    public event Action<string>? ExitedUnexpectedly;

    public string RecentErrors
    {
        get
        {
            lock (_logLock) return _recentErrors.ToString();
        }
    }

    /// <summary>
    /// エンコーダに応じた低遅延・Bフレームなし・短GOPの FFmpeg 引数を構築する。
    /// 出力先は 127.0.0.1 のローカル RTSP のみに固定し、ファイルへの録画保存は一切行わない。
    /// </summary>
    public static string BuildArguments(
        string videoPipePath,
        string audioPipePath,
        AppSettings settings,
        string encoderName)
    {
        settings.Normalize();

        var publishUrl = settings.RtspPublishUrl;
        if (!publishUrl.StartsWith("rtsp://127.0.0.1:", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("配信先はローカルループバック（127.0.0.1）のみ許可されています。");
        }

        var fps = settings.Fps;
        var vBitrate = settings.VideoBitrateKbps;
        var aBitrate = settings.AudioBitrateKbps;
        var gop = Math.Max(15, fps); // GOP = 1秒以下

        var encoderFlags = encoderName switch
        {
            "h264_nvenc" =>
                $"-c:v h264_nvenc -preset p1 -tune ull -rc cbr -zerolatency 1 -profile:v main -bf 0 -g {gop} -forced-idr 1 -b:v {vBitrate}k -maxrate {vBitrate}k -bufsize {vBitrate}k",
            "h264_qsv" =>
                $"-c:v h264_qsv -preset veryfast -low_power 0 -look_ahead 0 -async_depth 1 -profile:v main -bf 0 -g {gop} -b:v {vBitrate}k -maxrate {vBitrate}k -bufsize {vBitrate}k",
            "h264_amf" =>
                $"-c:v h264_amf -usage ultralowlatency -quality speed -rc cbr -profile:v main -bf 0 -g {gop} -b:v {vBitrate}k -maxrate {vBitrate}k -bufsize {vBitrate}k",
            _ =>
                $"-c:v libx264 -preset ultrafast -tune zerolatency -profile:v baseline -bf 0 -g {gop} -keyint_min {gop} -sc_threshold 0 -b:v {vBitrate}k -maxrate {vBitrate}k -bufsize {vBitrate}k"
        };

        return string.Join(' ',
            "-hide_banner -loglevel warning -nostats",
            // 入力0：映像 (Named Pipe / 定速BGRA) ※FFmpeg 9.x以降 -thread_queue_size はmuxer側専用のため入力側には指定しない
            $"-f rawvideo -pix_fmt bgra -s {settings.OutputWidth}x{settings.OutputHeight} -r {fps} -i \"{videoPipePath}\"",
            // 入力1：音声 (Named Pipe / 連続PCM)
            "-f s16le -ar 48000 -ac 2 -i", $"\"{audioPipePath}\"",
            // 映像＋音声を同一ストリームへ統合（ディスク保存なし）
            "-map 0:v:0 -map 1:a:0",
            "-vf format=yuv420p",
            encoderFlags,
            $"-c:a aac -b:a {aBitrate}k -ar 48000 -ac 2",
            "-fflags +nobuffer+genpts -flags +low_delay",
            "-f rtsp -rtsp_transport tcp -muxdelay 0 -muxpreload 0",
            $"\"{publishUrl}\"");
    }

    public void Start(
        string ffmpegPath,
        string videoPipePath,
        string audioPipePath,
        AppSettings settings,
        string encoderName,
        ChildProcessJob job)
    {
        Stop();

        if (!File.Exists(ffmpegPath))
        {
            throw new FileNotFoundException($"ffmpeg.exe が見つかりません: {ffmpegPath}", ffmpegPath);
        }

        lock (_logLock) _recentErrors.Clear();
        _stopping = false;

        var args = BuildArguments(videoPipePath, audioPipePath, settings, encoderName);
        var psi = new ProcessStartInfo
        {
            FileName = ffmpegPath,
            Arguments = args,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = false,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            StandardErrorEncoding = Encoding.UTF8
        };

        var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        process.ErrorDataReceived += (_, e) => AppendError(e.Data);
        process.Exited += OnProcessExited;

        if (!process.Start())
        {
            throw new InvalidOperationException("ffmpeg.exe の起動に失敗しました。");
        }

        _process = process;
        job.Assign(process);
        process.BeginErrorReadLine();
    }

    private void OnProcessExited(object? sender, EventArgs e)
    {
        if (_stopping) return;
        if (sender is Process p && ReferenceEquals(p, _process))
        {
            var code = "?";
            try { code = p.ExitCode.ToString(); } catch { }
            ExitedUnexpectedly?.Invoke($"FFmpeg エンコードが終了しました (ExitCode: {code})。{RecentErrors}");
        }
    }

    private void AppendError(string? line)
    {
        if (string.IsNullOrWhiteSpace(line)) return;
        lock (_logLock)
        {
            if (_recentErrors.Length > 4000)
            {
                _recentErrors.Remove(0, _recentErrors.Length - 2000);
            }
            _recentErrors.AppendLine(line);
        }
    }

    public void Stop()
    {
        _stopping = true;
        var p = _process;
        _process = null;
        if (p == null) return;

        p.Exited -= OnProcessExited;
        try
        {
            if (!p.HasExited)
            {
                try
                {
                    p.StandardInput.WriteLine("q");
                    p.StandardInput.Flush();
                }
                catch { }

                if (!p.WaitForExit(1200))
                {
                    p.Kill(entireProcessTree: true);
                    p.WaitForExit(1000);
                }
            }
        }
        catch
        {
            // 無視
        }
        finally
        {
            p.Dispose();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
    }
}
