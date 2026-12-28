using System.Diagnostics;
using System.IO.Pipes;
using VrcWindowRtsp.Native;

namespace VrcWindowRtsp.Services;

/// <summary>
/// 単一マスタークロック（Stopwatch / QPC）に基づき、
/// 映像（定速CFR BGRA）と音声（連続10ms PCMチャンク・無音補間）を
/// 2本の Named Pipe 経由で FFmpeg へ同期送出するパイプライン。
/// </summary>
public sealed class SyncStreamPipeline : IDisposable
{
    private const int AudioChunkMs = 10;
    private const int AudioChunkBytes = WasapiProcessAudio.BytesPerSecond * AudioChunkMs / 1000; // 1920 bytes

    private readonly int _width;
    private readonly int _height;
    private readonly int _fps;
    private readonly Func<byte[], int, int, bool> _videoProvider;
    private readonly Func<byte[], int, int, int> _audioProvider;

    private NamedPipeServerStream? _videoPipe;
    private NamedPipeServerStream? _audioPipe;
    private CancellationTokenSource? _cts;
    private Thread? _videoThread;
    private Thread? _audioThread;
    private bool _timerPeriodActive;
    private volatile bool _running;
    private bool _disposed;

    private long _startTimestamp;
    private long _sentVideoFrames;
    private long _sentAudioChunks;

    public string VideoPipeName { get; }
    public string AudioPipeName { get; }
    public string VideoPipePath => $@"\\.\pipe\{VideoPipeName}";
    public string AudioPipePath => $@"\\.\pipe\{AudioPipeName}";

    public long SentVideoFrames => Interlocked.Read(ref _sentVideoFrames);
    public long SentAudioChunks => Interlocked.Read(ref _sentAudioChunks);
    public double ElapsedSeconds => _startTimestamp == 0 ? 0 : Stopwatch.GetElapsedTime(_startTimestamp).TotalSeconds;

    public event Action<string>? Faulted;

    public SyncStreamPipeline(
        int width,
        int height,
        int fps,
        Func<byte[], int, int, bool> videoProvider,
        Func<byte[], int, int, int> audioProvider)
    {
        _width = width;
        _height = height;
        _fps = fps;
        _videoProvider = videoProvider;
        _audioProvider = audioProvider;

        var id = Guid.NewGuid().ToString("N")[..12];
        VideoPipeName = $"vrc_rtsp_v_{id}";
        AudioPipeName = $"vrc_rtsp_a_{id}";
    }

    /// <summary>
    /// 2本の名前付きパイプを作成し、接続待機タスクを開始する。
    /// </summary>
    public async Task WaitForConnectionsAndStartAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        var frameBytes = _width * _height * 4;
        _videoPipe = new NamedPipeServerStream(
            VideoPipeName,
            PipeDirection.Out,
            1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous,
            0,
            Math.Max(frameBytes * 2, 1024 * 1024));

