using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using VrcWindowRtsp.Models;
using VrcWindowRtsp.Native;
using VrcWindowRtsp.Services;

// VrcWindowRtsp の主要コンポーネント・構造体レイアウト・実機API動作を検証するセルフテスト。
Console.OutputEncoding = System.Text.Encoding.UTF8;
Console.WriteLine("=== VrcWindowRtsp セルフテスト開始 ===");

int passed = 0;
int failed = 0;

void RunTest(string name, Action test)
{
    try
    {
        test();
        Console.WriteLine($"[PASS] {name}");
        passed++;
    }
    catch (Exception ex)
    {
        Console.WriteLine($"[FAIL] {name}: {ex.Message}");
        failed++;
    }
}

void Assert(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

// 指定プロセスが待受中の TCP / UDP エンドポイントを netstat から取得する（IPv4 / IPv6）
List<string> GetListeningEndpoints(int processId)
{
    using var netstat = Process.Start(new ProcessStartInfo
    {
        FileName = Path.Combine(Environment.SystemDirectory, "netstat.exe"),
        Arguments = "-ano",
        UseShellExecute = false,
        CreateNoWindow = true,
        RedirectStandardOutput = true
    }) ?? throw new InvalidOperationException("netstat の起動に失敗しました。");
    var output = netstat.StandardOutput.ReadToEnd();
    netstat.WaitForExit();

    return output.Split('\n')
        .Select(line => line.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        .Where(c => c.Length >= 4 && c[^1] == processId.ToString())
        // TCP は待受（相手側ポートが 0）のみ、UDP は開いているものすべて
        .Where(c => c[0] == "UDP" || (c[0] == "TCP" && c[2].EndsWith(":0")))
        .Select(c => $"{c[0]} {c[1]}")
        .Distinct()
        .ToList();
}

// 1. x64 構造体レイアウト検証
RunTest("構造体サイズ検証 (JobObject / PROPVARIANT)", () =>
{
    var jobSize = Marshal.SizeOf<Win32Native.JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
    Assert(jobSize == 144, $"JOBOBJECT_EXTENDED_LIMIT_INFORMATION のサイズが 144 ではありません: {jobSize}");

    var propSize = Marshal.SizeOf<WasapiInterop.PROPVARIANT_BLOB>();
    Assert(propSize == 24, $"PROPVARIANT_BLOB のサイズが 24 ではありません: {propSize}");

    var waveSize = Marshal.SizeOf<WasapiInterop.WAVEFORMATEX>();
    Assert(waveSize == 18, $"WAVEFORMATEX のサイズが 18 ではありません: {waveSize}");
});

// 2. WindowEnumerator 検証
RunTest("WindowEnumerator ウィンドウ列挙", () =>
{
    var windows = WindowEnumerator.EnumerateWindows();
    Console.WriteLine($"       検出ウィンドウ数: {windows.Count}");
    foreach (var w in windows.Take(5))
    {
        Console.WriteLine($"       - {w.DisplayLabel} [{w.Width}x{w.Height}] OffsetT={w.ClientTopOffset}");
    }
    // テスト環境（ヘッドレス/サンドボックス）でも例外なく列挙できることを確認
    Assert(windows != null, "戻り値が null です。");
});

// 3. MediaMtxHost 設定YAML検証
RunTest("MediaMtxHost 127.0.0.1固定・TCP限定・録画無効YAML生成", () =>
{
    var yaml = MediaMtxHost.BuildConfigYaml(8554, "live");
    Assert(yaml.Contains("rtspAddress: 127.0.0.1:8554"), "rtspAddress が 127.0.0.1:8554 に固定されていません。");
    Assert(yaml.Contains("rtspTransports: [tcp]"), "rtspTransports が [tcp] に限定されていません。");
    Assert(yaml.Contains("rtmp: no"), "rtmp が無効化されていません。");
    Assert(yaml.Contains("hls: no"), "hls が無効化されていません。");
    Assert(yaml.Contains("webrtc: no"), "webrtc が無効化されていません。");
    Assert(yaml.Contains("srt: no"), "srt が無効化されていません。");
    Assert(yaml.Contains("moq: no"), "moq が無効化されていません（既定で有効なため、外向きに 8892 / 8893 が開きます）。");
    Assert(yaml.Contains("api: no"), "api が無効化されていません。");
    Assert(yaml.Contains("playback: no"), "playback が無効化されていません。");
    Assert(yaml.Contains("pathDefaults:\n  record: no") || yaml.Contains("record: no"), "record: no が明示されていません。");
    Assert(!yaml.Contains("0.0.0.0"), "0.0.0.0 が含まれています。");

    // 不正パス注入が無害化されること
    var injected = MediaMtxHost.BuildConfigYaml(8554, "live\"; record: yes");
    Assert(!injected.Contains("record: yes"), "パス注入により record: yes が混入しています。");
});

// 4. FFmpeg 低遅延引数検証
RunTest("FfmpegHost 低遅延・同期・127.0.0.1固定・録画なし引数生成", () =>
{
    var settings = new AppSettings { OutputWidth = 1280, OutputHeight = 720, Fps = 30, RtspPort = 8554, StreamPath = "live" };
    var nvenc = FfmpegHost.BuildArguments(@"\\.\pipe\v", @"\\.\pipe\a", settings, "h264_nvenc");
    Assert(nvenc.Contains("-bf 0"), "Bフレーム無効 (-bf 0) がありません。");
    Assert(nvenc.Contains("-g 30"), "GOP 1秒以下 (-g 30) がありません。");
    Assert(nvenc.Contains("-map 0:v:0 -map 1:a:0"), "映像・音声の単一ストリーム統合マップがありません。");
    Assert(nvenc.Contains("-rtsp_transport tcp"), "RTSP over TCP 指定がありません。");
    Assert(nvenc.Contains("\"rtsp://127.0.0.1:8554/live\""), "ローカル配信URLが一致しません。");
    Assert(!nvenc.Contains(".mp4") && !nvenc.Contains(".mkv"), "動画ファイル出力指定が混入しています。");

    var x264 = FfmpegHost.BuildArguments(@"\\.\pipe\v", @"\\.\pipe\a", settings, "libx264");
    Assert(x264.Contains("-preset ultrafast -tune zerolatency"), "libx264 低遅延プリセットがありません。");

    // 危険文字を含む StreamPath の無害化確認
    var unsafeSettings = new AppSettings { StreamPath = "live -f mp4 out.mp4" };
    unsafeSettings.Normalize();
    Assert(!unsafeSettings.NormalizedPath.Contains(' ') && !unsafeSettings.NormalizedPath.Contains('.'),
        $"危険文字が除去されていません: {unsafeSettings.NormalizedPath}");
});

// 5. クロップ＋16:9レターボックス変換検証
RunTest("WgcVideoCapture クロップ＆16:9黒帯パディング変換", () =>
{
    var rect = WgcVideoCapture.ClampCropRect(1000, 800, 2000, 2000, 100, 100);
    Assert(rect.Width >= 2 && rect.Height >= 2, $"不正なクランプ結果: {rect}");

    // 4:3 (400x300) の赤い画像を 16:9 (320x180) へフィット → 左右に黒帯が出るはず
    const int srcW = 400, srcH = 300;
    const int dstW = 320, dstH = 180;
    var src = new byte[srcW * srcH * 4];
    for (var i = 0; i < src.Length; i += 4)
    {
        src[i + 0] = 0;   // B
        src[i + 1] = 0;   // G
        src[i + 2] = 255; // R
        src[i + 3] = 255; // A
    }

    var dst = new byte[dstW * dstH * 4];
    unsafe
    {
        fixed (byte* pSrc = src)
        {
            WgcVideoCapture.CropAndLetterboxBgra(pSrc, srcW * 4, srcW, srcH, dst, dstW, dstH);
        }
    }

    // 左端（x=0, y=90）は黒帯（R=0, G=0, B=0, A=255）
    var leftIdx = (90 * dstW + 0) * 4;
    Assert(dst[leftIdx + 0] == 0 && dst[leftIdx + 1] == 0 && dst[leftIdx + 2] == 0 && dst[leftIdx + 3] == 255,
        "左側の黒帯が正しく描画されていません。");

    // 右端（x=319, y=90）も黒帯
    var rightIdx = (90 * dstW + 319) * 4;
    Assert(dst[rightIdx + 0] == 0 && dst[rightIdx + 1] == 0 && dst[rightIdx + 2] == 0 && dst[rightIdx + 3] == 255,
        "右側の黒帯が正しく描画されていません。");

    // 中央（x=160, y=90）は赤
    var centerIdx = (90 * dstW + 160) * 4;
    Assert(dst[centerIdx + 2] >= 250 && dst[centerIdx + 0] <= 5 && dst[centerIdx + 3] == 255,
        $"中央ピクセルの色が不正です: B={dst[centerIdx]} G={dst[centerIdx + 1]} R={dst[centerIdx + 2]}");
    // 保護コンテンツ相当の全ゼロ（黒画面）フレームでも例外・異常なく黒出力されること
    var blackSrc = new byte[srcW * srcH * 4];
    unsafe
    {
        fixed (byte* pBlack = blackSrc)
        {
            WgcVideoCapture.CropAndLetterboxBgra(pBlack, srcW * 4, srcW, srcH, dst, dstW, dstH);
        }
    }
    Assert(dst[centerIdx + 0] == 0 && dst[centerIdx + 1] == 0 && dst[centerIdx + 2] == 0 && dst[centerIdx + 3] == 255,
        "黒画面フレームの安全処理に失敗しました。");
});

// 6. SettingsStore & mute_guard.json 永続化検証
RunTest("SettingsStore 設定・ミュートガード保存/復元", () =>
{
    var tmpDir = Path.Combine(Path.GetTempPath(), $"vrc_rtsp_test_{Guid.NewGuid():N}");
    try
    {
        var store = new SettingsStore(tmpDir);
        var s = new AppSettings
        {
            CropTop = 80,
            CropBottom = 20,
            CropLeft = 10,
            CropRight = 10,
            OutputWidth = 1920,
            OutputHeight = 1080,
            Fps = 60,
            RtspPort = 18554,
            StreamPath = "sample"
        };
        store.Save(s);

        var loaded = store.Load();
        Assert(loaded.CropTop == 80 && loaded.OutputWidth == 1920 && loaded.Fps == 60, "設定が正しく復元されませんでした。");
        Assert(loaded.RtspPlayUrl == "rtspt://127.0.0.1:18554/sample", $"URL不一致: {loaded.RtspPlayUrl}");

        store.SaveMuteGuard(new[] { new MuteGuardEntry("sid-1", 1234, "sampleapp", false) });
        var guard = store.LoadMuteGuard();
        Assert(guard.Count == 1 && guard[0].SessionInstanceId == "sid-1", "ミュートガード保存/読込に失敗しました。");

        store.ClearMuteGuard();
        Assert(!File.Exists(store.MuteGuardPath), "ミュートガードファイルが削除されませんでした。");
    }
    finally
    {
        if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true);
    }
});

// 7. Job Object 連動終了検証
RunTest("ChildProcessJob 子プロセス連動終了", () =>
{
    Process? child = null;
    using (var job = new ChildProcessJob())
    {
        child = Process.Start(new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = "/c ping -n 30 127.0.0.1 > nul",
            CreateNoWindow = true,
            UseShellExecute = false
        });
        Assert(child != null, "テスト用子プロセスの起動に失敗しました。");
        job.Assign(child!);
        Assert(!child!.HasExited, "テスト開始直後に子プロセスが終了しています。");
    }

    Assert(child!.WaitForExit(3000), "Job Object 破棄後に子プロセスが終了しませんでした。");
    child.Dispose();
});

