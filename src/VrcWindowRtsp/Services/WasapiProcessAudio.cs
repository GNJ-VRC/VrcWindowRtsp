using System.Runtime.InteropServices;
using VrcWindowRtsp.Native;

namespace VrcWindowRtsp.Services;

/// <summary>
/// WASAPI Application Loopback (Process Loopback API) を用いて、
/// 指定プロセスツリーのみの音声を 48kHz / 2ch / 16-bit PCM でキャプチャする。
/// 呼び出し元が WPF の STA スレッドであっても確実に動作するよう、
/// すべての COM 有効化・初期化・キャプチャ・解放を専用 MTA スレッド内で完結させる。
/// </summary>
public sealed class WasapiProcessAudio : IDisposable
{
    public const int SampleRate = 48000;
    public const int Channels = 2;
    public const int BytesPerSample = 2;
    public const int BytesPerFrame = Channels * BytesPerSample; // 4 bytes
    public const int BytesPerSecond = SampleRate * BytesPerFrame; // 192,000 bytes/s

    private readonly uint _rootProcessId;
    private readonly byte[] _ringBuffer = new byte[BytesPerSecond / 2]; // 約500ms分
    private readonly object _ringLock = new();
    private int _readPos;
    private int _writePos;
    private int _availableBytes;

    private Thread? _captureThread;
    private volatile bool _running;
    private volatile bool _stopRequested;
    private bool _disposed;

    private float _peakLevel;
    private long _lastNonSilentTicks;

    public uint RootProcessId => _rootProcessId;
    public float PeakLevel => Volatile.Read(ref _peakLevel);

    /// <summary>連続して無音が続いている秒数。</summary>
    public double ConsecutiveSilentSeconds
    {
        get
        {
            var last = Interlocked.Read(ref _lastNonSilentTicks);
            if (last == 0) return 0;
            return Math.Max(0, (Environment.TickCount64 - last) / 1000.0);
        }
    }

    public int BufferedBytes
    {
        get
        {
            lock (_ringLock) return _availableBytes;
        }
    }

    public event Action<string>? Faulted;

    public WasapiProcessAudio(uint rootProcessId)
    {
        _rootProcessId = rootProcessId;
    }

    public void Start()
    {
        if (_running) return;
        ObjectDisposedException.ThrowIf(_disposed, this);

        _stopRequested = false;
        using var initCompleted = new ManualResetEventSlim(false);
        Exception? initError = null;

        var thread = new Thread(() => ThreadMain(initCompleted, ex => initError = ex))
        {
            IsBackground = true,
            Name = "WasapiProcessAudioCapture",
            Priority = ThreadPriority.AboveNormal
        };
        thread.SetApartmentState(ApartmentState.MTA);
        _captureThread = thread;
        thread.Start();

        if (!initCompleted.Wait(TimeSpan.FromSeconds(6)))
        {
            StopThread();
            throw new TimeoutException("WASAPI Process Loopback の初期化がタイムアウトしました。");
        }

        if (initError != null)
        {
            StopThread();
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(initError).Throw();
        }
    }

