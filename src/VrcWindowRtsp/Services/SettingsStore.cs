using System.IO;
using System.Text.Json;
using VrcWindowRtsp.Models;

namespace VrcWindowRtsp.Services;

/// <summary>
/// 設定ファイル（config.json）およびクラッシュ復元用ミュート記録（mute_guard.json）の永続化管理。
/// 実行フォルダへ書き込み可能ならポータブル配置し、不可なら %AppData%\VrcWindowRtsp を使用する。
/// </summary>
public sealed class SettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly object _lock = new();

    public string DataDirectory { get; }
    public string ConfigPath => Path.Combine(DataDirectory, "config.json");
    public string MuteGuardPath => Path.Combine(DataDirectory, "mute_guard.json");
    public string RouteGuardPath => Path.Combine(DataDirectory, "audio_route_guard.json");

    public SettingsStore(string? customDirectory = null)
    {
        DataDirectory = !string.IsNullOrWhiteSpace(customDirectory)
            ? customDirectory
            : ResolveWritableDirectory();

        Directory.CreateDirectory(DataDirectory);
    }

    private static string ResolveWritableDirectory()
    {
        var baseDir = AppContext.BaseDirectory;
        try
        {
            var probe = Path.Combine(baseDir, ".write_test.tmp");
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
            return baseDir;
        }
        catch
        {
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "VrcWindowRtsp");
        }
    }

    public AppSettings Load()
    {
        lock (_lock)
        {
            try
            {
                if (File.Exists(ConfigPath))
                {
                    var json = File.ReadAllText(ConfigPath);
                    var loaded = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);
                    if (loaded != null)
                    {
                        loaded.Normalize();
                        return loaded;
                    }
                }
            }
            catch
            {
                // 破損時はデフォルト設定へフォールバック
            }

            return new AppSettings();
        }
    }

    public void Save(AppSettings settings)
    {
        lock (_lock)
        {
            settings.Normalize();
            var json = JsonSerializer.Serialize(settings, JsonOptions);
            var tmp = ConfigPath + ".tmp";
            File.WriteAllText(tmp, json);
            File.Move(tmp, ConfigPath, overwrite: true);
        }
    }

    public void SaveMuteGuard(IReadOnlyCollection<MuteGuardEntry> entries)
    {
        lock (_lock)
        {
            if (entries.Count == 0)
            {
                ClearMuteGuard();
                return;
            }

            var json = JsonSerializer.Serialize(entries, JsonOptions);
            var tmp = MuteGuardPath + ".tmp";
            File.WriteAllText(tmp, json);
            File.Move(tmp, MuteGuardPath, overwrite: true);
        }
    }

    public List<MuteGuardEntry> LoadMuteGuard()
    {
        lock (_lock)
        {
            try
            {
                if (File.Exists(MuteGuardPath))
                {
                    var json = File.ReadAllText(MuteGuardPath);
                    var list = JsonSerializer.Deserialize<List<MuteGuardEntry>>(json, JsonOptions);
                    return list ?? new List<MuteGuardEntry>();
                }
            }
            catch
            {
                // 読み込み失敗時は空リスト扱い
            }

            return new List<MuteGuardEntry>();
        }
    }

    public void ClearMuteGuard()
    {
        lock (_lock)
        {
            try
            {
                if (File.Exists(MuteGuardPath))
                {
                    File.Delete(MuteGuardPath);
                }
            }
            catch
            {
                // 無視
            }
        }
    }

    public void SaveRouteGuard(AudioRouteGuardState? state)
    {
        lock (_lock)
        {
            if (state == null)
            {
                ClearRouteGuard();
                return;
            }

            var json = JsonSerializer.Serialize(state, JsonOptions);
            var tmp = RouteGuardPath + ".tmp";
            File.WriteAllText(tmp, json);
            File.Move(tmp, RouteGuardPath, overwrite: true);
        }
    }

    public AudioRouteGuardState? LoadRouteGuard()
    {
        lock (_lock)
        {
            try
            {
                if (File.Exists(RouteGuardPath))
                {
                    var json = File.ReadAllText(RouteGuardPath);
                    return JsonSerializer.Deserialize<AudioRouteGuardState>(json, JsonOptions);
                }
            }
            catch
            {
                // 読み込み失敗時は null
            }

            return null;
        }
    }

    public void ClearRouteGuard()
    {
        lock (_lock)
        {
            try
            {
                if (File.Exists(RouteGuardPath))
                {
                    File.Delete(RouteGuardPath);
                }
            }
            catch
            {
                // 無視
            }
        }
    }
}
