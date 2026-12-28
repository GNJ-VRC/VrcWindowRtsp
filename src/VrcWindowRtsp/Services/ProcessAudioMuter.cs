using System.Runtime.InteropServices;
using VrcWindowRtsp.Models;
using VrcWindowRtsp.Native;

namespace VrcWindowRtsp.Services;

/// <summary>
/// 対象プロセスツリーのローカル出力を無音化するサービス。
/// ISimpleAudioVolume のミュートは WASAPI Process Loopback の上流に作用して配信音まで消えてしまうため、
/// 対象プロセスの出力先を非既定の再生デバイス（退避先）へ切り替え、
/// その退避先デバイスのマスター音量（Process Loopback の下流）をミュートする方式を採用する。
/// 停止・終了・異常終了後の次回起動時に、ルーティングと退避先ミュート状態の両方を自動復元する。
/// </summary>
public sealed class ProcessAudioMuter : IDisposable
{
    private static readonly Guid EventContext = new("3C2E1A94-82B1-4C5E-A9D0-1F7E4C9B8A11");
    private static readonly int[] TargetRoles = { WasapiInterop.ERoleConsole, WasapiInterop.ERoleMultimedia };

    private static readonly string[] VirtualSinkKeywords =
    {
        "Steam Streaming",
        "VB-Audio",
        "CABLE Input",
        "VoiceMeeter",
        "Virtual"
    };

    private readonly SettingsStore _settingsStore;
    private readonly object _lock = new();

    private CancellationTokenSource? _watchCts;
    private Task? _watchTask;
    private string? _activeSinkDeviceId;
    private string? _activeSinkFriendlyName;
    private bool _originalSinkMuted;
    private readonly Dictionary<(uint Pid, int Role), RoutedProcessEntry> _routedEntries = new();
    private bool _disposed;

    public bool IsRoutingActive
    {
        get
        {
            lock (_lock) return !string.IsNullOrEmpty(_activeSinkDeviceId);
        }
    }

    public int RoutedEntryCount
    {
        get
        {
            lock (_lock) return _routedEntries.Count;
        }
    }

    public string ActiveSinkName
    {
        get
        {
            lock (_lock) return _activeSinkFriendlyName ?? string.Empty;
        }
    }

    public ProcessAudioMuter(SettingsStore settingsStore)
    {
        _settingsStore = settingsStore;
    }

    /// <summary>
    /// 退避先候補となる非既定のアクティブ再生デバイス一覧を列挙する。
    /// 仮想・補助スピーカー系デバイスを上位に並べる。実際の退避に使えるのはこの一覧のデバイスだけ。
    /// </summary>
    public static List<AudioEndpointInfo> EnumerateSinkCandidates()
        => EnumerateNonDefaultEndpoints(WasapiInterop.DEVICE_STATE_ACTIVE);

    /// <summary>
    /// Windows 側で無効化されている再生デバイス一覧を列挙する。
    /// 画面での表示・案内専用で、有効化されるまで退避先としては使用しない。
    /// </summary>
    public static List<AudioEndpointInfo> EnumerateDisabledSinks()
        => EnumerateNonDefaultEndpoints(WasapiInterop.DEVICE_STATE_DISABLED);