    private void ThreadMain(ManualResetEventSlim initCompleted, Action<Exception> setInitError)
    {
        WasapiInterop.IAudioClient? audioClient = null;
        WasapiInterop.IAudioCaptureClient? captureClient = null;
        WasapiInterop.IActivateAudioInterfaceAsyncOperation? asyncOp = null;
        IntPtr sampleEvent = IntPtr.Zero;
        IntPtr pParams = IntPtr.Zero;
        bool initSignaled = false;

        try
        {
            var activation = new WasapiInterop.AUDIOCLIENT_ACTIVATION_PARAMS
            {
                ActivationType = WasapiInterop.AUDIOCLIENT_ACTIVATION_TYPE_PROCESS_LOOPBACK,
                ProcessLoopbackParams = new WasapiInterop.AUDIOCLIENT_PROCESS_LOOPBACK_PARAMS
                {
                    TargetProcessId = _rootProcessId,
                    ProcessLoopbackMode = WasapiInterop.PROCESS_LOOPBACK_MODE_INCLUDE_TARGET_PROCESS_TREE
                }
            };

            var structSize = Marshal.SizeOf<WasapiInterop.AUDIOCLIENT_ACTIVATION_PARAMS>();
            pParams = Marshal.AllocCoTaskMem(structSize);
            Marshal.StructureToPtr(activation, pParams, false);

            var prop = new WasapiInterop.PROPVARIANT_BLOB
            {
                vt = WasapiInterop.VT_BLOB,
                cbSize = (uint)structSize,
                pBlobData = pParams
            };

            var handler = new CompletionHandler();
            var hr = WasapiInterop.ActivateAudioInterfaceAsync(
                WasapiInterop.VIRTUAL_AUDIO_DEVICE_PROCESS_LOOPBACK,
                WasapiInterop.IID_IAudioClient,
                ref prop,
                handler,
                out asyncOp);
            Marshal.ThrowExceptionForHR(hr);

            if (!handler.Wait(TimeSpan.FromSeconds(5)))
            {
                throw new TimeoutException("WASAPI Process Loopback の有効化待機がタイムアウトしました。");
            }

            // 完了待機終了まで非同期オペレーションの参照を保持
            GC.KeepAlive(asyncOp);

            if (handler.ActivateHr < 0)
            {
                throw new COMException(
                    $"WASAPI Process Loopback の有効化に失敗しました (HRESULT: 0x{handler.ActivateHr:X8})。Windows 10 Build 20348 以降が必要です。",
                    handler.ActivateHr);
            }

            if (handler.ActivatedObject is not WasapiInterop.IAudioClient client)
            {
                var objType = handler.ActivatedObject?.GetType().FullName ?? "null";
                throw new InvalidOperationException(
                    $"WASAPI Process Loopback の IAudioClient 取得に失敗しました (HRESULT: 0x{handler.ActivateHr:X8}, Type: {objType})。");
            }

            audioClient = client;

            // Process Loopback では GetMixFormat() が E_NOTIMPL のため、48kHz/2ch/16bit PCM を明示指定
            var format = new WasapiInterop.WAVEFORMATEX
            {
                wFormatTag = WasapiInterop.WAVE_FORMAT_PCM,
                nChannels = Channels,
                nSamplesPerSec = SampleRate,
                wBitsPerSample = BytesPerSample * 8,
                nBlockAlign = BytesPerFrame,
                nAvgBytesPerSec = BytesPerSecond,
                cbSize = 0
            };

            const uint flags = WasapiInterop.AUDCLNT_STREAMFLAGS_LOOPBACK
                             | WasapiInterop.AUDCLNT_STREAMFLAGS_EVENTCALLBACK
                             | WasapiInterop.AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM
                             | WasapiInterop.AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY;

            // バッファ長 200ms (100ns単位)
            hr = audioClient.Initialize(
                WasapiInterop.AUDCLNT_SHAREMODE_SHARED,
                flags,
                2_000_000,
                0,
                ref format,
                IntPtr.Zero);
            Marshal.ThrowExceptionForHR(hr);

            sampleEvent = Win32Native.CreateEventW(IntPtr.Zero, false, false, null);
            if (sampleEvent == IntPtr.Zero)
            {
                throw new InvalidOperationException("音声キャプチャ用イベントハンドルの作成に失敗しました。");
            }

            hr = audioClient.SetEventHandle(sampleEvent);
            Marshal.ThrowExceptionForHR(hr);

            hr = audioClient.GetService(WasapiInterop.IID_IAudioCaptureClient, out var serviceObj);
            Marshal.ThrowExceptionForHR(hr);
            captureClient = serviceObj as WasapiInterop.IAudioCaptureClient
                ?? throw new InvalidOperationException("IAudioCaptureClient の取得に失敗しました。");

            Interlocked.Exchange(ref _lastNonSilentTicks, Environment.TickCount64);
            hr = audioClient.Start();
            Marshal.ThrowExceptionForHR(hr);

            _running = true;
            initSignaled = true;
            initCompleted.Set();

            CaptureLoop(captureClient, sampleEvent);
        }
        catch (Exception ex)
        {
            if (!initSignaled)
            {
                setInitError(ex);
                initSignaled = true;
                initCompleted.Set();
            }
            else if (!_stopRequested)
            {
                Faulted?.Invoke($"音声キャプチャスレッド例外: {ex.Message}");
            }
        }
        finally
        {
            _running = false;

            if (pParams != IntPtr.Zero)
            {
                Marshal.FreeCoTaskMem(pParams);
            }

            try { audioClient?.Stop(); } catch { }

            if (captureClient != null)
            {
                try { Marshal.FinalReleaseComObject(captureClient); } catch { }
            }

            if (audioClient != null)
            {
                try { Marshal.FinalReleaseComObject(audioClient); } catch { }
            }

            if (asyncOp != null)
            {
                try { Marshal.FinalReleaseComObject(asyncOp); } catch { }
            }

            if (sampleEvent != IntPtr.Zero)
            {
                Win32Native.CloseHandle(sampleEvent);
            }

            Volatile.Write(ref _peakLevel, 0f);

            if (!initSignaled)
            {
                initCompleted.Set();
            }
        }
    }

