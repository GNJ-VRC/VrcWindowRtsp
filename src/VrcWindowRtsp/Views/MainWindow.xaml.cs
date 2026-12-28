using System.ComponentModel;
using System.Windows;
using VrcWindowRtsp.Services;
using VrcWindowRtsp.ViewModels;
using Forms = System.Windows.Forms;
using Drawing = System.Drawing;

namespace VrcWindowRtsp.Views;

/// <summary>
/// メインウィンドウおよびシステムトレイ常駐制御。
/// </summary>
public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel;
    private readonly StreamingOrchestrator _orchestrator;
    private readonly Forms.NotifyIcon _trayIcon;
    private bool _isClosing;
    private bool _shutdownComplete;

    public MainWindow(MainViewModel viewModel, StreamingOrchestrator orchestrator)
    {
        InitializeComponent();
        _viewModel = viewModel;
        _orchestrator = orchestrator;
        DataContext = _viewModel;

        _trayIcon = CreateTrayIcon();
        _viewModel.NotifyUserRequested += OnNotifyUserRequested;
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        CropOverlay.CropEdited += _viewModel.ApplyCropEdges;
    }

    private Forms.NotifyIcon CreateTrayIcon()
    {
        var menu = new Forms.ContextMenuStrip();

        var openItem = new Forms.ToolStripMenuItem("ウィンドウを表示");
        openItem.Click += (_, _) => Dispatcher.Invoke(RestoreFromTray);

        var toggleItem = new Forms.ToolStripMenuItem("配信開始 / 停止");
        toggleItem.Click += (_, _) => Dispatcher.Invoke(() => _ = _viewModel.ToggleStreamingAsync());

        var copyItem = new Forms.ToolStripMenuItem("配信URLをコピー");
        copyItem.Click += (_, _) => Dispatcher.Invoke(_viewModel.CopyRtspUrl);

        var exitItem = new Forms.ToolStripMenuItem("終了（ミュート復元）");
        exitItem.Click += (_, _) => Dispatcher.Invoke(Close);

        menu.Items.Add(openItem);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(toggleItem);
        menu.Items.Add(copyItem);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(exitItem);

        var icon = new Forms.NotifyIcon
        {
            Icon = Drawing.SystemIcons.Application,
            Text = "VrcWindowRtsp — 待機中",
            ContextMenuStrip = menu,
            Visible = true
        };
        icon.DoubleClick += (_, _) => Dispatcher.Invoke(RestoreFromTray);
        return icon;
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.StatusBadgeText))
        {
            var text = $"VrcWindowRtsp — {_viewModel.StatusBadgeText}";
            _trayIcon.Text = text.Length > 63 ? text[..63] : text;
        }
    }

    private void OnNotifyUserRequested(string message)
    {
        try
        {
            var shortMsg = message.Length > 200 ? message[..200] + "..." : message;
            _trayIcon.ShowBalloonTip(4000, "VrcWindowRtsp エラー", shortMsg, Forms.ToolTipIcon.Error);
        }
        catch
        {
            // トレイ通知失敗は無視
        }
    }

    protected override void OnStateChanged(EventArgs e)
    {
        base.OnStateChanged(e);
        if (WindowState == WindowState.Minimized && _viewModel.MinimizeToTray)
        {
            Hide();
            try
            {
                _trayIcon.ShowBalloonTip(
                    2000,
                    "VrcWindowRtsp",
                    "システムトレイに格納しました。アイコンをダブルクリックで再表示できます。",
                    Forms.ToolTipIcon.Info);
            }
            catch { }
        }
    }

    private void RestoreFromTray()
    {
        Show();
        WindowState = WindowState.Normal;
        Activate();
    }

    protected override async void OnClosing(CancelEventArgs e)
    {
        if (_shutdownComplete)
        {
            base.OnClosing(e);
            return;
        }

        // 非同期で安全に停止・ミュート復元してから閉じる
        e.Cancel = true;

        if (_isClosing) return;
        _isClosing = true;

        try
        {
            _viewModel.SaveSettingsNow();
            _orchestrator.StopPreviewOnly();
            await _orchestrator.StopStreamingAsync().ConfigureAwait(true);
        }
        catch
        {
            // 終了時は握りつぶして必ず閉じる
        }

        _viewModel.NotifyUserRequested -= OnNotifyUserRequested;
        _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        CropOverlay.CropEdited -= _viewModel.ApplyCropEdges;
        _viewModel.Dispose();

        _trayIcon.Visible = false;
        _trayIcon.Dispose();

        _shutdownComplete = true;
        // OnClosing が同期完了した場合の VerifyNotClosing 例外を防ぐため Dispatcher 経由で Close する
        _ = Dispatcher.BeginInvoke(Close);
    }
}
