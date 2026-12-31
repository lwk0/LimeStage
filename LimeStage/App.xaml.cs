using Windows.ApplicationModel;
using Windows.ApplicationModel.Activation;
using Windows.Foundation;
using Windows.Foundation.Collections;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using Microsoft.UI.Xaml.Shapes;
using System.Diagnostics;
using System.IO;

// To learn more about WinUI, the WinUI project structure,
// and more about our project templates, see: http://aka.ms/winui-project-info.

namespace LimeStage;

/// <summary>
/// Provides application-specific behavior to supplement the default Application class.
/// </summary>
public partial class App : Application
{
    private Window? _window;

    /// <summary>当前主窗口实例（供页面内自绘的窗口控制按钮使用）。</summary>
    public static MainWindow? MainWin { get; private set; }
    
    /// <summary>
    /// Initializes the singleton application object.  This is the first line of authored code
    /// executed, and as such is the logical equivalent of main() or WinMain().
    /// </summary>
    public App()
    {
        InitializeComponent();
        UnhandledException += App_UnhandledException;
    }

    private void App_UnhandledException(object sender, Microsoft.UI.Xaml.UnhandledExceptionEventArgs e)
    {
        // 记录未处理异常到应用数据目录，便于排查问题
        try
        {
            var dir = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var path = System.IO.Path.Combine(dir, "LimeStage", "error.log");
            System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
            File.AppendAllText(path, $"[{DateTime.Now}] {e.Exception}\n\n");
        }
        catch { }
        e.Handled = true;
    }

    /// <summary>
    /// Invoked when the application is launched.
    /// </summary>
    /// <param name="args">Details about the launch request and process.</param>
    protected override void OnLaunched(Microsoft.UI.Xaml.LaunchActivatedEventArgs args)
    {
        // ---- 单实例：第二次启动时把激活请求转交给已在跑的进程，自己立刻退出 ----
        // 关键点：RedirectActivationToAsync 要"等它转完"再杀自己，不能 async void 一路 await 下去
        // （await 之后 XAML 还没进消息循环，异常会变成 0xE0434352 崩溃退出的假象）。
        var current = Microsoft.Windows.AppLifecycle.AppInstance.GetCurrent();
        var mainInstance = Microsoft.Windows.AppLifecycle.AppInstance.FindOrRegisterForKey(SingleInstanceKey);

        if (!mainInstance.IsCurrent)
        {
            try
            {
                var redirect = mainInstance.RedirectActivationToAsync(current.GetActivatedEventArgs());
                redirect.AsTask().Wait(3000);
            }
            catch { }

            // 不能用 Application.Exit()：此时 XAML 还没进入消息循环，来不及退出
            Process.GetCurrentProcess().Kill();
            return;
        }

        // 已有实例收到转交来的激活请求 → 把窗口拉到前台
        mainInstance.Activated += (_, _) => BringToFront();

        _window = new MainWindow();
        MainWin = _window as MainWindow;
        _window.Activate();
    }

    private const string SingleInstanceKey = "LimeStage.Main";

    /// <summary>把主窗口从后台切到前台（被二次启动唤醒时用）。</summary>
    private void BringToFront()
    {
        try
        {
            var win = MainWin;
            if (win is null) return;

            // 窗口可能被最小化了：先恢复显示，再抢前台
            var hwnd = Win32Interop.GetWindowFromWindowId(win.AppWindow.Id);
            if (IsIconic(hwnd)) ShowWindow(hwnd, SW_RESTORE);

            win.Activate();
            win.ReassertFullScreen();
            SetForegroundWindow(hwnd);
        }
        catch { }
    }

    private const int SW_RESTORE = 9;

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);
}