// 8. WASAPI Process Loopback 実機初期化テスト
RunTest("WasapiProcessAudio 実機 Process Loopback 初期化・開始・停止", () =>
{
    using var audio = new WasapiProcessAudio((uint)Environment.ProcessId);
    audio.Start();
    Thread.Sleep(250);
    var pcm = new byte[1920];
    audio.ReadPcmOrSilence(pcm, 0, pcm.Length);
    // 例外なく初期化・開始・無音補間読み出し・停止できること
});

// 9. WGC サポート & D3D11 デバイス作成テスト
RunTest("WgcInterop D3D11 デバイス作成", () =>
{
    var (dev, ctx, winRtDev) = WgcInterop.CreateD3D11Device();
    Assert(dev != IntPtr.Zero && ctx != IntPtr.Zero && winRtDev != null, "D3D11 デバイス作成結果が無効です。");
    Marshal.Release(ctx);
    Marshal.Release(dev);
});

// 10. SyncStreamPipeline 実パイプ同期送出検証
RunTest("SyncStreamPipeline 単一クロック映像/音声同期送出", () =>
{
    using var pipeline = new SyncStreamPipeline(
        160,
        90,
        30,
        (buf, w, h) => { WgcVideoCapture.FillOpaqueBlack(buf); return true; },
        (buf, off, cnt) => { Array.Clear(buf, off, cnt); return cnt; });

    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
    var waitTask = pipeline.WaitForConnectionsAndStartAsync(TimeSpan.FromSeconds(5), cts.Token);

    using var vClient = new System.IO.Pipes.NamedPipeClientStream(".", pipeline.VideoPipeName, System.IO.Pipes.PipeDirection.In);
    using var aClient = new System.IO.Pipes.NamedPipeClientStream(".", pipeline.AudioPipeName, System.IO.Pipes.PipeDirection.In);
    vClient.Connect(3000);
    aClient.Connect(3000);
    waitTask.GetAwaiter().GetResult();

    // 約0.5秒間読み出してフレーム数・音声チャンク数が整合していることを確認
    var vBuf = new byte[160 * 90 * 4];
    var aBuf = new byte[1920];
    var vReadTask = Task.Run(() =>
    {
        for (var i = 0; i < 10; i++) vClient.ReadExactly(vBuf);
    });
    var aReadTask = Task.Run(() =>
    {
        for (var i = 0; i < 33; i++) aClient.ReadExactly(aBuf);
    });

    Assert(Task.WaitAll(new[] { vReadTask, aReadTask }, 4000), "同期パイプ読み出しがタイムアウトしました。");
    pipeline.Stop();

    var vFrames = pipeline.SentVideoFrames;
    var aChunks = pipeline.SentAudioChunks;
    var vTime = vFrames / 30.0;
    var aTime = aChunks * 0.010;
    Console.WriteLine($"       送出確認: 映像={vFrames}f ({vTime:F2}s), 音声={aChunks}chunks ({aTime:F2}s)");
    Assert(vFrames >= 10 && aChunks >= 30, "期待フレーム数・チャンク数に達していません。");
});

