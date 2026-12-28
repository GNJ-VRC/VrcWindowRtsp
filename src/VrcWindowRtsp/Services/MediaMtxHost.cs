using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using VrcWindowRtsp.Native;

namespace VrcWindowRtsp.Services;

/// <summary>
/// MediaMTX を 127.0.0.1・RTSP over TCP 専用で起動・終了管理するホスト。
/// 外部ネットワークや他プロトコル（RTMP / HLS / WebRTC / SRT / MoQ / API 等）はすべて無効化する。
/// </summary>
public sealed class MediaMtxHost : IDisposable
{
    private Process? _process;
    private string? _configPath;
    private readonly StringBuilder _recentLogs = new();
    private readonly object _logLock = new();
    private bool _disposed;

    public bool IsRunning => _process != null && !_process.HasExited;
    public int? ProcessId => _process?.Id;
    public event Action<string>? ExitedUnexpectedly;

    public string RecentLogs
    {
        get
        {
            lock (_logLock) return _recentLogs.ToString();
        }
    }

    /// <summary>
    /// 外部非公開（127.0.0.1固定）・TCP限定・録画無効の MediaMTX 設定 YAML を生成する。
    /// </summary>
    public static string BuildConfigYaml(int port, string streamPath)
    {
        if (port < 1024 || port > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(port), port, "ポート番号は 1024〜65535 の範囲で指定してください。");
        }

        var normalizedPath = (streamPath ?? "live").Trim().Trim('/');
        // パス内の許可文字以外を除去して設定注入を防止
        var safePath = new string(normalizedPath
            .Where(c => (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '-' || c == '_' || c == '/')
            .ToArray())
            .Trim('/');
        if (string.IsNullOrEmpty(safePath)) safePath = "live";

        return $"""
logLevel: warn
logDestinations: [stdout]

readTimeout: 10s
writeTimeout: 10s

api: no
metrics: no
pprof: no
playback: no

rtsp: yes
rtspAddress: 127.0.0.1:{port}
rtspTransports: [tcp]
rtspEncryption: "no"

rtmp: no
hls: no
webrtc: no
srt: no
moq: no

pathDefaults:
  record: no

paths:
  "{safePath}":
    source: publisher
    record: no
""";
    }

    /// <summary>
    /// 指定ポートが 127.0.0.1 で既に使用中かどうかを確認する。
    /// </summary>
    public static bool IsPortInUse(int port)
    {
        try
        {
            using var listener = new TcpListener(IPAddress.Loopback, port);
            listener.Start();
            listener.Stop();
            return false;
        }
        catch (SocketException)
        {
            return true;
        }
    }

    public async Task StartAsync(
        string mediaMtxPath,
        int port,
        string streamPath,
        ChildProcessJob job,
        CancellationToken cancellationToken)
    {
        Stop();

        if (!File.Exists(mediaMtxPath))
        {
            throw new FileNotFoundException($"mediamtx.exe が見つかりません: {mediaMtxPath}", mediaMtxPath);
        }

        if (IsPortInUse(port))
        {
            throw new InvalidOperationException(
                $"ローカルポート 127.0.0.1:{port} は既に使用されています。他のRTSPサーバーを終了するか、設定からポート番号を変更してください。");
        }

        _configPath = Path.Combine(Path.GetTempPath(), $"vrc_mediamtx_{Guid.NewGuid():N}.yml");
        await File.WriteAllTextAsync(_configPath, BuildConfigYaml(port, streamPath), new UTF8Encoding(false), cancellationToken)
            .ConfigureAwait(false);

        lock (_logLock) _recentLogs.Clear();

        var psi = new ProcessStartInfo
        {
            FileName = mediaMtxPath,
            Arguments = $"\"{_configPath}\"",
            WorkingDirectory = Path.GetDirectoryName(mediaMtxPath) ?? AppContext.BaseDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        // 外部環境変数（MTX_*）による 127.0.0.1 バインド変更や録画有効化を防止
        var mtxKeys = psi.Environment.Keys
            .Where(k => k.StartsWith("MTX_", StringComparison.OrdinalIgnoreCase))
            .ToList();
        foreach (var key in mtxKeys)
        {
            psi.Environment.Remove(key);
        }

        var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        process.OutputDataReceived += (_, e) => AppendLog(e.Data);
        process.ErrorDataReceived += (_, e) => AppendLog(e.Data);
        process.Exited += OnProcessExited;

        if (!process.Start())
        {
            throw new InvalidOperationException("mediamtx.exe の起動に失敗しました。");
        }

        _process = process;
        job.Assign(process);
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        // 127.0.0.1:<port> が Listen 状態になるまで最大5秒待機
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (process.HasExited)
            {
                throw new InvalidOperationException($"MediaMTX が起動直後に終了しました (ExitCode: {process.ExitCode})。{RecentLogs}");
            }

            if (await CanConnectLoopbackAsync(port, cancellationToken).ConfigureAwait(false))
            {
                return;
            }

            await Task.Delay(100, cancellationToken).ConfigureAwait(false);
        }

        throw new TimeoutException($"MediaMTX の待受確認 (127.0.0.1:{port}) がタイムアウトしました。{RecentLogs}");
    }

    private static async Task<bool> CanConnectLoopbackAsync(int port, CancellationToken ct)
    {
        try
        {
            using var client = new TcpClient();
            using var link = CancellationTokenSource.CreateLinkedTokenSource(ct);
            link.CancelAfter(200);
            await client.ConnectAsync(IPAddress.Loopback, port, link.Token).ConfigureAwait(false);
            return client.Connected;
        }
        catch
        {
            return false;
        }
    }

    private void OnProcessExited(object? sender, EventArgs e)
    {
        if (sender is Process p && ReferenceEquals(p, _process))
        {
            ExitedUnexpectedly?.Invoke($"MediaMTX が停止しました (ExitCode: {SafeExitCode(p)})。{RecentLogs}");
        }
    }

    private void AppendLog(string? line)
    {
        if (string.IsNullOrWhiteSpace(line)) return;
        lock (_logLock)
        {
            if (_recentLogs.Length > 4000)
            {
                _recentLogs.Remove(0, _recentLogs.Length - 2000);
            }
            _recentLogs.AppendLine(line);
        }
    }

    private static string SafeExitCode(Process p)
    {
        try { return p.ExitCode.ToString(); } catch { return "?"; }
    }

    public void Stop()
    {
        var p = _process;
        _process = null;
        if (p != null)
        {
            p.Exited -= OnProcessExited;
            try
            {
                if (!p.HasExited)
                {
                    p.Kill(entireProcessTree: true);
                    p.WaitForExit(1500);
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

        if (_configPath != null)
        {
            try
            {
                if (File.Exists(_configPath)) File.Delete(_configPath);
            }
            catch
            {
                // 無視
            }
            _configPath = null;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
    }
}