        _audioPipe = new NamedPipeServerStream(
            AudioPipeName,
            PipeDirection.Out,
            1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous,
            0,
            WasapiProcessAudio.BytesPerSecond / 2);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);

        Win32Native.timeBeginPeriod(1);
        _timerPeriodActive = true;
        _cts = new CancellationTokenSource();
        _startTimestamp = 0;
        _sentVideoFrames = 0;
        _sentAudioChunks = 0;
        _running = true;

        try
        {
            // FFmpeg は入力0（映像パイプ）を開いて最初のフレームを読み終えてから入力1（音声パイプ）を開くため、
            // 映像側・音声側それぞれ接続完了し次第、単一マスタークロック起点 T0 を共有して送出スレッドを開始する。
            var videoConnectTask = _videoPipe.WaitForConnectionAsync(timeoutCts.Token).ContinueWith(t =>
            {
                t.GetAwaiter().GetResult();
                var now = Stopwatch.GetTimestamp();
                Interlocked.CompareExchange(ref _startTimestamp, now, 0);
                _videoThread = new Thread(() => VideoPumpLoop(_cts.Token))
                {
                    IsBackground = true,
                    Name = "SyncVideoPipePump",
                    Priority = ThreadPriority.AboveNormal
                };
                _videoThread.Start();
            }, timeoutCts.Token, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

            var audioConnectTask = _audioPipe.WaitForConnectionAsync(timeoutCts.Token).ContinueWith(t =>
            {
                t.GetAwaiter().GetResult();
                var now = Stopwatch.GetTimestamp();
                Interlocked.CompareExchange(ref _startTimestamp, now, 0);
                _audioThread = new Thread(() => AudioPumpLoop(_cts.Token))
                {
                    IsBackground = true,
                    Name = "SyncAudioPipePump",
                    Priority = ThreadPriority.Highest
                };
                _audioThread.Start();
            }, timeoutCts.Token, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

            await Task.WhenAll(videoConnectTask, audioConnectTask).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            Stop();
            throw new TimeoutException("FFmpeg からのパイプ接続がタイムアウトしました。");
        }
        catch
        {
            Stop();
            throw;
        }
    }

    private void VideoPumpLoop(CancellationToken token)
    {
        var pipe = _videoPipe;
        if (pipe == null) return;

        var frameBuffer = new byte[_width * _height * 4];
        WgcVideoCapture.FillOpaqueBlack(frameBuffer);

        var freq = (double)Stopwatch.Frequency;
        var frameIntervalTicks = freq / _fps;
        long frameIndex = 0;

        try
        {
            while (_running && !token.IsCancellationRequested && pipe.IsConnected)
            {
                var targetTick = _startTimestamp + (long)Math.Round(frameIndex * frameIntervalTicks);
                SleepUntilTick(targetTick, token);
                if (!_running || token.IsCancellationRequested) break;

                // 大きく遅延（500ms超）していた場合は現在時刻基準へ引き上げ、音声との累積ズレを防ぐ
                var now = Stopwatch.GetTimestamp();
                var lagTicks = now - targetTick;
                if (lagTicks > freq * 0.5)
                {
                    frameIndex = (long)((now - _startTimestamp) / frameIntervalTicks);
                }

                _videoProvider(frameBuffer, _width, _height);
                pipe.Write(frameBuffer, 0, frameBuffer.Length);

                frameIndex++;
                Interlocked.Increment(ref _sentVideoFrames);
            }
        }
        catch (Exception ex)
        {
            if (_running && !token.IsCancellationRequested)
            {
                Faulted?.Invoke($"映像パイプ送出エラー: {ex.Message}");
            }
        }
    }

    private void AudioPumpLoop(CancellationToken token)
    {
        var pipe = _audioPipe;
        if (pipe == null) return;

        var chunkBuffer = new byte[AudioChunkBytes];
        var freq = (double)Stopwatch.Frequency;
        var chunkIntervalTicks = freq * AudioChunkMs / 1000.0;
        long chunkIndex = 0;

        try
        {
            while (_running && !token.IsCancellationRequested && pipe.IsConnected)
            {
                var targetTick = _startTimestamp + (long)Math.Round(chunkIndex * chunkIntervalTicks);
                SleepUntilTick(targetTick, token);
                if (!_running || token.IsCancellationRequested) break;

                var now = Stopwatch.GetTimestamp();
                var lagTicks = now - targetTick;
                if (lagTicks > freq * 0.5)
                {
                    // 大幅遅延時も音声タイムラインを整えて追従
                    var skipChunks = (long)(lagTicks / chunkIntervalTicks);
                    chunkIndex += Math.Max(0, skipChunks - 1);
                }

                _audioProvider(chunkBuffer, 0, chunkBuffer.Length);
                pipe.Write(chunkBuffer, 0, chunkBuffer.Length);

                chunkIndex++;
                Interlocked.Increment(ref _sentAudioChunks);
            }
        }
        catch (Exception ex)
        {
            if (_running && !token.IsCancellationRequested)
            {
                Faulted?.Invoke($"音声パイプ送出エラー: {ex.Message}");
            }
        }
    }

    private static void SleepUntilTick(long targetTick, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            var remainingTicks = targetTick - Stopwatch.GetTimestamp();
            if (remainingTicks <= 0) return;

            var remainingMs = remainingTicks * 1000.0 / Stopwatch.Frequency;
            if (remainingMs > 2.5)
            {
                Thread.Sleep((int)(remainingMs - 1.5));
            }
            else if (remainingMs > 0.5)
            {
                Thread.Sleep(1);
            }
            else
            {
                Thread.SpinWait(64);
            }
        }
    }

    public void Stop()
    {
        _running = false;
        try { _cts?.Cancel(); } catch { }

        try { _videoPipe?.Dispose(); } catch { }
        try { _audioPipe?.Dispose(); } catch { }
        _videoPipe = null;
        _audioPipe = null;

        try { _videoThread?.Join(500); } catch { }
        try { _audioThread?.Join(500); } catch { }
        _videoThread = null;
        _audioThread = null;

        _cts?.Dispose();
        _cts = null;

        if (_timerPeriodActive)
        {
            Win32Native.timeEndPeriod(1);
            _timerPeriodActive = false;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
    }
}