// 11. STAスレッドからの WasapiProcessAudio 連続2回 Start/Stop 検証（再発防止）
RunTest("WasapiProcessAudio STAスレッドからの連続2回 Start/Stop", () =>
{
    Exception? threadEx = null;
    var sta = new Thread(() =>
    {
        try
        {
            for (var i = 0; i < 2; i++)
            {
                using var audio = new WasapiProcessAudio((uint)Environment.ProcessId);
                audio.Start();
                Thread.Sleep(150);
                var pcm = new byte[1920];
                audio.ReadPcmOrSilence(pcm, 0, pcm.Length);
            }
        }
        catch (Exception ex)
        {
            threadEx = ex;
        }
    });
    sta.SetApartmentState(ApartmentState.STA);
    sta.Start();
    Assert(sta.Join(10000), "STAスレッドテストがタイムアウトしました。");
    if (threadEx != null) throw threadEx;
});

// 12. 実バイナリ（MediaMTX + FFmpeg）が存在する場合のローカルRTSP結合検証
RunTest("実バイナリ結合 (MediaMTX + SyncStreamPipeline + FFmpeg)", () =>
{
    var (ffmpegPath, mediaMtxPath) = StreamingOrchestrator.ResolveToolPaths();
    if (ffmpegPath == null || mediaMtxPath == null)
    {
        var repoTools = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "..", "tools"));
        var ff = Path.Combine(repoTools, "ffmpeg.exe");
        var mtxExe = Path.Combine(repoTools, "mediamtx.exe");
        if (File.Exists(ff) && File.Exists(mtxExe))
        {
            ffmpegPath = ff;
            mediaMtxPath = mtxExe;
        }
    }

    if (ffmpegPath == null || mediaMtxPath == null)
    {
        Console.WriteLine("       [SKIP] tools\\ に ffmpeg.exe / mediamtx.exe が未配置のためスキップ");
        return;
    }

    const int testPort = 18557;
    var settings = new AppSettings
    {
        OutputWidth = 640,
        OutputHeight = 360,
        Fps = 30,
        VideoBitrateKbps = 1500,
        AudioBitrateKbps = 96,
        RtspPort = testPort,
        StreamPath = "live"
    };

    var available = EncoderProbe.ProbeAvailableAsync(ffmpegPath).GetAwaiter().GetResult();
    var chosen = EncoderProbe.SelectBest("auto", available);
    Console.WriteLine($"       使用エンコーダ: {chosen.Name}");

    using var job = new ChildProcessJob();
    using var mtx = new MediaMtxHost();
    mtx.StartAsync(mediaMtxPath, testPort, "live", job, CancellationToken.None).GetAwaiter().GetResult();

    using var pipeline = new SyncStreamPipeline(
        settings.OutputWidth,
        settings.OutputHeight,
        settings.Fps,
        (buf, w, h) => { WgcVideoCapture.FillOpaqueBlack(buf); return true; },
        (buf, off, cnt) => { Array.Clear(buf, off, cnt); return cnt; });

    string? fault = null;
    pipeline.Faulted += msg => fault ??= msg;

    using var ffmpeg = new FfmpegHost();
    ffmpeg.ExitedUnexpectedly += msg => fault ??= msg;

    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    try
    {
        var waitTask = pipeline.WaitForConnectionsAndStartAsync(TimeSpan.FromSeconds(10), cts.Token);
        ffmpeg.Start(ffmpegPath, pipeline.VideoPipePath, pipeline.AudioPipePath, settings, chosen.Name, job);
        waitTask.GetAwaiter().GetResult();
    }
    catch (Exception ex)
    {
        throw new InvalidOperationException($"{ex.Message} | FFmpeg={ffmpeg.RecentErrors.Trim()} | MTX={mtx.RecentLogs.Trim()}", ex);
    }

    Thread.Sleep(1500);
    Assert(fault == null, $"配信中に異常終了: {fault}");
    Assert(ffmpeg.IsRunning, $"FFmpeg が停止しています: {ffmpeg.RecentErrors}");
    Assert(mtx.IsRunning, $"MediaMTX が停止しています: {mtx.RecentLogs}");

    // MediaMTX の新機能が既定で有効になっても気づけるよう、実際の待受が 127.0.0.1 の RTSP だけであることを確認
    var endpoints = GetListeningEndpoints(mtx.ProcessId!.Value);
    Console.WriteLine($"       MediaMTX 待受: {string.Join(", ", endpoints)}");
    Assert(endpoints.SequenceEqual(new[] { $"TCP 127.0.0.1:{testPort}" }),
        $"127.0.0.1:{testPort} (TCP) 以外の待受があります: {string.Join(", ", endpoints)}");
    Console.WriteLine($"       送出OK: 映像={pipeline.SentVideoFrames}f, 音声={pipeline.SentAudioChunks}chunks");

    pipeline.Stop();
    ffmpeg.Stop();
    mtx.Stop();
    Thread.Sleep(300);
    Assert(!MediaMtxHost.IsPortInUse(testPort), $"停止後にポート {testPort} が解放されていません。");
});

