using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using VrcWindowRtsp.Models;
using VrcWindowRtsp.Native;

namespace VrcWindowRtsp.Services;

/// <summary>
/// 現在開いているトップレベルウィンドウを列挙し、タイトル・プロセス名・アイコン・タイトルバー余白を取得する。
/// </summary>
public static class WindowEnumerator
{
    public static List<WindowInfo> EnumerateWindows()
    {
        var results = new List<WindowInfo>();
        var selfPid = (uint)Environment.ProcessId;
        var processMap = Win32Native.SnapshotProcesses();
        var rootPidCache = new Dictionary<uint, uint>();

        Win32Native.EnumWindows((hWnd, _) =>
        {
            try
            {
                if (!IsCandidateWindow(hWnd)) return true;

                Win32Native.GetWindowThreadProcessId(hWnd, out var pid);
                if (pid == 0 || pid == selfPid) return true;

                var titleLen = Win32Native.GetWindowTextLength(hWnd);
                if (titleLen <= 0) return true;

                var sb = new StringBuilder(titleLen + 1);
                Win32Native.GetWindowText(hWnd, sb, sb.Capacity);
                var title = sb.ToString().Trim();
                if (string.IsNullOrEmpty(title)) return true;

                // ウィンドウ矩形取得（DWM拡張フレーム優先）
                if (Win32Native.DwmGetWindowAttribute(
                        hWnd,
                        Win32Native.DWMWA_EXTENDED_FRAME_BOUNDS,
                        out Win32Native.RECT frameRect,
                        Marshal.SizeOf<Win32Native.RECT>()) != 0)
                {
                    if (!Win32Native.GetWindowRect(hWnd, out frameRect)) return true;
                }

                // 最小化中でなければサイズチェック
                var isMinimized = Win32Native.IsIconic(hWnd);
                if (!isMinimized && (frameRect.Width < 100 || frameRect.Height < 80))
                {
                    return true;
                }

                // クライアント領域のオフセット計算（タイトルバー・枠除外用）
                int topOffset = 0, leftOffset = 0, rightOffset = 0, bottomOffset = 0;
                if (!isMinimized && Win32Native.GetClientRect(hWnd, out var clientRect) &&
                    clientRect.Width > 0 && clientRect.Height > 0)
                {
                    var pt = new Win32Native.POINT { X = 0, Y = 0 };
                    if (Win32Native.ClientToScreen(hWnd, ref pt))
                    {
                        leftOffset = Math.Max(0, pt.X - frameRect.Left);
                        topOffset = Math.Max(0, pt.Y - frameRect.Top);
                        rightOffset = Math.Max(0, frameRect.Right - (pt.X + clientRect.Width));
                        bottomOffset = Math.Max(0, frameRect.Bottom - (pt.Y + clientRect.Height));
                    }
                }

                if (!rootPidCache.TryGetValue(pid, out var rootPid))
                {
                    rootPid = ResolveRootFromMap(pid, processMap);
                    rootPidCache[pid] = rootPid;
                }

                var procName = GetProcessDisplayName(rootPid, processMap);
                var icon = TryGetWindowIcon(hWnd, rootPid);

                results.Add(new WindowInfo
                {
                    Handle = hWnd,
                    ProcessId = pid,
                    RootProcessId = rootPid,
                    Title = title,
                    ProcessName = procName,
                    Icon = icon,
                    Width = Math.Max(0, frameRect.Width),
                    Height = Math.Max(0, frameRect.Height),
                    ClientTopOffset = topOffset,
                    ClientLeftOffset = leftOffset,
                    ClientRightOffset = rightOffset,
                    ClientBottomOffset = bottomOffset
                });
            }
            catch
            {
                // 単一ウィンドウの取得失敗はスキップ
            }

            return true;
        }, IntPtr.Zero);

        // プロセス名・タイトル順で汎用ソート
        return results
            .OrderBy(w => w.ProcessName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(w => w.Title, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static bool IsCandidateWindow(IntPtr hWnd)
    {
        if (!Win32Native.IsWindowVisible(hWnd)) return false;

        // Alt+Tab と同様にルートオーナーの最新ポップアップのみ対象
        var root = Win32Native.GetAncestor(hWnd, Win32Native.GA_ROOTOWNER);
        var walk = root;
        while (true)
        {
            var next = Win32Native.GetLastActivePopup(walk);
            if (next == walk) break;
            if (Win32Native.IsWindowVisible(next))
            {
                walk = next;
                break;
            }
            walk = next;
        }
        if (walk != hWnd && root != IntPtr.Zero && root != hWnd) return false;

        // 非表示（Cloaked）なUWP/バックグラウンド仮想デスクトップウィンドウを除外
        if (Win32Native.DwmGetWindowAttribute(hWnd, Win32Native.DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 &&
            cloaked != 0)
        {
            return false;
        }

        return true;
    }

    private static uint ResolveRootFromMap(uint pid, Dictionary<uint, (uint ParentPid, string ExeName)> map)
    {
        if (!map.TryGetValue(pid, out var current)) return pid;
        var exeName = current.ExeName;
        var curPid = pid;
        var visited = new HashSet<uint> { curPid };

        while (map.TryGetValue(curPid, out var info))
        {
            var parent = info.ParentPid;
            if (parent == 0 || parent == curPid || !visited.Add(parent)) break;
            if (map.TryGetValue(parent, out var pInfo) &&
                string.Equals(pInfo.ExeName, exeName, StringComparison.OrdinalIgnoreCase))
            {
                curPid = parent;
                continue;
            }
            break;
        }

        return curPid;
    }

    private static string GetProcessDisplayName(uint pid, Dictionary<uint, (uint ParentPid, string ExeName)> map)
    {
        if (map.TryGetValue(pid, out var info) && !string.IsNullOrEmpty(info.ExeName))
        {
            return System.IO.Path.GetFileNameWithoutExtension(info.ExeName);
        }

        return Win32Native.GetProcessName(pid);
    }

    private static ImageSource? TryGetWindowIcon(IntPtr hWnd, uint pid)
    {
        try
        {
            IntPtr hIcon = IntPtr.Zero;

            Win32Native.SendMessageTimeout(
                hWnd,
                Win32Native.WM_GETICON,
                Win32Native.ICON_SMALL2,
                IntPtr.Zero,
                Win32Native.SMTO_ABORTIFHUNG,
                50,
                out hIcon);

            if (hIcon == IntPtr.Zero)
            {
                Win32Native.SendMessageTimeout(
                    hWnd,
                    Win32Native.WM_GETICON,
                    Win32Native.ICON_SMALL,
                    IntPtr.Zero,
                    Win32Native.SMTO_ABORTIFHUNG,
                    50,
                    out hIcon);
            }

            if (hIcon == IntPtr.Zero)
            {
                Win32Native.SendMessageTimeout(
                    hWnd,
                    Win32Native.WM_GETICON,
                    Win32Native.ICON_BIG,
                    IntPtr.Zero,
                    Win32Native.SMTO_ABORTIFHUNG,
                    50,
                    out hIcon);
            }

            if (hIcon == IntPtr.Zero)
            {
                hIcon = Win32Native.GetClassLongPtr(hWnd, Win32Native.GCLP_HICONSM);
            }

            if (hIcon == IntPtr.Zero)
            {
                hIcon = Win32Native.GetClassLongPtr(hWnd, Win32Native.GCLP_HICON);
            }

            if (hIcon != IntPtr.Zero)
            {
                var src = Imaging.CreateBitmapSourceFromHIcon(
                    hIcon,
                    Int32Rect.Empty,
                    BitmapSizeOptions.FromWidthAndHeight(20, 20));
                src.Freeze();
                return src;
            }

            var path = Win32Native.TryGetProcessPath(pid);
            if (!string.IsNullOrEmpty(path) && System.IO.File.Exists(path))
            {
                using var ico = System.Drawing.Icon.ExtractAssociatedIcon(path);
                if (ico != null)
                {
                    var src = Imaging.CreateBitmapSourceFromHIcon(
                        ico.Handle,
                        Int32Rect.Empty,
                        BitmapSizeOptions.FromWidthAndHeight(20, 20));
                    src.Freeze();
                    return src;
                }
            }
        }
        catch
        {
            // アイコン取得失敗時はnull
        }

        return null;
    }
}
