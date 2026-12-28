using System.Windows;
using System.Windows.Threading;
using VrcWindowRtsp.Services;
using VrcWindowRtsp.ViewModels;
using VrcWindowRtsp.Views;
using WpfApp = System.Windows.Application;
using WpfMessageBox = System.Windows.MessageBox;

namespace VrcWindowRtsp;

/// <summary>
/// アプリケーションエントリポイント。
/// 多重起動防止・前回クラッシュ時のミュート復元・例外時フェイルセーフ復元を担当する。
/// </summary>
public partial class App : WpfApp
{
    private Mutex? _singleInstanceMutex;
    private SettingsStore? _settingsStore;
    private ProcessAudioMuter? _muter;
    private StreamingOrchestrator? _orchestrator;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _singleInstanceMutex = new Mutex(true, @"Local\VrcWindowRtsp_SingleInstance", out var createdNew);
        if (!createdNew)
        {
            WpfMessageBox.Show(
                "VrcWindowRtsp は既に起動しています。システムトレイを確認してください。",
                "VrcWindowRtsp",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            Shutdown();
            return;
        }

        _settingsStore = new SettingsStore();
        _muter = new ProcessAudioMuter(_settingsStore);

        // 前回クラッシュ等でミュートが残っていれば自動復元
        try
        {
            _muter.RecoverFromPreviousCrash();
        }
        catch
        {
            // 起動継続を優先
        }

        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        AppDomain.CurrentDomain.ProcessExit += OnProcessExit;

        _orchestrator = new StreamingOrchestrator(_settingsStore, _muter);
        var viewModel = new MainViewModel(_settingsStore, _orchestrator);
        var window = new MainWindow(viewModel, _orchestrator);
        MainWindow = window;
        window.Show();
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        WriteErrorLog(e.Exception);
        TryRestoreMute();
        WpfMessageBox.Show(
            $"予期しないエラーが発生しました。対象プロセスのミュート状態は復元を試みました。\n\n{e.Exception.Message}",
            "VrcWindowRtsp エラー",
            MessageBoxButton.OK,
            MessageBoxImage.Error);
        e.Handled = true;
    }

    private void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is Exception ex)
        {
            WriteErrorLog(ex);
        }
        TryRestoreMute();
    }

    private void WriteErrorLog(Exception ex)
    {
        try
        {
            var dir = _settingsStore?.DataDirectory ?? AppContext.BaseDirectory;
            var path = System.IO.Path.Combine(dir, "error.log");
            System.IO.File.AppendAllText(path, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {ex}\n\n");
        }
        catch { }
    }

    private void OnProcessExit(object? sender, EventArgs e)
    {
        TryRestoreMute();
    }

    private void TryRestoreMute()
    {
        try
        {
            _orchestrator?.Dispose();
            _muter?.StopAndRestore();
        }
        catch
        {
            // 終了時例外は無視
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        TryRestoreMute();
        _muter?.Dispose();
        _singleInstanceMutex?.Dispose();
        base.OnExit(e);
    }
}