// 13. 出力退避方式検証（退避先候補列挙＋ミュート済み退避先での Process Loopback 集音＋AudioPolicyConfig 往復復元）
RunTest("出力退避方式 (退避先ミュート状態でのProcess Loopback集音 & ルーティング復元)", () =>
{
    var candidates = ProcessAudioMuter.EnumerateSinkCandidates();
    Console.WriteLine($"       検出した非既定退避先候補数: {candidates.Count}");
    foreach (var c in candidates.Take(3))
    {
        Console.WriteLine($"       - {(c.IsPreferredVirtualSink ? "[仮想優先] " : "")}{c.FriendlyName}");
    }

    if (candidates.Count == 0)
    {
        Console.WriteLine("       [SKIP] 非既定の再生デバイスがないためスキップ");
        return;
    }

    var sink = candidates[0];
    var sinkIfId = AudioPolicyConfigInterop.BuildRenderDeviceInterfaceId(sink.Id);
    var pid = (uint)Environment.ProcessId;

    var enumerator = (WasapiInterop.IMMDeviceEnumerator)new WasapiInterop.MMDeviceEnumerator();
    Assert(enumerator.GetDevice(sink.Id, out var dev) >= 0 && dev != null, "退避先デバイスの取得に失敗しました。");
    Assert(dev!.Activate(WasapiInterop.IID_IAudioEndpointVolume, WasapiInterop.CLSCTX_ALL, IntPtr.Zero, out var volObj) >= 0,
        "IAudioEndpointVolume 取得に失敗しました。");
    var epVol = volObj as WasapiInterop.IAudioEndpointVolume
        ?? throw new InvalidOperationException("IAudioEndpointVolume キャストに失敗しました。");

    Assert(epVol.GetMute(out var origMute) >= 0, "退避先ミュート状態の取得に失敗しました。");
    var ctx = Guid.NewGuid();
    epVol.SetMute(true, in ctx);

    try
    {
        // ミュート状態の退避先へ 440Hz サイン波を再生しつつ、Process Loopback で通常音量の音声が取れることを検証
        Assert(dev.Activate(WasapiInterop.IID_IAudioClient, WasapiInterop.CLSCTX_ALL, IntPtr.Zero, out var acObj) >= 0,
            "IAudioClient 取得に失敗しました。");
        var ac = acObj as WasapiInterop.IAudioClient
            ?? throw new InvalidOperationException("IAudioClient キャストに失敗しました。");

        var fmt = new WasapiInterop.WAVEFORMATEX
        {
            wFormatTag = WasapiInterop.WAVE_FORMAT_PCM,
            nChannels = 2,
            nSamplesPerSec = 48000,
            wBitsPerSample = 16,
            nBlockAlign = 4,
            nAvgBytesPerSec = 192000,
            cbSize = 0
        };
        const uint renderFlags = WasapiInterop.AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM | WasapiInterop.AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY;
        Assert(ac.Initialize(WasapiInterop.AUDCLNT_SHAREMODE_SHARED, renderFlags, 2_000_000, 0, ref fmt, IntPtr.Zero) >= 0,
            "レンダークライアント初期化に失敗しました。");
        Assert(ac.GetBufferSize(out var bufFrames) >= 0, "バッファサイズ取得に失敗しました。");
        Assert(ac.GetService(WasapiInterop.IID_IAudioRenderClient, out var rcObj) >= 0,
            "IAudioRenderClient 取得に失敗しました。");
        var rc = rcObj as WasapiInterop.IAudioRenderClient
            ?? throw new InvalidOperationException("IAudioRenderClient キャストに失敗しました。");

        Assert(rc.GetBuffer(bufFrames, out var pData) >= 0, "レンダーバッファ取得に失敗しました。");
        var samples = new short[bufFrames * 2];
        for (var i = 0; i < bufFrames; i++)
        {
            var s = (short)(Math.Sin(2.0 * Math.PI * 440.0 * i / 48000.0) * 16000);
            samples[i * 2] = s;
            samples[i * 2 + 1] = s;
        }
        Marshal.Copy(samples, 0, pData, samples.Length);
        rc.ReleaseBuffer(bufFrames, 0);

        float maxPeak = 0f;
        using (var cap = new WasapiProcessAudio(pid))
        {
            cap.Start();
            ac.Start();
            for (var k = 0; k < 20; k++)
            {
                Thread.Sleep(15);
                if (cap.PeakLevel > maxPeak) maxPeak = cap.PeakLevel;
            }
            ac.Stop();
        }

        Console.WriteLine($"       退避先ミュート状態での Process Loopback 最大ピーク: {maxPeak:F3}");
        Assert(maxPeak > 0.25f, $"ミュート済み退避先から十分な音量が取得できませんでした: {maxPeak:F3}");

        // AudioPolicyConfig の往復（設定 → 取得一致 → 元へ復元）
        var original = AudioPolicyConfigInterop.GetPersistedRenderEndpoint(pid, WasapiInterop.ERoleConsole);
        try
        {
            Assert(AudioPolicyConfigInterop.SetPersistedRenderEndpoint(pid, WasapiInterop.ERoleConsole, sinkIfId),
                "AudioPolicyConfig SetPersistedRenderEndpoint が失敗しました。");
            var current = AudioPolicyConfigInterop.GetPersistedRenderEndpoint(pid, WasapiInterop.ERoleConsole);
            Assert(string.Equals(current, sinkIfId, StringComparison.OrdinalIgnoreCase),
                $"ルーティング取得値が一致しません: {current}");
        }
        finally
        {
            AudioPolicyConfigInterop.SetPersistedRenderEndpoint(pid, WasapiInterop.ERoleConsole, original);
        }

        var restored = AudioPolicyConfigInterop.GetPersistedRenderEndpoint(pid, WasapiInterop.ERoleConsole);
        Assert(string.Equals(restored, original, StringComparison.OrdinalIgnoreCase),
            $"ルーティングが元の値へ復元されていません: {restored}");
    }
    finally
    {
        epVol.SetMute(origMute, in ctx);
    }
});

