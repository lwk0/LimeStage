using System.Diagnostics;
using System.Drawing;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;
using LimeStage.Shared;

namespace LimeStage.Launcher;

/// <summary>
/// 常驻托盘的展台联动检测程序。
/// 开机自启只启动它；它检测到目标展台进程后，打开青柠展台并结束目标进程。
/// 配置每次轮询都重新读，所以主程序设置页改完无需重启托盘程序。
/// 检测循环跑在后台线程（Process 枚举很重），托盘/菜单/UI 回调全部留在 UI 线程，
/// 否则右键菜单会被轮询卡住。
/// </summary>
internal sealed class TrayAppContext : ApplicationContext
{
    private static int Clamp(int value, int min, int max) =>
        value < min ? min : (value > max ? max : value);

    private readonly NotifyIcon _tray;
    private readonly TrayMenu _menu;
    // UI 线程创建的隐形控件：后台线程靠它 BeginInvoke 把气球提示等 UI 操作排队回 UI 线程
    private readonly Control _marshalAnchor;
    private readonly Thread _pollThread;
    private volatile bool _pollRunning = true;

    private readonly Dictionary<string, DateTime> _lastTriggered = new(StringComparer.OrdinalIgnoreCase);
    private DateTime _suppressUntil = DateTime.MinValue;
    private LauncherConfig _config;

    public TrayAppContext()
    {
        _config = LauncherConfig.Load();

        // 主程序可能刚改过开机自启设置，启动时先按配置同步一次注册表。
        SyncAutoStart(_config.StartWithWindows);
        // 注册到「设置 → 应用 → 应用和功能」，卸载青柠展台后可单独卸载检测程序。
        RegisterArpEntry();

        _marshalAnchor = new Control { Visible = false };
        _ = _marshalAnchor.Handle;   // 提前在 UI 线程创建句柄，供后台线程 BeginInvoke

        _menu = new TrayMenu
        {
            IsAutoStartEnabled = IsAutoStartEnabled,
        };
        _menu.OpenAppItem.Click += (_, _) => Safe(LaunchMainApp);
        _menu.OpenConfigItem.Click += (_, _) => Safe(OpenConfigFolder);
        _menu.AutoStartItem.Click += (_, _) => Safe(ToggleAutoStart);
        _menu.UninstallItem.Click += (_, _) =>
        {
            ExitTray();
            LauncherUninstaller.RunUninstall(quiet: false, Array.Empty<string>());
        };
        _menu.ExitItem.Click += (_, _) => ExitTray();

        // NotifyIcon 挂 ContextMenuStrip：右键自动弹出，点击菜单外任意位置自动收起，
        // 也不会出现"菜单挂着不关"的经典 Win32 问题。
        _tray = new NotifyIcon
        {
            Icon = LoadIcon(),
            Text = "青柠展台 · 展台联动检测",
            ContextMenuStrip = _menu,
            Visible = true,
        };
        _tray.DoubleClick += (_, _) => Safe(LaunchMainApp);

        _pollThread = new Thread(PollLoop)
        {
            IsBackground = true,
            Name = "LimeStageLauncherPoll",
            Priority = ThreadPriority.BelowNormal,
        };
        _pollThread.Start();
    }

    private static void Safe(Action action)
    {
        try { action(); }
        catch { /* 菜单动作不能抛异常崩掉托盘 */ }
    }

    /// <summary>后台线程调用：把气球提示排回 UI 线程（NotifyIcon 只能在 UI 线程用）。</summary>
    private void ShowBalloon(string message, ToolTipIcon icon)
    {
        try
        {
            _marshalAnchor.BeginInvoke((MethodInvoker)(() =>
                _tray.ShowBalloonTip(3000, "青柠展台", message, icon)));
        }
        catch { }
    }

    private static Icon LoadIcon()
    {
        try
        {
            var icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            if (icon is not null) return icon;
        }
        catch { }
        return SystemIcons.Application;
    }

    // ---------- 后台检测循环 ----------

