using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using System.Runtime.InteropServices;
using Windows.Graphics;

namespace LimeStage;

public sealed partial class MainWindow : Window
{
    private bool _isFullScreen;
    private bool _closeConfirmed;        // 已确认退出（「退出」按钮确认 / 关闭确认框里点了退出）
    private bool _closingDialogOpen;     // 关闭确认框弹出中，防止重入

    public MainWindow()
    {
        InitializeComponent();
        AppWindow.SetIcon("Assets/AppIcon.ico");
        AppWindow.Resize(new SizeInt32(1500, 940));

        // 系统级关闭（Alt+F4 / 标题栏关闭按钮 / 任务栏关闭）也要先确认，取消就不关
        AppWindow.Closing += OnAppWindowClosing;

        // 用「无边框铺满全屏」代替独占全屏：
        // NVIDIA 等覆盖层依赖独占全屏的 DWM 注入，会把 WinUI 合成层弄成透明，
        // 无边框窗口可以避开这个问题，视觉上仍然是全屏。
        SetFullScreen(true);

        RootFrame.Navigate(typeof(MainPage));

        Closed += (_, _) => ShowTaskbar(true);
        Activated += (_, e) =>
        {
            if (e.WindowActivationState == WindowActivationState.Deactivated)
            {
                // 切到别的程序前先退出词典的英文输入模式，免得在别处还要手动切回中文
                if (RootFrame.Content is MainPage offPage) offPage.RestoreDictInputState();
                return;
            }

            // 回到本窗口且焦点还在词典输入框里时，重新切回英文模式
            if (RootFrame.Content is MainPage onPage) onPage.ReapplyDictInputStateOnActivate();

            if (!_isFullScreen) return;

            ShowTaskbar(false);

            // 从任务栏恢复（最小化→还原）时最大化状态会丢，窗口回来就变成小窗，
            // 这里重新铺满一次；已经全屏时这一步是幂等的。
            ReassertFullScreen();
        };
    }

    public bool IsFullScreen => _isFullScreen;

    public void SetFullScreen(bool full)
    {
        if (full == _isFullScreen) return;
        _isFullScreen = full;

        if (full)
        {
            AppWindow.SetPresenter(AppWindowPresenterKind.Overlapped);
            if (AppWindow.Presenter is OverlappedPresenter presenter)
            {
                presenter.SetBorderAndTitleBar(false, false);
                presenter.IsResizable = false;
                presenter.IsMaximizable = false;
                presenter.IsMinimizable = true;
            }

            ShowTaskbar(false);
            if (AppWindow.Presenter is OverlappedPresenter maximized)
                maximized.Maximize();

            FitClientToScreen();
        }
        else
        {
            if (AppWindow.Presenter is OverlappedPresenter presenter)
            {
                presenter.Restore();
                // 窗口模式恢复标题栏，方便拖动/关闭
                presenter.SetBorderAndTitleBar(true, true);
                presenter.IsResizable = true;
                presenter.IsMaximizable = true;
            }

            ShowTaskbar(true);
            AppWindow.Resize(new SizeInt32(1500, 940));

            // 居中到工作区，避免窗口底部跑到屏幕外
            var display = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
            var work = display.WorkArea;
            AppWindow.Move(new PointInt32(
                work.X + Math.Max(0, (work.Width - 1500) / 2),
                work.Y + Math.Max(0, (work.Height - 940) / 2)));
        }
    }

    public void ToggleFullScreen() => SetFullScreen(!IsFullScreen);

    /// <summary>
    /// 在已处于全屏的状态下重新铺满一次。
    /// 文件选择器这类独立顶层窗口关闭后，最大化状态会丢回窗口模式，
    /// 而 SetFullScreen(true) 因为状态没变会直接 return，所以要单独走这条路径。
    /// </summary>
    public void ReassertFullScreen()
    {
        if (!_isFullScreen) return;

        if (AppWindow.Presenter is OverlappedPresenter presenter)
            presenter.Maximize();

        FitClientToScreen();
        ShowTaskbar(false);
    }

    /// <summary>
    /// 让客户区正好铺满屏幕。
    /// 即使 SetBorderAndTitleBar(false,false)，窗口仍带着几个像素的 DWM 边框，
    /// 客户区会比屏幕小一圈（实测 1920×1080 屏幕上客户区只有 1914×1074，四周各缩进 3px），
    /// 贴边的工具栏就会离屏幕边缘漏出几像素。这里按实际边框量把窗口放大并外移补回来。
    /// </summary>
    private void FitClientToScreen()
    {
        var display = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
        var bounds = display.OuterBounds;
        var hwnd = Win32Interop.GetWindowFromWindowId(AppWindow.Id);

        GetWindowRect(hwnd, out var windowRect);
        GetClientRect(hwnd, out var clientRect);

        var dx = ((windowRect.Right - windowRect.Left) - (clientRect.Right - clientRect.Left)) / 2;
        var dy = ((windowRect.Bottom - windowRect.Top) - (clientRect.Bottom - clientRect.Top)) / 2;

        SetWindowPos(hwnd, IntPtr.Zero,
            bounds.X - dx, bounds.Y - dy,
            bounds.Width + 2 * dx, bounds.Height + 2 * dy,
            SWP_SHOWWINDOW);
    }

    public void Minimize()
    {
        // 最小化时先放出任务栏，否则用户无法从任务栏恢复窗口
        ShowTaskbar(true);
        if (AppWindow.Presenter is OverlappedPresenter presenter)
            presenter.Minimize();
    }

    public void CloseWindow()
    {
        _closeConfirmed = true;
        ShowTaskbar(true);
        Application.Current.Exit();
    }

    /// <summary>
    /// 拦截窗口关闭：先弹退出确认框，用户确认后才真正退出。
    /// 左下角「退出」按钮已经在 MainPage 里确认过，走 CloseWindow 时 _closeConfirmed=true 直接放行。
    /// </summary>
    private async void OnAppWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_closeConfirmed) return;

        // 不管这次能不能弹框，都要先取消这次关闭；确认后再走 CloseWindow
        args.Cancel = true;
        if (_closingDialogOpen) return;
        _closingDialogOpen = true;
        try
        {
            var ok = RootFrame.Content is MainPage page ? await page.ConfirmCloseAsync() : true;
            if (ok)
            {
                _closeConfirmed = true;
                CloseWindow();
            }
        }
        catch
        {
            // 弹框失败时不阻断关闭，避免用户关不掉应用
            _closeConfirmed = true;
            CloseWindow();
        }
        finally
        {
            _closingDialogOpen = false;
        }
    }

    private static void ShowTaskbar(bool show)
    {
        var tray = FindWindow("Shell_TrayWnd", null);
        if (tray != IntPtr.Zero)
            ShowWindow(tray, show ? SW_SHOW : SW_HIDE);
    }

    private const int SW_HIDE = 0;
    private const int SW_SHOW = 5;
    private const uint SWP_SHOWWINDOW = 0x0040;

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string? lpClassName, string? lpWindowName);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(
        IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern bool GetClientRect(IntPtr hWnd, out RECT lpRect);
}