// 14. 無効デバイスの列挙・表示（有効な退避先候補には混ざらないこと）
RunTest("退避先デバイス 無効デバイスの列挙・表示", () =>
{
    var active = ProcessAudioMuter.EnumerateSinkCandidates();
    var disabled = ProcessAudioMuter.EnumerateDisabledSinks();
    Console.WriteLine($"       有効な退避先: {active.Count} 件 / 無効な再生デバイス: {disabled.Count} 件");
    foreach (var d in disabled.Take(5))
    {
        Console.WriteLine($"       - {d.DisplayName}");
    }

    Assert(active.All(d => !d.IsDisabled), "有効な退避先候補に無効デバイスが混入しています。");
    Assert(disabled.All(d => d.IsDisabled && d.DisplayName == $"（無効）{d.FriendlyName}"), "無効デバイスの表示名が不正です。");
    Assert(!active.Select(d => d.Id).Intersect(disabled.Select(d => d.Id), StringComparer.OrdinalIgnoreCase).Any(),
        "同じデバイスが有効・無効の両方に含まれています。");
});

// 15. 退避先の案内文判定
RunTest("退避先デバイス 案内表示の判定", () =>
{
    var on = new AudioEndpointInfo("id-on", "有効スピーカー", false);
    var off = new AudioEndpointInfo("id-off", "モニター", false, IsDisabled: true);
    var one = new[] { new DefaultEndpointInfo("id-main", "ヘッドホン", true, true) };
    var split = new[]
    {
        new DefaultEndpointInfo("id-main", "ヘッドホン", true, false),
        new DefaultEndpointInfo("id-comm", "オーディオIF", false, true)
    };

    Assert(SinkDeviceGuidance.SelectVisibleDevices(new[] { on }, new[] { off }).SequenceEqual(new[] { on }),
        "有効な退避先があるのに無効デバイスが一覧に出ています。");
    Assert(SinkDeviceGuidance.SelectVisibleDevices(Array.Empty<AudioEndpointInfo>(), new[] { off }).SequenceEqual(new[] { off }),
        "有効な退避先0件のときに無効デバイスが一覧に出ていません。");

    Assert(SinkDeviceGuidance.Build(new[] { on, off }, "", one) == string.Empty, "有効な退避先があるのに案内が出ています。");
    Assert(SinkDeviceGuidance.Build(new[] { on, off }, "id-on", one) == string.Empty, "有効デバイス選択時に案内が出ています。");

    var none = SinkDeviceGuidance.Build(new[] { off }, "", one);
    Assert(none.Contains("既定・既定の通信デバイスは") && none.Contains("（無効）"), "有効な退避先0件の案内が出ていません。");
    Assert(SinkDeviceGuidance.Build(Array.Empty<AudioEndpointInfo>(), null, one).Contains("サウンド設定を開く"), "デバイス0件の案内が出ていません。");

    var selected = SinkDeviceGuidance.Build(new[] { on, off }, "ID-OFF", one);
    Assert(selected.Contains("「モニター」") && selected.Contains("無効なデバイスの表示") && selected.Contains("「有効」を押す") && selected.Contains("一覧を更新"), "無効デバイス選択時の案内が不正です。");
    Assert(selected.Contains("既定のデバイスとして設定"), "有効化の手順に既定の外し方がありません。");

    // 既定と既定の通信が別々のデバイスに分かれていて退避先がないとき
    Assert(!none.Contains("別の方法"), "既定が1台なのに、まとめる案内が出ています。");
    var splitText = SinkDeviceGuidance.Build(new[] { off }, "", split);
    Assert(splitText.Contains("ヘッドホン") && splitText.Contains("オーディオIF") && splitText.Contains("既定の通信デバイスとして設定"),
        "既定が分かれているときの案内が不正です。");
    Assert(SinkDeviceGuidance.Build(new[] { on }, "", split) == string.Empty, "有効な退避先があるのに既定の案内が出ています。");

    // 選んでいたデバイスが既定になったときは、ほかに有効な退避先があっても案内する
    Assert(SinkDeviceGuidance.Build(new[] { on }, "", split, "ID-COMM").Contains("「既定の通信デバイスとして設定」を選ぶ"),
        "既定の通信になったデバイスの外し方が出ていません。");
    Assert(SinkDeviceGuidance.Build(new[] { on }, "", one, "id-main").Contains("「既定のデバイス」と「既定の通信デバイス」"),
        "既定になったデバイスの外し方が出ていません。");
});

