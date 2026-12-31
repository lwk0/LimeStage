using System.Threading;

namespace LimeStage.Launcher;

internal static class Program
{
    // Local\ 前缀保证单实例只针对当前登录会话，不会跨用户互相挡住。
    private const string SingleInstanceMutex = @"Local\LimeStage.Launcher.SingleInstance";

    [STAThread]
    private static void Main(string[] args)
    {
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        // 安装/卸载/停止走独立分支，必须在单实例互斥之前处理（可能已有托盘实例在跑）。
        if (args.Any(a => a.Equals("--uninstall", StringComparison.OrdinalIgnoreCase)))
        {
            LauncherUninstaller.RunUninstall(
                args.Any(a => a.Equals("/quiet", StringComparison.OrdinalIgnoreCase)), args);
            return;
        }
        if (args.Any(a => a.Equals("--install-update", StringComparison.OrdinalIgnoreCase)))
        {
            LauncherUninstaller.RunInstallUpdate(args);
            return;
        }
        if (args.Any(a => a.Equals("--stop", StringComparison.OrdinalIgnoreCase)))
        {
            LauncherUninstaller.RunStop();
            return;
        }

        using var mutex = new Mutex(true, SingleInstanceMutex, out var createdNew);
        if (!createdNew)
        {
            // 已经在托盘里跑着了，重复启动直接退出，避免出现两个图标。
            return;
        }

        Application.Run(new TrayAppContext());
    }
}
