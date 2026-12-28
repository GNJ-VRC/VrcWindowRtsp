using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using VrcWindowRtsp.Models;
using VrcWindowRtsp.Services;
using WpfApp = System.Windows.Application;
using WpfBrush = System.Windows.Media.Brush;
using WpfColor = System.Windows.Media.Color;
using Forms = System.Windows.Forms;

namespace VrcWindowRtsp.ViewModels;

/// <summary>
/// 解像度プリセット項目。
/// </summary>
public sealed record ResolutionOption(int Width, int Height, string Label)
{
    public override string ToString() => Label;
}

/// <summary>
/// シンプルなリレーコマンド実装。
/// </summary>
public sealed class RelayCommand : ICommand
{
    private readonly Action<object?> _execute;
    private readonly Func<object?, bool>? _canExecute;

    public RelayCommand(Action execute, Func<bool>? canExecute = null)
        : this(_ => execute(), canExecute == null ? null : _ => canExecute())
    {
    }

    public RelayCommand(Action<object?> execute, Func<object?, bool>? canExecute = null)
    {
        _execute = execute;
        _canExecute = canExecute;
    }

    public event EventHandler? CanExecuteChanged;

    public bool CanExecute(object? parameter) => _canExecute?.Invoke(parameter) ?? true;
    public void Execute(object? parameter) => _execute(parameter);
    public void RaiseCanExecuteChanged() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
}

/// <summary>
/// メイン画面の ViewModel。ウィンドウ選択、クロップ調整、プレビュー描画、配信制御、自動保存を管理する。
/// </summary>
public sealed class MainViewModel : INotifyPropertyChanged, IDisposable
{
    private readonly SettingsStore _settingsStore;
    private readonly StreamingOrchestrator _orchestrator;
    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _saveDebounceTimer;
    private readonly DispatcherTimer _meterTimer;

    private AppSettings _settings;
    private WindowInfo? _selectedWindow;
    private StreamStatus _status = StreamStatus.Idle;
    private string _statusMessage = "待機中";
    private string _copyFeedback = string.Empty;
    private string _logText = string.Empty;
    private string _toolWarningText = string.Empty;
    private string _silenceWarningText = string.Empty;
    private string _sinkGuidanceText = string.Empty;
    private bool _isRefreshingSinks;
    private string _turnedDefaultSinkId = string.Empty;
    private IReadOnlyList<DefaultEndpointInfo> _defaultEndpoints = Array.Empty<DefaultEndpointInfo>();
    private readonly Action _launchSoundSettings;
    private double _audioLevelPercent;
    private string _streamMetricsText = string.Empty;
    private WriteableBitmap? _previewBitmap;
    private int _previewBitmapW;
    private int _previewBitmapH;
    private WriteableBitmap? _rawPreviewBitmap;
    private int _rawPreviewBitmapW;
    private int _rawPreviewBitmapH;
    private int _sourceFrameWidth;
    private int _sourceFrameHeight;
    private bool _disposed;

    public ObservableCollection<WindowInfo> Windows { get; } = new();
    public ObservableCollection<AudioEndpointInfo> SinkDevices { get; } = new();
    public ObservableCollection<ResolutionOption> ResolutionOptions { get; } = new()
    {
        new(1280, 720, "1280 × 720 (HD / 推奨)"),
        new(1920, 1080, "1920 × 1080 (Full HD)")
    };
    public ObservableCollection<int> FpsOptions { get; } = new() { 30, 60 };
    public ObservableCollection<EncoderCandidate> EncoderOptions { get; } = new()
    {
        new("auto", "自動選択（GPU優先）", true),
        new("h264_nvenc", "NVIDIA NVENC (GPU)", true),
        new("h264_qsv", "Intel QuickSync (GPU)", true),
        new("h264_amf", "AMD AMF (GPU)", true),
        new("libx264", "libx264 (CPU / 低遅延)", false)
    };

    public event PropertyChangedEventHandler? PropertyChanged;
    public event Action<string>? NotifyUserRequested;

    public ICommand RefreshWindowsCommand { get; }
    public ICommand ToggleStreamCommand { get; }
    public ICommand CopyUrlCommand { get; }
    public ICommand ResetCropCommand { get; }
    public ICommand RefreshSinkDevicesCommand { get; }
    public ICommand OpenSoundSettingsCommand { get; }
    public ICommand SetEditPreviewModeCommand { get; }
    public ICommand SetOutputPreviewModeCommand { get; }