    /// <summary>
    /// 「既定」「既定の通信」になっている再生デバイスを列挙する（案内表示専用。同じデバイスは1件にまとめる）。
    /// </summary>
    public static List<DefaultEndpointInfo> EnumerateDefaultEndpoints()
    {
        var results = new List<DefaultEndpointInfo>();
        WasapiInterop.IMMDeviceEnumerator? enumerator = null;
        try
        {
            enumerator = (WasapiInterop.IMMDeviceEnumerator)new WasapiInterop.MMDeviceEnumerator();
            foreach (var role in new[] { WasapiInterop.ERoleConsole, WasapiInterop.ERoleMultimedia, WasapiInterop.ERoleCommunications })
            {
                WasapiInterop.IMMDevice? dev = null;
                try
                {
                    if (enumerator.GetDefaultAudioEndpoint(WasapiInterop.ERender, role, out dev) < 0 || dev == null) continue;
                    if (dev.GetId(out var id) < 0 || string.IsNullOrEmpty(id)) continue;

                    var isComm = role == WasapiInterop.ERoleCommunications;
                    var index = results.FindIndex(d => d.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
                    if (index < 0)
                    {
                        results.Add(new DefaultEndpointInfo(id, GetDeviceFriendlyName(dev) ?? id, !isComm, isComm));
                    }
                    else
                    {
                        var known = results[index];
                        results[index] = known with
                        {
                            IsDefault = known.IsDefault || !isComm,
                            IsCommunications = known.IsCommunications || isComm
                        };
                    }
                }
                finally
                {
                    if (dev != null) try { Marshal.ReleaseComObject(dev); } catch { }
                }
            }
        }
        catch
        {
            // 案内用のため、取得できた分だけ返す
        }
        finally
        {
            if (enumerator != null) try { Marshal.ReleaseComObject(enumerator); } catch { }
        }

        return results;
    }

    private static List<AudioEndpointInfo> EnumerateNonDefaultEndpoints(uint deviceState)
    {
        var results = new List<AudioEndpointInfo>();
        WasapiInterop.IMMDeviceEnumerator? enumerator = null;
        WasapiInterop.IMMDeviceCollection? devices = null;

        try
        {
            enumerator = (WasapiInterop.IMMDeviceEnumerator)new WasapiInterop.MMDeviceEnumerator();

            // 既定デバイス（Console / Multimedia / Communications）はすべて退避先候補から除外する
            var defaultIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var role in new[] { WasapiInterop.ERoleConsole, WasapiInterop.ERoleMultimedia, WasapiInterop.ERoleCommunications })
            {
                WasapiInterop.IMMDevice? defDev = null;
                try
                {
                    if (enumerator.GetDefaultAudioEndpoint(WasapiInterop.ERender, role, out defDev) >= 0 && defDev != null)
                    {
                        if (defDev.GetId(out var defId) >= 0 && !string.IsNullOrEmpty(defId))
                        {
                            defaultIds.Add(defId);
                        }
                    }
                }
                finally
                {
                    if (defDev != null) try { Marshal.ReleaseComObject(defDev); } catch { }
                }
            }

            if (enumerator.EnumAudioEndpoints(WasapiInterop.ERender, deviceState, out devices) < 0 ||
                devices == null)
            {
                return results;
            }

            if (devices.GetCount(out var count) < 0) return results;

            for (uint i = 0; i < count; i++)
            {
                WasapiInterop.IMMDevice? dev = null;
                try
                {
                    if (devices.Item(i, out dev) < 0 || dev == null) continue;
                    if (dev.GetId(out var id) < 0 || string.IsNullOrEmpty(id)) continue;
                    if (defaultIds.Contains(id)) continue;

                    var friendly = GetDeviceFriendlyName(dev) ?? id;
                    var isVirtual = VirtualSinkKeywords.Any(k => friendly.Contains(k, StringComparison.OrdinalIgnoreCase));
                    results.Add(new AudioEndpointInfo(
                        id,
                        friendly,
                        isVirtual,
                        IsDisabled: deviceState == WasapiInterop.DEVICE_STATE_DISABLED));
                }
                finally
                {
                    if (dev != null) try { Marshal.ReleaseComObject(dev); } catch { }
                }
            }
        }
        catch
        {
            // デバイス列挙失敗時は空リスト
        }
        finally
        {
            if (devices != null) try { Marshal.ReleaseComObject(devices); } catch { }
            if (enumerator != null) try { Marshal.ReleaseComObject(enumerator); } catch { }
        }

        return results
            .OrderByDescending(d => d.IsPreferredVirtualSink)
            .ThenBy(d => d.FriendlyName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// 対象プロセスツリーの音声出力を非既定デバイスへ退避し、退避先をミュートしてローカル音声のみ無音化する。
    /// </summary>
    public (bool Success, string Message) StartLocalSilence(uint rootProcessId, string? preferredSinkDeviceId = null)
    {
        StopAndRestore();

        var candidates = EnumerateSinkCandidates();
        if (candidates.Count == 0)
        {
            return (
                false,
                "退避先となる非既定の再生デバイスが見つからないため、対象アプリは通常出力のまま継続します。二重音声を防ぐには未使用の再生デバイス（Steam Streaming Speakers やモニター音声等）を有効にしてください。");
        }

        var sink = (!string.IsNullOrWhiteSpace(preferredSinkDeviceId)
                ? candidates.FirstOrDefault(c => c.Id.Equals(preferredSinkDeviceId, StringComparison.OrdinalIgnoreCase))
                : null)
            ?? candidates[0];

        var sinkInterfaceId = AudioPolicyConfigInterop.BuildRenderDeviceInterfaceId(sink.Id);
        if (string.IsNullOrEmpty(sinkInterfaceId))
        {
            return (false, "退避先デバイスのインターフェイスID生成に失敗しました。");
        }

        // 退避先デバイスの元のミュート状態を取得して記録してからミュートする
        if (!TryGetEndpointMute(sink.Id, out var originalMuted))
        {
            return (false, $"退避先デバイス ({sink.FriendlyName}) の音量制御取得に失敗しました。");
        }

        lock (_lock)
        {
            _activeSinkDeviceId = sink.Id;
            _activeSinkFriendlyName = sink.FriendlyName;
            _originalSinkMuted = originalMuted;
            _routedEntries.Clear();
            PersistGuardStateLocked();
        }

        if (!originalMuted)
        {
            TrySetEndpointMute(sink.Id, true);
        }

        // 初回ルーティング適用
        ScanAndRouteProcessTree(rootProcessId, sinkInterfaceId);

        // 配信開始後に生成された音声セッションも自動追従して退避先へ切り替える（500ms周期）
        _watchCts = new CancellationTokenSource();
        var token = _watchCts.Token;
        _watchTask = Task.Run(async () =>
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(500, token).ConfigureAwait(false);
                    if (token.IsCancellationRequested) break;
                    ScanAndRouteProcessTree(rootProcessId, sinkInterfaceId);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch
                {
                    // 監視は継続
                }
            }
        }, token);

        return (true, $"対象アプリのローカル出力を無音化しました（退避先: {sink.FriendlyName} / 配信音声は維持）");
    }