    /// <summary>
    /// リングバッファから指定バイト数を読み出す。不足分はゼロ（無音PCM）で埋める。
    /// 過剰滞留（maxLagBytes超）時は古いサンプルを破棄して低遅延を維持する。
    /// </summary>
    public int ReadPcmOrSilence(byte[] destination, int offset, int count, int maxLagBytes = BytesPerSecond / 8)
    {
        lock (_ringLock)
        {
            if (_availableBytes > maxLagBytes)
            {
                var drop = _availableBytes - (maxLagBytes / 2);
                drop = (drop / BytesPerFrame) * BytesPerFrame;
                _readPos = (_readPos + drop) % _ringBuffer.Length;
                _availableBytes -= drop;
            }

            var toRead = Math.Min(count, _availableBytes);
            if (toRead > 0)
            {
                var firstChunk = Math.Min(toRead, _ringBuffer.Length - _readPos);
                Buffer.BlockCopy(_ringBuffer, _readPos, destination, offset, firstChunk);
                var remaining = toRead - firstChunk;
                if (remaining > 0)
                {
                    Buffer.BlockCopy(_ringBuffer, 0, destination, offset + firstChunk, remaining);
                }

                _readPos = (_readPos + toRead) % _ringBuffer.Length;
                _availableBytes -= toRead;
            }

            if (toRead < count)
            {
                Array.Clear(destination, offset + toRead, count - toRead);
            }

            return toRead;
        }
    }

    public void ClearBuffer()
    {
        lock (_ringLock)
        {
            _readPos = 0;
            _writePos = 0;
            _availableBytes = 0;
        }
    }

    private void CaptureLoop(WasapiInterop.IAudioCaptureClient cap, IntPtr sampleEvent)
    {
        var temp = new byte[BytesPerSecond / 10];

        while (!_stopRequested && _running)
        {
            var waitRes = Win32Native.WaitForSingleObject(sampleEvent, 20);
            if (_stopRequested || !_running) break;
            if (waitRes != Win32Native.WAIT_OBJECT_0 && waitRes != 258 /* WAIT_TIMEOUT */)
            {
                continue;
            }

            while (!_stopRequested && _running)
            {
                var hr = cap.GetNextPacketSize(out var packetFrames);
                if (hr < 0)
                {
                    Faulted?.Invoke($"音声キャプチャ中にエラーが発生しました (HRESULT: 0x{hr:X8})");
                    return;
                }

                if (packetFrames == 0) break;

                hr = cap.GetBuffer(out var pData, out var framesToRead, out var flags, out _, out _);
                if (hr < 0)
                {
                    Faulted?.Invoke($"音声バッファ取得エラー (HRESULT: 0x{hr:X8})");
                    return;
                }

                try
                {
                    var byteCount = (int)(framesToRead * BytesPerFrame);
                    if (byteCount <= 0) continue;

                    if (byteCount > temp.Length)
                    {
                        temp = new byte[byteCount];
                    }

                    float packetPeak = 0f;
                    if ((flags & WasapiInterop.AUDCLNT_BUFFERFLAGS_SILENT) != 0 || pData == IntPtr.Zero)
                    {
                        Array.Clear(temp, 0, byteCount);
                    }
                    else
                    {
                        Marshal.Copy(pData, temp, 0, byteCount);
                        packetPeak = ComputePeak16(temp, byteCount);
                    }

                    WriteRingBuffer(temp, byteCount);
                    UpdateMeter(packetPeak);
                }
                finally
                {
                    cap.ReleaseBuffer(framesToRead);
                }
            }
        }
    }