    private void PollLoop()
    {
        while (_pollRunning)
        {
            var interval = 1000;
            try
            {
                // 每次重新读配置：主程序设置页改完能立刻生效，不用重启托盘程序。
                _config = LauncherConfig.Load();
                interval = Clamp(_config.PollIntervalMs, 200, 10000);
                SyncAutoStart(_config.StartWithWindows);

                if (_config.Enabled && _config.Targets.Count > 0)
                    ScanTargets();
            }
            catch
            {
                // 检测循环不能因为个别进程异常而停摆。
            }
            Thread.Sleep(interval);
        }
    }

    private void ScanTargets()
    {
        var now = DateTime.Now;
        if (now < _suppressUntil) return;

        foreach (var proc in Process.GetProcesses())
        {
            if (IsSelf(proc)) continue;

            // 高权限进程（如以管理员运行的展台软件）读不到 MainModule.FileName，
            // 所以路径拿不到也要继续走进程名匹配，不能在这里 continue。
            string? procPath = null;
            try { procPath = proc.MainModule?.FileName; }
            catch { /* 权限不足时 procPath 保持 null，改用进程名匹配 */ }

            foreach (var target in _config.Targets)
            {
                if (!IsTargetMatch(procPath, proc.ProcessName, target)) continue;

                // 同一个目标 15 秒内只处理一次，避免进程还没退干净被反复触发。
                if (_lastTriggered.TryGetValue(target, out var last) &&
                    (now - last) < TimeSpan.FromSeconds(15)) continue;

                _lastTriggered[target] = now;
                _suppressUntil = now.AddSeconds(5);

                var killed = KillTarget(proc);
                LaunchMainApp();
                ShowBalloon(
                    killed
                        ? $"检测到展台程序，已启动青柠展台并结束「{proc.ProcessName}」。"
                        : $"检测到「{proc.ProcessName}」，但无法结束它——请右键托盘图标用管理员身份重启检测程序。",
                    killed ? ToolTipIcon.Info : ToolTipIcon.Warning);
            }
        }
    }