    /// <summary>
    /// ルーティング監視を停止し、対象プロセスの出力先と退避先デバイスのミュート状態をすべて復元する。
    /// </summary>
    public void StopAndRestore()
    {
        var cts = _watchCts;
        _watchCts = null;
        if (cts != null)
        {
            try { cts.Cancel(); } catch { }
            try { _watchTask?.Wait(1000); } catch { }
            cts.Dispose();
        }
        _watchTask = null;

        AudioRouteGuardState? snapshot = null;
        lock (_lock)
        {
            if (!string.IsNullOrEmpty(_activeSinkDeviceId))
            {
                snapshot = new AudioRouteGuardState(
                    _activeSinkDeviceId,
                    _activeSinkFriendlyName ?? string.Empty,
                    _originalSinkMuted,
                    _routedEntries.Values.ToList());
            }

            _activeSinkDeviceId = null;
            _activeSinkFriendlyName = null;
            _originalSinkMuted = false;
            _routedEntries.Clear();
        }

        if (snapshot != null)
        {
            RestoreRouteGuard(snapshot);
        }

        _settingsStore.ClearRouteGuard();
    }

    /// <summary>
    /// 前回アプリが異常終了して残った退避ガード（および旧 mute_guard.json）を自動復元する。
    /// </summary>
    public int RecoverFromPreviousCrash()
    {
        var recovered = 0;

        var routeGuard = _settingsStore.LoadRouteGuard();
        if (routeGuard != null)
        {
            RestoreRouteGuard(routeGuard);
            _settingsStore.ClearRouteGuard();
            recovered += Math.Max(1, routeGuard.RoutedProcesses.Count);
        }

        // 旧バージョンの ISimpleAudioVolume ミュート記録が残っていれば併せて復元
        var legacyMute = _settingsStore.LoadMuteGuard();
        if (legacyMute.Count > 0)
        {
            RestoreLegacyMuteEntries(legacyMute);
            _settingsStore.ClearMuteGuard();
            recovered += legacyMute.Count;
        }

        return recovered;
    }