    /// <param name="launchSoundSettings">サウンド設定を開く処理（テスト用の差し替え口。省略時は mmsys.cpl を開く）。</param>
    public MainViewModel(
        SettingsStore settingsStore,
        StreamingOrchestrator orchestrator,
        Action? launchSoundSettings = null)
    {
        _launchSoundSettings = launchSoundSettings ?? LaunchSoundSettings;
        _settingsStore = settingsStore;
        _orchestrator = orchestrator;
        _dispatcher = WpfApp.Current.Dispatcher;
        _settings = _settingsStore.Load();

        _saveDebounceTimer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(400)
        };
        _saveDebounceTimer.Tick += (_, _) =>
        {
            _saveDebounceTimer.Stop();
            _settingsStore.Save(_settings);
        };

        _meterTimer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(100)
        };
        _meterTimer.Tick += OnMeterTick;
        _meterTimer.Start();

        _orchestrator.RawPreviewEnabled = _settings.PreviewEditMode;
        _orchestrator.StatusChanged += OnOrchestratorStatusChanged;
        _orchestrator.PreviewFrameReady += OnPreviewFrameReady;
        _orchestrator.RawPreviewFrameReady += OnRawPreviewFrameReady;
        _orchestrator.LogMessage += AppendLog;

        RefreshWindowsCommand = new RelayCommand(RefreshWindows);
        ToggleStreamCommand = new RelayCommand(() => _ = ToggleStreamingAsync(), () => CanToggleStream);
        CopyUrlCommand = new RelayCommand(CopyRtspUrl);
        ResetCropCommand = new RelayCommand(ResetCrop);
        RefreshSinkDevicesCommand = new RelayCommand(RefreshSinkDevicesByUser);
        OpenSoundSettingsCommand = new RelayCommand(OpenSoundSettings);
        SetEditPreviewModeCommand = new RelayCommand(() => IsEditPreviewMode = true);
        SetOutputPreviewModeCommand = new RelayCommand(() => IsEditPreviewMode = false);

        CheckExternalTools();
        RefreshWindows();
        AppendLog("準備完了。対象ウィンドウを選択して「配信開始」を押してください。");
    }

    public WindowInfo? SelectedWindow
    {
        get => _selectedWindow;
        set
        {
            if (Equals(_selectedWindow, value)) return;
            _selectedWindow = value;
            _sourceFrameWidth = 0;
            _sourceFrameHeight = 0;
            OnPropertyChanged();
            OnPropertyChanged(nameof(SourceFrameWidth));
            OnPropertyChanged(nameof(SourceFrameHeight));
            OnPropertyChanged(nameof(MaxCropHorizontal));
            OnPropertyChanged(nameof(MaxCropVertical));
            OnPropertyChanged(nameof(SelectedCropSizeText));

            if (value != null)
            {
                _settings.LastProcessName = value.ProcessName;
                _settings.LastWindowTitle = value.Title;
                ScheduleSave();
            }

            if (!IsStreaming)
            {
                _orchestrator.StartOrUpdatePreview(_selectedWindow, BuildTransformConfig(), EnableLivePreview);
            }
        }
    }

    public int CropTop
    {
        get => _settings.CropTop;
        set { if (SetCrop(value, v => _settings.CropTop = v)) OnPropertyChanged(); }
    }

    public int CropBottom
    {
        get => _settings.CropBottom;
        set { if (SetCrop(value, v => _settings.CropBottom = v)) OnPropertyChanged(); }
    }

    public int CropLeft
    {
        get => _settings.CropLeft;
        set { if (SetCrop(value, v => _settings.CropLeft = v)) OnPropertyChanged(); }
    }

    public int CropRight
    {
        get => _settings.CropRight;
        set { if (SetCrop(value, v => _settings.CropRight = v)) OnPropertyChanged(); }
    }

    public int MaxCropHorizontal => Math.Max(400, SourceFrameWidth - 64);
    public int MaxCropVertical => Math.Max(300, SourceFrameHeight - 64);

    /// <summary>元画面（タイトルバー除外後）の実幅。未取得時はウィンドウ推定サイズ。</summary>
    public int SourceFrameWidth => _sourceFrameWidth > 0
        ? _sourceFrameWidth
        : Math.Max(0, (_selectedWindow?.Width ?? 0) - (_settings.ExcludeTitleBar ? (_selectedWindow?.ClientLeftOffset ?? 0) + (_selectedWindow?.ClientRightOffset ?? 0) : 0));

    /// <summary>元画面（タイトルバー除外後）の実高さ。未取得時はウィンドウ推定サイズ。</summary>
    public int SourceFrameHeight => _sourceFrameHeight > 0
        ? _sourceFrameHeight
        : Math.Max(0, (_selectedWindow?.Height ?? 0) - (_settings.ExcludeTitleBar ? (_selectedWindow?.ClientTopOffset ?? 0) + (_selectedWindow?.ClientBottomOffset ?? 0) : 0));

    public string SelectedCropSizeText
    {
        get
        {
            var sw = SourceFrameWidth;
            var sh = SourceFrameHeight;
            if (sw < 2 || sh < 2) return string.Empty;
            var rect = CropGeometry.EdgesToRect(_settings.CropLeft, _settings.CropTop, _settings.CropRight, _settings.CropBottom, sw, sh, minSize: 2);
            return $"切り抜き: {rect.Width} × {rect.Height} px（元サイズ: {sw} × {sh} px）";
        }
    }

    public bool IsEditPreviewMode
    {
        get => _settings.PreviewEditMode;
        set
        {
            if (_settings.PreviewEditMode == value) return;
            _settings.PreviewEditMode = value;
            _orchestrator.RawPreviewEnabled = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsOutputPreviewMode));
            OnPropertyChanged(nameof(ActivePreviewBitmap));
            OnPropertyChanged(nameof(ShowCropOverlay));
            ScheduleSave();
        }
    }

    public bool IsOutputPreviewMode
    {
        get => !_settings.PreviewEditMode;
        set => IsEditPreviewMode = !value;
    }

    public bool ShowCropOverlay => IsEditPreviewMode && SourceFrameWidth >= 2 && SourceFrameHeight >= 2;

    public WriteableBitmap? ActivePreviewBitmap => IsEditPreviewMode ? _rawPreviewBitmap : _previewBitmap;

    public bool ExcludeTitleBar
    {
        get => _settings.ExcludeTitleBar;
        set
        {
            if (_settings.ExcludeTitleBar == value) return;
            _settings.ExcludeTitleBar = value;
            _sourceFrameWidth = 0;
            _sourceFrameHeight = 0;
            OnPropertyChanged();
            OnPropertyChanged(nameof(SourceFrameWidth));
            OnPropertyChanged(nameof(SourceFrameHeight));
            OnPropertyChanged(nameof(SelectedCropSizeText));
            OnPropertyChanged(nameof(ShowCropOverlay));
            ApplyTransformAndSave();
        }
    }

    public bool HideCursor
    {
        get => _settings.HideCursor;
        set
        {
            if (_settings.HideCursor == value) return;
            _settings.HideCursor = value;
            OnPropertyChanged();
            ApplyTransformAndSave();
        }
    }

    public bool AutoMuteProcess
    {
        get => _settings.AutoMuteProcess;
        set
        {
            if (_settings.AutoMuteProcess == value) return;
            _settings.AutoMuteProcess = value;
            OnPropertyChanged();
            ScheduleSave();
        }
    }

    public string SelectedSinkDeviceId
    {
        // 一覧の作り直し中は一旦「自動選択」を返し、完了後の通知で ComboBox に本来の選択を表示し直させる
        get => _isRefreshingSinks ? string.Empty : _settings.PreferredSinkDeviceId ?? string.Empty;
        set
        {
            // 一覧の作り直し中に ComboBox から届く null で、選択を消さない
            if (_isRefreshingSinks) return;

            var next = value ?? string.Empty;
            if (_settings.PreferredSinkDeviceId == next) return;
            _settings.PreferredSinkDeviceId = next;
            _turnedDefaultSinkId = string.Empty;
            OnPropertyChanged();
            UpdateSinkGuidance();
            ScheduleSave();

            // 利用者が無効デバイスを選んだときだけ、有効化できる画面を開く（設定の復元や一覧更新ではここへ来ない）
            if (SinkDeviceGuidance.FindDisabledSelection(SinkDevices, next) != null)
            {
                OpenSoundSettings();
            }
        }
    }

    public bool EnableLivePreview
    {
        get => _settings.EnableLivePreview;
        set
        {
            if (_settings.EnableLivePreview == value) return;
            _settings.EnableLivePreview = value;
            OnPropertyChanged();
            ScheduleSave();
            if (!IsStreaming)
            {
                _orchestrator.StartOrUpdatePreview(_selectedWindow, BuildTransformConfig(), value);
            }
        }
    }

    public bool MinimizeToTray
    {
        get => _settings.MinimizeToTray;
        set
        {
            if (_settings.MinimizeToTray == value) return;
            _settings.MinimizeToTray = value;
            OnPropertyChanged();
            ScheduleSave();
        }
    }

    public ResolutionOption SelectedResolution
    {
        get => ResolutionOptions.FirstOrDefault(r => r.Width == _settings.OutputWidth && r.Height == _settings.OutputHeight)
               ?? ResolutionOptions[0];
        set
        {
            if (value == null) return;
            _settings.OutputWidth = value.Width;
            _settings.OutputHeight = value.Height;
            OnPropertyChanged();
            ApplyTransformAndSave();
        }
    }

    public int SelectedFps
    {
        get => _settings.Fps;
        set
        {
            if (_settings.Fps == value) return;
            _settings.Fps = value;
            OnPropertyChanged();
            ScheduleSave();
        }
    }

    public int VideoBitrateKbps
    {
        get => _settings.VideoBitrateKbps;
        set
        {
            var v = Math.Clamp(value, 500, 25000);
            if (_settings.VideoBitrateKbps == v) return;
            _settings.VideoBitrateKbps = v;
            OnPropertyChanged();
            ScheduleSave();
        }
    }

    public string SelectedEncoder
    {
        get => _settings.PreferredEncoder;
        set
        {
            if (string.IsNullOrEmpty(value) || _settings.PreferredEncoder == value) return;
            _settings.PreferredEncoder = value;
            OnPropertyChanged();
            ScheduleSave();
        }
    }

    public int RtspPort
    {
        get => _settings.RtspPort;
        set
        {
            var v = Math.Clamp(value, 1024, 65535);
            if (_settings.RtspPort == v) return;
            _settings.RtspPort = v;
            OnPropertyChanged();
            OnPropertyChanged(nameof(RtspUrl));
            ScheduleSave();
        }
    }

    public string StreamPath
    {
        get => _settings.StreamPath;
        set
        {
            var v = (value ?? "live").Trim().Trim('/');
            if (string.IsNullOrEmpty(v)) v = "live";
            if (_settings.StreamPath == v) return;
            _settings.StreamPath = v;
            OnPropertyChanged();
            OnPropertyChanged(nameof(RtspUrl));
            ScheduleSave();
        }
    }

    public string RtspUrl => _settings.RtspPlayUrl;

    public StreamStatus Status
    {
        get => _status;
        private set
        {
            if (_status == value) return;
            _status = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsStreaming));
            OnPropertyChanged(nameof(IsSettingsEditable));
            OnPropertyChanged(nameof(CanToggleStream));
            OnPropertyChanged(nameof(StreamButtonText));
            OnPropertyChanged(nameof(StatusBadgeText));
            OnPropertyChanged(nameof(StatusBadgeBrush));
            (ToggleStreamCommand as RelayCommand)?.RaiseCanExecuteChanged();
        }
    }

    public bool IsStreaming => _status is StreamStatus.Streaming or StreamStatus.Starting;
    public bool IsSettingsEditable => _status is StreamStatus.Idle or StreamStatus.Error;
    public bool CanToggleStream => _status is not (StreamStatus.Starting or StreamStatus.Stopping);
    public string StreamButtonText => IsStreaming ? "配信停止" : "配信開始";

    public string StatusBadgeText => _status switch
    {
        StreamStatus.Idle => "待機中",
        StreamStatus.Starting => "準備中...",
        StreamStatus.Streaming => "配信中",
        StreamStatus.Stopping => "停止中...",
        StreamStatus.Error => "エラー",
        _ => "待機中"
    };

    public WpfBrush StatusBadgeBrush => _status switch
    {
        StreamStatus.Streaming => new SolidColorBrush(WpfColor.FromRgb(0x2E, 0xCC, 0x71)),
        StreamStatus.Starting or StreamStatus.Stopping => new SolidColorBrush(WpfColor.FromRgb(0xF3, 0x9C, 0x12)),
        StreamStatus.Error => new SolidColorBrush(WpfColor.FromRgb(0xE7, 0x4C, 0x3C)),
        _ => new SolidColorBrush(WpfColor.FromRgb(0x6C, 0x76, 0x8A))
    };

    public string StatusMessage
    {
        get => _statusMessage;
        private set { _statusMessage = value; OnPropertyChanged(); }
    }

    public string CopyFeedback
    {
        get => _copyFeedback;
        private set { _copyFeedback = value; OnPropertyChanged(); }
    }

    public string LogText
    {
        get => _logText;
        private set { _logText = value; OnPropertyChanged(); }
    }

    public string ToolWarningText
    {
        get => _toolWarningText;
        private set
        {
            _toolWarningText = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasToolWarning));
        }
    }

    public bool HasToolWarning => !string.IsNullOrEmpty(_toolWarningText);

    public string SilenceWarningText
    {
        get => _silenceWarningText;
        private set
        {
            _silenceWarningText = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasSilenceWarning));
        }
    }

    public bool HasSilenceWarning => !string.IsNullOrEmpty(_silenceWarningText);

    /// <summary>退避先デバイスの選び方・有効化方法の案内（不要なときは空文字）。</summary>
    public string SinkGuidanceText
    {
        get => _sinkGuidanceText;
        private set
        {
            _sinkGuidanceText = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasSinkGuidance));
        }
    }

    public bool HasSinkGuidance => !string.IsNullOrEmpty(_sinkGuidanceText);

    public double AudioLevelPercent
    {
        get => _audioLevelPercent;
        private set { _audioLevelPercent = value; OnPropertyChanged(); }
    }

    public string StreamMetricsText
    {
        get => _streamMetricsText;
        private set { _streamMetricsText = value; OnPropertyChanged(); }
    }

    public WriteableBitmap? PreviewBitmap
    {
        get => _previewBitmap;
        private set { _previewBitmap = value; OnPropertyChanged(); }
    }

    public void RefreshWindows()
    {
        RefreshSinkDevices();

        var previousHandle = _selectedWindow?.Handle ?? IntPtr.Zero;
        var list = WindowEnumerator.EnumerateWindows();

        Windows.Clear();
        foreach (var w in list)
        {
            Windows.Add(w);
        }

        // 1. 既存選択ハンドル維持 → 2. 前回プロセス＆タイトル一致 → 3. 先頭
        var restore = list.FirstOrDefault(w => w.Handle == previousHandle)
                   ?? list.FirstOrDefault(w =>
                          !string.IsNullOrEmpty(_settings.LastProcessName) &&
                          w.ProcessName.Equals(_settings.LastProcessName, StringComparison.OrdinalIgnoreCase) &&
                          w.Title.Contains(_settings.LastWindowTitle, StringComparison.OrdinalIgnoreCase))
                   ?? list.FirstOrDefault(w =>
                          !string.IsNullOrEmpty(_settings.LastProcessName) &&
                          w.ProcessName.Equals(_settings.LastProcessName, StringComparison.OrdinalIgnoreCase))
                   ?? list.FirstOrDefault();

        _selectedWindow = restore;
        _sourceFrameWidth = 0;
        _sourceFrameHeight = 0;
        OnPropertyChanged(nameof(SelectedWindow));
        OnPropertyChanged(nameof(SourceFrameWidth));
        OnPropertyChanged(nameof(SourceFrameHeight));
        OnPropertyChanged(nameof(MaxCropHorizontal));
        OnPropertyChanged(nameof(MaxCropVertical));
        OnPropertyChanged(nameof(SelectedCropSizeText));
        OnPropertyChanged(nameof(ShowCropOverlay));

        if (!IsStreaming)
        {
            _orchestrator.StartOrUpdatePreview(_selectedWindow, BuildTransformConfig(), EnableLivePreview);
        }
    }

    private void RefreshSinkDevices()
    {
        var selected = _settings.PreferredSinkDeviceId ?? string.Empty;
        _isRefreshingSinks = true;
        try
        {
            SinkDevices.Clear();
            SinkDevices.Add(new AudioEndpointInfo(string.Empty, "自動選択（推奨：非既定デバイスへ退避）", true));
            // 有効な退避先が1件もないときだけ、有効化の候補として無効デバイスを並べる
            foreach (var dev in SinkDeviceGuidance.SelectVisibleDevices(
                         ProcessAudioMuter.EnumerateSinkCandidates(),
                         ProcessAudioMuter.EnumerateDisabledSinks()))
            {
                SinkDevices.Add(dev);
            }
            OnPropertyChanged(nameof(SelectedSinkDeviceId));
        }
        finally
        {
            _isRefreshingSinks = false;
        }

        _defaultEndpoints = ProcessAudioMuter.EnumerateDefaultEndpoints();
        if (!string.IsNullOrEmpty(selected))
        {
            // 選んでいたデバイスが既定になって一覧から外れたら、既定の外し方を案内するために覚えておく
            _turnedDefaultSinkId = _defaultEndpoints.Any(d => d.Id.Equals(selected, StringComparison.OrdinalIgnoreCase))
                ? selected
                : string.Empty;
        }
        else if (SinkDevices.Any(d => !d.IsDisabled && !string.IsNullOrEmpty(_turnedDefaultSinkId) &&
                                      d.Id.Equals(_turnedDefaultSinkId, StringComparison.OrdinalIgnoreCase)))
        {
            // 既定から外れて使えるようになったら、元の選択へ戻す
            _settings.PreferredSinkDeviceId = _turnedDefaultSinkId;
            selected = _turnedDefaultSinkId;
            _turnedDefaultSinkId = string.Empty;
        }

        // 以前選んだデバイスが消えている場合は自動選択へ戻す
        if (!string.IsNullOrEmpty(selected) && !SinkDevices.Any(d => d.Id.Equals(selected, StringComparison.OrdinalIgnoreCase)))
        {
            _settings.PreferredSinkDeviceId = string.Empty;
        }
        OnPropertyChanged(nameof(SelectedSinkDeviceId));
        UpdateSinkGuidance();
    }

    private void UpdateSinkGuidance()
    {
        // 先頭の「自動選択」は実デバイスではないため判定から外す
        var devices = SinkDevices.Where(d => !string.IsNullOrEmpty(d.Id)).ToList();
        SinkGuidanceText = SinkDeviceGuidance.Build(
            devices,
            _settings.PreferredSinkDeviceId,
            _defaultEndpoints,
            _turnedDefaultSinkId);
    }

    private void RefreshSinkDevicesByUser()
    {
        RefreshSinkDevices();
        var disabled = SinkDevices.Count(d => d.IsDisabled);
        var active = SinkDevices.Count(d => !string.IsNullOrEmpty(d.Id)) - disabled;
        AppendLog(active > 0
            ? $"退避先デバイスの一覧を更新しました（使える退避先 {active} 件）。"
            : $"退避先デバイスの一覧を更新しました（使える退避先なし / 無効なデバイス {disabled} 件を表示）。");
    }

    /// <summary>
    /// Windows のサウンド設定（mmsys.cpl）の「再生」タブを開く。設定の変更自体は利用者が行う。
    /// </summary>
    private void OpenSoundSettings()
    {
        try
        {
            _launchSoundSettings();
        }
        catch (Exception ex)
        {
            AppendLog($"サウンド設定を開けませんでした: {ex.Message}（Win+R で mmsys.cpl を実行してください）");
        }
    }

    private static void LaunchSoundSettings()
    {
        using var process = Process.Start(new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, "control.exe"),
            Arguments = "mmsys.cpl,,0",
            UseShellExecute = false
        });
    }

    public async Task ToggleStreamingAsync()
    {
        if (IsStreaming)
        {
            await _orchestrator.StopStreamingAsync().ConfigureAwait(false);
            _dispatcher.Invoke(() =>
            {
                if (EnableLivePreview)
                {
                    _orchestrator.StartOrUpdatePreview(_selectedWindow, BuildTransformConfig(), true);
                }
            });
            return;
        }

        var target = _selectedWindow;
        if (target == null)
        {
            StatusMessage = "配信対象のウィンドウを選択してください。";
            AppendLog("エラー: 対象ウィンドウが未選択です。");
            return;
        }

        // 直前の有効化・無効化を画面にも反映してから開始する（無効デバイス選択時の中止は Orchestrator 側で行う）
        RefreshSinkDevices();

        _settingsStore.Save(_settings);
        await _orchestrator.StartStreamingAsync(target, _settings, BuildTransformConfig()).ConfigureAwait(false);
    }

    public void CopyRtspUrl()
    {
        try
        {
            // 他アプリやクリップボード履歴の一時的なロック（CLIPBRD_E_CANT_OPEN）に備えてリトライする
            Forms.Clipboard.SetDataObject(RtspUrl, copy: true, retryTimes: 10, retryDelay: 40);
            CopyFeedback = "コピーしました";
            AppendLog($"配信URLをコピーしました: {RtspUrl}");

            var timer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher)
            {
                Interval = TimeSpan.FromSeconds(2)
            };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                CopyFeedback = string.Empty;
            };
            timer.Start();
        }
        catch (Exception ex)
        {
            CopyFeedback = "コピー失敗";
            AppendLog($"クリップボードエラー: {ex.Message}（他アプリが占有している可能性があります）");
        }
    }

    public void ResetCrop()
    {
        ApplyCropEdges(0, 0, 0, 0);
    }

    /// <summary>
    /// オーバーレイのドラッグ操作・リセットから4辺のクロップ値を一括反映し、
    /// スライダー・数値入力・配信キャプチャ・JSON設定をリアルタイム同期する。
    /// </summary>
    public void ApplyCropEdges(int left, int top, int right, int bottom)
    {
        var l = Math.Max(0, left);
        var t = Math.Max(0, top);
        var r = Math.Max(0, right);
        var b = Math.Max(0, bottom);

        if (_settings.CropLeft == l && _settings.CropTop == t && _settings.CropRight == r && _settings.CropBottom == b)
        {
            return;
        }

        _settings.CropLeft = l;
        _settings.CropTop = t;
        _settings.CropRight = r;
        _settings.CropBottom = b;

        OnPropertyChanged(nameof(CropLeft));
        OnPropertyChanged(nameof(CropTop));
        OnPropertyChanged(nameof(CropRight));
        OnPropertyChanged(nameof(CropBottom));
        OnPropertyChanged(nameof(SelectedCropSizeText));
        ApplyTransformAndSave();
    }

    public void SaveSettingsNow()
    {
        _saveDebounceTimer.Stop();
        _settingsStore.Save(_settings);
    }

    private void CheckExternalTools()
    {
        var (ffmpeg, mediamtx) = StreamingOrchestrator.ResolveToolPaths();
        var missing = new List<string>();
        if (ffmpeg == null) missing.Add("ffmpeg.exe");
        if (mediamtx == null) missing.Add("mediamtx.exe");

        ToolWarningText = missing.Count > 0
            ? $"外部ツール未配置: {string.Join(" / ", missing)} — tools\\ フォルダに配置してください（scripts\\fetch-tools.ps1 で自動取得できます）。"
            : string.Empty;
    }

    private bool SetCrop(int raw, Action<int> assign)
    {
        var clamped = Math.Max(0, raw);
        assign(clamped);
        OnPropertyChanged(nameof(SelectedCropSizeText));
        ApplyTransformAndSave();
        return true;
    }

    private void ApplyTransformAndSave()
    {
        _orchestrator.UpdateTransformConfig(BuildTransformConfig());
        ScheduleSave();
    }

    private VideoTransformConfig BuildTransformConfig()
    {
        var w = _selectedWindow;
        return new VideoTransformConfig(
            CropTop: _settings.CropTop,
            CropBottom: _settings.CropBottom,
            CropLeft: _settings.CropLeft,
            CropRight: _settings.CropRight,
            TitleBarOffsetTop: w?.ClientTopOffset ?? 0,
            TitleBarOffsetLeft: w?.ClientLeftOffset ?? 0,
            TitleBarOffsetRight: w?.ClientRightOffset ?? 0,
            TitleBarOffsetBottom: w?.ClientBottomOffset ?? 0,
            ExcludeTitleBar: _settings.ExcludeTitleBar,
            OutputWidth: _settings.OutputWidth,
            OutputHeight: _settings.OutputHeight,
            HideCursor: _settings.HideCursor);
    }

    private void ScheduleSave()
    {
        _saveDebounceTimer.Stop();
        _saveDebounceTimer.Start();
    }

    private void OnOrchestratorStatusChanged(StreamStatus status, string message)
    {
        _dispatcher.BeginInvoke(() =>
        {
            Status = status;
            StatusMessage = message;
            if (status == StreamStatus.Error)
            {
                NotifyUserRequested?.Invoke(message);
            }
            if (status == StreamStatus.Idle)
            {
                SilenceWarningText = string.Empty;
                AudioLevelPercent = 0;
                StreamMetricsText = string.Empty;
            }
        });
    }

    private void OnPreviewFrameReady(byte[] bgra, int width, int height)
    {
        _dispatcher.BeginInvoke(DispatcherPriority.Render, () =>
        {
            if (_disposed) return;

            if (_previewBitmap == null || _previewBitmapW != width || _previewBitmapH != height)
            {
                _previewBitmap = new WriteableBitmap(width, height, 96, 96, PixelFormats.Bgra32, null);
                _previewBitmapW = width;
                _previewBitmapH = height;
                OnPropertyChanged(nameof(PreviewBitmap));
                if (!IsEditPreviewMode) OnPropertyChanged(nameof(ActivePreviewBitmap));
            }

            try
            {
                _previewBitmap.WritePixels(new Int32Rect(0, 0, width, height), bgra, width * 4, 0);
            }
            catch
            {
                // 解像度切替直後の1フレーム不一致を無視
            }
        });
    }

    private void OnRawPreviewFrameReady(byte[] bgra, int width, int height)
    {
        _dispatcher.BeginInvoke(DispatcherPriority.Render, () =>
        {
            if (_disposed) return;

            var sizeChanged = _sourceFrameWidth != width || _sourceFrameHeight != height;
            if (sizeChanged)
            {
                _sourceFrameWidth = width;
                _sourceFrameHeight = height;
                OnPropertyChanged(nameof(SourceFrameWidth));
                OnPropertyChanged(nameof(SourceFrameHeight));
                OnPropertyChanged(nameof(MaxCropHorizontal));
                OnPropertyChanged(nameof(MaxCropVertical));
                OnPropertyChanged(nameof(SelectedCropSizeText));
                OnPropertyChanged(nameof(ShowCropOverlay));
            }

            if (_rawPreviewBitmap == null || _rawPreviewBitmapW != width || _rawPreviewBitmapH != height)
            {
                _rawPreviewBitmap = new WriteableBitmap(width, height, 96, 96, PixelFormats.Bgra32, null);
                _rawPreviewBitmapW = width;
                _rawPreviewBitmapH = height;
                if (IsEditPreviewMode) OnPropertyChanged(nameof(ActivePreviewBitmap));
            }

            try
            {
                _rawPreviewBitmap.WritePixels(new Int32Rect(0, 0, width, height), bgra, width * 4, 0);
            }
            catch
            {
                // リサイズ遷移中の1フレーム不一致を無視
            }
        });
    }

    private void OnMeterTick(object? sender, EventArgs e)
    {
        if (_status == StreamStatus.Streaming)
        {
            var level = _orchestrator.CurrentAudioLevel;
            AudioLevelPercent = Math.Round(Math.Clamp(level * 100.0, 0, 100), 1);

            var elapsed = TimeSpan.FromSeconds(_orchestrator.StreamElapsedSeconds);
            StreamMetricsText =
                $"経過 {elapsed:hh\\:mm\\:ss} | 映像 {_orchestrator.SentVideoFrames} f | 音声 {_orchestrator.SentAudioChunks * 10 / 1000.0:F1} s | エンコーダ {_orchestrator.ActiveEncoderName}";

            if (_orchestrator.ConsecutiveSilentSeconds >= 5.0)
            {
                SilenceWarningText =
                    "※ 5秒以上無音が続いています。対象アプリが音声を再生していないか、プロセス別キャプチャ／出力退避に非対応のアプリの可能性があります。";
            }
            else
            {
                SilenceWarningText = string.Empty;
            }
        }
        else
        {
            AudioLevelPercent = 0;
        }
    }

    private void AppendLog(string message)
    {
        _dispatcher.BeginInvoke(() =>
        {
            var line = $"[{DateTime.Now:HH:mm:ss}] {message}";
            var lines = (string.IsNullOrEmpty(_logText) ? Array.Empty<string>() : _logText.Split('\n'))
                .Append(line)
                .TakeLast(12);
            LogText = string.Join('\n', lines);
        });
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _meterTimer.Stop();
        _saveDebounceTimer.Stop();
        _orchestrator.StatusChanged -= OnOrchestratorStatusChanged;
        _orchestrator.PreviewFrameReady -= OnPreviewFrameReady;
        _orchestrator.RawPreviewFrameReady -= OnRawPreviewFrameReady;
        _orchestrator.LogMessage -= AppendLog;
    }
}