    private static bool IsSelf(Process proc) =>
        proc.ProcessName.Equals("LimeStage", StringComparison.OrdinalIgnoreCase) ||
        proc.ProcessName.Equals(LauncherConfig.LauncherProcessName, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 目标可以是 exe 完整路径，也可以是进程名（带不带 .exe 都行）。
    /// 高权限进程读不到路径，所以无论配置写的是路径还是进程名，最终都落到进程名比对；
    /// 路径能读到时先做一次精确匹配，避免误杀同名进程。
    /// </summary>
    private static bool IsTargetMatch(string? procPath, string procName, string target)
    {
        if (string.IsNullOrWhiteSpace(target)) return false;
        var t = target.Trim().Trim('"');

        if (t.Contains('\\') || t.Contains('/'))
        {
            // 能读到路径时精确比对，命中即返回
            if (!string.IsNullOrWhiteSpace(procPath))
            {
                try
                {
                    if (string.Equals(Path.GetFullPath(t), Path.GetFullPath(procPath),
                        StringComparison.OrdinalIgnoreCase)) return true;
                }
                catch { }
            }
            // 读不到路径（高权限进程）时，退回用文件名比对进程名
        }

        var name = Path.GetFileNameWithoutExtension(t);
        return string.Equals(name, procName, StringComparison.OrdinalIgnoreCase);
    }

    private void LaunchMainApp()
    {
        // 打包应用必须通过 AUMID 走 Shell 激活，直接用 exe 路径会绕开包身份，
        // 而且正式安装后 exe 在 WindowsApps 里，普通路径根本访问不到。
        var aumid = _config.MainAppAumid;
        if (!string.IsNullOrWhiteSpace(aumid))
        {
            try
            {
                Process.Start(new ProcessStartInfo("shell:AppsFolder\\" + aumid)
                {
                    UseShellExecute = true,
                });
                return;
            }
            catch { /* AUMID 失效（卸载/换证书）时再尝试 exe 兜底 */ }
        }

        // 兜底：仅适用于未打包的调试运行。
        var path = _config.MainAppPath;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            path = Path.Combine(AppContext.BaseDirectory, "LimeStage.exe");
        if (!File.Exists(path))
        {
            ShowBalloon("找不到主程序，请先在「设置 → 展台联动」里启动一次主程序以写入包标识。", ToolTipIcon.Warning);
            return;
        }
        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch { }
    }

    private static bool KillTarget(Process proc)
    {
        try
        {
            if (!proc.HasExited) proc.Kill();
            return true;
        }
        catch
        {
            // 高权限进程普通权限结束不了，提示用户用管理员身份运行检测程序
            return false;
        }
    }

    private static void OpenConfigFolder()
    {
        try
        {
            Directory.CreateDirectory(LauncherConfig.ConfigDir);
            Process.Start(new ProcessStartInfo("explorer.exe", LauncherConfig.ConfigDir)
            {
                UseShellExecute = true,
            });
        }
        catch { }
    }

    private void ToggleAutoStart()
    {
        _config = LauncherConfig.Load();
        _config.StartWithWindows = !IsAutoStartEnabled();
        _config.Save();
        var enabled = SyncAutoStart(_config.StartWithWindows);
        _tray.ShowBalloonTip(2000, "青柠展台",
            enabled ? "已设置开机自动启动" : "已取消开机自动启动",
            ToolTipIcon.Info);
    }

    private void ExitTray()
    {
        _pollRunning = false;
        _tray.Visible = false;
        _tray.Dispose();
        _menu.Dispose();
        _marshalAnchor.Dispose();
        ExitThread();
    }

    // —— 开机自启动：注册表由托盘程序写，绕开 MSIX 对主程序的注册表虚拟化 ——

    private static bool SyncAutoStart(bool enable)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(LauncherConfig.AutoStartRegistryKey, true);
            if (key is null) return false;
            if (enable)
                key.SetValue(LauncherConfig.AutoStartValueName, $"\"{Application.ExecutablePath}\"");
            else
                key.DeleteValue(LauncherConfig.AutoStartValueName, false);
            return enable;
        }
        catch { return false; }
    }

    private static bool IsAutoStartEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(LauncherConfig.AutoStartRegistryKey);
            return key?.GetValue(LauncherConfig.AutoStartValueName) is string s && !string.IsNullOrEmpty(s);
        }
        catch { return false; }
    }

    /// <summary>
    /// 注册到「设置 → 应用 → 应用和功能」。优先 HKLM（管理员权限），失败退 HKCU；
    /// 只写一处避免列表里出现两个重复条目。卸载由 LauncherUninstaller 统一清理两处。
    /// </summary>
    private static void RegisterArpEntry()
    {
        var exe = Application.ExecutablePath;
        var subKey = LauncherConfig.ArpRegistryKey + "\\" + LauncherConfig.ArpKeyName;
        foreach (var root in new[] { Registry.LocalMachine, Registry.CurrentUser })
        {
            try
            {
                using var key = root.CreateSubKey(subKey);
                if (key is null) continue;
                key.SetValue("DisplayName", LauncherConfig.ArpDisplayName);
                key.SetValue("DisplayVersion", LauncherConfig.ArpDisplayVersion);
                key.SetValue("Publisher", "lwk");
                key.SetValue("InstallLocation", Path.GetDirectoryName(exe) ?? string.Empty);
                key.SetValue("DisplayIcon", exe);
                key.SetValue("UninstallString", $"\"{exe}\" --uninstall");
                key.SetValue("QuietUninstallString", $"\"{exe}\" --uninstall /quiet");
                key.SetValue("NoModify", 1, RegistryValueKind.DWord);
                key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
                key.SetValue("EstimatedSize", 400, RegistryValueKind.DWord);
                return; // 写成功即退出，避免重复条目
            }
            catch { }
        }
    }
}