    private void ScanAndRouteProcessTree(uint rootProcessId, string sinkInterfaceId)
    {
        var treePids = Win32Native.GetProcessTreePids(rootProcessId);
        var targetPids = new HashSet<uint> { rootProcessId };

        // 現在アクティブなセッションを持つプロセスツリー内 PID を優先追加
        ForEachRenderSession((session2, _) =>
        {
            if (session2.GetProcessId(out var sessionPid) >= 0 && treePids.Contains(sessionPid))
            {
                targetPids.Add(sessionPid);
            }
        });

        var updated = false;
        foreach (var pid in targetPids)
        {
            foreach (var role in TargetRoles)
            {
                lock (_lock)
                {
                    if (_routedEntries.ContainsKey((pid, role)))
                    {
                        continue;
                    }
                }

                var originalDeviceId = AudioPolicyConfigInterop.GetPersistedRenderEndpoint(pid, role);
                if (string.Equals(originalDeviceId, sinkInterfaceId, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                // クラッシュ時も復元できるよう、変更前に記録を保存
                var entry = new RoutedProcessEntry(pid, role, originalDeviceId);
                lock (_lock)
                {
                    _routedEntries[(pid, role)] = entry;
                    PersistGuardStateLocked();
                }

                if (AudioPolicyConfigInterop.SetPersistedRenderEndpoint(pid, role, sinkInterfaceId))
                {
                    updated = true;
                }
                else
                {
                    // セッション未初期化等で失敗した場合は次回スキャンで再試行できるよう外す
                    lock (_lock)
                    {
                        _routedEntries.Remove((pid, role));
                    }
                }
            }
        }

        if (updated)
        {
            lock (_lock)
            {
                PersistGuardStateLocked();
            }
        }
    }

    private void PersistGuardStateLocked()
    {
        if (string.IsNullOrEmpty(_activeSinkDeviceId)) return;

        var state = new AudioRouteGuardState(
            _activeSinkDeviceId,
            _activeSinkFriendlyName ?? string.Empty,
            _originalSinkMuted,
            _routedEntries.Values.ToList());
        _settingsStore.SaveRouteGuard(state);
    }

    private static void RestoreRouteGuard(AudioRouteGuardState state)
    {
        foreach (var entry in state.RoutedProcesses)
        {
            try
            {
                AudioPolicyConfigInterop.SetPersistedRenderEndpoint(
                    entry.ProcessId,
                    entry.Role,
                    entry.OriginalDeviceInterfaceId);
            }
            catch
            {
                // 単一エントリ復元失敗は他を続行
            }
        }

        try
        {
            TrySetEndpointMute(state.SinkDeviceId, state.OriginalSinkMuted);
        }
        catch
        {
            // デバイス取り外し等
        }
    }

    private static void RestoreLegacyMuteEntries(IReadOnlyList<MuteGuardEntry> entries)
    {
        var byId = new Dictionary<string, MuteGuardEntry>(StringComparer.OrdinalIgnoreCase);
        var byPid = new Dictionary<uint, MuteGuardEntry>();

        foreach (var e in entries)
        {
            byId[e.SessionInstanceId] = e;
            byPid[e.ProcessId] = e;
        }

        ForEachRenderSession((session2, volume) =>
        {
            session2.GetSessionInstanceIdentifier(out var instanceId);
            session2.GetProcessId(out var pid);

            MuteGuardEntry? match = null;
            if (!string.IsNullOrEmpty(instanceId) && byId.TryGetValue(instanceId, out var idEntry))
            {
                match = idEntry;
            }
            else if (byPid.TryGetValue(pid, out var pidEntry))
            {
                match = pidEntry;
            }

            if (match != null)
            {
                volume.SetMute(match.OriginalMuted, in EventContext);
            }
        });
    }

    private static bool TryGetEndpointMute(string deviceId, out bool isMuted)
    {
        isMuted = false;
        WasapiInterop.IMMDeviceEnumerator? enumerator = null;
        WasapiInterop.IMMDevice? device = null;
        WasapiInterop.IAudioEndpointVolume? vol = null;

        try
        {
            enumerator = (WasapiInterop.IMMDeviceEnumerator)new WasapiInterop.MMDeviceEnumerator();
            if (enumerator.GetDevice(deviceId, out device) < 0 || device == null) return false;
            if (device.Activate(WasapiInterop.IID_IAudioEndpointVolume, WasapiInterop.CLSCTX_ALL, IntPtr.Zero, out var volObj) < 0 ||
                volObj is not WasapiInterop.IAudioEndpointVolume epVol)
            {
                return false;
            }

            vol = epVol;
            return vol.GetMute(out isMuted) >= 0;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (vol != null) try { Marshal.ReleaseComObject(vol); } catch { }
            if (device != null) try { Marshal.ReleaseComObject(device); } catch { }
            if (enumerator != null) try { Marshal.ReleaseComObject(enumerator); } catch { }
        }
    }

    private static bool TrySetEndpointMute(string deviceId, bool mute)
    {
        WasapiInterop.IMMDeviceEnumerator? enumerator = null;
        WasapiInterop.IMMDevice? device = null;
        WasapiInterop.IAudioEndpointVolume? vol = null;

        try
        {
            enumerator = (WasapiInterop.IMMDeviceEnumerator)new WasapiInterop.MMDeviceEnumerator();
            if (enumerator.GetDevice(deviceId, out device) < 0 || device == null) return false;
            if (device.Activate(WasapiInterop.IID_IAudioEndpointVolume, WasapiInterop.CLSCTX_ALL, IntPtr.Zero, out var volObj) < 0 ||
                volObj is not WasapiInterop.IAudioEndpointVolume epVol)
            {
                return false;
            }

            vol = epVol;
            return vol.SetMute(mute, in EventContext) >= 0;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (vol != null) try { Marshal.ReleaseComObject(vol); } catch { }
            if (device != null) try { Marshal.ReleaseComObject(device); } catch { }
            if (enumerator != null) try { Marshal.ReleaseComObject(enumerator); } catch { }
        }
    }

    private static string? GetDeviceFriendlyName(WasapiInterop.IMMDevice device)
    {
        WasapiInterop.IPropertyStore? store = null;
        try
        {
            if (device.OpenPropertyStore(WasapiInterop.STGM_READ, out store) < 0 || store == null)
            {
                return null;
            }

            var key = WasapiInterop.PKEY_Device_FriendlyName;
            if (store.GetValue(in key, out var pv) < 0)
            {
                return null;
            }

            try
            {
                if (pv.vt == WasapiInterop.VT_LPWSTR && pv.pwszVal != IntPtr.Zero)
                {
                    return Marshal.PtrToStringUni(pv.pwszVal);
                }
                return null;
            }
            finally
            {
                WasapiInterop.PropVariantClear(ref pv);
            }
        }
        catch
        {
            return null;
        }
        finally
        {
            if (store != null) try { Marshal.ReleaseComObject(store); } catch { }
        }
    }

    private static void ForEachRenderSession(Action<WasapiInterop.IAudioSessionControl2, WasapiInterop.ISimpleAudioVolume> callback)
    {
        WasapiInterop.IMMDeviceEnumerator? enumerator = null;
        WasapiInterop.IMMDeviceCollection? devices = null;

        try
        {
            enumerator = (WasapiInterop.IMMDeviceEnumerator)new WasapiInterop.MMDeviceEnumerator();
            if (enumerator.EnumAudioEndpoints(WasapiInterop.ERender, WasapiInterop.DEVICE_STATE_ACTIVE, out devices) < 0 ||
                devices == null)
            {
                return;
            }

            if (devices.GetCount(out var deviceCount) < 0) return;

            for (uint i = 0; i < deviceCount; i++)
            {
                WasapiInterop.IMMDevice? device = null;
                WasapiInterop.IAudioSessionManager2? manager = null;
                WasapiInterop.IAudioSessionEnumerator? sessionEnum = null;

                try
                {
                    if (devices.Item(i, out device) < 0 || device == null) continue;
                    if (device.Activate(WasapiInterop.IID_IAudioSessionManager2, WasapiInterop.CLSCTX_ALL, IntPtr.Zero, out var mgrObj) < 0 ||
                        mgrObj is not WasapiInterop.IAudioSessionManager2 mgr)
                    {
                        continue;
                    }

                    manager = mgr;
                    if (manager.GetSessionEnumerator(out sessionEnum) < 0 || sessionEnum == null) continue;
                    if (sessionEnum.GetCount(out var sessionCount) < 0) continue;

                    for (var s = 0; s < sessionCount; s++)
                    {
                        WasapiInterop.IAudioSessionControl? control = null;
                        try
                        {
                            if (sessionEnum.GetSession(s, out control) < 0 || control == null) continue;
                            if (control is WasapiInterop.IAudioSessionControl2 control2 &&
                                control is WasapiInterop.ISimpleAudioVolume volume)
                            {
                                callback(control2, volume);
                            }
                        }
                        catch
                        {
                            // 単一セッション操作失敗は無視して他を続行
                        }
                        finally
                        {
                            if (control != null) try { Marshal.ReleaseComObject(control); } catch { }
                        }
                    }
                }
                catch
                {
                    // デバイスごとの失敗は無視
                }
                finally
                {
                    if (sessionEnum != null) try { Marshal.ReleaseComObject(sessionEnum); } catch { }
                    if (manager != null) try { Marshal.ReleaseComObject(manager); } catch { }
                    if (device != null) try { Marshal.ReleaseComObject(device); } catch { }
                }
            }
        }
        catch
        {
            // COM初期化・デバイス不在時は無視
        }
        finally
        {
            if (devices != null) try { Marshal.ReleaseComObject(devices); } catch { }
            if (enumerator != null) try { Marshal.ReleaseComObject(enumerator); } catch { }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopAndRestore();
    }
}