// 16. 無効デバイス選択時の配信開始ガード（実在ウィンドウを渡さないため、ガードが効かなくても配信は始まらない）
RunTest("退避先デバイス 無効デバイス選択時の配信開始ガード", () =>
{
    var disabled = ProcessAudioMuter.EnumerateDisabledSinks();
    if (disabled.Count == 0)
    {
        Console.WriteLine("       [SKIP] 無効化された再生デバイスがないためスキップ");
        return;
    }

    var tmpDir = Path.Combine(Path.GetTempPath(), $"vrc_rtsp_test_{Guid.NewGuid():N}");
    try
    {
        var store = new SettingsStore(tmpDir);
        using var muter = new ProcessAudioMuter(store);
        using var orchestrator = new StreamingOrchestrator(store, muter);
        var lastMessage = string.Empty;
        orchestrator.StatusChanged += (_, message) => lastMessage = message;

        var transform = new VideoTransformConfig(0, 0, 0, 0, 0, 0, 0, 0, true, 1280, 720, true);
        var settings = new AppSettings { AutoMuteProcess = true, PreferredSinkDeviceId = disabled[0].Id };

        orchestrator.StartStreamingAsync(new WindowInfo(), settings, transform).GetAwaiter().GetResult();
        Assert(orchestrator.Status == StreamStatus.Error, $"配信開始が中止されていません: {orchestrator.Status}");
        Assert(lastMessage == SinkDeviceGuidance.BuildStartBlockedMessage(disabled[0]), $"有効化の案内になっていません: {lastMessage}");
        Assert(!muter.IsRoutingActive && !File.Exists(store.RouteGuardPath), "中止時に出力退避が始まっています。");

        // 無音化OFFでは退避先を使わないため、ガード対象外（後段のウィンドウ確認まで進む）
        settings.AutoMuteProcess = false;
        orchestrator.StartStreamingAsync(new WindowInfo(), settings, transform).GetAwaiter().GetResult();
        Assert(lastMessage.Contains("ウィンドウが見つかりません"), $"無音化OFFでもガードされています: {lastMessage}");
    }
    finally
    {
        if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true);
    }
});

