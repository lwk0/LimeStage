using System.Diagnostics;
using Microsoft.Win32;
using LimeStage.Shared;

namespace LimeStage.Launcher;

/// <summary>
/// 独立安装/卸载器，由暂存目录里的新版 exe 提权运行（--uninstall / --install-update）。
/// 这样即使旧版托盘正在运行、锁住了正式目录里的 exe，也能先结束旧托盘再替换或删除文件。
/// 同时清理开机自启项和「应用和功能」条目，解决 MSIX 卸载只删主程序、检测程序残留的问题。
/// </summary>
internal static class LauncherUninstaller
{
    private static IEnumerable<string> EnumerateRuntimeFiles(string dir)
    {
        if (!Directory.Exists(dir)) yield break;
        foreach (var file in Directory.EnumerateFiles(dir))
        {
            var ext = Path.GetExtension(file);
            if (ext.Equals(".exe", StringComparison.OrdinalIgnoreCase) ||
                ext.Equals(".dll", StringComparison.OrdinalIgnoreCase) ||
                ext.Equals(".config", StringComparison.OrdinalIgnoreCase))
                yield return file;
        }
    }

    private const string ArpSubKey =
        @"Software\Microsoft\Windows\CurrentVersion\Uninstall\" + LauncherConfig.ArpKeyName;

    public static void RunStop()
    {
        KillRunningTrays();
    }

    private static string GetStageDir(string[] args)
    {
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (args[i].Equals("--stage-dir", StringComparison.OrdinalIgnoreCase))
                return args[i + 1].Trim('"');
        }
        return LauncherConfig.ExternalUpdateDir;
    }

    public static void RunUninstall(bool quiet, string[] args)
    {
        var stageDir = GetStageDir(args);
        KillRunningTrays();

        // 删除开机自启项
        foreach (var root in new[] { Registry.CurrentUser, Registry.LocalMachine })
        {
            try
            {
                using var key = root.OpenSubKey(LauncherConfig.AutoStartRegistryKey, true);
                key?.DeleteValue(LauncherConfig.AutoStartValueName, false);
            }
            catch { }
        }

        // 删除「应用和功能」条目（HKLM / HKCU 两处都清一遍）
        foreach (var root in new[] { Registry.LocalMachine, Registry.CurrentUser })
        {
            try { root.DeleteSubKeyTree(ArpSubKey, throwOnMissingSubKey: false); }
            catch { }
        }

        // 旧托盘已结束，正式目录里的 exe 不再被占用，可以直接删除
        DeleteFilesIn(LauncherConfig.ExternalLauncherDir);

        var cfg = LauncherConfig.Load();
        cfg.StartWithWindows = false;
        cfg.LauncherPath = string.Empty;
        cfg.Save();

        if (!quiet)
            MessageBox.Show("青柠展台 · 展台联动检测已卸载。", "青柠展台",
                MessageBoxButtons.OK, MessageBoxIcon.Information);

        // 清理本次暂存目录（本 exe 正在运行无法自删，交给延迟清理进程）
        ScheduleCleanup(stageDir, alsoRemoveParentIfEmpty: true);
    }

    public static void RunInstallUpdate(string[] args)
    {
        var stageDir = GetStageDir(args);
        KillRunningTrays();

        var targetDir = LauncherConfig.ExternalLauncherDir;
        Directory.CreateDirectory(targetDir);

        // 删除旧版文件，再把暂存目录里的新版复制过去
        DeleteFilesIn(targetDir);
        foreach (var src in EnumerateRuntimeFiles(stageDir))
        {
            try { File.Copy(src, Path.Combine(targetDir, Path.GetFileName(src)), overwrite: true); }
            catch { }
        }

        var targetExe = Path.Combine(targetDir, LauncherConfig.LauncherExeName);
        var cfg = LauncherConfig.Load();
        cfg.LauncherPath = targetExe;
        cfg.Enabled = true;
        cfg.Save();

        // 本进程已提权，直接启动正式 exe 不会再弹一次 UAC
        if (File.Exists(targetExe))
        {
            try
            {
                Process.Start(new ProcessStartInfo(targetExe) { UseShellExecute = true });
            }
            catch { }
        }

        ScheduleCleanup(stageDir, alsoRemoveParentIfEmpty: false);
    }

    private static void KillRunningTrays()
    {
        try
        {
            var self = Process.GetCurrentProcess().Id;
            foreach (var proc in Process.GetProcessesByName(LauncherConfig.LauncherProcessName))
            {
                if (proc.Id == self) continue;
                try { proc.Kill(); }
                catch { }
            }
        }
        catch { }
        Thread.Sleep(800);
    }

    private static void DeleteFilesIn(string dir)
    {
        try
        {
            if (!Directory.Exists(dir)) return;
            foreach (var file in EnumerateRuntimeFiles(dir))
            {
                try { File.Delete(file); }
                catch { }
            }
        }
        catch { }
    }

    /// <summary>派生延迟清理进程，等本 exe 退出后删掉暂存目录里的文件与空目录。</summary>
    private static void ScheduleCleanup(string dir, bool alsoRemoveParentIfEmpty)
    {
        try
        {
            if (!Directory.Exists(dir)) return;
            var cmd = new System.Text.StringBuilder("/c ping -n 5 127.0.0.1 >nul");
            foreach (var mask in new[] { "*.exe", "*.dll", "*.config" })
                cmd.Append(" & del /f /q \"").Append(Path.Combine(dir, mask)).Append('"');
            cmd.Append(" & rmdir \"").Append(dir).Append("\" 2>nul");
            if (alsoRemoveParentIfEmpty)
                cmd.Append(" & rmdir \"").Append(LauncherConfig.ExternalLauncherDir).Append("\" 2>nul");

            Process.Start(new ProcessStartInfo("cmd.exe", cmd.ToString())
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
            });
        }
        catch { }
    }
}