    private void WriteRingBuffer(byte[] data, int count)
    {
        lock (_ringLock)
        {
            if (count >= _ringBuffer.Length)
            {
                var start = count - _ringBuffer.Length;
                Buffer.BlockCopy(data, start, _ringBuffer, 0, _ringBuffer.Length);
                _readPos = 0;
                _writePos = 0;
                _availableBytes = _ringBuffer.Length;
                return;
            }

            // 溢れる場合は古いデータを破棄
            var overflow = (_availableBytes + count) - _ringBuffer.Length;
            if (overflow > 0)
            {
                _readPos = (_readPos + overflow) % _ringBuffer.Length;
                _availableBytes -= overflow;
            }

            var firstChunk = Math.Min(count, _ringBuffer.Length - _writePos);
            Buffer.BlockCopy(data, 0, _ringBuffer, _writePos, firstChunk);
            var remaining = count - firstChunk;
            if (remaining > 0)
            {
                Buffer.BlockCopy(data, firstChunk, _ringBuffer, 0, remaining);
            }

            _writePos = (_writePos + count) % _ringBuffer.Length;
            _availableBytes += count;
        }
    }

    private void UpdateMeter(float packetPeak)
    {
        var current = Volatile.Read(ref _peakLevel);
        var smoothed = packetPeak >= current ? packetPeak : current * 0.85f;
        Volatile.Write(ref _peakLevel, smoothed);

        if (packetPeak > 0.0005f)
        {
            Interlocked.Exchange(ref _lastNonSilentTicks, Environment.TickCount64);
        }
    }

    private static float ComputePeak16(byte[] pcm, int byteCount)
    {
        var span = MemoryMarshal.Cast<byte, short>(pcm.AsSpan(0, byteCount));
        var maxAbs = 0;
        for (var i = 0; i < span.Length; i++)
        {
            var v = Math.Abs((int)span[i]);
            if (v > maxAbs) maxAbs = v;
        }
        return Math.Clamp(maxAbs / 32768f, 0f, 1f);
    }

    private void StopThread()
    {
        _stopRequested = true;
        _running = false;

        var thread = _captureThread;
        _captureThread = null;
        if (thread != null && thread != Thread.CurrentThread)
        {
            try { thread.Join(1000); } catch { }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopThread();
    }

    /// <summary>
    /// ActivateAudioInterfaceAsync 用アジャイル完了ハンドラ。
    /// </summary>
    [ComVisible(true)]
    private sealed class CompletionHandler : WasapiInterop.IActivateAudioInterfaceCompletionHandler, WasapiInterop.IAgileObject
    {
        private readonly ManualResetEventSlim _completed = new(false);

        public int ActivateHr { get; private set; }
        public object? ActivatedObject { get; private set; }

        public int ActivateCompleted(WasapiInterop.IActivateAudioInterfaceAsyncOperation activateOperation)
        {
            try
            {
                var hr = activateOperation.GetActivateResult(out var activateHr, out var obj);
                ActivateHr = hr < 0 ? hr : activateHr;
                ActivatedObject = obj;
            }
            catch (Exception ex)
            {
                ActivateHr = ex.HResult;
            }
            finally
            {
                _completed.Set();
            }

            return 0;
        }

        public bool Wait(TimeSpan timeout) => _completed.Wait(timeout);
    }
}