// 17. CropGeometry 座標変換・DPI非依存往復検証
RunTest("CropGeometry Uniform 座標変換・DPIシミュレーション往復精度", () =>
{
    // 論理コンテナサイズ（100% / 125% / 150% 相当の異なるDIPサイズ）
    var cases = new[]
    {
        (ContainerW: 640.0, ContainerH: 480.0, SrcW: 1920, SrcH: 1080),
        (ContainerW: 512.0, ContainerH: 384.0, SrcW: 1920, SrcH: 1080), // 125% DPI 相当
        (ContainerW: 426.67, ContainerH: 320.0, SrcW: 1920, SrcH: 1080), // 150% DPI 相当
        (ContainerW: 700.0, ContainerH: 300.0, SrcW: 1280, SrcH: 1024)  // 左右余白（ピラーボックス）
    };

    foreach (var c in cases)
    {
        var vp = CropGeometry.ComputeUniformViewport(c.ContainerW, c.ContainerH, c.SrcW, c.SrcH);
        Assert(vp.IsValid, "Viewport が無効です。");

        var original = new CropRectPx(200, 120, 1280, 720);
        if (original.X + original.Width > c.SrcW || original.Y + original.Height > c.SrcH)
        {
            original = CropGeometry.NormalizeRect(100, 80, 800, 600, c.SrcW, c.SrcH);
        }

        var dipRect = CropGeometry.SourceRectToDip(original, vp);
        var (px0, py0) = CropGeometry.DipToSourcePixel(dipRect.Left, dipRect.Top, vp, c.SrcW, c.SrcH);
        var (px1, py1) = CropGeometry.DipToSourcePixel(dipRect.Right, dipRect.Bottom, vp, c.SrcW, c.SrcH);

        Assert(Math.Abs(px0 - original.X) < 0.01 && Math.Abs(py0 - original.Y) < 0.01,
            $"左上座標の往復誤差が大きいです: ({px0},{py0}) != ({original.X},{original.Y})");
        Assert(Math.Abs((px1 - px0) - original.Width) < 0.01 && Math.Abs((py1 - py0) - original.Height) < 0.01,
            $"サイズの往復誤差が大きいです: ({px1 - px0}x{py1 - py0}) != ({original.Width}x{original.Height})");

        // 余白領域クリックが境界内 [0..SrcW, 0..SrcH] にクランプされること
        var (cl0, ct0) = CropGeometry.DipToSourcePixel(-50, -50, vp, c.SrcW, c.SrcH);
        var (cl1, ct1) = CropGeometry.DipToSourcePixel(c.ContainerW + 50, c.ContainerH + 50, vp, c.SrcW, c.SrcH);
        Assert(cl0 == 0 && ct0 == 0 && cl1 == c.SrcW && ct1 == c.SrcH, "余白座標の境界クランプが不正です。");
    }
});

