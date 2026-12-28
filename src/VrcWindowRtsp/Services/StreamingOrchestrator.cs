using System.IO;
using VrcWindowRtsp.Models;
using VrcWindowRtsp.Native;

namespace VrcWindowRtsp.Services;

/// <summary>
/// WGC映像キャプチャ・WASAPI音声キャプチャ・自動ミュート・同期パイプライン・
/// MediaMTX・FFmpeg のライフサイクルを一元管理するオーケストレーター。
/// </summary>
public sealed class StreamingOrchestrator : IDisposable
{
    private readonly SettingsStore _settingsStore;
    private readonly ProcessAudioMuter _muter;
    private readonly SemaphoreSlim _stateLock = new(1, 1);

    private ChildProcessJob? _job;
    private MediaMtxHost? _mediaMtx;
    private FfmpegHost? _ffmpeg;
    private SyncStreamPipeline? _pipeline;
    private WasapiProcessAudio? _audioCapture;
    private WgcVideoCapture? _streamVideoCapture;
    private WgcVideoCapture? _previewVideoCapture;

    private IReadOnlyList<EncoderCandidate>? _cachedEncoders;
    private volatile StreamStatus _status = StreamStatus.Idle;
    private volatile bool _rawPreviewEnabled = true;
    private bool _disposed;

    public StreamStatus Status => _status;
    public string ActiveEncoderName { get; private set; } = string.Empty;
    public float CurrentAudioLevel => _audioCapture?.PeakLevel ?? 0f;
    public double ConsecutiveSilentSeconds => _audioCapture?.ConsecutiveSilentSeconds ?? 0;
    public long SentVideoFrames => _pipeline?.SentVideoFrames ?? 0;
    public long SentAudioChunks => _pipeline?.SentAudioChunks ?? 0;
    public double StreamElapsedSeconds => _pipeline?.ElapsedSeconds ?? 0;
    public bool IsMutingActive => _muter.IsRoutingActive;

    /// <summary>元画面（クロップ前・枠編集モード）のプレビュー配信を有効にするか。</summary>
    public bool RawPreviewEnabled
    {
        get => _rawPreviewEnabled;
        set
        {
            _rawPreviewEnabled = value;
            if (_streamVideoCapture != null) _streamVideoCapture.RawPreviewEnabled = value;
            if (_previewVideoCapture != null) _previewVideoCapture.RawPreviewEnabled = value;
        }
    }

    public event Action<StreamStatus, string>? StatusChanged;
    public event Action<byte[], int, int>? PreviewFrameReady;
    public event Action<byte[], int, int>? RawPreviewFrameReady;
    public event Action<string>? LogMessage;

    public StreamingOrchestrator(SettingsStore settingsStore, ProcessAudioMuter muter)
    {
        _settingsStore = settingsStore;
        _muter = muter;
    }