// 18. CropGeometry 最小サイズ(64x64)・偶数丸め・境界クランプ検証
RunTest("CropGeometry 最小サイズ・偶数丸め・境界クランプ", () =>
{
    var small = CropGeometry.NormalizeRect(100, 100, 15, 23, 1920, 1080);
    Assert(small.Width == 64 && small.Height == 64, $"最小サイズが 64x64 ではありません: {small}");

    // 逆方向ドラッグ（負の幅・高さ）かつ奇数サイズ
    var rev = CropGeometry.NormalizeRect(500, 400, -301, -203, 1920, 1080);
    Assert((rev.Width & 1) == 0 && (rev.Height & 1) == 0, $"偶数ピクセルに丸められていません: {rev}");
    Assert(rev.X >= 0 && rev.Y >= 0 && rev.X + rev.Width <= 1920 && rev.Y + rev.Height <= 1080, $"境界外: {rev}");
});

// 19. WgcVideoCapture.ClampCropRect の任意奇数入力に対する偶数幅・偶数高保証検証
RunTest("WgcVideoCapture.ClampCropRect 偶数ピクセル保証", () =>
{
    var oddCases = new[]
    {
        (1920, 1080, 1, 3, 5, 7),
        (1919, 1079, 0, 0, 0, 0),
        (1280, 720, 101, 51, 99, 49),
        (800, 600, 799, 599, 0, 0)
    };

    foreach (var (sw, sh, l, t, r, b) in oddCases)
    {
        var (x, y, w, h) = WgcVideoCapture.ClampCropRect(sw, sh, l, t, r, b);
        Assert(w >= 2 && h >= 2 && (w & 1) == 0 && (h & 1) == 0,
            $"偶数幅・偶数高になっていません: ({sw}x{sh}, {l},{t},{r},{b}) -> ({x},{y},{w},{h})");
        Assert(x >= 0 && y >= 0 && x + w <= sw && y + h <= sh,
            $"境界外になっています: ({x},{y},{w},{h}) / {sw}x{sh}");
    }
});

Console.WriteLine($"=== 結果: PASS={passed}, FAIL={failed} ===");
return failed == 0 ? 0 : 1;