    /// <summary>
    /// 外部バイナリ（ffmpeg.exe / mediamtx.exe）の配置パスを探索する。
    /// </summary>
    public static (string? FfmpegPath, string? MediaMtxPath) ResolveToolPaths()
    {
        var baseDir = AppContext.BaseDirectory;
        var candidates = new List<string>
        {
            Path.Combine(baseDir, "tools"),
            baseDir,
            Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "..", "tools"))
        };

        string? ffmpeg = null;
        string? mediamtx = null;

        foreach (var dir in candidates)
        {
            if (ffmpeg == null)
            {
                var p = Path.Combine(dir, "ffmpeg.exe");
                if (File.Exists(p)) ffmpeg = p;
            }
            if (mediamtx == null)
            {
                var p = Path.Combine(dir, "mediamtx.exe");
                if (File.Exists(p)) mediamtx = p;
            }
        }

        return (ffmpeg, mediamtx);
    }

    /// <summary>
    /// 利用可能なエンコーダ一覧をプローブする（結果はキャッシュ）。
    /// </summary>
    public async Task<IReadOnlyList<EncoderCandidate>> GetAvailableEncodersAsync(CancellationToken ct = default)
    {
        if (_cachedEncoders != null) return _cachedEncoders;

        var (ffmpeg, _) = ResolveToolPaths();
        if (ffmpeg == null)
        {
            return EncoderProbe.AllCandidates;
        }

        _cachedEncoders = await EncoderProbe.ProbeAvailableAsync(ffmpeg, ct).ConfigureAwait(false);
        return _cachedEncoders;
    }

    /// <summary>
    /// 待機中のプレビュー専用キャプチャを開始・切替する。
    /// </summary>
    public void StartOrUpdatePreview(WindowInfo? target, VideoTransformConfig config, bool enabled)
    {
        // 配信中は配信側キャプチャの変換設定だけ更新
        if (_streamVideoCapture != null)
        {
            _streamVideoCapture.UpdateConfig(config);
            return;
        }

        StopPreviewOnly();

        if (!enabled || target == null || !Win32Native.IsWindow(target.Handle))
        {
            return;
        }

        try
        {
            var cap = new WgcVideoCapture(target.Handle, config)
            {
                RawPreviewEnabled = _rawPreviewEnabled
            };
            cap.PreviewFrameReady += OnPreviewFrame;
            cap.RawPreviewFrameReady += OnRawPreviewFrame;
            cap.TargetClosed += () => LogMessage?.Invoke("プレビュー対象のウィンドウが閉じられました。");
            cap.Start();
            _previewVideoCapture = cap;
        }
        catch (Exception ex)
        {
            LogMessage?.Invoke($"プレビュー開始失敗: {ex.Message}");
        }
    }

    public void UpdateTransformConfig(VideoTransformConfig config)
    {
        _streamVideoCapture?.UpdateConfig(config);
        _previewVideoCapture?.UpdateConfig(config);
    }

    public void StopPreviewOnly()
    {
        var prev = _previewVideoCapture;
        _previewVideoCapture = null;
        if (prev != null)
        {
            prev.PreviewFrameReady -= OnPreviewFrame;
            prev.RawPreviewFrameReady -= OnRawPreviewFrame;
            prev.Dispose();
        }
    }

    /// <summary>
    /// ローカルRTSP配信を開始する。
    /// </summary>
    public async Task StartStreamingAsync(
        WindowInfo target,
        AppSettings settings,
        VideoTransformConfig transformConfig,
        CancellationToken cancellationToken = default)
    {
        // UI（STA）スレッドをブロックしないよう、初期化処理をバックグラウンド（MTA / ThreadPool）で実行
        await Task.Run(async () =>
        {
            await _stateLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (_status is StreamStatus.Streaming or StreamStatus.Starting)
                {
                    return;
                }

                SetStatus(StreamStatus.Starting, "配信を準備中...");

                // 無効化されたデバイスが退避先に選ばれたままなら、別デバイスへ黙って切り替えず有効化を案内して中止する
                if (settings.AutoMuteProcess)
                {
                    var disabledSink = SinkDeviceGuidance.FindDisabledSelection(
                        ProcessAudioMuter.EnumerateDisabledSinks(),
                        settings.PreferredSinkDeviceId);
                    if (disabledSink != null)
                    {
                        throw new InvalidOperationException(SinkDeviceGuidance.BuildStartBlockedMessage(disabledSink));
                    }
                }

                if (!Win32Native.IsWindow(target.Handle))
                {
                    throw new InvalidOperationException("選択されたウィンドウが見つかりません。一覧を更新してください。");
                }

                var (ffmpegPath, mediaMtxPath) = ResolveToolPaths();
                if (ffmpegPath == null || mediaMtxPath == null)
                {
                    var missing = new List<string>();
                    if (ffmpegPath == null) missing.Add("ffmpeg.exe");
                    if (mediaMtxPath == null) missing.Add("mediamtx.exe");
                    throw new FileNotFoundException(
                        $"必要な外部ツールが見つかりません: {string.Join(", ", missing)}。実行フォルダ内の tools\\ フォルダへ配置してください（scripts\\fetch-tools.ps1 でも取得できます）。");
                }

                StopPreviewOnly();

                var availableEncoders = await GetAvailableEncodersAsync(cancellationToken).ConfigureAwait(false);
                var chosenEncoder = EncoderProbe.SelectBest(settings.PreferredEncoder, availableEncoders);
                ActiveEncoderName = chosenEncoder.Name;
                LogMessage?.Invoke($"使用エンコーダ: {chosenEncoder.DisplayName}");

                _job = new ChildProcessJob();

                // 1. 映像キャプチャ開始（WGC）
                _streamVideoCapture = new WgcVideoCapture(target.Handle, transformConfig)
                {
                    RawPreviewEnabled = _rawPreviewEnabled
                };
                _streamVideoCapture.PreviewFrameReady += OnPreviewFrame;
                _streamVideoCapture.RawPreviewFrameReady += OnRawPreviewFrame;
                _streamVideoCapture.TargetClosed += OnTargetWindowClosed;
                _streamVideoCapture.Start();

                // 2. プロセス別音声キャプチャ開始（WASAPI Process Loopback）
                _audioCapture = new WasapiProcessAudio(target.RootProcessId);
                _audioCapture.Faulted += OnPipelineFaulted;
                _audioCapture.Start();

                // 3. ローカル出力の無音化（出力退避＋退避先エンドポイントミュート方式で配信音声は100%維持）
                if (settings.AutoMuteProcess)
                {
                    var (_, muteMessage) = _muter.StartLocalSilence(target.RootProcessId, settings.PreferredSinkDeviceId);
                    LogMessage?.Invoke(muteMessage);
                }

                // 4. MediaMTX 起動（127.0.0.1・TCP限定）
                _mediaMtx = new MediaMtxHost();
                _mediaMtx.ExitedUnexpectedly += OnPipelineFaulted;
                await _mediaMtx.StartAsync(mediaMtxPath, settings.RtspPort, settings.NormalizedPath, _job, cancellationToken)
                    .ConfigureAwait(false);

                // 5. 同期パイプライン待機 & FFmpeg 起動
                _pipeline = new SyncStreamPipeline(
                    settings.OutputWidth,
                    settings.OutputHeight,
                    settings.Fps,
                    (buf, w, h) => _streamVideoCapture?.CopyLatestFrame(buf, w, h) ?? false,
                    (buf, off, cnt) => _audioCapture?.ReadPcmOrSilence(buf, off, cnt) ?? 0);
                _pipeline.Faulted += OnPipelineFaulted;

                var connectTask = _pipeline.WaitForConnectionsAndStartAsync(TimeSpan.FromSeconds(10), cancellationToken);

                _ffmpeg = new FfmpegHost();
                _ffmpeg.ExitedUnexpectedly += OnPipelineFaulted;
                _ffmpeg.Start(ffmpegPath, _pipeline.VideoPipePath, _pipeline.AudioPipePath, settings, chosenEncoder.Name, _job);

                await connectTask.ConfigureAwait(false);

                SetStatus(StreamStatus.Streaming, $"配信中 ({chosenEncoder.Name} / {settings.OutputWidth}x{settings.OutputHeight} {settings.Fps}fps)");
                LogMessage?.Invoke($"RTSP配信を開始しました: {settings.RtspPlayUrl}");
            }
            catch (Exception ex)
            {
                await CleanupInternalAsync().ConfigureAwait(false);
                SetStatus(StreamStatus.Error, ex.Message);
                LogMessage?.Invoke($"配信開始エラー: {ex.Message}");
            }
            finally
            {
                _stateLock.Release();
            }
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// 配信を安全に停止し、ミュート状態を確実に復元する。
    /// </summary>
    public async Task StopStreamingAsync(string? reason = null, bool isError = false)
    {
        await _stateLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_status is StreamStatus.Idle or StreamStatus.Stopping && _mediaMtx == null && _ffmpeg == null)
            {
                _muter.StopAndRestore();
                return;
            }

            SetStatus(StreamStatus.Stopping, "配信を停止中...");
            await CleanupInternalAsync().ConfigureAwait(false);

            if (isError)
            {
                SetStatus(StreamStatus.Error, reason ?? "配信中にエラーが発生しました。");
            }
            else
            {
                SetStatus(StreamStatus.Idle, reason ?? "待機中");
            }
        }
        finally
        {
            _stateLock.Release();
        }
    }

    private Task CleanupInternalAsync()
    {
        return Task.Run(() =>
        {
            // パイプライン停止
            var pipe = _pipeline;
            _pipeline = null;
            if (pipe != null)
            {
                pipe.Faulted -= OnPipelineFaulted;
                pipe.Dispose();
            }

            // FFmpeg 停止
            var ffmpeg = _ffmpeg;
            _ffmpeg = null;
            if (ffmpeg != null)
            {
                ffmpeg.ExitedUnexpectedly -= OnPipelineFaulted;
                ffmpeg.Dispose();
            }

            // MediaMTX 停止
            var mtx = _mediaMtx;
            _mediaMtx = null;
            if (mtx != null)
            {
                mtx.ExitedUnexpectedly -= OnPipelineFaulted;
                mtx.Dispose();
            }

            // 音声キャプチャ停止
            var audio = _audioCapture;
            _audioCapture = null;
            if (audio != null)
            {
                audio.Faulted -= OnPipelineFaulted;
                audio.Dispose();
            }

            // 映像キャプチャ停止
            var video = _streamVideoCapture;
            _streamVideoCapture = null;
            if (video != null)
            {
                video.PreviewFrameReady -= OnPreviewFrame;
                video.RawPreviewFrameReady -= OnRawPreviewFrame;
                video.TargetClosed -= OnTargetWindowClosed;
                video.Dispose();
            }

            // Job Object 破棄（残存子プロセスをOSレベルで終了）
            var job = _job;
            _job = null;
            job?.Dispose();

            // 必ずミュート状態を復元
            _muter.StopAndRestore();
            ActiveEncoderName = string.Empty;
        });
    }

    private void OnTargetWindowClosed()
    {
        if (_status is StreamStatus.Streaming or StreamStatus.Starting)
        {
            LogMessage?.Invoke("対象ウィンドウが閉じられたため配信を停止します。");
            _ = StopStreamingAsync("対象ウィンドウが閉じられました。配信を停止しました。", isError: true);
        }
    }

    private void OnPipelineFaulted(string message)
    {
        if (_status is StreamStatus.Streaming or StreamStatus.Starting)
        {
            LogMessage?.Invoke($"異常検知: {message}");
            _ = StopStreamingAsync(message, isError: true);
        }
    }

    private void OnPreviewFrame(byte[] bgra, int width, int height)
    {
        PreviewFrameReady?.Invoke(bgra, width, height);
    }

    private void OnRawPreviewFrame(byte[] bgra, int width, int height)
    {
        RawPreviewFrameReady?.Invoke(bgra, width, height);
    }

    private void SetStatus(StreamStatus status, string message)
    {
        _status = status;
        StatusChanged?.Invoke(status, message);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopPreviewOnly();
        try { CleanupInternalAsync().Wait(3000); } catch { }
        _stateLock.Dispose();
    }
}
