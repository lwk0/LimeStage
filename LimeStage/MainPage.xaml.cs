using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Navigation;
using Microsoft.UI.Xaml.Shapes;
using LimeStage.Services;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using Windows.Devices.Enumeration;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Globalization;
using Windows.Storage;
using Windows.Storage.AccessCache;
using Windows.Storage.Pickers;
using Microsoft.UI.Input;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Automation;
using Windows.Media.Capture;
using Windows.Media.MediaProperties;
using Windows.Media.Playback;
using Windows.Media.Core;
using System.Diagnostics;
using LimeStage.Shared;
using UiColor = Windows.UI.Color;
using UiPanel = Microsoft.UI.Xaml.Controls.Panel;
using WinPoint = Windows.Foundation.Point;

namespace LimeStage;

public sealed partial class MainPage : Page
{
    private enum ToolMode { Select, Pen, Eraser }
    private enum EraserMode { Stroke, Area }
    private enum DrawAction { Add }

    private readonly CameraService _camera = new();

    // 画面滤镜（黑白/锐化）：对拍照/导入的画面做像素级处理，实时画面不支持。
    private bool _fxBlackWhite;
    private bool _fxSharpen;
    // 文档扫描增强：局部光照归一化，让纸面接近纯白、文字保持清晰。
    private bool _fxDocumentEnhance;
    // 锐化强度（1~10），设置页可调；XAML 的 Value="5" 初始化事件要抑制，
    // 否则会在读取 LocalSettings 前把用户保存的值覆盖掉。
    private double _sharpenAmount = 5.0;
    private bool _suppressSharpenSlider = true;
    // 每次请求滤镜都递增；像素处理是异步的，只有最后一次请求能写回主画面，
    // 否则快速连点两个效果时旧结果会覆盖新结果，表现为"只能开一个"。
    private int _fxApplyVersion;
    // 镜像：画面左右翻转。作用到三个 transform 的 ScaleX，TransformToVisual 会自动
    // 把符号算进笔迹坐标换算，所以在镜像画面上书写的笔迹位置依然正确。
    private bool _mirrored;

    // 快门音效：单个 MediaPlayer 复用，避免每次拍照都新建实例导致资源泄漏
    private MediaPlayer? _shutterPlayer;

    // 拍照音效设置
    private const string ShutterSoundOnKey = "ShutterSoundOn";
    private const string ShutterSoundTokenKey = "ShutterSoundToken";
    private const string ShutterSoundNameKey = "ShutterSoundName";
    private bool _shutterSoundOn = true;
    // XAML 的 IsOn 默认值会在页面初始化时先触发一次 Toggled，
    // 若不抑制，这次事件会把刚从 LocalSettings 读出来的设置覆盖掉。

    // ---------- 批注 ----------
    // 每个画面各自一份笔画：实时画面存在 _liveInk，拍照/导入的图存在 CaptureItem.InkStrokes，
    // 切换画面时互相不串味。
    private readonly List<InkStrokeData> _liveInk = new();
    private readonly Stack<DrawAction> _history = new();

    // 撤销/还原栈：记录被撤掉的那一笔、它在集合里的位置，以及它属于哪个画面的集合
    private readonly List<(List<InkStrokeData> Store, int Index, InkStrokeData Stroke)> _redo = new();
    // 每个指针各自一笔：PointerId -> 笔画会话，支持多指同时书写。
    // 不能用单个 _currentStrokeData —— 第二根手指按下会覆盖第一笔，第一笔就再也不动了。
    private sealed class StrokeSession
    {
        public InkStrokeData Stroke = null!;
        public List<InkStrokeData> Store = null!;
    }
    private readonly Dictionary<uint, StrokeSession> _activeStrokes = new();
    private uint _panPointerId;      // 平移由哪个指针发起，别的指针抬起不能结束它
    private uint _erasePointerId;    // 橡皮同理

    private ToolMode _toolMode = ToolMode.Select;
    private EraserMode _eraserMode = EraserMode.Area;
    private double _eraserRadius = 24;
    private bool _isErasing;
    private WinPoint _lastErasePoint;
    private UiColor _inkColor = UiColor.FromArgb(255, 244, 67, 54);
    private double _inkWidth = 4;

    // 三级菜单「调色板」的状态：统一以 HSV 为源（H 0-360，S/V 0-1），
    // 色域/色相拖动、十六进制输入、RGB 输入都先写回这里再刷新界面。
    private double _paletteHue;
    private double _paletteSat = 1;
    private double _paletteVal = 1;
    private bool _suppressPaletteInputs = true;
    private bool _paletteSvDragging, _paletteHueDragging;
    private uint _paletteSvPointerId, _paletteHuePointerId;

    /// <summary>调色板目标：Ink=画笔颜色（笔菜单），Accent=主题色（首次向导）。</summary>
    private enum PaletteMode { Ink, Accent }
    private PaletteMode _paletteMode = PaletteMode.Ink;

    // 橡皮菜单里的「滑动清屏」
    private bool _clearSlideDragging;
    private uint _clearSlidePointerId;
    private double _clearSlideStartX, _clearSlideStartOffset;

    // 外观模式：system / light / dark
    private const string ThemeModeKey = "ThemeMode";
    private bool _suppressThemeMode = true;

    // 关闭确认框防重入
    private bool _closeDialogOpen;

    private bool _isFrozen;
    private bool _sidePanelVisible = true;
    // 把手的“期望位置”单独存一份。切换实时/非实时画面会改变工具面板高度，
    // 需要从期望值重新算面板位置；不能拿已被 Clamp 过的当前位置反复套用，否则会逐次漂移。
    private double? _leftHandleDesiredY;
    private double? _sideHandleDesiredY;
    private double _zoom = 100;

    // 工具按钮配色（运行时只改 Brush，不换 Style，避免重建 ControlTemplate）。
    // 主题色可换，所以这里不能是 readonly：换色时整体替换并重新刷一遍按钮。
    private SolidColorBrush _accentBrush = new(UiColor.FromArgb(255, 0xE5, 0x39, 0x35));
    private static readonly SolidColorBrush TransparentBrush =
        new(UiColor.FromArgb(0, 0, 0, 0));
    private static readonly SolidColorBrush WhiteBrush =
        new(UiColor.FromArgb(255, 255, 255, 255));
    // 底部工具栏未选中按钮的前景色，跟随深浅主题（在 ApplyTheme 里更新）
    private SolidColorBrush NormalToolBrush =
        new(UiColor.FromArgb(255, 0x3C, 0x3C, 0x3C));
    // "更多"浮层上未激活图标色，跟随深浅主题（在 ApplyTheme 里更新）
    private SolidColorBrush _fxIdleBrush =
        new(UiColor.FromArgb(255, 0x3C, 0x3C, 0x3C));

    // ShowWrite 风格 5×6 调色板
    private static readonly string[] Palette =
    [
        "#FFF44336", "#FFFF9800", "#FFFFFF00", "#FF2E7D32", "#FF00BCD4",
        "#FF1565C0", "#FF6A1B9A", "#FFE91E63", "#FFB71C1C", "#FF757575",
        "#FF000000", "#FFFFFFFF", "#FFFFCDD2", "#FFA5D6A7", "#FFB3E5FC",
        "#FFFFE0B2", "#FFCE93D8", "#FFFFF9C4", "#FFFF7043", "#FF66BB6A",
        "#FF42A5F5", "#FFFF4081", "#FFFFA726", "#FF26A69A", "#FFAB47BC",
        "#FFF48FB1", "#FF00E676", "#FF1A237E", "#FF8D6E63", "#FF9E9E9E",
    ];

    // 拍摄/导入的画面（不含实时画面，实时画面在 UI 层单列）
    private readonly List<CaptureItem> _captures = new();

    // 实时画面缩略图：定时抓一帧喂给 bitmap，供预览栏的实时卡片在“独立播放器不可用”时兜底。
    // 定时器只在预览栏可见且播放器失败时跑，且抓帧串行，避免和拍照抢摄像头。
    private readonly BitmapImage _liveThumb = new();
    private DispatcherQueueTimer? _liveThumbTimer;
    private bool _capturingLiveThumb;
    private bool _liveThumbHasFrame;
    // 帧读取器是否启动成功；失败时才允许用一次 CapturePhoto 打底
    private bool _thumbReaderOk;

    // 预览栏“实时画面”卡片：第二个 MediaPlayer 播放同一摄像头帧源，和总览复用主播放器一个思路，
    // 画面是真正的实时视频，不需要抓帧/编码。
    private MediaPlayerElement? _railLiveMpe;
    private MediaPlayer? _railLivePlayer;
    private MediaSource? _railLiveSource;
    private bool _railLiveFailed;
    // 预览栏“实时画面”那张卡片整张复用，并且始终留在视觉树上（只增删后面的照片卡片）。
    // 不能在每次 Rebuild 时 Clear() 再新建卡片、把同一个 _railLiveMpe 挂进新 Grid：
    // 等于反复给正在播放的视频元素换父级，WinUI 会抛 0x80070490（“没有检测到已安装的组件。”），
    // 解锁/刷新预览栏、拍照后刷新列表都会半路中断。
    private Button? _railLiveCard;
    private CaptureItem? _railLiveItem;
    // 预览栏实时卡片的「兜底图」与视频层：卡片尺寸固定而旋转角是全局的，
    // 通过 RenderTransform 同步旋转（90/270 时再按卡片宽高比放大，保证转完仍盖满卡片）。
    private Microsoft.UI.Xaml.Controls.Image? _railLiveThumbImage;
    private CompositeTransform? _railLiveImageTransform;
    private CompositeTransform? _railLiveMpeTransform;
    private bool _previewSizeHooked;

    // 总览里的实时卡片直接复用主预览播放器，播同一个 MediaSource，
    // 不再定时抓帧/全分辨率拍照——那会把摄像头管线堵住，表现为画面卡顿。
    private UiPanel? _previewPlayerHomePanel;
    private int _previewPlayerHomeIndex = -1;
    private bool _previewPlayerInTaskCard;
    private double _savedPreviewScaleX = 1;
    private double _savedPreviewScaleY = 1;
    private double _savedPreviewTranslateX;
    private double _savedPreviewTranslateY;
    private Stretch _savedPreviewStretch = Stretch.Uniform;


    // 当前正在显示的图片（null 表示实时画面）
    private CaptureItem? _activeCapture;
    private bool _isTaskViewOpen;
    private bool _previewRailOpen;
    private bool _taskViewZoomEnabled;   // 全部画面是否允许手势缩放（设置里可开）
    private int _taskViewColumns = 3;    // 全部画面一行显示几个，默认 3

    // 设置面板 / 画面拖动状态
    private readonly List<DeviceInformation> _cameras = new();
    private VideoRotation _cameraRotation = VideoRotation.None;
    private bool _isPanning;
    private WinPoint _lastPanPoint;
    private bool _cameraErrorDialogOpen;   // 防止重复弹摄像头错误框
    private Exception? _pendingCameraError; // 开屏期间先记下错误，等开屏播完再弹

    // 收起把手拖动：区分"点击收起/展开"和"拖动改位置"
    private bool _handleDragging;
    private bool _handleMoved;
    private Button? _dragHandleBtn;
    private TranslateTransform? _dragHandleTransform;
    private WinPoint _dragStartPoint;
    private double _dragStartOffsetY;

    // 橡皮光标最后停留的位置（相对 InkOverlay）。触控没有 hover，
    // 选中橡皮工具后先按这个位置常驻显示，没记录过就落在画面中央。
    private WinPoint? _lastEraserCursorPos;

    public MainPage()
    {
        InitializeComponent();
        DisablePreviewMediaControls();
        BuildColorGrid();
        RefreshEraserModeButtons();

        // handledEventsToo: true —— 浮层以外的地方大多会自己把 PointerPressed 标成 Handled
        // （Button 的 Click 内部就是这么干的），不这样监听就收不到"点了别处"。
        RootGrid.AddHandler(PointerPressedEvent,
            new PointerEventHandler(RootGrid_PointerPressed), true);

        // 全部画面拖拽平移：必须用 handledEventsToo 注册 —— 卡片(GridViewItem)会自己
        // 把 PointerPressed/Released 标成 Handled，普通事件处理函数根本收不到，导致
        // 「点在画面上拖不动」以及「松手后 _tvDragging 没复位、界面还跟着鼠标跑」。
        TaskViewScroller.AddHandler(PointerPressedEvent,
            new PointerEventHandler(TaskViewScroller_PointerPressed), true);
        TaskViewScroller.AddHandler(PointerMovedEvent,
            new PointerEventHandler(TaskViewScroller_PointerMoved), true);
        TaskViewScroller.AddHandler(PointerReleasedEvent,
            new PointerEventHandler(TaskViewScroller_PointerReleased), true);
        TaskViewScroller.AddHandler(PointerCanceledEvent,
            new PointerEventHandler(TaskViewScroller_PointerReleased), true);
        TaskViewScroller.AddHandler(PointerCaptureLostEvent,
            new PointerEventHandler(TaskViewScroller_PointerReleased), true);

        // 收起把手：Button 会自己把 Pointer 事件标成 Handled，必须用 handledEventsToo 注册，
        // 否则点/拖都收不到。
        foreach (var handle in new[] { LeftCollapseBtn, SideCollapseBtn })
        {
            handle.AddHandler(PointerPressedEvent, new PointerEventHandler(CollapseHandle_PointerPressed), true);
            handle.AddHandler(PointerMovedEvent, new PointerEventHandler(CollapseHandle_PointerMoved), true);
            handle.AddHandler(PointerReleasedEvent, new PointerEventHandler(CollapseHandle_PointerReleased), true);
            handle.AddHandler(PointerCanceledEvent, new PointerEventHandler(CollapseHandle_PointerReleased), true);
            handle.AddHandler(PointerCaptureLostEvent, new PointerEventHandler(CollapseHandle_PointerReleased), true);
        }

        Loaded += MainPage_Loaded;
        ActualThemeChanged += OnActualThemeChanged;
        RootGrid.SizeChanged += RootGrid_SizeChanged;
    }

    private void BuildColorGrid()
    {
        for (int i = 0; i < Palette.Length; i++)
        {
            var hex = Palette[i];
            var button = new Button
            {
                Tag = hex,
                Style = (Style)Resources["SwatchButton"],
                Background = new SolidColorBrush(ParseColor(hex)),
                BorderBrush = i == 0 ? SelectedSwatchBrush : NoBrush,
            };
            ToolTipService.SetToolTip(button, hex);
            button.Click += InkColorBtn_Click;
            Grid.SetRow(button, i / 5);
            Grid.SetColumn(button, i % 5);
            ColorGrid.Children.Add(button);
        }

        InkPreviewPath.Stroke = new SolidColorBrush(_inkColor);
        InkPreviewPath.StrokeThickness = Math.Clamp(_inkWidth, 1, 9);
    }

    // ---------- 主题色 ----------

    // 预设主题色：Windows 蓝打头（Win11 默认强调色），青柠绿次之
    private static readonly string[] ThemeColors =
    [
        "#FF0078D4", "#FF7ED321", "#FFE53935", "#FF1E88E5", "#FF8E24AA", "#FFFB8C00", "#FF00ACC1",
    ];

    private static readonly SolidColorBrush SelectedSwatchBrush =
        new(UiColor.FromArgb(255, 0x33, 0x33, 0x33));
    private static readonly SolidColorBrush NoBrush = new(UiColor.FromArgb(0, 0, 0, 0));

    /// <summary>读取系统强调色（Win11 默认就是蓝色）；失败则回退到 Windows 蓝。</summary>
    private static UiColor GetSystemAccentColor()
    {
        try
        {
            return new Windows.UI.ViewManagement.UISettings()
                .GetColorValue(Windows.UI.ViewManagement.UIColorType.Accent);
        }
        catch
        {
            return UiColor.FromArgb(255, 0, 120, 212);
        }
    }



    private const string AccentChoiceKey = "AccentChoice";


    /// <summary>启动时恢复上次选的主题色；没选过则默认跟随系统。</summary>
    private void RestoreThemeChoice()
    {
        var v = ApplicationData.Current.LocalSettings.Values;
        if (v.TryGetValue(AccentChoiceKey, out var o) && o is string choice && choice.StartsWith("#"))
            ApplyAccent(ParseColor(choice));
        else
            ApplyAccent(GetSystemAccentColor());
    }

    private void ApplyAccent(UiColor color)
    {
        _accentBrush = new SolidColorBrush(color);
        EraserPreviewDot.Stroke = new SolidColorBrush(color);
        EraserPreviewDot.Fill = new SolidColorBrush(UiColor.FromArgb(64, color.R, color.G, color.B));

        // 橡皮光标（圆环 / 小橡皮）也跟着主题色
        EraserCursorRing.Stroke = new SolidColorBrush(color);
        EraserCursorRing.Fill = new SolidColorBrush(UiColor.FromArgb(64, color.R, color.G, color.B));
        EraserCursorBody.Fill = new SolidColorBrush(color);
        EraserCursorStroke.Stroke = new SolidColorBrush(color);

        RefreshEraserModeButtons();
        RefreshInkPanelColors();
        RefreshToolButtonColors();
        UpdateFreezeVisual();
    }

    // ---------- 深浅色主题 ----------

    private bool _isDarkTheme = true;

    /// <summary>
    /// 让主要界面跟随系统深浅色（WinUI 会自动切 ActualTheme，这里只负责把硬编码的颜色刷成对应主题）。
    /// </summary>
    private void ApplyTheme()
    {
        var dark = ActualTheme == ElementTheme.Dark;
        _isDarkTheme = dark;
        UpdateLogoImages();

        var rootBg = dark ? UiColor.FromArgb(255, 7, 7, 7) : UiColor.FromArgb(255, 242, 242, 242);
        var dockBg = dark ? UiColor.FromArgb(0xCC, 0x1A, 0x1A, 0x1A) : UiColor.FromArgb(0xCC, 0xFF, 0xFF, 0xFF);
        var sideFg = dark ? UiColor.FromArgb(255, 0xE6, 0xE6, 0xE6) : UiColor.FromArgb(255, 0x3C, 0x3C, 0x3C);
        // Win11 风格：浅色用近乎白的 #F9F9F9，深色用 #202020，边框压到很淡
        var panelBg = dark ? UiColor.FromArgb(255, 0x20, 0x20, 0x20) : UiColor.FromArgb(255, 0xF9, 0xF9, 0xF9);
        var panelBorder = dark ? UiColor.FromArgb(255, 0x33, 0x33, 0x33) : UiColor.FromArgb(255, 0xE6, 0xE6, 0xE6);
        var railBg = dark ? UiColor.FromArgb(0xF5, 0x20, 0x20, 0x20) : UiColor.FromArgb(0xF2, 0xFF, 0xFF, 0xFF);
        var railBorder = dark ? UiColor.FromArgb(0x26, 0xFF, 0xFF, 0xFF) : UiColor.FromArgb(0x26, 0x00, 0x00, 0x00);
        var textStrong = dark ? UiColor.FromArgb(255, 255, 255, 255) : UiColor.FromArgb(255, 0x1A, 0x1A, 0x1A);
        var textBody = dark ? UiColor.FromArgb(255, 0xCC, 0xCC, 0xCC) : UiColor.FromArgb(255, 0x3C, 0x3C, 0x3C);
        var textMuted = dark ? UiColor.FromArgb(255, 0x9E, 0x9E, 0x9E) : UiColor.FromArgb(255, 0x77, 0x77, 0x77);

        if (RootGrid is not null) RootGrid.Background = new SolidColorBrush(rootBg);

        // 左右侧栏：背景 + 内部所有图标/文字
        if (LeftDock is not null) LeftDock.Background = new SolidColorBrush(dockBg);
        if (SideDock is not null) SideDock.Background = new SolidColorBrush(dockBg);
        if (LeftHandleDock is not null) LeftHandleDock.Background = new SolidColorBrush(dockBg);
        if (SideHandleDock is not null) SideHandleDock.Background = new SolidColorBrush(dockBg);
        if (LeftDock is not null) SetDescendantForeground(LeftDock, sideFg, sideFg);
        if (SideDock is not null) SetDescendantForeground(SideDock, sideFg, sideFg);

        // 左上 logo 文字
        if (LogoTitle is not null) LogoTitle.Foreground = new SolidColorBrush(textStrong);

        // 右上状态条：深色主题半透明黑底，浅色主题半透明白底
        if (StatusPill is not null)
            StatusPill.Background = new SolidColorBrush(dark
                ? UiColor.FromArgb(0x99, 0x00, 0x00, 0x00)
                : UiColor.FromArgb(0x99, 0xFF, 0xFF, 0xFF));
        if (StatusText is not null) StatusText.Foreground = new SolidColorBrush(textBody);

        // 设置浮层：背景 + 边框（深浅色跟随系统）
        if (SettingsPanel is not null)
        {
            SettingsPanel.Background = new SolidColorBrush(panelBg);
            SettingsPanel.BorderBrush = new SolidColorBrush(panelBorder);
        }

        // 预览栏：背景 + 标题/计数 + 保存/导入按钮前景
        if (PreviewRail is not null)
        {
            PreviewRail.Background = new SolidColorBrush(railBg);
            PreviewRail.BorderBrush = new SolidColorBrush(railBorder);
            if (PreviewRailTitle is not null) PreviewRailTitle.Foreground = new SolidColorBrush(textStrong);
            if (PreviewRailCount is not null) PreviewRailCount.Foreground = new SolidColorBrush(textMuted);
            if (SavePhotoBtn is not null) SavePhotoBtn.Foreground = new SolidColorBrush(textBody);
            if (ImportBtn is not null) ImportBtn.Foreground = new SolidColorBrush(textBody);
        }

        // 全部画面总览：背景 + 标题/计数 + 返回按钮前景
        if (TaskViewOverlay is not null)
        {
            TaskViewOverlay.Background = new SolidColorBrush(rootBg);
            if (TaskViewTitle is not null) TaskViewTitle.Foreground = new SolidColorBrush(textStrong);
            if (TaskViewCount is not null) TaskViewCount.Foreground = new SolidColorBrush(textMuted);
            if (TaskViewCloseBtn is not null)
            {
                TaskViewCloseBtn.Foreground = new SolidColorBrush(textBody);
                TaskViewCloseBtn.Background = new SolidColorBrush(dark
                    ? UiColor.FromArgb(0xF5, 0x22, 0x22, 0x22)
                    : UiColor.FromArgb(0xF2, 0xFF, 0xFF, 0xFF));
                TaskViewCloseBtn.BorderBrush = new SolidColorBrush(dark
                    ? UiColor.FromArgb(0x33, 0xFF, 0xFF, 0xFF)
                    : UiColor.FromArgb(0x33, 0x00, 0x00, 0x00));
            }
        }

        // 开屏
        if (SplashOverlay is not null) SplashOverlay.Background = new SolidColorBrush(rootBg);
        if (SplashTitle is not null) SplashTitle.Foreground = new SolidColorBrush(textStrong);

        // 收起把手颜色跟着主题走
        StyleCollapseHandle(SideHandlePlate, SideCollapseIcon, _sidePanelVisible);
        StyleCollapseHandle(LeftHandlePlate, LeftCollapseIcon, _sidePanelVisible);
        UpdateFreezeVisual();

        // "更多"浮层未激活图标色跟随主题
        _fxIdleBrush = new SolidColorBrush(sideFg);
        // 主题切换会把侧栏前景整体刷一遍，这里按当前滤镜开关状态恢复高亮
        if (FxBlackWhiteBtn is not null) RefreshFxButtons();

        // 底部三块工具栏（中间主工具栏 / 右下总览·画面 / 左下设置·最小化·退出）适配深浅色：
        // 浅色保持白底深字；深色换成面板同款深底 + 浅字，边框跟着反转。
        var toolBarBg = dark ? UiColor.FromArgb(255, 0x2B, 0x2B, 0x2B) : UiColor.FromArgb(255, 0xFF, 0xFF, 0xFF);
        var toolBarBorder = dark ? UiColor.FromArgb(0x33, 0xFF, 0xFF, 0xFF) : UiColor.FromArgb(0x24, 0x00, 0x00, 0x00);
        // 未选中工具按钮的图标/文字色 = 侧栏同款前景（深色浅字 / 浅色深字），选中态仍是主题色底 + 白字
        NormalToolBrush = new SolidColorBrush(sideFg);
        foreach (var bar in new[] { BottomToolBar, BottomRightBar, BottomLeftBar })
        {
            if (bar is null) continue;
            bar.Background = new SolidColorBrush(toolBarBg);
            bar.BorderBrush = new SolidColorBrush(toolBarBorder);
            // 板块里所有按钮（含撤销/还原/清屏/最小化/退出这些没名字的）一起刷前景，
            // 不然它们还留着 ToolButton 样式里的深灰前景，在深色底上看不见
            SetBarButtonsForeground(bar, NormalToolBrush);
        }
        // 工具按钮（移动/批注/橡皮）按选中态再刷一遍：选中 = 主题色底 + 白字
        RefreshToolButtonColors();

        // 橡皮图标是 XAML 里自绘的两条 Path（填色段 + 外描边），颜色在 RefreshToolButtonColors 里按选中态刷

        // 笔/橡皮二级菜单浮层 + 滑动清屏：底色、边框、预览框、按钮前景按深浅色刷新
        RefreshInkPanelColors();
    }

    /// <summary>
    /// 笔/橡皮浮层及调色板里靠代码上色的部分随深浅色刷新。
    /// 面板背景/边框/预览框/滑动轨道/提示文字/橡皮模式胶囊都要刷；原生控件（Slider/TextBox/ComboBox）
    /// 以及用 ThemeResource 的元素会自动跟随页面主题，不用管。
    /// </summary>
    private void RefreshInkPanelColors()
    {
        var dark = _isDarkTheme;
        var panelBg = dark ? UiColor.FromArgb(255, 0x26, 0x26, 0x26) : UiColor.FromArgb(255, 0xF8, 0xF8, 0xF9);
        var panelBorder = dark ? UiColor.FromArgb(0x33, 0xFF, 0xFF, 0xFF) : UiColor.FromArgb(0x1A, 0x00, 0x00, 0x00);
        var previewBg = dark ? UiColor.FromArgb(255, 0x3A, 0x3A, 0x3A) : UiColor.FromArgb(255, 0xEA, 0xEA, 0xEC);
        var trackBg = dark ? UiColor.FromArgb(255, 0x33, 0x33, 0x33) : UiColor.FromArgb(255, 0xEC, 0xEC, 0xEC);
        var textMuted = dark ? UiColor.FromArgb(255, 0x9E, 0x9E, 0x9E) : UiColor.FromArgb(255, 0x77, 0x77, 0x77);

        if (InkOptionsPanel is not null)
        {
            InkOptionsPanel.Background = new SolidColorBrush(panelBg);
            InkOptionsPanel.BorderBrush = new SolidColorBrush(panelBorder);
        }
        if (EraserOptionsPanel is not null)
        {
            EraserOptionsPanel.Background = new SolidColorBrush(panelBg);
            EraserOptionsPanel.BorderBrush = new SolidColorBrush(panelBorder);
        }
        if (InkPreviewBox is not null) InkPreviewBox.Background = new SolidColorBrush(previewBg);
        if (EraserPreviewBox is not null) EraserPreviewBox.Background = new SolidColorBrush(previewBg);
        if (ClearSlideTrack is not null)
        {
            ClearSlideTrack.Background = new SolidColorBrush(trackBg);
            ClearSlideTrack.BorderBrush = new SolidColorBrush(panelBorder);
        }
        if (ClearSlideHint is not null && !_clearSlideDragging)
        {
            ClearSlideHint.Text = "滑动清屏  ›››";
            ClearSlideHint.Foreground = new SolidColorBrush(textMuted);
        }
        if (ClearSlideKnob is not null)
            ClearSlideKnob.Background = _clearSlideDragging && ClearSlideKnobTransform is not null
                && ClearSlideMax > 0 && ClearSlideKnobTransform.X >= ClearSlideMax * 0.85
                ? new SolidColorBrush(UiColor.FromArgb(255, 0xE5, 0x39, 0x35))
                : _accentBrush;
        if (PaletteApplyBtn is not null)
        {
            PaletteApplyBtn.Background = _accentBrush;
            PaletteApplyBtn.Foreground = WhiteBrush;
        }
        RefreshEraserModeButtons();
    }

    /// <summary>沿逻辑子级（Border.Child / Panel.Children）把底部板块里所有按钮的前景刷成指定颜色。</summary>
    private static void SetBarButtonsForeground(object? node, SolidColorBrush fg)
    {
        switch (node)
        {
            case Border { Child: not null } border:
                SetBarButtonsForeground(border.Child, fg);
                break;
            case Microsoft.UI.Xaml.Controls.Panel panel:
                foreach (var child in panel.Children)
                    SetBarButtonsForeground(child, fg);
                break;
            case Button btn:
                btn.Foreground = fg;
                break;
        }
    }

    /// <summary>把一个子树里的 TextBlock/FontIcon/PathIcon 全部刷成指定前景（用于侧栏这类纯工具区）。</summary>
    private static void SetDescendantForeground(DependencyObject root, UiColor text, UiColor icon)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var c = VisualTreeHelper.GetChild(root, i);
            if (c is TextBlock tb) tb.Foreground = new SolidColorBrush(text);
            else if (c is FontIcon fi) fi.Foreground = new SolidColorBrush(icon);
            else if (c is PathIcon pi) pi.Foreground = new SolidColorBrush(icon);
            SetDescendantForeground(c, text, icon);
        }
    }

    /// <summary>设置面板文本：大字号当标题，小字号当说明。</summary>
    private static void SetTextTheme(DependencyObject root, UiColor title, UiColor body)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var c = VisualTreeHelper.GetChild(root, i);
            if (c is TextBlock tb)
                tb.Foreground = new SolidColorBrush(tb.FontSize >= 18 ? title : body);
            SetTextTheme(c, title, body);
        }
    }

    private void OnActualThemeChanged(FrameworkElement sender, object args) => ApplyTheme();

    // ---------- 外观模式：跟随系统 / 浅色 / 深色 ----------

    /// <summary>启动时按本地设置还原外观模式；没存过默认跟随系统。</summary>
    private void ApplySavedThemeMode()
    {
        var v = ApplicationData.Current.LocalSettings.Values;
        var mode = v.TryGetValue(ThemeModeKey, out var o) && o is string s ? s : "system";
        RequestedTheme = mode switch
        {
            "light" => ElementTheme.Light,
            "dark" => ElementTheme.Dark,
            _ => ElementTheme.Default,
        };
    }

    private void ThemeModeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressThemeMode) return;
        if (ThemeModeCombo.SelectedItem is not ComboBoxItem item) return;
        var mode = item.Tag as string ?? "system";
        ApplicationData.Current.LocalSettings.Values[ThemeModeKey] = mode;
        RequestedTheme = mode switch
        {
            "light" => ElementTheme.Light,
            "dark" => ElementTheme.Dark,
            _ => ElementTheme.Default,
        };
        // ActualThemeChanged 会自己再刷一次；这里补一拍保证立即生效
        DispatcherQueue.TryEnqueue(ApplyTheme);
        ShowStatus(mode switch
        {
            "light" => "已切换为浅色外观",
            "dark" => "已切换为深色外观",
            _ => "外观已跟随系统",
        });
    }

    private async void MainPage_Loaded(object sender, RoutedEventArgs e)
    {
        // 启动时按真实状态刷新一次，避免初始化期事件把侧栏误收起
        UpdateSidePanelVisibility();
        UpdatePreviewRailHeight();

        var settings = ApplicationData.Current.LocalSettings.Values;

        // 把当前包身份的 AUMID 写进共享配置，托盘程序靠它激活打包后的主程序。
        // 发布者哈希随签名证书变化，必须运行时取，不能写死。
        var aumid = GetCurrentAumid();
        if (!string.IsNullOrWhiteSpace(aumid))
        {
            var cfg = LauncherConfig.Load();
            if (!string.Equals(cfg.MainAppAumid, aumid, StringComparison.OrdinalIgnoreCase))
            {
                cfg.MainAppAumid = aumid;
                cfg.Save();
            }
        }

        // 恢复用户拖过的把手位置。左右高度同步：只读一个值，两边一起摆到同一高度。
        DispatcherQueue.TryEnqueue(() =>
        {
            var savedY = settings.TryGetValue("LeftDockOffsetY", out var ly) && ly is double ld
                ? ld
                : settings.TryGetValue("SideDockOffsetY", out var sy) && sy is double sd
                    ? sd
                    : 0d;
            _leftHandleDesiredY = savedY;
            _sideHandleDesiredY = savedY;
            ApplyHandleOffset(LeftCollapseBtn, savedY);
        });

        // 恢复“全部画面一行几个”，默认 3（设置窗口打开时会读取这个值刷新下拉框）
        _taskViewColumns = settings.TryGetValue("TaskViewColumns", out var cv) && cv is int ci
            ? Math.Clamp(ci, 2, 5) : 3;
        UpdateTaskViewItemSize();

        // 恢复词典上次选择的数据来源（默认有道词典）
        _suppressDictSource = true;
        var savedDictSource = settings.TryGetValue("DictSource", out var dsv) && dsv is string dss ? dss : "youdao";
        DictSourceCombo.SelectedIndex = savedDictSource switch { "bing" => 1, "baidu" => 2, _ => 0 };
        _suppressDictSource = false;

        // 恢复默认摄像头方向（默认不旋转）
        _cameraRotation = settings.TryGetValue("CameraRotation", out var rv) && rv is int ri
            ? RotationFromDegrees(ri) : VideoRotation.None;
        // 预览实际由 UI 层的 PreviewTransform 旋转，启动时同步还原保存的方向
        _rotation = DegreesFromRotation(_cameraRotation);
        ApplyRotation();

        // 恢复总览缩放开关（默认关闭＝固定布局翻页）
        _taskViewZoomEnabled = settings.TryGetValue("TaskViewZoomEnabled", out var zv) && zv is bool zb && zb;
        TaskViewScroller.ZoomMode = _taskViewZoomEnabled ? ZoomMode.Enabled : ZoomMode.Disabled;

        // 恢复拍照音效设置。LocalSettings 取出的布尔在不同 WinRT 投影下
        // 可能是 bool / int / string，全部兼容，否则关掉后重启会被误判回开。
        _shutterSoundOn = true;
        if (settings.TryGetValue(ShutterSoundOnKey, out var son))
        {
            _shutterSoundOn = son switch
            {
                bool b => b,
                int i => i != 0,
                long l => l != 0,
                string s when bool.TryParse(s, out var sb) => sb,
                _ => true,
            };
        }

        // 启动时是实时画面，黑白/锐化不支持视频（会全黑），这两个默认强制关；
        // 镜像是变换层，可安全恢复。
        _fxBlackWhite = false;
        _fxSharpen = false;
        _fxDocumentEnhance = false;
        _sharpenAmount = ReadSharpenAmount();
        _suppressSharpenSlider = false;
        _mirrored = settings.TryGetValue("FxMirror", out var mr) && mr is bool mrb && mrb;
        ApplyScale(_zoom / 100.0);
        RefreshFxButtons();

        // 恢复上次选的主题色（默认跟随系统，Win11 默认即蓝色）
        RestoreThemeChoice();

        // 恢复外观模式（跟随系统 / 固定浅色 / 固定深色），再应用主题配色
        ApplySavedThemeMode();
        ApplyTheme();
        // RequestedTheme 刚改时 ActualTheme 可能还没刷新，下一拍补刷一次
        DispatcherQueue.TryEnqueue(ApplyTheme);

        PlaySplash();

        await InitializeCameraAsync();

        // 启动时按设定周期清理一次保存目录
        var cleanDays = GetAutoCleanDays();
        if (cleanDays > 0) _ = RunAutoCleanupAsync(cleanDays);

        // 自动更新：延迟几秒静默检查一次 GitHub 最新 Release
        StartStartupUpdateCheck();

        // 开发者信息：缓存立即显示 + 后台拉 QQ 头像实时同步
        InitDeveloperInfo();
    }

    private static int GetAutoCleanDays()
    {
        var v = ApplicationData.Current.LocalSettings.Values;
        return v.TryGetValue("AutoCleanDays", out var o) && o is int d ? d : 0;
    }

    /// <summary>删除保存目录里超过 N 天的本应用生成文件（只动 展台_ / 青柠展台_ 前缀的）。</summary>
    private static async Task RunAutoCleanupAsync(int days)
    {
        try
        {
            var folder = await CameraService.GetSaveFolderAsync();
            var cutoff = DateTimeOffset.Now - TimeSpan.FromDays(days);
            foreach (var f in await folder.GetFilesAsync())
            {
                if (!(f.Name.StartsWith("展台_") || f.Name.StartsWith("青柠展台_"))) continue;
                var props = await f.GetBasicPropertiesAsync();
                if (props.DateModified < cutoff) await f.DeleteAsync();
            }
        }
        catch { }
    }

    /// <summary>开屏动画：logo 淡入，停留片刻后整体淡出，露出主界面。</summary>
    private void PlaySplash()
    {
        try
        {
            var sb = new Storyboard();

            var fadeIn = new DoubleAnimation
            {
                From = 0,
                To = 1,
                Duration = TimeSpan.FromMilliseconds(260),
                EnableDependentAnimation = true,
            };
            Storyboard.SetTarget(fadeIn, SplashContent);
            Storyboard.SetTargetProperty(fadeIn, "Opacity");

            sb.Children.Add(fadeIn);

            // 首次启动（还没做过初始化设置）：开屏淡入后无缝切向导，不让主界面闪现一拍
            if (NeedsFirstRunWizard())
            {
                sb.Duration = TimeSpan.FromMilliseconds(340);
                sb.Completed += (_, _) =>
                {
                    SplashOverlay.Visibility = Visibility.Collapsed;
                    MaybeShowFirstRunWizard();
                };
                sb.Begin();
                return;
            }

            var fadeOut = new DoubleAnimation
            {
                To = 0,
                Duration = TimeSpan.FromMilliseconds(360),
                BeginTime = TimeSpan.FromMilliseconds(1500),
                EnableDependentAnimation = true,
            };
            Storyboard.SetTarget(fadeOut, SplashOverlay);
            Storyboard.SetTargetProperty(fadeOut, "Opacity");

            sb.Children.Add(fadeOut);
            sb.Completed += async (_, _) =>
            {
                SplashOverlay.Visibility = Visibility.Collapsed;
                MaybeShowFirstRunWizard();
                // 开屏播完后再弹摄像头错误框，避免对话框顶掉开屏动画
                if (_pendingCameraError is not null)
                {
                    var err = _pendingCameraError;
                    _pendingCameraError = null;
                    await ShowCameraErrorDialogAsync(err);
                }
            };
            sb.Begin();
        }
        catch
        {
            SplashOverlay.Visibility = Visibility.Collapsed;
            MaybeShowFirstRunWizard();
            // 动画异常没跑 Completed，这里兜底把积攒的错误显示出来
            if (_pendingCameraError is not null)
            {
                var err = _pendingCameraError;
                _pendingCameraError = null;
                _ = ShowCameraErrorDialogAsync(err);
            }
        }
    }


    /// <summary>
    /// 摄像头预览也是 MediaPlayer，默认会注册系统媒体会话，导致 Windows 控制中心出现「青柠展台」媒体卡片。
    /// 预览不需要媒体控制，直接禁用 SMTC / CommandManager。
    /// </summary>
    private void DisablePreviewMediaControls()
    {
        try
        {
            var mp = PreviewPlayer.MediaPlayer;
            if (mp is null)
            {
                mp = new MediaPlayer();
                PreviewPlayer.SetMediaPlayer(mp);
            }
            try { mp.CommandManager.IsEnabled = false; } catch { }
            try { mp.SystemMediaTransportControls.IsEnabled = false; } catch { }
        }
        catch { }
    }

    private void SetPreviewSource(MediaSource source)
    {
        DisablePreviewMediaControls();
        PreviewPlayer.Source = source;

        // 摄像头（重新）就绪：给预览栏的实时卡片也接上第二路源
        _railLiveFailed = false;
        RefreshRailLiveSource();
    }

    /// <summary>预览栏实时卡片的独立播放器：只播画面，禁用媒体控制（避免控制中心出现媒体卡片）。</summary>
    private MediaPlayerElement EnsureRailLivePlayer()
    {
        if (_railLiveMpe is not null) return _railLiveMpe;

        var player = new MediaPlayer { AutoPlay = true };
        try { player.CommandManager.IsEnabled = false; } catch { }
        try { player.SystemMediaTransportControls.IsEnabled = false; } catch { }
        player.MediaFailed += (_, e) =>
        {
            var detail = $"{e.Error} {e.ErrorMessage}";
            DispatcherQueue.TryEnqueue(() => OnRailLiveFailed(detail));
        };

        var mpe = new MediaPlayerElement
        {
            Stretch = Stretch.UniformToFill,
            IsHitTestVisible = false,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
        };
        mpe.SetMediaPlayer(player);
        _railLivePlayer = player;
        _railLiveMpe = mpe;
        return mpe;
    }

    private void RefreshRailLiveSource()
    {
        if (_railLiveFailed) return;
        try
        {
            var mpe = EnsureRailLivePlayer();
            var aux = _camera.CreateAuxPreviewSource();
            if (aux is null) { OnRailLiveFailed("AuxSource=null"); return; }
            var old = _railLiveSource;
            _railLiveSource = aux;
            _railLivePlayer!.Source = aux;
            try { old?.Dispose(); } catch { }
            mpe.Visibility = Visibility.Visible;
        }
        catch (Exception ex) { OnRailLiveFailed(ex.Message); }
    }

    /// <summary>第二路实时画面起不来（个别摄像头不允许同一帧源开两路）：退回定时抓帧缩略图。</summary>
    private void OnRailLiveFailed(string detail)
    {
        if (_railLiveFailed) return;
        _railLiveFailed = true;
        Debug.WriteLine("RailLiveFailed: " + detail);
        if (_railLiveMpe is not null) _railLiveMpe.Visibility = Visibility.Collapsed;
        UpdateLiveThumbTimer();
    }

    private async Task InitializeCameraAsync()
    {
        try
        {
            await _camera.InitializeAsync();
            _camera.SetRotation(_cameraRotation);

            var source = _camera.CreatePreviewSource();
            if (source is not null) SetPreviewSource(source);

            var cameras = await CameraService.GetCamerasAsync();
            UpdateCameraList(cameras, _camera.CurrentDeviceId);
            var res = _camera.GetPreviewResolution();
            var name = _camera.CurrentDeviceName ?? "摄像头";
            StatusText.Text = res.HasValue
                ? $"● {name} · {res.Value.Width}×{res.Value.Height}"
                : $"● {name} 已就绪";
            EmptyHint.Visibility = Visibility.Collapsed;
            // 预览栏若已展开，摄像头就绪后立刻接上缩略图流
            _liveThumbHasFrame = false;
            UpdateLiveThumbTimer();
        }
        catch (Exception ex)
        {
            StatusText.Text = "摄像头不可用";
            EmptyHint.Visibility = Visibility.Visible;
            EmptyHint.Text = "请检查摄像头连接状态，或切换摄像头";

            // 开屏动画还在播就先记着，等它结束再弹，否则会顶掉开屏页
            if (SplashOverlay.Visibility == Visibility.Visible)
                _pendingCameraError = ex;
            else
                await ShowCameraErrorDialogAsync(ex);
        }
    }

    /// <summary>
    /// 摄像头打不开时弹窗：提示检查连接，并列出当前可用摄像头让用户切换重试。
    /// </summary>
    private async Task ShowCameraErrorDialogAsync(Exception? ex)
    {
        if (_cameraErrorDialogOpen) return;
        _cameraErrorDialogOpen = true;
        try
        {
            // 重新枚举一次：出错可能正是设备被拔了或换了，要拿最新列表
            IReadOnlyList<DeviceInformation> cameras;
            try { cameras = await CameraService.GetCamerasAsync(); }
            catch { cameras = _cameras; }

            CameraRetryCombo.Items.Clear();
            foreach (var camera in cameras)
                CameraRetryCombo.Items.Add(new ComboBoxItem { Content = camera.Name, Tag = camera.Id });
            CameraRetryCombo.SelectedIndex = cameras.Count > 0 ? 0 : -1;

            CameraErrorDetail.Text = cameras.Count == 0
                ? "未检测到可用的摄像头设备。"
                : $"错误信息：{ex?.Message ?? "未知错误"}";

            CameraErrorDialog.XamlRoot = XamlRoot;
            var result = await CameraErrorDialog.ShowAsync();

            // 用户点了“切换并重试”且确实选了设备
            if (result == ContentDialogResult.Primary)
            {
                if (CameraRetryCombo.SelectedItem is ComboBoxItem { Tag: string deviceId })
                    await SwitchCameraFromDialogAsync(deviceId);
                else
                    StatusText.Text = "没有可切换的摄像头";
            }
        }
        catch (Exception dialogEx)
        {
            StatusText.Text = $"提示失败：{dialogEx.Message}";
        }
        finally
        {
            _cameraErrorDialogOpen = false;
        }
    }

    /// <summary>错误框里选了摄像头后切换并重新接管预览。</summary>
    private async Task SwitchCameraFromDialogAsync(string deviceId)
    {
        try
        {
            await _camera.SwitchDeviceAsync(deviceId);
            _camera.SetRotation(_cameraRotation);
            var source = _camera.CreatePreviewSource();
            if (source is not null) SetPreviewSource(source);

            FrozenImage.Visibility = Visibility.Collapsed;
            _isFrozen = false;
            SetFreezeLabel("锁定");

            var cameras = await CameraService.GetCamerasAsync();
            UpdateCameraList(cameras, _camera.CurrentDeviceId);
            var res = _camera.GetPreviewResolution();
            var name = _camera.CurrentDeviceName ?? "摄像头";
            StatusText.Text = res.HasValue
                ? $"● {name} · {res.Value.Width}×{res.Value.Height}"
                : $"● {name} 已就绪";
            EmptyHint.Visibility = Visibility.Collapsed;
            _liveThumbHasFrame = false;
            UpdateLiveThumbTimer();
        }
        catch (Exception ex)
        {
            // 切换仍失败：状态栏留痕，不递归弹窗（否则用户关不掉）
            StatusText.Text = "摄像头不可用";
            EmptyHint.Visibility = Visibility.Visible;
            EmptyHint.Text = "请检查摄像头连接状态，或切换摄像头";
            CameraErrorDetail.Text = $"错误信息：{ex.Message}";
        }
    }

    // WinRT 的 VideoRotation 是 None=0 / Clockwise90Degrees=1 / Clockwise180Degrees=2 /
    // Clockwise270Degrees=3，不能把界面角度直接强转，否则 SetPreviewRotation 会抛"参数错误"。
    private static VideoRotation RotationFromDegrees(int degrees) => degrees switch
    {
        90 => VideoRotation.Clockwise90Degrees,
        180 => VideoRotation.Clockwise180Degrees,
        270 => VideoRotation.Clockwise270Degrees,
        _ => VideoRotation.None,
    };

    private static int DegreesFromRotation(VideoRotation rotation) => rotation switch
    {
        VideoRotation.Clockwise90Degrees => 90,
        VideoRotation.Clockwise180Degrees => 180,
        VideoRotation.Clockwise270Degrees => 270,
        _ => 0,
    };


    private void UpdateCameraList(IReadOnlyList<DeviceInformation> cameras, string? currentId)
    {
        // 只维护设备列表状态；下拉框在独立设置窗口打开时从中读取并填充
        _cameras.Clear();
        _cameras.AddRange(cameras);
    }

    // ---------- 采集 ----------

    /// <summary>拍照反馈：全屏白闪一下 + 快门音效（受设置开关控制）。失败不影响拍照主流程。</summary>
    private void PlayShutterFeedback()
    {
        // 视觉：白闪快速淡出（0.9 -> 0，约 260ms）
        try
        {
            ShutterFlash.Opacity = 0.9;
            var anim = new DoubleAnimation
            {
                From = 0.9,
                To = 0,
                Duration = TimeSpan.FromMilliseconds(260),
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut },
            };
            Storyboard.SetTarget(anim, ShutterFlash);
            Storyboard.SetTargetProperty(anim, "Opacity");
            var sb = new Storyboard();
            sb.Children.Add(anim);
            sb.Begin();
        }
        catch { }

        if (!_shutterSoundOn) return;
        _ = PlayShutterSoundAsync();
    }

    /// <summary>播放快门音效：优先用自定义文件（FutureAccessList token），否则用内置 mp3。</summary>
    private async Task PlayShutterSoundAsync()
    {
        try
        {
            if (_shutterPlayer is null)
            {
                _shutterPlayer = new MediaPlayer();
                _shutterPlayer.Volume = 1.0;
                // 快门音效只是短提示音，不需要也不应该在 Windows 控制中心/锁屏出现媒体卡片
                try { _shutterPlayer.CommandManager.IsEnabled = false; } catch { }
                try { _shutterPlayer.SystemMediaTransportControls.IsEnabled = false; } catch { }
            }

            var settings = ApplicationData.Current.LocalSettings;
            var sourceChanged = false;

            if (settings.Values.TryGetValue(ShutterSoundTokenKey, out var token) && token is string t)
            {
                try
                {
                    var file = await StorageApplicationPermissions.FutureAccessList.GetFileAsync(t);
                    if (!_customSoundLoaded)
                    {
                        _shutterPlayer.Source = MediaSource.CreateFromStorageFile(file);
                        _customSoundLoaded = true;
                        sourceChanged = true;
                    }
                }
                catch { /* 自定义文件失效，回退默认 */ }
            }

            if (!_customSoundLoaded)
            {
                if (!_defaultSoundLoaded)
                {
                    _shutterPlayer.Source = MediaSource.CreateFromUri(
                        new Uri("ms-appx:///Assets/Shutter.mp3"));
                    _defaultSoundLoaded = true;
                    sourceChanged = true;
                }
            }

            // 刚换过 Source 要给一点加载时间，否则第一次可能没声音
            if (sourceChanged) await Task.Delay(60);

            _shutterPlayer.PlaybackSession.Position = TimeSpan.Zero;
            _shutterPlayer.Play();
        }
        catch { }
    }

    // 音效来源是否已设置（换音效时重置，让下次播放重新加载）
    private bool _customSoundLoaded;
    private bool _defaultSoundLoaded;


    /// <summary>设置面板里显示当前音效名称。</summary>

    /// <summary>选一个本地音频文件作为自定义快门音效。</summary>

    /// <summary>恢复使用内置快门音效。</summary>

    private async void CaptureBtn_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var stream = await _camera.CaptureFrameAsync();
            var bitmap = new BitmapImage();
            await bitmap.SetSourceAsync(stream);

            stream.Seek(0);
            byte[] bytes;
            using (var buffer = new MemoryStream())
            {
                await stream.AsStreamForRead().CopyToAsync(buffer);
                bytes = buffer.ToArray();
            }

            // 画面菜单/全部画面的缩略图不叠加主画面的旋转变换，摄像头默认方向旋转过时
            // 直接用原始 JPEG 会显示成默认方向的歪图——这里按当前方向转正一份给缩略图用。
            var thumb = _rotation != 0 ? await CreateOrientedThumbAsync(bytes, _rotation) : null;
            AddCapture(bitmap, bytes, thumb);
            PlayShutterFeedback();
            StatusText.Text = $"已拍摄 · 共 {_captures.Count} 张";

            // 不再自动展开预览栏：触控设备上它会挤掉右侧栏，导致连着拍照时点不到拍照键。
            // 缩略图已经静默刷新，用户想看时再手动展开即可。
        }
        catch (Exception ex) { StatusText.Text = $"拍照失败：{ex.Message}"; }
    }

    private void AddCapture(BitmapImage bitmap, byte[]? pngBytes = null, BitmapImage? thumb = null)
    {
        _captures.Add(new CaptureItem { Image = bitmap, PngBytes = pngBytes, Thumb = thumb });
        RefreshCaptureViews();
    }

    /// <summary>
    /// 把画面字节按旋转角（90/180/270，顺时针，与主画面 CompositeTransform.Rotation 同向）
    /// 转正，生成缩略图专用的位图。主画面显示照片靠的是 FrozenTransform.Rotation，
    /// 而画面菜单/全部画面的卡片只是普通 Image（无旋转变换），所以缩略图必须用转正后的像素。
    /// 解码/逐像素旋转在后台线程完成；全部用 WinRT 原生解码/编码，不经过 GDI+
    /// （和 PictureFxService 一样，GDI+ 在打包环境下解码摄像头 JPEG 并不可靠）。
    /// 失败返回 null（调用方退回原图）并把异常记到 diag.log。
    /// </summary>
    private static async Task<BitmapImage?> CreateOrientedThumbAsync(byte[] sourceBytes, int rotation)
    {
        if (rotation is not (90 or 180 or 270)) return null;
        try
        {
            var (dst, nw, nh) = await Task.Run<(byte[]? dst, int w, int h)>(async () =>
            {
                using var src = new InMemoryRandomAccessStream();
                await src.WriteAsync(sourceBytes.AsBuffer());
                src.Seek(0);

                var decoder = await BitmapDecoder.CreateAsync(src);
                int w = (int)decoder.PixelWidth, h = (int)decoder.PixelHeight;
                if (w <= 0 || h <= 0) return (null, 0, 0);

                var provider = await decoder.GetPixelDataAsync(
                    BitmapPixelFormat.Bgra8,
                    BitmapAlphaMode.Premultiplied,
                    new BitmapTransform(),
                    ExifOrientationMode.IgnoreExifOrientation,
                    ColorManagementMode.DoNotColorManage);
                byte[] px = provider.DetachPixelData();
                if (px.Length < w * h * 4) return (null, 0, 0);

                // 顺时针旋转后的尺寸：90/270 宽高互换
                int rw = rotation is 90 or 270 ? h : w;
                int rh = rotation is 90 or 270 ? w : h;
                byte[] rotated = new byte[rw * rh * 4];
                for (int y = 0; y < h; y++)
                {
                    int rowBase = y * w;
                    for (int x = 0; x < w; x++)
                    {
                        int nx, ny;
                        switch (rotation)
                        {
                            case 90: nx = h - 1 - y; ny = x; break;            // 顺时针 90°
                            case 180: nx = w - 1 - x; ny = h - 1 - y; break;   // 顺时针 180°
                            default: nx = y; ny = w - 1 - x; break;            // 顺时针 270°
                        }
                        int si = (rowBase + x) * 4;
                        int di = (ny * rw + nx) * 4;
                        rotated[di] = px[si];
                        rotated[di + 1] = px[si + 1];
                        rotated[di + 2] = px[si + 2];
                        rotated[di + 3] = px[si + 3];
                    }
                }
                return (rotated, rw, rh);
            });

            if (dst is null) return null;

            using var outMs = new InMemoryRandomAccessStream();
            var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, outMs);
            encoder.SetPixelData(
                BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
                (uint)nw, (uint)nh, 96, 96, dst);
            await encoder.FlushAsync();
            outMs.Seek(0);

            var img = new BitmapImage();
            await img.SetSourceAsync(outMs);
            return img;
        }
        catch (Exception ex)
        {
            LogDiag("CreateOrientedThumb", ex);
            return null;
        }
    }

    /// <summary>
    /// 预览栏实时卡片跟随当前旋转角：视频层与兜底图绕中心旋转；
    /// 90°/270° 时元素自身宽高转置后盖不住原卡片，按 max(w/h, h/w) 放大补足。
    /// 注意只作用于「实时」卡片；已拍/导入的照片缩略图按拍摄那一刻的方向定稿，不随旋转变化。
    /// </summary>
    private void ApplyLiveRailRotation()
    {
        var rot = _rotation;
        Apply(_railLiveMpeTransform, _railLiveMpe);
        Apply(_railLiveImageTransform, _railLiveThumbImage);

        void Apply(CompositeTransform? t, FrameworkElement? el)
        {
            if (t is null || el is null) return;
            t.Rotation = rot;
            double s = 1;
            if (rot is 90 or 270 && el.ActualWidth > 0 && el.ActualHeight > 0)
                s = Math.Max(el.ActualWidth / el.ActualHeight, el.ActualHeight / el.ActualWidth);
            t.ScaleX = t.ScaleY = s;
        }
    }

    /// <summary>
    /// 全部画面里实时卡片复用主预览播放器：它继承了主画面的旋转，但卡片只按原始比例铺满，
    /// 旋转 90°/270° 后两侧会露黑边，这里同样按宽高比放大到能盖满卡片。
    /// </summary>
    private void ApplyTaskCardPreviewRotation()
    {
        if (!_previewPlayerInTaskCard || PreviewTransform is null) return;
        double s = 1;
        if (_rotation is 90 or 270 && PreviewPlayer.ActualWidth > 0 && PreviewPlayer.ActualHeight > 0)
            s = Math.Max(PreviewPlayer.ActualWidth / PreviewPlayer.ActualHeight,
                         PreviewPlayer.ActualHeight / PreviewPlayer.ActualWidth);
        PreviewTransform.ScaleX = PreviewTransform.ScaleY = s;
    }

    // ---------- 实时画面 / 图片切换 ----------

    /// <summary>左右两侧栏的「锁定/解锁」文字必须同步。</summary>
    private void SetFreezeLabel(string text)
    {
        FreezeLabel.Text = text;
        LeftFreezeLabel.Text = text;
        UpdateFreezeVisual();
    }

    /// <summary>
    /// 锁定激活时只有图标变成主题色高亮，文字保持普通颜色；不加按钮背景块（与其它侧栏工具一致）。
    /// 写法完全复用“更多”浮层效果按钮那一套（SetFxButtonState）：按钮背景透明、前景刷新，
    /// 再把图标/文字自己的 Foreground 刷一遍。图标已改成 TextBlock（Segoe Fluent Icons 字形），
    /// 因为 FontIcon.Foreground 在按钮内容里改完不重绘，之前正是它导致图标始终不变色。
    /// </summary>
    private void UpdateFreezeVisual()
    {
        var dim = _isDarkTheme
            ? UiColor.FromArgb(255, 0xE6, 0xE6, 0xE6)
            : UiColor.FromArgb(255, 0x3C, 0x3C, 0x3C);
        var iconFg = _isFrozen ? _accentBrush.Color : dim;
        var textFg = dim;

        ApplyFreezeButton(FreezeBtn, FreezeIcon, FreezeLabel, iconFg, textFg);
        ApplyFreezeButton(LeftFreezeBtn, LeftFreezeIcon, LeftFreezeLabel, iconFg, textFg);
    }

    /// <summary>与 SetFxButtonState 同构：背景透明 + 按钮/图标/文字各自的 Foreground。</summary>
    private static void ApplyFreezeButton(Button? btn, TextBlock? icon, TextBlock? label, UiColor iconFg, UiColor textFg)
    {
        if (btn is null) return;
        btn.Background = TransparentBrush;
        btn.Foreground = new SolidColorBrush(textFg);
        if (icon is not null) icon.Foreground = new SolidColorBrush(iconFg);
        if (label is not null) label.Foreground = new SolidColorBrush(textFg);
    }

    /// <summary>切回摄像头实时画面。</summary>
    private void SwitchToLive()
    {
        _activeCapture = null;
        // 实时画面不支持黑白/锐化，切回实时时强制关闭
        _fxBlackWhite = false;
        _fxSharpen = false;
        _fxDocumentEnhance = false;

        // 每一步单独兜底并记录：任何一步（刷新效果按钮、清冻结图、重建预览栏……）出错，
        // 都不能把“回到实时画面”卡在半路。以前整段共用一个 try，预览栏重建一抛异常
        // 就中断在中间，画面停在冻结状态，状态栏还报“解除锁定失败”。
        RunStep("fx", RefreshFxButtons);
        RunStep("frozen", () =>
        {
            FrozenImage.Source = null;
            FrozenImage.Visibility = Visibility.Collapsed;
        });
        // 0.999 而不是 1：既显示视频，又保留"非完全不透明"以规避 MPO 抢占合成层
        RunStep("opacity", () => PreviewPlayer.Opacity = 0.999);
        RunStep("backdrop", () => PhotoBackdrop.Visibility = Visibility.Collapsed);
        _isFrozen = false;
        RunStep("ink", LoadInk);
        RunStep("label", () => SetFreezeLabel("锁定"));
        RunStep("views", RefreshCaptureViews);
        StatusText.Text = "摄像头实时画面";
    }

    /// <summary>执行一步 UI 操作；出错只记诊断日志，不向外抛、不打断后续步骤。</summary>
    private static void RunStep(string name, Action action)
    {
        try { action(); }
        catch (Exception ex) { LogDiag($"SwitchToLive/{name}", ex); }
    }

    /// <summary>把异常写进 LocalState\diag.log 并输出到调试器：现场看不到，事后能查。</summary>
    private static void LogDiag(string stage, Exception ex)
    {
        Debug.WriteLine($"[diag] {stage}: {ex}");
        try
        {
            var path = System.IO.Path.Combine(ApplicationData.Current.LocalFolder.Path, "diag.log");
            var info = new System.IO.FileInfo(path);
            if (info.Exists && info.Length > 64 * 1024) info.Delete();
            System.IO.File.AppendAllText(path,
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {stage}: 0x{ex.HResult:X8} {ex}\r\n");
        }
        catch { }
    }

    /// <summary>切换到指定画面（实时项会自动回到实时）。</summary>
    private void SwitchToCapture(CaptureItem item)
    {
        if (item.IsLive)
        {
            SwitchToLive();
            CloseTaskView();
            return;
        }

        _activeCapture = item;
        RefreshFxButtons();   // 照片画面：显示黑白/锐化按钮
        _ = ApplyFxToCurrentCapture();   // 按当前滤镜开关生成主画面
        FrozenImage.Visibility = Visibility.Visible;
        // 用不透明黑色遮板盖住实时画面，而不是把视频层 Opacity 设成 0：
        // 后者会让整片合成区域失效，连这张图片都画不出来。
        PhotoBackdrop.Visibility = Visibility.Visible;
        _isFrozen = true;
        LoadInk();
        SetFreezeLabel("解锁");
        StatusText.Text = item.Title;
        RefreshCaptureViews();
        CloseTaskView();
    }

    /// <summary>重建竖状预览栏与任务视图，并刷新选中态。</summary>
    private void RefreshCaptureViews()
    {
        for (int i = 0; i < _captures.Count; i++)
        {
            _captures[i].Label = (i + 1).ToString();
            _captures[i].Title = $"照片 {i + 1}";
        }

        // 拍照、锁定都只在实时画面时出现（左右两侧栏同步）
        var captureVis = _activeCapture is null ? Visibility.Visible : Visibility.Collapsed;
        SideCaptureBtn.Visibility = captureVis;
        LeftSideCaptureBtn.Visibility = captureVis;
        FreezeBtn.Visibility = captureVis;
        LeftFreezeBtn.Visibility = captureVis;
        // 面板少/多两个按钮后高度变了，重算位置，底边继续贴住收起把手。
        ReapplyHandleLayout();

        PreviewRailCount.Text = _captures.Count.ToString();
        TaskViewCount.Text = _captures.Count == 0 ? "暂无图片" : $"共 {_captures.Count} 张图片";

        BuildPreviewRail();
        BuildTaskView();
    }

    private void BuildPreviewRail()
    {
        // 实时卡片只建一次，而且始终留在 PreviewRailStrip 里：重建时只移除/重建照片卡片。
        // 这样卡片内部的 _railLiveMpe（正在播放摄像头帧源的视频元素）永远不会换父级、不会被卸载。
        _railLiveItem ??= CaptureItem.CreateLive(_liveThumb);
        _railLiveCard ??= CreateRailCard(_railLiveItem);

        var liveCard = _railLiveCard;
        for (int i = PreviewRailStrip.Children.Count - 1; i >= 0; i--)
        {
            if (!ReferenceEquals(PreviewRailStrip.Children[i], liveCard))
                PreviewRailStrip.Children.RemoveAt(i);
        }
        if (!PreviewRailStrip.Children.Contains(liveCard))
            PreviewRailStrip.Children.Insert(0, liveCard);

        UpdateRailCardSelection(liveCard, _activeCapture is null);
        foreach (var item in _captures)
            PreviewRailStrip.Children.Add(CreateRailCard(item));
    }

    /// <summary>预览栏卡片选中态：选中用主题绿 2px 边框，未选中用 1px 半透明白边。</summary>
    private static void UpdateRailCardSelection(Button card, bool selected)
    {
        card.BorderBrush = new SolidColorBrush(selected
            ? UiColor.FromArgb(255, 124, 179, 66)
            : UiColor.FromArgb(40, 255, 255, 255));
        card.BorderThickness = new Thickness(selected ? 2 : 1);
    }

    /// <summary>生成竖状预览栏里的一张卡片。</summary>
    private Button CreateRailCard(CaptureItem item)
    {
        var selected = item.IsLive ? _activeCapture is null : ReferenceEquals(item, _activeCapture);

        var layer = new Grid();

        // 实时项：先放占位符，再把共享缩略图盖在上面。
        // 之前顺序写反了，占位符一直压在真实帧上面，看起来像没抓到画面。
        if (item.IsLive)
        {
            var placeholder = new StackPanel
            {
                Spacing = 6,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
            placeholder.Children.Add(new FontIcon
            {
                Glyph = "\uE722",
                FontSize = 28,
                HorizontalAlignment = HorizontalAlignment.Center,
                Foreground = new SolidColorBrush(UiColor.FromArgb(255, 160, 160, 160)),
            });
            placeholder.Children.Add(new TextBlock
            {
                Text = "实时画面",
                FontSize = 12,
                HorizontalAlignment = HorizontalAlignment.Center,
                Foreground = new SolidColorBrush(UiColor.FromArgb(255, 160, 160, 160)),
            });
            layer.Children.Add(placeholder);
        }

        var thumbImage = new Microsoft.UI.Xaml.Controls.Image
        {
            Source = item.IsLive ? _liveThumb : (item.Thumb ?? item.Image),
            Stretch = Stretch.UniformToFill,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
        };
        if (item.IsLive)
        {
            // 实时卡片里的图和视频不重新生成像素，方向靠变换跟随当前旋转角
            _railLiveThumbImage = thumbImage;
            thumbImage.RenderTransformOrigin = new WinPoint(0.5, 0.5);
            _railLiveImageTransform = new CompositeTransform();
            thumbImage.RenderTransform = _railLiveImageTransform;
            thumbImage.SizeChanged += (_, _) => ApplyLiveRailRotation();
            ApplyLiveRailRotation();
        }
        layer.Children.Add(thumbImage);

        // 实时项最上层盖一路独立播放器：直接播摄像头原始帧源（实时视频），
        // 下面那层缩略图只在播放器失败时兜底，平时被视频完全盖住。
        if (item.IsLive)
        {
            var railMpe = EnsureRailLivePlayer();
            railMpe.Visibility = _railLiveFailed ? Visibility.Collapsed : Visibility.Visible;
            if (_railLiveMpeTransform is null)
            {
                railMpe.RenderTransformOrigin = new WinPoint(0.5, 0.5);
                _railLiveMpeTransform = new CompositeTransform();
                railMpe.RenderTransform = _railLiveMpeTransform;
                railMpe.SizeChanged += (_, _) => ApplyLiveRailRotation();
            }
            ApplyLiveRailRotation();
            layer.Children.Add(railMpe);
        }

        // 序号角标
        var badge = new Border
        {
            Background = new SolidColorBrush(UiColor.FromArgb(178, 0, 0, 0)),
            CornerRadius = new CornerRadius(3),
            Padding = new Thickness(5, 1, 5, 1),
            Margin = new Thickness(5),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Child = new TextBlock
            {
                Text = item.Label,
                FontSize = 10,
                Foreground = new SolidColorBrush(UiColor.FromArgb(255, 255, 255, 255)),
            },
        };
        layer.Children.Add(badge);

        // 删除按钮（实时画面不可删）
        if (item.CanDelete)
        {
            var del = new Button
            {
                Style = (Style)Resources["FlatBase"],
                Width = 24,
                Height = 24,
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(12),
                Background = new SolidColorBrush(UiColor.FromArgb(216, 211, 47, 47)),
                Foreground = new SolidColorBrush(UiColor.FromArgb(255, 255, 255, 255)),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(5),
                Tag = item,
                Content = new FontIcon { Glyph = "\uE74D", FontSize = 10 },
            };
            ToolTipService.SetToolTip(del, "删除这张图片");
            del.Click += RailDelete_Click;
            layer.Children.Add(del);
        }

        var card = new Button
        {
            // 宽高都写死：预览栏宽 200，ScrollViewer 左右各留 10 的内边距 → 卡片 180。
            Width = 180,
            Height = 132,
            HorizontalAlignment = HorizontalAlignment.Center,
            Padding = new Thickness(0),
            Style = (Style)Resources["FlatBase"],
            Background = new SolidColorBrush(UiColor.FromArgb(255, 42, 42, 42)),
            BorderBrush = new SolidColorBrush(UiColor.FromArgb(40, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Stretch,
            Tag = item,
            Content = layer,
        };
        UpdateRailCardSelection(card, selected);
        AutomationProperties.SetName(card, item.Title);
        ToolTipService.SetToolTip(card, item.Title);
        card.Click += RailCard_Click;
        return card;
    }

    private void RailCard_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: CaptureItem item }) SwitchToCapture(item);
    }

    private void RailDelete_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: CaptureItem item }) DeleteCapture(item);
    }

    private void DeleteCapture(CaptureItem item)
    {
        if (item.IsLive || !_captures.Remove(item)) return;
        if (ReferenceEquals(item, _activeCapture)) SwitchToLive();
        else RefreshCaptureViews();
        StatusText.Text = $"已删除 · 剩余 {_captures.Count} 张";
    }

    // ---------- 任务视图（全部画面总览） ----------

    private void BuildTaskView()
    {
        // 用代码生成卡片而不是 DataTemplate+{Binding}：GridView 会复用容器，
        // 绑定到 CaptureItem 计算属性（Visibility）时会串味——照片卡片显示成实时占位符。
        // 代码构建每张卡片，显隐在生成时就定死，不会复用错乱。
        var cards = new List<FrameworkElement>();
        cards.Add(CreateTaskCard(CaptureItem.CreateLive(_liveThumb)));
        foreach (var item in _captures)
            cards.Add(CreateTaskCard(item));
        TaskViewGrid.ItemsSource = cards;
    }

    /// <summary>总览里的一张卡片（代码生成，避免绑定复用串味）。</summary>
    private FrameworkElement CreateTaskCard(CaptureItem item)
    {
        var root = new Grid { HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch };
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var layer = new Grid();

        if (item.IsLive)
        {
            // 底下垫占位符（摄像头还没就绪时才看得到）
            var placeholder = new StackPanel
            {
                Spacing = 6,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
            placeholder.Children.Add(new FontIcon
            {
                Glyph = "\uE722", FontSize = 26,
                Foreground = new SolidColorBrush(UiColor.FromArgb(255, 160, 160, 160)),
                HorizontalAlignment = HorizontalAlignment.Center,
            });
            placeholder.Children.Add(new TextBlock
            {
                Text = "实时画面", FontSize = 12,
                Foreground = new SolidColorBrush(UiColor.FromArgb(255, 160, 160, 160)),
                HorizontalAlignment = HorizontalAlignment.Center,
            });
            layer.Children.Add(placeholder);

            // 总览打开时把主预览播放器短暂挪进卡片，直接播同一个摄像头源。
            // 这是真正的实时画面，零抓帧开销，因此不会再把主预览拖卡。
            if (_isTaskViewOpen)
            {
                var liveHost = new Grid
                {
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    VerticalAlignment = VerticalAlignment.Stretch,
                };
                layer.Children.Add(liveHost);
                MovePreviewPlayerToTaskCard(liveHost);
            }
        }
        else
        {
            layer.Children.Add(new Microsoft.UI.Xaml.Controls.Image
            {
                Source = item.Thumb ?? item.Image,
                Stretch = Stretch.UniformToFill,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch,
            });
        }

        // 序号角标
        layer.Children.Add(new Border
        {
            Background = new SolidColorBrush(UiColor.FromArgb(178, 0, 0, 0)),
            CornerRadius = new CornerRadius(4), Padding = new Thickness(6, 2, 6, 2),
            Margin = new Thickness(6), HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Child = new TextBlock { Text = item.Label, FontSize = 11, Foreground = WhiteBrush },
        });

        // 删除按钮（实时画面不可删）
        if (item.CanDelete)
        {
            var del = new Button
            {
                Style = (Style)Resources["FlatBase"],
                Width = 26, Height = 26, Padding = new Thickness(0),
                CornerRadius = new CornerRadius(13),
                Background = new SolidColorBrush(UiColor.FromArgb(179, 211, 47, 47)),
                Foreground = WhiteBrush,
                HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(6), Tag = item,
                Content = new FontIcon { Glyph = "\uE74D", FontSize = 11 },
            };
            ToolTipService.SetToolTip(del, "删除这张图片");
            del.Click += TaskItemDelete_Click;
            layer.Children.Add(del);
        }

        var border = new Border
        {
            CornerRadius = new CornerRadius(8),
            Background = new SolidColorBrush(UiColor.FromArgb(255, 0x1A, 0x1A, 0x1A)),
            BorderBrush = new SolidColorBrush(UiColor.FromArgb(0x26, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            Child = layer,
        };
        Grid.SetRow(border, 0);
        root.Children.Add(border);

        var title = new TextBlock
        {
            Text = item.Title, FontSize = 12,
            Foreground = new SolidColorBrush(UiColor.FromArgb(255, 0xCC, 0xCC, 0xCC)),
            Margin = new Thickness(4, 6, 4, 0), TextTrimming = TextTrimming.CharacterEllipsis,
        };
        Grid.SetRow(title, 1);
        root.Children.Add(title);

        root.Tag = item;
        return root;
    }

    private void TaskViewGrid_ItemClick(object sender, ItemClickEventArgs e)
    {
        // 拖拽平移结束后的那次 ItemClick 要丢掉
        if (_suppressNextItemClick)
        {
            _suppressNextItemClick = false;
            return;
        }

        // ItemsSource 现在是代码生成的卡片 FrameworkElement，CaptureItem 放在 Tag 上
        var item = (e.ClickedItem as FrameworkElement)?.Tag as CaptureItem;
        if (item is not null) SwitchToCapture(item);
    }

    private void TaskItemDelete_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: CaptureItem item }) DeleteCapture(item);
    }

    private void TaskViewBtn_Click(object sender, RoutedEventArgs e) => OpenTaskView();

    private void TaskViewCloseBtn_Click(object sender, RoutedEventArgs e) => CloseTaskView();

    // ---------- 总览实时卡片：复用主预览播放器 ----------

    private void RememberPreviewPlayerHome()
    {
        if (_previewPlayerHomePanel is not null) return;
        if (PreviewPlayer.Parent is UiPanel panel)
        {
            _previewPlayerHomePanel = panel;
            _previewPlayerHomeIndex = panel.Children.IndexOf(PreviewPlayer);
        }
    }

    private void MovePreviewPlayerToTaskCard(UiPanel host)
    {
        RememberPreviewPlayerHome();
        if (_previewPlayerHomePanel is null) return;

        if (!_previewPlayerInTaskCard)
        {
            _savedPreviewScaleX = PreviewTransform.ScaleX;
            _savedPreviewScaleY = PreviewTransform.ScaleY;
            _savedPreviewTranslateX = PreviewTransform.TranslateX;
            _savedPreviewTranslateY = PreviewTransform.TranslateY;
            _savedPreviewStretch = PreviewPlayer.Stretch;
            _previewPlayerInTaskCard = true;
        }

        // 卡片只按原始比例铺满，不继承主画面的缩放/平移
        PreviewTransform.ScaleX = PreviewTransform.ScaleY = 1;
        PreviewTransform.TranslateX = PreviewTransform.TranslateY = 0;
        PreviewPlayer.Stretch = Stretch.UniformToFill;
        PreviewPlayer.IsHitTestVisible = false;

        if (!_previewSizeHooked)
        {
            _previewSizeHooked = true;
            // 卡片尺寸/窗口变化后重新算一次旋转后的铺满比例
            PreviewPlayer.SizeChanged += (_, _) => ApplyTaskCardPreviewRotation();
        }

        if (PreviewPlayer.Parent is UiPanel oldParent && !ReferenceEquals(oldParent, host))
            oldParent.Children.Remove(PreviewPlayer);
        if (!ReferenceEquals(PreviewPlayer.Parent, host))
            host.Children.Add(PreviewPlayer);

        // 主预览继承了当前旋转角，旋转 90/270 时要放大盖满卡片
        ApplyTaskCardPreviewRotation();
    }

    private void RestorePreviewPlayer()
    {
        if (!_previewPlayerInTaskCard || _previewPlayerHomePanel is null) return;

        if (PreviewPlayer.Parent is UiPanel current && !ReferenceEquals(current, _previewPlayerHomePanel))
            current.Children.Remove(PreviewPlayer);

        PreviewTransform.ScaleX = _savedPreviewScaleX;
        PreviewTransform.ScaleY = _savedPreviewScaleY;
        PreviewTransform.TranslateX = _savedPreviewTranslateX;
        PreviewTransform.TranslateY = _savedPreviewTranslateY;
        PreviewPlayer.Stretch = _savedPreviewStretch;
        PreviewPlayer.IsHitTestVisible = true;

        var index = Math.Clamp(_previewPlayerHomeIndex, 0, _previewPlayerHomePanel.Children.Count);
        if (!ReferenceEquals(PreviewPlayer.Parent, _previewPlayerHomePanel))
            _previewPlayerHomePanel.Children.Insert(index, PreviewPlayer);
        _previewPlayerInTaskCard = false;
    }

    // ---------- 实时画面缩略图：播放器失败时的兜底（只服务右侧预览栏） ----------

    private void EnsureLiveThumbTimer()
    {
        if (_liveThumbTimer is not null) return;
        _liveThumbTimer = DispatcherQueue.CreateTimer();
        // 兜底路径：帧读取器取帧 + 小图编码都在 UI 线程，4fps 足够且不至于拖卡主预览
        _liveThumbTimer.Interval = TimeSpan.FromMilliseconds(250);
        _liveThumbTimer.Tick += LiveThumbTimer_Tick;
    }

    private async void UpdateLiveThumbTimer()
    {
        EnsureLiveThumbTimer();
        // 预览栏的实时卡片默认走第二路播放器（真·实时视频），不需要定时抓帧；
        // 只有播放器起不来（_railLiveFailed）时才退回帧读取器缩略图。
        // 帧读取器不能常驻：它和主预览/第二路播放器抢同一个帧源，反而拖慢预览和拍照管线。
        var needThumb = _previewRailOpen && !_isTaskViewOpen && _railLiveFailed;
        if (needThumb)
        {
            if (_camera.Capture is not null)
                _thumbReaderOk = await _camera.StartThumbReaderAsync();
            if (!_liveThumbTimer!.IsRunning)
                _liveThumbTimer.Start();
        }
        else
        {
            if (_liveThumbTimer!.IsRunning)
                _liveThumbTimer.Stop();
            _camera.StopThumbReader();
        }
    }

    private async void LiveThumbTimer_Tick(DispatcherQueueTimer timer, object args)
    {
        if (_capturingLiveThumb || _camera.Capture is null) return;
        if (_previewRailOpen is false || _isTaskViewOpen) return;
        // 查看已拍照片时预览栏里的实时卡片也继续刷新（纯读帧，不碰拍照管线）
        _capturingLiveThumb = true;
        try
        {
            // 注意：帧读取器 / SoftwareBitmap 有线程亲和性，必须在 UI 线程取帧；
            // 之前丢到 Task.Run 里会直接抛异常，表现为实时卡片只剩占位图标。
            var bytes = await _camera.GetLatestThumbJpegAsync(320);
            if (bytes is null)
            {
                // 帧读取器起不来：只在第一次打底时抓一张静态图，之后保留上一帧。
                if (!_liveThumbHasFrame && !_thumbReaderOk)
                {
                    var stream = await _camera.CaptureFrameAsync();
                    if (stream is null) return;
                    using (stream)
                        await _liveThumb.SetSourceAsync(stream);
                    _liveThumbHasFrame = true;
                }
                return;
            }
            if (_previewRailOpen is false || _isTaskViewOpen) return;

            using var ms = new Windows.Storage.Streams.InMemoryRandomAccessStream();
            var writer = new Windows.Storage.Streams.DataWriter(ms);
            writer.WriteBytes(bytes);
            await writer.StoreAsync();
            await writer.FlushAsync();
            writer.DetachStream();
            writer.Dispose();
            ms.Seek(0);
            await _liveThumb.SetSourceAsync(ms);
            _liveThumbHasFrame = true;
        }
        catch { /* 抓帧失败就保留上一帧，不影响主预览 */ }
        finally { _capturingLiveThumb = false; }
    }

    private void OpenTaskView()
    {
        // 先把界面切出来，再做重建。以前 RefreshCaptureViews() 在前面，
        // 只要卡片重建抛一次异常，整个 Click 事件中道中断，按钮看起来就像"打不开"。
        _isTaskViewOpen = true;
        TaskViewOverlay.Visibility = Visibility.Visible;
        StatusText.Text = "全部画面";

        try
        {
            // CreateTaskCard 要看这个标志决定是否把 PreviewPlayer 移进实时卡片。
            RefreshCaptureViews();
            UpdateLiveThumbTimer();

            // 打开时布局还没跑完，ItemsPanelRoot/ActualHeight 都可能是 0，等两拍再算尺寸
            UpdateTaskViewCenterHeight();
            DispatcherQueue.TryEnqueue(() =>
            {
                UpdateTaskViewCenterHeight();
                UpdateTaskViewItemSize();
                DispatcherQueue.TryEnqueue(UpdateTaskViewItemSize);
            });
        }
        catch (Exception ex)
        {
            StatusText.Text = $"全部画面加载异常：{ex.Message}";
        }
    }

    /// <summary>
    /// 固定布局：每行张数由设置决定（默认三张），从顶部往下排，只纵向滚动。
    /// 显式给 TaskViewCenter 宽度（否则横向测量无限宽、ItemsWrapGrid 不换行），
    /// 并按视口宽度算出每项宽度，让每行刚好铺满。
    /// </summary>
    private void UpdateTaskViewCenterHeight()
    {
        if (TaskViewCenter is null || TaskViewScroller is null) return;

        var width = TaskViewScroller.ActualWidth;
        var viewport = TaskViewScroller.ActualHeight;
        if (viewport <= 0 || width <= 0) return;

        // ScrollViewer 缩放后视口按 ZoomFactor 折算
        var factor = TaskViewScroller.ZoomFactor > 0 ? TaskViewScroller.ZoomFactor : 1;

        TaskViewCenter.MinHeight = Math.Max(0, viewport / factor);
        TaskViewCenter.Width = Math.Max(0, width / factor);
        UpdateTaskViewItemSize();
    }

    /// <summary>按视口宽度和设置的行列数算每项尺寸，让每行正好铺满。</summary>
    private void UpdateTaskViewItemSize()
    {
        if (TaskViewGrid.ItemsPanelRoot is not ItemsWrapGrid wrap) return;
        var width = TaskViewScroller.ActualWidth;
        if (width <= 0) return;

        var columns = Math.Clamp(_taskViewColumns, 2, 5);
        wrap.MaximumRowsOrColumns = columns;

        // 可用宽度 = 视口宽 - GridView 左右 Padding(34*2) - 每项 Margin(7*2)*列数
        var usable = Math.Max(columns * 120, width - 68 - 14 * 2 * columns);
        wrap.ItemWidth = Math.Max(120, usable / columns);
        wrap.ItemHeight = Math.Max(120, wrap.ItemWidth * 0.78);
    }

    private void TaskViewGrid_SizeChanged(object sender, SizeChangedEventArgs e)
        => UpdateTaskViewItemSize();

    private void TaskViewScroller_SizeChanged(object sender, SizeChangedEventArgs e)
        => UpdateTaskViewCenterHeight();

    private void CloseTaskView()
    {
        if (!_isTaskViewOpen) return;
        _isTaskViewOpen = false;
        TaskViewOverlay.Visibility = Visibility.Collapsed;
        RestorePreviewPlayer();
        UpdateLiveThumbTimer();
    }

    private async void ImportBtn_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FileOpenPicker();
            picker.FileTypeFilter.Add(".jpg");
            picker.FileTypeFilter.Add(".jpeg");
            picker.FileTypeFilter.Add(".png");
            picker.FileTypeFilter.Add(".bmp");

            var hwnd = Microsoft.UI.Win32Interop.GetWindowFromWindowId(App.MainWin!.AppWindow.Id);
            WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);

            var files = await picker.PickMultipleFilesAsync();
            foreach (var file in files)
            {
                using var stream = await file.OpenAsync(FileAccessMode.Read);
                var bitmap = new BitmapImage();
                await bitmap.SetSourceAsync(stream);

                stream.Seek(0);
                using var buffer = new MemoryStream();
                await stream.AsStreamForRead().CopyToAsync(buffer);
                _captures.Add(new CaptureItem { Image = bitmap, PngBytes = buffer.ToArray() });
            }

            if (files.Count > 0)
            {
                RefreshCaptureViews();
                // 导入后直接切到最后一张，用户能立刻看到结果
                SwitchToCapture(_captures[^1]);
                StatusText.Text = $"已导入 {files.Count} 张图片";
            }
        }
        catch (Exception ex) { StatusText.Text = $"导入失败：{ex.Message}"; }
        finally
        {
            // 文件选择器是独立顶层窗口，关闭后会把无边框全屏的最大化状态带回窗口模式，
            // 这里重新铺满一次，避免导入完窗口突然变小。
            App.MainWin?.ReassertFullScreen();
        }
    }

    private bool _freezeBusy;

    private async void FreezeBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_freezeBusy) return;

        // 已冻结（或正在看历史图片）：回到实时画面。单独 try/catch，
        // 以前和“锁定”共用一个 catch，解锁时出任何异常都会被报成“锁定失败”，提示驴唇不对马嘴。
        if (_isFrozen || _activeCapture is not null)
        {
            try { SwitchToLive(); }
            catch (Exception ex) { StatusText.Text = $"解除锁定失败：{ex.Message}"; }
            return;
        }

        // 点下去立刻切到激活态（图标变主题色、文字变“解锁”），不等抓帧完成——
        // 按钮先有反应，抓帧慢几帧也不会像“点了没动静”；真失败了再回滚。
        _freezeBusy = true;
        _isFrozen = true;
        SetFreezeLabel("解锁");
        StatusText.Text = "正在锁定…";
        try
        {
            // 回到最初的原厂拍照管线：全分辨率抓一帧，延迟最低；
            // 拍照管线在个别设备上失败时，CameraService 内部会退回预览抓帧。
            var stream = await _camera.CaptureFrameAsync();
            var bitmap = new BitmapImage();
            await bitmap.SetSourceAsync(stream);
            FrozenImage.Source = bitmap;
            FrozenImage.Visibility = Visibility.Visible;
            StatusText.Text = "已锁定画面";
        }
        catch (Exception ex)
        {
            _isFrozen = false;
            SetFreezeLabel("锁定");
            StatusText.Text = $"锁定失败：{ex.Message}";
        }
        finally { _freezeBusy = false; }
    }

    private async void ScreenshotBtn_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            float cw = (float)InkSurface.ActualWidth;
            float ch = (float)InkSurface.ActualHeight;
            if (cw <= 0 || ch <= 0) return;

            const float q = 2f;
            using var output = new Bitmap((int)(cw * q), (int)(ch * q), PixelFormat.Format32bppArgb);
            using var g = Graphics.FromImage(output);
            g.SmoothingMode = SmoothingMode.HighQuality;
            g.Clear(System.Drawing.Color.Black);

            var frame = await _camera.CaptureFrameAsync();
            using var frameStream = frame.AsStreamForRead();
            using var frameBitmap = new Bitmap(frameStream);
            float scale = (float)(_zoom / 100.0);
            float tx = (float)(InkTransform?.TranslateX ?? 0);
            float ty = (float)(InkTransform?.TranslateY ?? 0);

            float fit = Math.Min(cw / frameBitmap.Width, ch / frameBitmap.Height);
            float baseW = frameBitmap.Width * fit, baseH = frameBitmap.Height * fit;
            float dw = baseW * scale, dh = baseH * scale;
            float dx = (cw - baseW) / 2 + tx;
            float dy = (ch - baseH) / 2 + ty;
            g.DrawImage(frameBitmap, new RectangleF(dx * q, dy * q, dw * q, dh * q));

            float ccx = cw / 2, ccy = ch / 2;
            foreach (var stroke in CurrentInkStore)
            {
                if (stroke.Points.Count == 0) continue;
                var c = stroke.Color;
                float width = Math.Max(1f, (float)(stroke.Width * q * scale));
                using var pen = new Pen(System.Drawing.Color.FromArgb(c.A, c.R, c.G, c.B), width)
                {
                    StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round
                };
                var mapped = stroke.Points.Select(p => new PointF(
                    (float)((ccx + (p.X - ccx) * scale + tx) * q),
                    (float)((ccy + (p.Y - ccy) * scale + ty) * q))).ToArray();
                if (mapped.Length == 1)
                    g.DrawEllipse(pen, mapped[0].X - width / 2, mapped[0].Y - width / 2, width, width);
                else
                    g.DrawLines(pen, mapped);
            }

            // 画面被旋转过的话，导出的图也跟着转，否则存下来和图面上看到的不一致
            if (_rotation != 0)
            {
                output.RotateFlip(_rotation switch
                {
                    90 => RotateFlipType.Rotate90FlipNone,
                    180 => RotateFlipType.Rotate180FlipNone,
                    _ => RotateFlipType.Rotate270FlipNone,
                });
            }

            var folder = await CameraService.GetSaveFolderAsync();
            var file = await folder.CreateFileAsync(
                $"展台_{DateTime.Now:yyyyMMdd_HHmmss}.png", CreationCollisionOption.GenerateUniqueName);
            using (var fs = await file.OpenAsync(FileAccessMode.ReadWrite))
            using (var ns = fs.AsStreamForWrite())
                output.Save(ns, ImageFormat.Png);

            StatusText.Text = $"截图已保存：{file.Name}";
        }
        catch (Exception ex) { StatusText.Text = $"保存失败：{ex.Message}"; }
    }

    // ---------- 右侧工具 ----------

    private void UndoBtn_Click(object sender, RoutedEventArgs e)
    {
        var store = CurrentInkStore;
        if (store.Count == 0)
        {
            StatusText.Text = "没有可撤销的笔画";
            return;
        }

        // 记住被撤掉的那一笔（连同它原来的位置），还原时原位插回去
        var index = store.Count - 1;
        var stroke = store[index];
        RemoveStroke(store, index);
        _redo.Add((store, index, stroke));

        StatusText.Text = "已撤销上一笔";
    }

    private void RedoBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_redo.Count == 0)
        {
            StatusText.Text = "没有可还原的笔画";
            return;
        }

        var (store, index, stroke) = _redo[^1];
        _redo.RemoveAt(_redo.Count - 1);

        // 换了画面就不能把别的画面的笔画塞回来
        if (!ReferenceEquals(store, CurrentInkStore))
        {
            _redo.Clear();
            StatusText.Text = "已切换画面，无法还原";
            return;
        }

        var at = Math.Clamp(index, 0, store.Count);
        store.Insert(at, stroke);
        stroke.Visual = CreateInkVisual(stroke);
        InkSurface.Children.Add(stroke.Visual);

        StatusText.Text = "已还原";
    }

    /// <summary>清空当前画面的批注（撤销/还原记录一并清掉）。橡皮菜单里的滑动清屏到位后调用。</summary>
    private void ClearCurrentInk()
    {
        CancelPointerInteractions();
        CurrentInkStore.Clear();
        _history.Clear();
        _redo.Clear();
        InkSurface.Children.Clear();
    }

    // ---------- 旋转 / 复位 ----------

    /// <summary>当前画面旋转角度（0/90/180/270），三个图层必须同步转。</summary>
    private int _rotation;

    /// <summary>右旋 90°（顺时针）。</summary>
    private void RotateRightBtn_Click(object sender, RoutedEventArgs e)
    {
        _rotation = (_rotation + 90) % 360;
        ApplyRotation();
        StatusText.Text = $"画面已右旋 90°（累计 {_rotation}°）";
    }

    /// <summary>左旋 90°（逆时针）。</summary>
    private void RotateLeftBtn_Click(object sender, RoutedEventArgs e)
    {
        _rotation = (_rotation - 90 + 360) % 360;
        ApplyRotation();
        StatusText.Text = $"画面已左旋 90°（累计 {_rotation}°）";
    }

    private void ApplyRotation()
    {
        // RenderTransformOrigin 都是 0.5,0.5，绕画面中心转
        if (PreviewTransform is not null) PreviewTransform.Rotation = _rotation;
        if (FrozenTransform is not null) FrozenTransform.Rotation = _rotation;
        if (InkTransform is not null) InkTransform.Rotation = _rotation;
        // 实时卡片跟随主画面旋转；照片缩略图按各自拍摄时的方向定格，不动
        ApplyLiveRailRotation();
        ApplyTaskCardPreviewRotation();
    }

    // ---------- 画面效果：黑白 / 镜像 / 锐化 / 文档增强 ----------

    /// <summary>
    /// 统一设置三个图层的缩放。镜像就是给 ScaleX 加负号——实时画面、拍照图、批注层
    /// 一起左右翻转。因为坐标换算走 TransformToVisual（见 ToInkContentPoint），
    /// 负号会被自动算进去，镜像状态下书写的笔迹仍然落在手指/鼠标位置。
    /// </summary>
    private void ApplyScale(double scale)
    {
        var sx = _mirrored ? -scale : scale;
        if (PreviewTransform is not null) { PreviewTransform.ScaleX = sx; PreviewTransform.ScaleY = scale; }
        if (FrozenTransform is not null) { FrozenTransform.ScaleX = sx; FrozenTransform.ScaleY = scale; }
        if (InkTransform is not null) { InkTransform.ScaleX = sx; InkTransform.ScaleY = scale; }
    }

    private void MirrorBtn_Click(object sender, RoutedEventArgs e)
    {
        _mirrored = !_mirrored;
        ApplyScale(_zoom / 100.0);
        ApplicationData.Current.LocalSettings.Values["FxMirror"] = _mirrored;
        RefreshFxButtons();
        StatusText.Text = _mirrored ? "画面已镜像（左右翻转）" : "画面已取消镜像";
    }

    private void BlackWhiteBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_activeCapture is null)
        {
            StatusText.Text = "黑白仅对拍照/导入的画面生效";
            return;
        }
        _fxBlackWhite = !_fxBlackWhite;
        ApplicationData.Current.LocalSettings.Values["FxBlackWhite"] = _fxBlackWhite;
        RefreshFxButtons();
        StatusText.Text = _fxBlackWhite ? "正在开启黑白…" : "正在关闭黑白…";
        _ = ApplyFxToCurrentCapture(reportStatus: true);
    }

    private void SharpenBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_activeCapture is null)
        {
            StatusText.Text = "锐化仅对拍照/导入的画面生效";
            return;
        }
        _fxSharpen = !_fxSharpen;
        ApplicationData.Current.LocalSettings.Values["FxSharpen"] = _fxSharpen;
        RefreshFxButtons();
        StatusText.Text = _fxSharpen ? "正在开启锐化…" : "正在关闭锐化…";
        _ = ApplyFxToCurrentCapture(reportStatus: true);
    }

    private void DocumentEnhanceBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_activeCapture is null)
        {
            StatusText.Text = "增强仅对拍照/导入的画面生效";
            return;
        }
        _fxDocumentEnhance = !_fxDocumentEnhance;
        ApplicationData.Current.LocalSettings.Values["FxDocumentEnhance"] = _fxDocumentEnhance;
        RefreshFxButtons();
        StatusText.Text = _fxDocumentEnhance ? "正在开启文档增强…" : "正在关闭文档增强…";
        _ = ApplyFxToCurrentCapture(reportStatus: true);
    }

    /// <summary>
    /// 按当前黑白/锐化/增强开关，用原图字节重新生成主画面的 FrozenImage.Source。
    /// 缩略图/任务视图仍用 CaptureItem.Image 原图，不受影响。
    /// reportStatus=true 时把处理结果写到状态栏，方便确认滤镜是否真的生效。
    /// </summary>
    private async Task ApplyFxToCurrentCapture(bool reportStatus = false)
    {
        var version = ++_fxApplyVersion;
        var item = _activeCapture;
        if (item is null || item.IsLive)
        {
            if (FrozenImage is not null) FrozenImage.Source = null;
            return;
        }

        // 先快照开关：await 期间用户可能又点了另一个效果。
        bool bw = _fxBlackWhite;
        bool sharp = _fxSharpen;
        bool doc = _fxDocumentEnhance;

        if (!bw && !sharp && !doc)
        {
            if (version == _fxApplyVersion && ReferenceEquals(_activeCapture, item))
                FrozenImage.Source = item.Image;
            if (reportStatus) StatusText.Text = "画面效果已全部关闭";
            return;
        }

        var processed = await PictureFxService.ProcessAsync(item.PngBytes, bw, sharp, _sharpenAmount, doc);

        // 只有最后一次请求、且仍是同一个画面，才允许写回，避免旧结果覆盖新结果。
        if (version != _fxApplyVersion || !ReferenceEquals(_activeCapture, item)) return;

        if (processed is null)
        {
            FrozenImage.Source = item.Image;
            if (reportStatus) StatusText.Text = "画面效果处理失败，已显示原图";
            return;
        }

        FrozenImage.Source = processed;
        if (reportStatus)
        {
            var names = new List<string>();
            if (bw) names.Add("黑白");
            if (sharp) names.Add("锐化");
            if (doc) names.Add("增强");
            StatusText.Text = $"已应用：{string.Join(" + ", names)}";
        }
    }

    /// <summary>点击侧栏"更多"：在按钮内侧弹出横向画面功能浮层；再点一次收起。</summary>
    private void MoreFxBtn_Click(object sender, RoutedEventArgs e)
    {
        if (FxOptionsPanel is null || sender is not Button anchor) return;

        if (IsPanelOpen(FxOptionsPanel))
        {
            HidePanel(FxOptionsPanel);
            return;
        }

        CancelClosingAnimation(FxOptionsPanel);
        RefreshFxButtons();
        FxOptionsPanel.Opacity = 0;
        FxPanelTransform.ScaleX = FxPanelTransform.ScaleY = 1;
        FxPanelTransform.TranslateY = 8;
        FxOptionsPanel.Visibility = Visibility.Visible;
        FxOptionsPanel.UpdateLayout();

        var w = FxOptionsPanel.ActualWidth > 0 ? FxOptionsPanel.ActualWidth : 176d;
        var h = FxOptionsPanel.ActualHeight > 0 ? FxOptionsPanel.ActualHeight : 66d;
        var pos = anchor.TransformToVisual(RootGrid).TransformPoint(new WinPoint(0, 0));
        var rootW = RootGrid.ActualWidth;

        // 左侧栏按钮：浮层往右弹；右侧栏按钮：往左弹（都不越界）
        var centerX = pos.X + anchor.ActualWidth / 2;
        double left = centerX < rootW / 2 ? pos.X + anchor.ActualWidth + 6 : pos.X - w - 6;
        left = Math.Clamp(left, 8, Math.Max(8, rootW - w - 8));
        var top = Math.Clamp(pos.Y + (anchor.ActualHeight - h) / 2, 8, Math.Max(8, RootGrid.ActualHeight - h - 8));
        Canvas.SetLeft(FxOptionsPanel, left);
        Canvas.SetTop(FxOptionsPanel, top);
        AnimatePanelIn(FxOptionsPanel, FxPanelTransform);
    }

    /// <summary>
    /// "更多"浮层里效果按钮的状态同步：图标/文字变色表示激活（不加背景块）；
    /// 实时画面不支持黑白/锐化/增强（视频纹理抓不到会整片变黑），这三个按钮在实时画面下隐藏。
    /// </summary>
    private void RefreshFxButtons()
    {
        var bw = _fxBlackWhite;
        var sharp = _fxSharpen;
        var isLive = _activeCapture is null;

        SetFxButtonState(FxBlackWhiteBtn, bw, visible: !isLive);
        SetFxButtonState(FxMirrorBtn, _mirrored, visible: true);
        SetFxButtonState(FxSharpenBtn, sharp, visible: !isLive);
        SetFxButtonState(FxDocEnhanceBtn, _fxDocumentEnhance, visible: !isLive);
    }

    private void SetFxButtonState(Button? btn, bool on, bool visible)
    {
        if (btn is null) return;
        btn.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        // 激活态只改前景色，背景保持透明。
        // 必须把 TextBlock/FontIcon/PathIcon 也刷一遍：ApplyTheme 会给它们写局部 Foreground，
        // 只改 Button.Foreground 时局部值会盖住继承值，导致高亮状态看不见。
        var fg = on ? _accentBrush.Color : _fxIdleBrush.Color;
        btn.Background = TransparentBrush;
        btn.Foreground = new SolidColorBrush(fg);
        SetDescendantForeground(btn, fg, fg);
    }

    /// <summary>复位：缩放回 100%、平移归零、旋转归零。</summary>
    private void ResetViewBtn_Click(object sender, RoutedEventArgs e)
    {
        // 复位也要结束所有指针交互：否则「复位 → 切换画面 → 再选笔」时
        // 上一次没抬起的指针会把平移状态带进画笔模式。
        CancelPointerInteractions();

        _zoom = 100;
        _rotation = 0;
        _mirrored = false;

        foreach (var t in new[] { PreviewTransform, FrozenTransform, InkTransform })
        {
            if (t is null) continue;
            t.ScaleX = 1;
            t.ScaleY = 1;
            t.TranslateX = 0;
            t.TranslateY = 0;
            t.Rotation = 0;
        }
        // 旋转归零后实时卡片也要摘掉旋转（照片缩略图保持拍摄时方向，不受影响）
        ApplyLiveRailRotation();

        // 复位同时关闭画面效果，回到原始状态
        _fxBlackWhite = false;
        _fxSharpen = false;
        _fxDocumentEnhance = false;
        _ = ApplyFxToCurrentCapture();
        var fxSettings = ApplicationData.Current.LocalSettings.Values;
        fxSettings["FxBlackWhite"] = false;
        fxSettings["FxSharpen"] = false;
        fxSettings["FxDocumentEnhance"] = false;
        fxSettings["FxMirror"] = false;
        RefreshFxButtons();

        StatusText.Text = "已复位：缩放 100% · 位置居中 · 未旋转";
    }


    private void ZoomInBtn_Click(object sender, RoutedEventArgs e) => SetZoom(_zoom + 25);
    private void ZoomOutBtn_Click(object sender, RoutedEventArgs e) => SetZoom(_zoom - 25);

    /// <summary>
    /// 设置缩放，并可选地以某个视口坐标点为锚点（保持该点下的画面内容不动）。
    /// </summary>
    /// <param name="anchor">
    /// 视口坐标（相对 InputSurface 左上角，单位 DIP）：双指捏合时传两指中点，
    /// 滚轮时传鼠标位置。传 null 表示绕画面当前中心缩放（按钮/快捷键用）。
    /// </param>
    private void SetZoom(double value, WinPoint? anchor = null, bool updateStatus = true)
    {
        if (PreviewTransform is null || FrozenTransform is null || InkTransform is null) return;

        var oldZoom = _zoom;
        _zoom = Math.Clamp(value, 50, 400);
        var oldScale = oldZoom / 100.0;
        var scale = _zoom / 100.0;

        // 画面坐标关系（CompositeTransform 依次做缩放、旋转、平移，RenderTransformOrigin=0.5,0.5）：
        //   屏幕位置 = 中心 c + 平移 T + R·S·(内容坐标 - c)
        // 缩放倍率 k = scale / oldScale 时，要让锚点 p 下的内容保持不动，解出新的平移量：
        //   T' = k·T + (1 - k)·(p - c)
        // 均匀缩放与旋转可交换，镜像只是把 ScaleX 变号（新旧比值仍是 k），所以旋转 90/180/270°、
        // 镜像状态下这个式子同样精确成立。
        // 注意 p 必须是“视口坐标”，不能换算成批注层内容坐标；以前用内容坐标去乘 (oldScale - scale)，
        // 漏了已有平移 T 与 1/oldScale，旋转/镜像时方向也不对，而且每个 Delta 的误差逐帧累积，
        // 这正是捏合缩放时中心慢慢漂移的原因。
        if (anchor is not null && Math.Abs(scale - oldScale) > 1e-6)
        {
            var cx = InputSurface.ActualWidth / 2;
            var cy = InputSurface.ActualHeight / 2;
            var k = scale / oldScale;
            var tx = InkTransform.TranslateX;
            var ty = InkTransform.TranslateY;
            SetPan(
                k * tx + (1 - k) * (anchor.Value.X - cx),
                k * ty + (1 - k) * (anchor.Value.Y - cy));
        }

        ApplyScale(scale);

        if (updateStatus) StatusText.Text = $"缩放 {_zoom:0}%";
    }

    /// <summary>把三个图层的平移量同步设成同一个值（视口坐标 / DIP）。</summary>
    private void SetPan(double tx, double ty)
    {
        if (PreviewTransform is not null)
        {
            PreviewTransform.TranslateX = tx;
            PreviewTransform.TranslateY = ty;
        }
        if (FrozenTransform is not null)
        {
            FrozenTransform.TranslateX = tx;
            FrozenTransform.TranslateY = ty;
        }
        if (InkTransform is not null)
        {
            InkTransform.TranslateX = tx;
            InkTransform.TranslateY = ty;
        }
    }

    private void ApplyPan(double dx, double dy)
    {
        if (PreviewTransform is not null)
        {
            PreviewTransform.TranslateX += dx;
            PreviewTransform.TranslateY += dy;
        }
        if (FrozenTransform is not null)
        {
            FrozenTransform.TranslateX += dx;
            FrozenTransform.TranslateY += dy;
        }
        if (InkTransform is not null)
        {
            InkTransform.TranslateX += dx;
            InkTransform.TranslateY += dy;
        }
    }

    /// <summary>
    /// 把手势事件里的坐标（相对窗口/应用根内容）换算成 InputSurface 的视口坐标。
    /// ManipulationDelta 的 Position 是应用根坐标系里的点，不是相对控件本身；
    /// InputSurface 目前铺满整个窗口、偏移为 0，换算结果基本就是原值，
    /// 这样写是为了窗口布局以后加了顶部/侧边栏也不会错位。
    /// </summary>
    private WinPoint ToViewportPoint(WinPoint rootPoint)
    {
        try
        {
            var inv = InputSurface.TransformToVisual(null).Inverse;
            if (inv is not null) return inv.TransformPoint(rootPoint);
        }
        catch { }
        return rootPoint;
    }

    private void InkSurface_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (_toolMode != ToolMode.Select) return;

        var point = e.GetCurrentPoint(InputSurface);
        var delta = point.Properties.MouseWheelDelta;
        if (delta == 0) return;

        // 以鼠标所在的视口位置为锚点缩放（黑色区域也生效）；SetZoom 内部自己换算锚点平移。
        SetZoom(_zoom + delta / 120.0 * 25, point.Position);
        e.Handled = true;
    }

    private void InkSurface_ManipulationDelta(object sender, ManipulationDeltaRoutedEventArgs e)
    {
        // 只有「选择/箭头」工具才动画面。画笔/橡皮模式下系统手势已关闭
        // （见 SetTool 里的 ManipulationMode），这里再加一道保险：
        // 绝不允许一边画一边平移 —— 这正是「箭头和笔状态叠加」的根因。
        if (_toolMode != ToolMode.Select) return;

        // 系统这一步变换的语义 = 先把旧画面平移 Δ，再以「当前两指中点」e.Position 为中心缩放 k。
        // 所以必须先平移、再以平移后的中点缩放；反过来（先缩放再平移）会多出 (k-1)·Δ 的偏差，
        // 捏合同时移动手指时画面就会打滑，缩放中心也跟着跑偏。
        var dx = e.Delta.Translation.X;
        var dy = e.Delta.Translation.Y;
        if (Math.Abs(dx) + Math.Abs(dy) > 0.001)
            ApplyPan(dx, dy);

        var scale = e.Delta.Scale;
        if (scale > 0 && Math.Abs(scale - 1.0) > 0.0001)
            SetZoom(_zoom * scale, ToViewportPoint(e.Position), updateStatus: false);

        StatusText.Text = $"缩放 {_zoom:0}%";
        e.Handled = true;
    }

    private void MoreBtn_Click(object sender, RoutedEventArgs e)
        => StatusText.Text = "更多功能：旋转/设备切换可通过展台设置实现";

    private void ExpandBtn_Click(object sender, RoutedEventArgs e)
    {
        _sidePanelVisible = !_sidePanelVisible;
        UpdateSidePanelVisibility();
    }

    private void SideCollapseBtn_Click(object sender, RoutedEventArgs e)
    {
        // 拖动把手后松手也会触发 Click，别把"移动位置"误当成"收起/展开"
        if (_handleMoved) { _handleMoved = false; return; }

        _sidePanelVisible = !_sidePanelVisible;
        UpdateSidePanelVisibility();
    }

    // ---------- 收起把手：拖动上下移动侧栏位置 ----------

    private void CollapseHandle_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (sender is not Button btn) return;
        _dragHandleBtn = btn;
        _dragHandleTransform = GetHandleTransform(btn);
        _dragStartPoint = e.GetCurrentPoint(this).Position;
        _dragStartOffsetY = _dragHandleTransform.Y;
        _handleDragging = true;
        _handleMoved = false;
        try { btn.CapturePointer(e.Pointer); } catch { }
        e.Handled = true;
    }

    private void CollapseHandle_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_handleDragging || _dragHandleTransform is null || _dragHandleBtn is null) return;

        var p = e.GetCurrentPoint(this).Position;
        var dy = p.Y - _dragStartPoint.Y;
        if (Math.Abs(dy) < 4) return;   // 轻微抖动不算拖动

        _handleMoved = true;
        ApplyHandleOffset(_dragHandleBtn, _dragStartOffsetY + dy);
        e.Handled = true;
    }

    private void CollapseHandle_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_handleDragging) return;
        _handleDragging = false;

        if (_dragHandleBtn is not null)
        {
            try { _dragHandleBtn.ReleasePointerCapture(e.Pointer); } catch { }

            // PointerMoved 可能被 Button 内部吞掉，这里用起止点再兜底判定一次：
            // 位移超过 4px 就算拖动，把位置正式定下来并抑制随后的 Click。
            var end = e.GetCurrentPoint(this).Position;
            var dy = end.Y - _dragStartPoint.Y;
            if (Math.Abs(dy) >= 4)
            {
                _handleMoved = true;
                ApplyHandleOffset(_dragHandleBtn, _dragStartOffsetY + dy);
            }

            // 记住位置（左右同步同一高度），下次启动恢复
            var appliedY = _dragHandleTransform?.Y ?? 0;
            _leftHandleDesiredY = appliedY;
            _sideHandleDesiredY = appliedY;
            ApplicationData.Current.LocalSettings.Values["LeftDockOffsetY"] = appliedY;
            ApplicationData.Current.LocalSettings.Values["SideDockOffsetY"] = appliedY;

            // 没拖动过＝点击：切换收起/展开。不走 Click 事件，避免和拖动打架。
            // 箭头是独立元素，展开/收起只隐藏工具面板，箭头位置完全不动。
            if (!_handleMoved)
            {
                _sidePanelVisible = !_sidePanelVisible;
                UpdateSidePanelVisibility();
            }
        }
        _dragHandleBtn = null;
        _dragHandleTransform = null;
        _handleMoved = false;
        e.Handled = true;
    }

    private bool IsLeftHandle(Button btn) => ReferenceEquals(btn, LeftCollapseBtn);

    private FrameworkElement GetHandleDock(Button btn) => IsLeftHandle(btn) ? LeftHandleDock : SideHandleDock;

    private FrameworkElement GetToolDock(Button btn) => IsLeftHandle(btn) ? LeftDock : SideDock;

    private TranslateTransform GetHandleTransform(Button btn)
        => IsLeftHandle(btn) ? LeftHandleTransform : SideHandleTransform;

    private TranslateTransform GetToolDockTransform(Button btn)
        => IsLeftHandle(btn) ? LeftDockTransform : SideDockTransform;

    /// <summary>
    /// 拖动范围限制：竖条本身必须在屏幕内；展开时工具面板还要完整留在屏幕上方。
    /// 返回的是“可保存到本地的把手 Y 偏移”，工具面板位置由它反推。
    /// </summary>
    private double ClampHandleOffset(Button btn, double desired)
    {
        var handleH = GetHandleDock(btn).ActualHeight;
        if (handleH <= 0) handleH = 56;

        var viewport = ActualHeight > 0 ? ActualHeight : 720;
        var half = Math.Max(0, (viewport - handleH) / 2);
        var min = -half + 20;
        var max = half - 20;

        // 收起时 dock.ActualHeight 为 0，但仍按完整面板高度预留空间：
        // 这样即使先收起再拖到很高，展开时也无需下移箭头来躲避屏幕边缘。
        var dockH = GetToolDock(btn).ActualHeight;
        if (dockH <= 0) dockH = 420;
        min += dockH;

        if (min > max) min = max;
        return Math.Clamp(desired, min, max);
    }

    /// <summary>
    /// 应用把手偏移。工具面板停在竖条上方：面板底边对着竖条顶边，
    /// 这样点击展开/收起时箭头不会被工具面板顶走，也不会被盖住。
    /// 左右两侧高度同步：拖任意一边，两侧把手和工具面板都用同一个 Y。
    /// </summary>
    private void ApplyHandleOffset(Button btn, double desired)
    {
        var handleDock = GetHandleDock(btn);
        var toolDock = GetToolDock(btn);
        // 可见性刚变过时必须先跑布局，否则 ActualHeight 还是旧值，
        // 面板会按"拍照/锁定还在"的高度摆位，和非实时画面实际高度对不上，看起来像断裂。
        handleDock.UpdateLayout();
        toolDock.UpdateLayout();

        var y = ClampHandleOffset(btn, desired);
        ApplyDockOffset(LeftCollapseBtn, y);
        ApplyDockOffset(SideCollapseBtn, y);
    }

    /// <summary>把某一侧的把手竖条和工具面板摆到指定 Y（工具面板底边贴竖条顶边）。</summary>
    private void ApplyDockOffset(Button btn, double y)
    {
        var handleDock = GetHandleDock(btn);
        var toolDock = GetToolDock(btn);
        var handleH = handleDock.ActualHeight;
        if (handleH <= 0) handleH = 56;

        GetHandleTransform(btn).Y = y;

        // 工具面板底边要贴着竖条顶边：面板中心 = 竖条顶边 - 面板半高。
        var handleTopOffset = y - handleH / 2;
        var dockH = toolDock.ActualHeight;
        if (dockH <= 0) dockH = 420;
        GetToolDockTransform(btn).Y = handleTopOffset - dockH / 2;
    }

    /// <summary>
    /// 用“期望位置”重新计算两侧工具面板的位置。切换实时/非实时画面会隐藏/显示
    /// 拍照、锁定按钮，面板高度变了，必须重算才能让面板底边继续贴着把手顶边。
    /// </summary>
    private void ReapplyHandleLayout()
    {
        if (!IsLoaded) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_leftHandleDesiredY is double ly)
                ApplyHandleOffset(LeftCollapseBtn, ly);
            if (_sideHandleDesiredY is double sy)
                ApplyHandleOffset(SideCollapseBtn, sy);
        });
    }

    private void RootGrid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        ReapplyHandleLayout();
        UpdatePreviewRailHeight();
    }

    /// <summary>
    /// 画面菜单（右侧预览栏）固定为屏幕高度的 2/3，并且贴底。
    /// 老师站在电子白板前不用抬手够屏幕顶部，最上面一张也能点到。
    /// </summary>
    private void UpdatePreviewRailHeight()
    {
        if (PreviewRail is null) return;
        var viewport = RootGrid.ActualHeight;
        if (viewport <= 0) return;
        PreviewRail.Height = Math.Clamp(viewport * 2.0 / 3.0, 320, viewport - 96);
    }

    /// <summary>
    /// 统一裁决左右侧边栏显隐（左右完全一致，同一开关一起收/展）：
    /// 右侧停靠区在预览栏展开时整体隐藏（否则会压在预览栏上）；
    /// 左侧停靠区不受预览栏影响，始终保留。
    /// 箭头方向：右侧栏展开时指右（往右收），收起后指左（往左展）；
    /// 左侧栏完全镜像——展开时指左，收起后指右。
    /// </summary>
    private void UpdateSidePanelVisibility()
    {
        var railOpen = _previewRailOpen;
        var rightAvailable = !railOpen;

        // 工具面板只在展开态存在；把手竖条始终存在（预览栏展开时右侧整体让位）。
        // 内层 StackPanel 常驻可见，显隐统一由外层 Dock 的滑出/滑入 + 淡入淡出动画控制。
        SidePanel.Visibility = Visibility.Visible;
        LeftSidePanel.Visibility = Visibility.Visible;
        SideHandleDock.Visibility = rightAvailable ? Visibility.Visible : Visibility.Collapsed;
        LeftHandleDock.Visibility = Visibility.Visible;

        var gen = ++_dockAnimGen;
        AnimateDockVisibility(SideDock, SideDockTransform, 52, _sidePanelVisible && rightAvailable, gen);
        AnimateDockVisibility(LeftDock, LeftDockTransform, -52, _sidePanelVisible, gen);

        // 箭头指向"点它会往哪边展开"：展开态指外（收起方向），收起态指内（展开方向）。
        // 用 ‹ › 字符而非 MDL2 FontIcon：FontIcon 在此按钮上会莫名停止绘制（只剩背景块）。
        SideCollapseIcon.Text = _sidePanelVisible ? "›" : "‹";
        LeftCollapseIcon.Text = _sidePanelVisible ? "‹" : "›";

        StyleCollapseHandle(SideHandlePlate, SideCollapseIcon, _sidePanelVisible);
        StyleCollapseHandle(LeftHandlePlate, LeftCollapseIcon, _sidePanelVisible);

        var tip = _sidePanelVisible ? "收起侧边栏" : "展开侧边栏";
        ToolTipService.SetToolTip(SideCollapseBtn, tip);
        ToolTipService.SetToolTip(LeftCollapseBtn, tip);

        UpdateDockCorners();
        ReapplyHandleLayout();
    }

    private int _dockAnimGen;
    private readonly Dictionary<FrameworkElement, Storyboard> _dockAnimations = new();

    /// <summary>
    /// 侧边栏 Dock 展开/收起动画：朝屏幕外侧滑出（右侧向右、左侧向左）同时淡出，展开反向滑入。
    /// 连续快点时从当前进度接着播，播完才真正切 Collapsed。
    /// </summary>
    private void AnimateDockVisibility(Border dock, TranslateTransform t, double hiddenX, bool show, int gen)
    {
        if (dock is null || t is null) return;

        var wasAnimating = _dockAnimations.TryGetValue(dock, out var prev);
        var curOpacity = dock.Opacity;
        var curX = t.X;

        if (wasAnimating)
        {
            _dockAnimations.Remove(dock);
            try { prev!.Stop(); } catch { }
        }

        if (show)
        {
            if (!wasAnimating && dock.Visibility == Visibility.Visible
                && curOpacity >= 0.99 && Math.Abs(curX) < 0.01) return;
            var fromCollapsed = dock.Visibility != Visibility.Visible || curOpacity < 0.01;
            dock.Visibility = Visibility.Visible;
            if (fromCollapsed) { curOpacity = 0; curX = hiddenX; }
        }
        else if (!wasAnimating && dock.Visibility != Visibility.Visible)
        {
            return;
        }

        dock.Visibility = Visibility.Visible;
        dock.Opacity = curOpacity;
        t.X = curX;

        var duration = TimeSpan.FromMilliseconds(160);
        var ease = new CubicEase { EasingMode = show ? EasingMode.EaseOut : EasingMode.EaseIn };
        var sb = new Storyboard();
        AddAnim(sb, dock, "Opacity", show ? 1 : 0, duration, ease, curOpacity);
        AddAnim(sb, t, "X", show ? 0 : hiddenX, duration, ease, curX);

        _dockAnimations[dock] = sb;
        sb.Completed += (_, _) =>
        {
            if (gen != _dockAnimGen) return;
            if (!_dockAnimations.TryGetValue(dock, out var cur) || !ReferenceEquals(cur, sb)) return;
            _dockAnimations.Remove(dock);
            if (!show)
            {
                dock.Visibility = Visibility.Collapsed;
                dock.Opacity = 1;
                t.X = 0;
            }
        };

        try { sb.Begin(); }
        catch
        {
            _dockAnimations.Remove(dock);
            dock.Opacity = 1;
            t.X = show ? 0 : hiddenX;
            if (!show) dock.Visibility = Visibility.Collapsed;
        }
    }

    /// <summary>
    /// 展开侧栏时，工具面板底边和把手顶边上下拼接；若两处都留圆角，中间会出现
    /// 沙漏状凹陷。展开态把拼接处的圆角抹平（整体像一根连续竖条），收起态把手
    /// 独立显示时恢复四角圆角。
    /// </summary>
    private void UpdateDockCorners()
    {
        if (SideDock is null || SideHandleDock is null || LeftDock is null || LeftHandleDock is null) return;
        if (_sidePanelVisible)
        {
            // 右侧栏贴右边缘：左侧朝内。工具面板底部直角、把手顶部直角
            SideDock.CornerRadius = new CornerRadius(10, 0, 0, 0);
            SideHandleDock.CornerRadius = new CornerRadius(0, 0, 0, 10);
            // 左侧栏贴左边缘：右侧朝内
            LeftDock.CornerRadius = new CornerRadius(0, 10, 0, 0);
            LeftHandleDock.CornerRadius = new CornerRadius(0, 0, 10, 0);
        }
        else
        {
            SideDock.CornerRadius = new CornerRadius(10, 0, 0, 10);
            SideHandleDock.CornerRadius = new CornerRadius(10, 0, 0, 10);
            LeftDock.CornerRadius = new CornerRadius(0, 10, 10, 0);
            LeftHandleDock.CornerRadius = new CornerRadius(0, 10, 10, 0);
        }
    }

    /// <summary>
    /// 只改内部 Grid（plate）和 TextBlock，绝不改 Button 本身的属性——
    /// 运行时给 Button 换 Background/CornerRadius 会让它内部的文字/图标停止绘制（只剩底块）。
    /// 竖条背景由外层 Border 提供，所以两种状态都不再额外画强调块。
    /// </summary>
    private void StyleCollapseHandle(Grid plate, TextBlock icon, bool panelsOpen)
    {
        _ = panelsOpen;
        plate.Width = 22;
        plate.Height = 22;
        plate.Background = NoBrush;
        icon.FontSize = 18;
        icon.Foreground = new SolidColorBrush(_isDarkTheme
            ? UiColor.FromArgb(255, 0xE6, 0xE6, 0xE6)
            : UiColor.FromArgb(255, 0x3C, 0x3C, 0x3C));
    }

    // ---------- 底部：窗口控制 ----------

    private void SettingsBtn_Click(object sender, RoutedEventArgs e)
    {
        BuildThemeSwatches();
        LoadAllSettings();
        // 打开设置时强制展开左侧导航并同步选中项：
        // - 首次打开时 NavigationView 可能还停留在折叠(仅图标)状态，看不到分类文字；
        // - 不设 SelectedItem 的话原生选中指示条不会出现（见 SelectSettingsTab）。
        SettingsNav.PaneDisplayMode = NavigationViewPaneDisplayMode.Left;
        SettingsNav.IsPaneOpen = true;
        SelectSettingsTab("display");
        AnimateFlyout(SettingsPanel, true);
        // 面板改为 Visible 后再补一次：部分情况下 NavigationView 在不可见期间
        // 会忽略 IsPaneOpen，等真正完成布局后再展开一次才生效。
        DispatcherQueue.TryEnqueue(() =>
        {
            if (SettingsPanel.Visibility != Visibility.Visible) return;
            SettingsNav.IsPaneOpen = true;
        });
        StartLauncherStatusMonitor();
    }

    private void CloseSettingsBtn_Click(object sender, RoutedEventArgs e)
    {
        _launcherStatusTimer?.Stop();
        AnimateFlyout(SettingsPanel, false);
    }

    /// <summary>设置面板打开期间持续刷新检测程序状态，托盘退出/启动后 1 秒内同步。</summary>
    private void StartLauncherStatusMonitor()
    {
        _launcherStatusTimer ??= DispatcherQueue.CreateTimer();
        _launcherStatusTimer.Interval = TimeSpan.FromSeconds(1);
        _launcherStatusTimer.Tick += (_, _) => RefreshLauncherStatus();
        _launcherStatusTimer.Start();
    }

    // ---------- 预览栏 ----------

    private void PreviewToggleBtn_Click(object sender, RoutedEventArgs e)
        => TogglePreviewRail(!_previewRailOpen);

    private void TogglePreviewRail(bool show)
    {
        // 先把按钮状态和面板显隐切到位，再做卡片重建。
        // 之前 RefreshCaptureViews() 在最前面，重建一抛异常整个 Click 就中断，
        // 表现就是右下角"画面"按钮点了没反应。
        _previewRailOpen = show;
        PreviewToggleLabel.Text = show ? "收起" : "画面";
        PreviewRailTransform.TranslateX = 0;
        // 从屏幕下方往上弹出/收回，240ms 适中；X 不再位移，避免快速连点后停在屏幕外。
        PreviewRailTransform.TranslateY = show ? 72 : 0;
        AnimatePanel(PreviewRail, PreviewRailTransform, show, 0, 72, 240);

        try
        {
            RefreshCaptureViews();
            UpdateLiveThumbTimer();

            // 预览栏和右侧工具栏都在右边，展开预览栏时先把右侧工具栏收起，避免叠在一起。
            // 用 _previewRailOpen 而不是读 Visibility：收起动画还没播完时 Visibility 仍是 Visible，
            // 会导致侧栏"收了却回不来"。
            UpdateSidePanelVisibility();
        }
        catch (Exception ex)
        {
            StatusText.Text = $"画面列表刷新异常：{ex.Message}";
        }
    }

    /// <summary>把当前显示的图片存到「图片\青柠展台」。</summary>
    private async void SavePhotoBtn_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_activeCapture?.PngBytes is not { Length: > 0 } bytes)
            {
                StatusText.Text = "请先在列表里选择一张图片";
                return;
            }

            var folder = await CameraService.GetSaveFolderAsync();
            var file = await folder.CreateFileAsync(
                $"青柠展台_{DateTime.Now:yyyyMMdd_HHmmss}.png", CreationCollisionOption.GenerateUniqueName);

            using (var stream = await file.OpenAsync(FileAccessMode.ReadWrite))
            {
                stream.Size = 0;
                using var writer = new Windows.Storage.Streams.DataWriter(stream);
                writer.WriteBytes(bytes);
                await writer.StoreAsync();
                await writer.FlushAsync();
            }

            StatusText.Text = $"已保存：{file.Name}";
        }
        catch (Exception ex) { StatusText.Text = $"保存失败：{ex.Message}"; }
    }



    /// <summary>全部画面缩放开关：关闭时按设置的列数固定翻页，打开时才允许手势/Ctrl+滚轮缩放。</summary>


    private void MinimizeBtn_Click(object sender, RoutedEventArgs e) => App.MainWin?.Minimize();
    private async void ExitBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!await ConfirmCloseAsync()) return;
        App.MainWin?.CloseWindow();
    }

    /// <summary>
    /// 退出前的确认框。左下角「退出」按钮和窗口关闭（Alt+F4 / 标题栏关闭）共用。
    /// 返回 true 表示用户确认退出。已有确认框弹出时直接返回 false，避免叠出第二个对话框。
    /// </summary>
    internal async Task<bool> ConfirmCloseAsync()
    {
        if (_closeDialogOpen) return false;
        if (XamlRoot is null) return true;
        _closeDialogOpen = true;
        try
        {
            var dialog = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = "退出青柠展台？",
                Content = "退出后，尚未保存的拍摄画面和批注将会丢失。",
                PrimaryButtonText = "退出",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Close,
                // 跟随当前外观模式，避免深色界面里弹出一个白色对话框
                RequestedTheme = RequestedTheme,
            };
            var result = await dialog.ShowAsync();
            return result == ContentDialogResult.Primary;
        }
        catch
        {
            return true;
        }
        finally
        {
            _closeDialogOpen = false;
        }
    }

    // ---------- 底部：工具模式 ----------

    private void SetTool(ToolMode mode, Button active)
    {
        // 记下切换前的工具：第一次点击只切换工具、不弹二级菜单（避免遮挡画面内容）；
        // 已经处于该工具状态时再点一次，才弹出/收起对应的颜色或橡皮面板。
        var alreadyActive = _toolMode == mode;
        _toolMode = mode;
        // 换工具必须清掉所有上一次的指针交互，否则残留的指针状态会串到新工具上
        // （例如画笔模式下残留的手指让 Manipulation 继续平移画面）。
        CancelPointerInteractions();
        // 换工具时收起三级调色板、把滑动清屏复位
        HidePanel(PalettePanel);
        ResetClearSlide();

        // 关键：画笔/橡皮模式下关掉系统的平移缩放手势，让多指事件全部以
        // PointerPressed/Moved/Released 送达，才能每根手指各画一笔。
        // 选择模式再打开手势，保留单指/双指平移缩放。
        InputSurface.ManipulationMode = mode == ToolMode.Select
            ? ManipulationModes.TranslateX | ManipulationModes.TranslateY | ManipulationModes.Scale
            : ManipulationModes.None;

        RefreshToolButtonColors();

        switch (mode)
        {
            case ToolMode.Pen:
                HidePanel(EraserOptionsPanel);
                if (alreadyActive)
                {
                    if (IsPanelOpen(InkOptionsPanel)) HidePanel(InkOptionsPanel);
                    else ShowOptionsPanel(InkOptionsPanel, InkPanelTransform, PenToolBtn);
                }
                else HidePanel(InkOptionsPanel);
                HideEraserCursor();
                break;

            case ToolMode.Eraser:
                HidePanel(InkOptionsPanel);
                if (alreadyActive)
                {
                    if (IsPanelOpen(EraserOptionsPanel)) HidePanel(EraserOptionsPanel);
                    else ShowOptionsPanel(EraserOptionsPanel, EraserPanelTransform, EraserToolBtn);
                }
                else HidePanel(EraserOptionsPanel);
                // 光标只在手指按住屏幕时出现，抬起就隐藏，平时不遮挡画面内容。
                HideEraserCursor();
                break;

            default:
                HidePanel(InkOptionsPanel);
                HidePanel(EraserOptionsPanel);
                HideEraserCursor();
                break;
        }
    }

    /// <summary>
    /// 只改颜色，绝不替换 Style —— 换 Style 会强制重建 ControlTemplate，
    /// 会连带同面板内其它按钮的图标/文字停止绘制（表现为「UI 变透明」）。
    /// </summary>
    private void RefreshToolButtonColors()
    {
        var active = _toolMode switch
        {
            ToolMode.Pen => PenToolBtn,
            ToolMode.Eraser => EraserToolBtn,
            _ => SelectToolBtn,
        };

        foreach (var b in new[] { SelectToolBtn, PenToolBtn, EraserToolBtn })
        {
            var isActive = ReferenceEquals(b, active);
            b.Background = isActive ? _accentBrush : TransparentBrush;
            b.Foreground = isActive ? WhiteBrush : NormalToolBrush;
        }

        // 笔/橡皮图标是自绘 Path 线稿（不像 PathIcon 会自动继承 Foreground），各自按选中态刷强调色底上的白 / 常规前景
        if (PenIconStroke is not null)
            PenIconStroke.Stroke = _toolMode == ToolMode.Pen ? WhiteBrush : NormalToolBrush;
        if (EraserIconStroke is not null)
            EraserIconStroke.Stroke = _toolMode == ToolMode.Eraser ? WhiteBrush : NormalToolBrush;
        if (DictIconStroke is not null)
            DictIconStroke.Stroke = NormalToolBrush;
    }

    /// <summary>把浮层摆到按钮正上方居中，带淡入 + 轻微放大动画。</summary>
    private void ShowOptionsPanel(FrameworkElement panel, CompositeTransform transform, FrameworkElement anchor)
    {
        try
        {
            // 若上一次收起动画还没播完，先取消它，再重新摆位淡入（否则旧动画结束会把面板收掉）
            CancelClosingAnimation(panel);

            // 已经完整显示就不重复播动画；若只是 Visibility=Visible 但还透明（动画被打断/复位），
            // 继续走下面的流程重新摆位并淡入，避免"菜单看不见、再点也不出来"。
            if (panel.Visibility == Visibility.Visible && panel.Opacity >= 0.9) return;

            var pos = anchor.TransformToVisual(RootGrid).TransformPoint(new WinPoint(0, 0));

            // DesiredSize 在没进过布局树时恒为 0：先透明上屏 + UpdateLayout 再读实际尺寸
            panel.Opacity = 0;
            transform.ScaleX = transform.ScaleY = 1;
            transform.TranslateY = 20; // 从下方 20px 起步，动画向上滑入
            panel.Visibility = Visibility.Visible;
            panel.UpdateLayout();

            var w = panel.ActualWidth > 0 ? panel.ActualWidth : 272d;
            var h = panel.ActualHeight > 0 ? panel.ActualHeight : 150d;

            var left = pos.X + (anchor.ActualWidth - w) / 2;
            left = Math.Clamp(left, 8, Math.Max(8, RootGrid.ActualWidth - w - 8));
            Canvas.SetLeft(panel, left);
            Canvas.SetTop(panel, Math.Max(8d, pos.Y - h - 10));

            AnimatePanelIn(panel, transform);
        }
        catch (Exception ex)
        {
            StatusText.Text = "面板打开失败：" + ex.Message;
            panel.Visibility = Visibility.Visible;
            panel.Opacity = 1;
        }
    }

    /// <summary>浮层面板入场：从底部向上滑入 + 淡入，130ms（比原来 170ms 更快）。</summary>
    private static void AnimatePanelIn(FrameworkElement panel, CompositeTransform transform)
    {
        var duration = TimeSpan.FromMilliseconds(130);
        var storyboard = new Storyboard();

        var fade = new DoubleAnimation { From = 0, To = 1, Duration = duration, EnableDependentAnimation = true };
        Storyboard.SetTarget(fade, panel);
        Storyboard.SetTargetProperty(fade, "Opacity");
        storyboard.Children.Add(fade);

        // 从下方 20px 向上滑到位（TranslateY 20 -> 0），不再做缩放，观感更接近 Win11 浮层
        var slide = new DoubleAnimation { From = 20, To = 0, Duration = duration, EnableDependentAnimation = true };
        Storyboard.SetTarget(slide, transform);
        Storyboard.SetTargetProperty(slide, "TranslateY");
        storyboard.Children.Add(slide);

        storyboard.Begin();
    }

    /// <summary>正在播放收起动画的浮层 → 它们的 Storyboard。动画播完才真正 Collapsed。</summary>
    private readonly Dictionary<FrameworkElement, Storyboard> _closingPanelAnimations = new();

    /// <summary>浮层是否处于"打开"状态（收起动画进行中也算已关闭，避免连点把状态判反）。</summary>
    private bool IsPanelOpen(FrameworkElement panel)
        => panel is not null
           && panel.Visibility == Visibility.Visible
           && !_closingPanelAnimations.ContainsKey(panel);

    /// <summary>取浮层自己的位移变换（收起/入场动画用）。</summary>
    private CompositeTransform? GetPanelTransform(FrameworkElement panel)
    {
        if (ReferenceEquals(panel, InkOptionsPanel)) return InkPanelTransform;
        if (ReferenceEquals(panel, EraserOptionsPanel)) return EraserPanelTransform;
        if (ReferenceEquals(panel, PalettePanel)) return PalettePanelTransform;
        if (ReferenceEquals(panel, FxOptionsPanel)) return FxPanelTransform;
        if (ReferenceEquals(panel, DictPanel)) return DictPanelTransform;
        return null;
    }

    /// <summary>取消浮层正在进行的收起动画（准备重新展开时调用）。</summary>
    private void CancelClosingAnimation(FrameworkElement panel)
    {
        if (panel is not null && _closingPanelAnimations.TryGetValue(panel, out var sb))
        {
            _closingPanelAnimations.Remove(panel);
            try { sb.Stop(); } catch { }
        }
    }

    /// <summary>收起浮层：淡出 + 轻微下移（与入场动画互逆），播完再切 Collapsed。</summary>
    private void HidePanel(FrameworkElement panel)
    {
        if (panel is null || panel.Visibility != Visibility.Visible) return;
        if (_closingPanelAnimations.ContainsKey(panel)) return;   // 已在收起中，别重启动画
        if (ReferenceEquals(panel, DictPanel)) RestoreDictInputState();   // 收起词典时把输入法切回原来的

        var tf = GetPanelTransform(panel);
        var duration = TimeSpan.FromMilliseconds(110);
        var ease = new CubicEase { EasingMode = EasingMode.EaseIn };
        var sb = new Storyboard();

        var fade = new DoubleAnimation { To = 0, Duration = duration, EasingFunction = ease, EnableDependentAnimation = true };
        Storyboard.SetTarget(fade, panel);
        Storyboard.SetTargetProperty(fade, "Opacity");
        sb.Children.Add(fade);

        if (tf is not null)
        {
            var slide = new DoubleAnimation { To = 12, Duration = duration, EasingFunction = ease, EnableDependentAnimation = true };
            Storyboard.SetTarget(slide, tf);
            Storyboard.SetTargetProperty(slide, "TranslateY");
            sb.Children.Add(slide);
        }

        _closingPanelAnimations[panel] = sb;
        sb.Completed += (_, _) =>
        {
            // 若期间被重新展开（取消过）或又启动了新动画，这个回调就不作数
            if (!_closingPanelAnimations.TryGetValue(panel, out var cur) || !ReferenceEquals(cur, sb)) return;
            _closingPanelAnimations.Remove(panel);
            panel.Visibility = Visibility.Collapsed;
            panel.Opacity = 1;
            if (tf is not null) tf.TranslateY = 0;
        };

        try { sb.Begin(); }
        catch
        {
            _closingPanelAnimations.Remove(panel);
            panel.Visibility = Visibility.Collapsed;
            panel.Opacity = 1;
            if (tf is not null) tf.TranslateY = 0;
        }
    }

    /// <summary>面板显隐动画：淡入淡出 +（可选）位移动画。t 传 null 时只做透明度。</summary>
    private static void AnimatePanel(FrameworkElement el, CompositeTransform? t, bool show, double dx, double dy, double ms = 200)
    {
        try
        {
            var sb = new Storyboard();
            var dur = TimeSpan.FromMilliseconds(ms);

            if (show)
            {
                el.Visibility = Visibility.Visible;
                el.Opacity = 0;
                if (t is not null) { t.TranslateX = dx; t.TranslateY = dy; }
                AddAnim(sb, el, "Opacity", 1, dur);
                if (t is not null) { AddAnim(sb, t, "TranslateX", 0, dur); AddAnim(sb, t, "TranslateY", 0, dur); }
                sb.Begin();
            }
            else
            {
                AddAnim(sb, el, "Opacity", 0, dur);
                if (t is not null) { AddAnim(sb, t, "TranslateX", dx, dur); AddAnim(sb, t, "TranslateY", dy, dur); }
                var captured = el;
                sb.Completed += (_, _) => { captured.Visibility = Visibility.Collapsed; captured.Opacity = 1; };
                sb.Begin();
            }
        }
        catch
        {
            el.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private static void AddAnim(Storyboard sb, DependencyObject target, string prop, double to, TimeSpan dur,
        EasingFunctionBase? ease = null, double? from = null)
    {
        var a = new DoubleAnimation { To = to, Duration = dur, EnableDependentAnimation = true };
        if (from is double f) a.From = f;
        if (ease is not null) a.EasingFunction = ease;
        Storyboard.SetTarget(a, target);
        Storyboard.SetTargetProperty(a, prop);
        sb.Children.Add(a);
    }

    /// <summary>
    /// 使用 Win11 原生主题动画显隐浮层：PopIn/PopOut 是 ContentDialog、Flyout 的系统同款动画
    /// （轻微位移 + 缩放 + 淡入淡出），曲线由系统提供，无需自定义 Storyboard 补间。
    /// </summary>
    /// <summary>设置浮层开关：Fluent 曲线缩放 + 淡入淡出 + 轻微上移（Argus 风格）。</summary>
    private void AnimateFlyout(FrameworkElement el, bool show)
    {
        try
        {
            var sb = new Storyboard();
            var ease = new CubicEase { EasingMode = show ? EasingMode.EaseOut : EasingMode.EaseIn };
            var ms = show ? 220 : 150;
            var duration = TimeSpan.FromMilliseconds(ms);

            if (show)
            {
                el.Visibility = Visibility.Visible;
                el.Opacity = 0;
                SettingsPanelTransform.TranslateY = 24;
                SettingsPanelTransform.ScaleX = 0.97;
                SettingsPanelTransform.ScaleY = 0.97;
            }

            var opacity = new DoubleAnimation
            {
                From = show ? 0 : 1, To = show ? 1 : 0,
                Duration = duration, EasingFunction = ease,
            };
            Storyboard.SetTarget(opacity, el);
            Storyboard.SetTargetProperty(opacity, "Opacity");
            sb.Children.Add(opacity);

            var translate = new DoubleAnimation
            {
                From = show ? 24 : 0, To = show ? 0 : 16,
                Duration = duration, EasingFunction = ease,
            };
            Storyboard.SetTarget(translate, SettingsPanelTransform);
            Storyboard.SetTargetProperty(translate, "TranslateY");
            sb.Children.Add(translate);

            var scaleX = new DoubleAnimation
            {
                From = show ? 0.97 : 1, To = show ? 1 : 0.98,
                Duration = duration, EasingFunction = ease,
            };
            Storyboard.SetTarget(scaleX, SettingsPanelTransform);
            Storyboard.SetTargetProperty(scaleX, "ScaleX");
            sb.Children.Add(scaleX);

            var scaleY = new DoubleAnimation
            {
                From = show ? 0.97 : 1, To = show ? 1 : 0.98,
                Duration = duration, EasingFunction = ease,
            };
            Storyboard.SetTarget(scaleY, SettingsPanelTransform);
            Storyboard.SetTargetProperty(scaleY, "ScaleY");
            sb.Children.Add(scaleY);

            if (!show)
                sb.Completed += (_, _) => el.Visibility = Visibility.Collapsed;
            sb.Begin();
        }
        catch
        {
            el.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void SelectToolBtn_Click(object sender, RoutedEventArgs e) => SetTool(ToolMode.Select, SelectToolBtn);
    private void PenToolBtn_Click(object sender, RoutedEventArgs e) => SetTool(ToolMode.Pen, PenToolBtn);
    private void EraserToolBtn_Click(object sender, RoutedEventArgs e) => SetTool(ToolMode.Eraser, EraserToolBtn);
    private void ToolMoreBtn_Click(object sender, RoutedEventArgs e)
        => StatusText.Text = "工具：更多绘图形状即将推出";

    private void InkColorBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string hex) return;
        _inkColor = ParseColor(hex);
        InkPreviewPath.Stroke = new SolidColorBrush(_inkColor);

        foreach (var b in ColorGrid.Children.OfType<Button>())
            b.BorderBrush = ReferenceEquals(b, btn) ? SelectedSwatchBrush : NoBrush;
        HidePanel(PalettePanel);
    }

    private void InkWidthSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        _inkWidth = e.NewValue;
        if (InkPreviewPath is null) return;
        InkPreviewPath.StrokeThickness = Math.Clamp(e.NewValue, 1, 9);
    }

    private void EraserSizeSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        _eraserRadius = e.NewValue;
        if (EraserPreviewDot is null) return;

        // 预览圆点按擦除范围等比放大，夹在 34px 高的底框内
        var d = Math.Clamp(e.NewValue * 0.55, 6, 30);
        EraserPreviewDot.Width = d;
        EraserPreviewDot.Height = d;

        // 只有光标正显示着（手指按在屏幕上）时才跟着范围大小刷新
        if (_toolMode == ToolMode.Eraser && _lastEraserCursorPos is WinPoint cp
            && (EraserCursorRing.Visibility == Visibility.Visible
                || EraserCursorIcon.Visibility == Visibility.Visible))
            ShowEraserCursor(cp);
    }

    private void EraserModeBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string tag) return;
        _eraserMode = tag == "Area" ? EraserMode.Area : EraserMode.Stroke;
        RefreshEraserModeButtons();
        StatusText.Text = _eraserMode == EraserMode.Area ? "橡皮：范围擦除" : "橡皮：笔画擦除";

        // 手指正按着时，模式切换立刻在圆环/小橡皮之间变
        if (_toolMode == ToolMode.Eraser && _lastEraserCursorPos is WinPoint cp
            && (EraserCursorRing.Visibility == Visibility.Visible
                || EraserCursorIcon.Visibility == Visibility.Visible))
            ShowEraserCursor(cp);
    }

    private void RefreshEraserModeButtons()
    {
        if (EraserAreaModeBtn is null || EraserStrokeModeBtn is null) return;
        var area = _eraserMode == EraserMode.Area;
        // 未选中胶囊跟着深浅色：浅色浅灰底深字，深色深灰底浅字
        var idleBg = _isDarkTheme
            ? UiColor.FromArgb(255, 0x3A, 0x3A, 0x3A)
            : UiColor.FromArgb(255, 0xEA, 0xEA, 0xEA);
        var idleFg = _isDarkTheme
            ? UiColor.FromArgb(255, 0xDD, 0xDD, 0xDD)
            : UiColor.FromArgb(255, 0x44, 0x44, 0x44);
        var onFg = UiColor.FromArgb(255, 255, 255, 255);

        EraserAreaModeBtn.Background = new SolidColorBrush(area ? _accentBrush.Color : idleBg);
        EraserAreaModeBtn.Foreground = new SolidColorBrush(area ? onFg : idleFg);
        EraserStrokeModeBtn.Background = new SolidColorBrush(area ? idleBg : _accentBrush.Color);
        EraserStrokeModeBtn.Foreground = new SolidColorBrush(area ? idleFg : onFg);
    }

    // ---------- 橡皮二级菜单：滑动清屏 ----------

    /// <summary>圆钮可滑动的最大距离（轨道宽 - 旋钮宽 - 两侧留白）。</summary>
    private double ClearSlideMax =>
        ClearSlideTrack is null || ClearSlideKnob is null
            ? 0
            : Math.Max(0, ClearSlideTrack.ActualWidth - ClearSlideKnob.ActualWidth - 6);

    private void ClearSlide_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (ClearSlideTrack is null || ClearSlideKnobTransform is null) return;
        var point = e.GetCurrentPoint(ClearSlideTrack);
        // 鼠标只认左键，避免右键/中键把滑钮带跑
        if (e.Pointer.PointerDeviceType == PointerDeviceType.Mouse
            && !point.Properties.IsLeftButtonPressed) return;
        _clearSlideDragging = true;
        _clearSlidePointerId = e.Pointer.PointerId;
        _clearSlideStartX = point.Position.X;
        _clearSlideStartOffset = ClearSlideKnobTransform.X;
        ClearSlideTrack.CapturePointer(e.Pointer);
        e.Handled = true;
    }

    private void ClearSlide_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_clearSlideDragging || e.Pointer.PointerId != _clearSlidePointerId) return;
        if (ClearSlideKnobTransform is null || ClearSlideTrack is null) return;
        var max = ClearSlideMax;
        if (max <= 0) return;
        var x = e.GetCurrentPoint(ClearSlideTrack).Position.X;
        var offset = Math.Clamp(_clearSlideStartOffset + (x - _clearSlideStartX), 0, max);
        ClearSlideKnobTransform.X = offset;
        UpdateClearSlideVisual(offset >= max * 0.85);
        e.Handled = true;
    }

    private void ClearSlide_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_clearSlideDragging || e.Pointer.PointerId != _clearSlidePointerId) return;
        _clearSlideDragging = false;
        ClearSlideTrack?.ReleasePointerCaptures();
        e.Handled = true;

        var max = ClearSlideMax;
        var armed = max > 0 && ClearSlideKnobTransform is not null && ClearSlideKnobTransform.X >= max * 0.85;
        if (armed)
        {
            ClearCurrentInk();
            StatusText.Text = "已清除当前画面的批注";
        }
        ResetClearSlide();
    }

    /// <summary>指针被系统取消 / 丢失捕获：不清屏，只把圆钮复位。</summary>
    private void ClearSlide_Cancelled(object sender, PointerRoutedEventArgs e)
    {
        if (!_clearSlideDragging) return;
        _clearSlideDragging = false;
        ClearSlideTrack?.ReleasePointerCaptures();
        ResetClearSlide();
    }

    /// <summary>滑到松手就清屏的位置时，圆钮变红、提示改成「松手清屏」。</summary>
    private void UpdateClearSlideVisual(bool armed)
    {
        if (ClearSlideKnob is not null)
            ClearSlideKnob.Background = armed
                ? new SolidColorBrush(UiColor.FromArgb(255, 0xE5, 0x39, 0x35))
                : _accentBrush;
        if (ClearSlideHint is not null)
        {
            ClearSlideHint.Text = armed ? "松手清屏" : "滑动清屏  ›››";
            ClearSlideHint.Foreground = new SolidColorBrush(armed
                ? UiColor.FromArgb(255, 0xE5, 0x39, 0x35)
                : (_isDarkTheme ? UiColor.FromArgb(255, 0x9E, 0x9E, 0x9E) : UiColor.FromArgb(255, 0x77, 0x77, 0x77)));
        }
    }

    /// <summary>圆钮回到轨道最左端，提示恢复默认。</summary>
    private void ResetClearSlide()
    {
        _clearSlideDragging = false;
        if (ClearSlideKnobTransform is not null) ClearSlideKnobTransform.X = 0;
        UpdateClearSlideVisual(false);
    }

    // ---------- 底部：词典（在线英汉 / 汉英查询） ----------

    private int _dictQueryGen;
    private CancellationTokenSource? _dictCts;
    private MediaPlayer? _dictPlayer;
    private int _dictAudioGen;
    private InMemoryRandomAccessStream? _dictAudioStream;
    private string _dictPronounceWord = "";
    private string _dictUsAudioUrl = "";
    private string _dictUkAudioUrl = "";
    private string _dictSpeakAudioUrl = "";
    private bool _suppressDictSource = true;

    /// <summary>词典当前数据来源：youdao（有道词典）/ bing（必应搜索）/ baidu（百度搜索）。</summary>
    private string CurrentDictSource
        => (DictSourceCombo?.SelectedItem as ComboBoxItem)?.Tag as string ?? "youdao";

    private async void DictSourceCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressDictSource) return;
        try { ApplicationData.Current.LocalSettings.Values["DictSource"] = CurrentDictSource; } catch { }
        // 切换来源后，如果输入框里已有词就直接按新来源重新查一次
        if (DictQueryBox is not null && !string.IsNullOrWhiteSpace(DictQueryBox.Text)
            && DictPanel is not null && IsPanelOpen(DictPanel))
        {
            await RunDictQueryAsync();
        }
    }

    private void DictToolBtn_Click(object sender, RoutedEventArgs e)
    {
        if (DictPanel is null) return;
        if (IsPanelOpen(DictPanel))
        {
            HidePanel(DictPanel);
            return;
        }
        CancelClosingAnimation(DictPanel);
        if (DictPanel.Visibility == Visibility.Visible && DictPanel.Opacity >= 0.9) return;

        DictPanel.Opacity = 0;
        DictPanelTransform.ScaleX = DictPanelTransform.ScaleY = 1;
        DictPanelTransform.TranslateY = 16;
        DictPanel.Visibility = Visibility.Visible;
        DictPanel.UpdateLayout();

        var w = DictPanel.ActualWidth > 0 ? DictPanel.ActualWidth : 440d;
        var h = DictPanel.ActualHeight > 0 ? DictPanel.ActualHeight : 460d;
        var tb = BottomToolBar.TransformToVisual(RootGrid).TransformPoint(new WinPoint(0, 0));
        var left = tb.X + (BottomToolBar.ActualWidth - w) / 2;
        left = Math.Clamp(left, 8, Math.Max(8, RootGrid.ActualWidth - w - 8));
        var top = Math.Clamp(tb.Y - h - 10, 8, Math.Max(8, RootGrid.ActualHeight - h - 8));
        Canvas.SetLeft(DictPanel, left);
        Canvas.SetTop(DictPanel, top);
        AnimatePanelIn(DictPanel, DictPanelTransform);

        DictQueryBox.Focus(FocusState.Programmatic);
        if (string.IsNullOrWhiteSpace(DictQueryBox.Text))
            ResetDictToInitialState();
    }

    // ---------- 词典输入框：只接受英文 + 自动切英文输入模式 + 离开恢复 + 清空即复位 ----------

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern IntPtr LoadKeyboardLayout(string pwszKLID, uint flags);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr GetKeyboardLayout(uint idThread);

    [System.Runtime.InteropServices.DllImport("imm32.dll")]
    private static extern IntPtr ImmGetContext(IntPtr hWnd);

    [System.Runtime.InteropServices.DllImport("imm32.dll")]
    private static extern bool ImmReleaseContext(IntPtr hWnd, IntPtr hIMC);

    [System.Runtime.InteropServices.DllImport("imm32.dll")]
    private static extern bool ImmGetConversionStatus(IntPtr hIMC, out int lpConversion, out int lpSentence);

    [System.Runtime.InteropServices.DllImport("imm32.dll")]
    private static extern bool ImmSetConversionStatus(IntPtr hIMC, int dwConversion, int dwSentence);

    private const uint WM_INPUTLANGCHANGEREQUEST = 0x0050;
    private const uint KLF_ACTIVATE = 0x00000001;

    // 进入输入框前记录的输入法状态：离开时原样恢复，免得去别的程序还要手动切回中文
    private bool _dictInputSaved;
    private IntPtr _dictPrevHkl;
    private bool _dictHasImeConversion;
    private int _dictPrevImeConversion;
    private int _dictPrevImeSentence;
    private int _dictInputGen;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _dictImeRestoreTimer;
    private int _dictImePendingGen;
    private int _dictImePendingConversion;
    private int _dictImePendingSentence;

    private static bool IsEnglishQueryChar(char c)
        => (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z')
           || c == ' ' || c == '\'' || c == '-' || c == '.';

    private static bool HasEnglishLetter(string s)
        => s.Any(c => (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z'));

    /// <summary>只允许输入英文：中文、日文等其他语言字符直接拦掉。</summary>
    private void DictQueryBox_BeforeTextChanging(TextBox sender, TextBoxBeforeTextChangingEventArgs args)
    {
        var text = args.NewText ?? "";
        if (text.All(IsEnglishQueryChar)) return;
        args.Cancel = true;
    }

    private static IntPtr GetMainWindowHwnd()
    {
        var win = App.MainWin;
        if (win is null) return IntPtr.Zero;
        try { return WinRT.Interop.WindowNative.GetWindowHandle(win); }
        catch { return IntPtr.Zero; }
    }

    /// <summary>进入输入框时：先记下当前输入法状态（键盘布局 + IME 中/英转换模式），再切到微软拼音的英文模式。</summary>
    private void DictQueryBox_GotFocus(object sender, RoutedEventArgs e)
    {
        SaveDictInputState();
        SwitchToEnglishInput();
    }

    /// <summary>离开输入框时：把输入法恢复到进入前的状态（中文模式）。</summary>
    private void DictQueryBox_LostFocus(object sender, RoutedEventArgs e) => RestoreDictInputState();

    private void SaveDictInputState()
    {
        if (_dictInputSaved) return;
        _dictInputSaved = true;
        ++_dictInputGen;
        _dictPrevHkl = IntPtr.Zero;
        _dictHasImeConversion = false;

        try { _dictPrevHkl = GetKeyboardLayout(0); } catch { }

        var hwnd = GetMainWindowHwnd();
        if (hwnd == IntPtr.Zero) return;
        try
        {
            var himc = ImmGetContext(hwnd);
            if (himc == IntPtr.Zero) return;
            if (ImmGetConversionStatus(himc, out var conv, out var sentence))
            {
                _dictPrevImeConversion = conv;
                _dictPrevImeSentence = sentence;
                _dictHasImeConversion = true;
            }
            ImmReleaseContext(hwnd, himc);
        }
        catch { }
    }

    private static void SwitchToEnglishInput()
    {
        // 给窗口发 WM_INPUTLANGCHANGEREQUEST，让微软拼音进入英文模式。
        // 机器上没装英语(美国)键盘时，系统会把它落到当前中文输入法的英文模式，这正是想要的效果；
        // 不要改成安装/切换到 ENG 键盘。
        try
        {
            var hwnd = GetMainWindowHwnd();
            if (hwnd == IntPtr.Zero) return;
            var hkl = LoadKeyboardLayout("00000409", KLF_ACTIVATE);
            if (hkl != IntPtr.Zero)
                PostMessage(hwnd, WM_INPUTLANGCHANGEREQUEST, IntPtr.Zero, hkl);
        }
        catch { /* 切换失败不影响输入，字符过滤仍然生效 */ }
    }

    /// <summary>窗口失活 / 面板收起 / 离开输入框时调用：恢复进入输入框前的输入法状态。</summary>
    internal void RestoreDictInputState()
    {
        if (!_dictInputSaved) return;
        var prevHkl = _dictPrevHkl;
        var hasConv = _dictHasImeConversion;
        var conv = _dictPrevImeConversion;
        var sentence = _dictPrevImeSentence;

        _dictInputSaved = false;
        _dictPrevHkl = IntPtr.Zero;
        _dictHasImeConversion = false;
        var gen = ++_dictInputGen;

        var hwnd = GetMainWindowHwnd();
        if (hwnd == IntPtr.Zero) return;
        try
        {
            // 先把键盘布局切回进入前那个，退出微软拼音的英文模式
            if (prevHkl != IntPtr.Zero)
                PostMessage(hwnd, WM_INPUTLANGCHANGEREQUEST, IntPtr.Zero, prevHkl);

            if (!hasConv) return;

            // 再恢复记录的 IME 转换模式（中/英、全/半角等）。
            // 布局切换是异步消息，落地后再补一次，避免被布局切换覆盖。
            ApplyImeConversion(hwnd, conv, sentence);
            _dictImeRestoreTimer ??= DispatcherQueue.CreateTimer();
            _dictImeRestoreTimer.Stop();
            _dictImeRestoreTimer.Interval = TimeSpan.FromMilliseconds(120);
            _dictImeRestoreTimer.IsRepeating = false;
            _dictImeRestoreTimer.Tick -= DictImeRestoreTimer_Tick;
            _dictImeRestoreTimer.Tick += DictImeRestoreTimer_Tick;
            _dictImePendingGen = gen;
            _dictImePendingConversion = conv;
            _dictImePendingSentence = sentence;
            _dictImeRestoreTimer.Start();
        }
        catch { }
    }

    private void DictImeRestoreTimer_Tick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
    {
        sender.Stop();
        if (_dictImePendingGen != _dictInputGen) return;   // 期间又进了输入框，别动
        var hwnd = GetMainWindowHwnd();
        if (hwnd != IntPtr.Zero)
            ApplyImeConversion(hwnd, _dictImePendingConversion, _dictImePendingSentence);
    }

    private static void ApplyImeConversion(IntPtr hwnd, int conversion, int sentence)
    {
        try
        {
            var himc = ImmGetContext(hwnd);
            if (himc == IntPtr.Zero) return;
            ImmSetConversionStatus(himc, conversion, sentence);
            ImmReleaseContext(hwnd, himc);
        }
        catch { }
    }

    /// <summary>窗口重新激活时，若焦点仍在词典输入框里，重新切回英文模式（失活时被恢复成中文了）。</summary>
    internal void ReapplyDictInputStateOnActivate()
    {
        if (DictQueryBox is null || DictPanel is null) return;
        if (DictPanel.Visibility != Visibility.Visible) return;
        if (DictQueryBox.FocusState == FocusState.Unfocused) return;
        SaveDictInputState();
        SwitchToEnglishInput();
    }

    /// <summary>输入框被清空时：取消未完成的查询、清空结果、回到初始提示。</summary>
    private void DictQueryBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (DictPanel is null) return;
        if (string.IsNullOrWhiteSpace(DictQueryBox.Text))
            ResetDictToInitialState();
    }

    /// <summary>词典面板初始状态：清空结果，正文显示提示“键入英文以查询翻译”。</summary>
    private void ResetDictToInitialState()
    {
        ++_dictQueryGen;
        try { _dictCts?.Cancel(); } catch { }
        if (DictSearchBtn is not null) DictSearchBtn.IsEnabled = true;

        DictWordText.Text = "";
        DictPhoneticText.Text = "";
        HideDictPronunciation();
        DictResultPanel.Children.Clear();
        DictStatusText.Text = "";
        DictResultPanel.Children.Add(new TextBlock
        {
            Text = "键入英文以查询翻译",
            FontSize = 13,
            Foreground = DictSecondaryBrush,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 48, 0, 0),
        });
    }

    private async void DictSearchBtn_Click(object sender, RoutedEventArgs e) => await RunDictQueryAsync();

    private async void DictQueryBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != Windows.System.VirtualKey.Enter) return;
        e.Handled = true;
        await RunDictQueryAsync();
    }

    private async Task RunDictQueryAsync()
    {
        if (DictPanel is null) return;
        var q = DictQueryBox.Text?.Trim() ?? "";
        if (q.Length == 0)
        {
            ResetDictToInitialState();
            return;
        }
        if (!HasEnglishLetter(q))
        {
            DictStatusText.Text = "请输入英文单词或短语";
            DictWordText.Text = "";
            DictPhoneticText.Text = "";
            HideDictPronunciation();
            DictResultPanel.Children.Clear();
            return;
        }

        // 新查询取消上一次未完成的请求，旧结果回来时用序号丢弃
        var gen = ++_dictQueryGen;
        try { _dictCts?.Cancel(); } catch { }
        _dictCts?.Dispose();
        _dictCts = new CancellationTokenSource();
        var ct = _dictCts.Token;

        DictStatusText.Text = "查询中…";
        DictSearchBtn.IsEnabled = false;
        DictWordText.Text = "";
        DictPhoneticText.Text = "";
        HideDictPronunciation();
        DictResultPanel.Children.Clear();

        var source = CurrentDictSource;
        try
        {
            switch (source)
            {
                case "bing":
                {
                    // 必应词典页（不是网页搜索）：词头 + 音标 + 发音 + 简明释义
                    var r = await DictionaryService.QueryBingDictAsync(q, ct);
                    if (gen != _dictQueryGen) return;
                    RenderDictResult(q, r);
                    break;
                }
                case "baidu":
                {
                    // 百度翻译/词典接口：返回主词条释义 + 相关词条
                    var r = await DictionaryService.QueryBaiduAsync(q, ct);
                    if (gen != _dictQueryGen) return;
                    RenderDictResult(q, r);
                    break;
                }
                default:
                {
                    var result = await DictionaryService.QueryAsync(q, ct);
                    if (gen != _dictQueryGen) return;
                    RenderDictResult(q, result);
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 被新查询顶掉，什么都不做
        }
        catch (Exception ex)
        {
            if (gen != _dictQueryGen) return;
            DictStatusText.Text = "查询失败";
            AddDictText("查询失败：" + ex.Message, DictSecondaryBrush, 12, wrap: true);
            AddDictText("请检查网络连接后重试。", DictSecondaryBrush, 12, wrap: true);
        }
        finally
        {
            if (gen == _dictQueryGen) DictSearchBtn.IsEnabled = true;
        }
    }

    private void RenderDictResult(string query, DictLookupResult result)
    {
        DictResultPanel.Children.Clear();
        DictWordText.Text = "";
        DictPhoneticText.Text = "";
        HideDictPronunciation();

        var sourceLabel = CurrentDictSource switch
        {
            "bing" => "必应词典",
            "baidu" => "百度翻译",
            _ => "有道词典",
        };

        if (result.Meanings.Count > 0)
        {
            var word = string.IsNullOrWhiteSpace(result.Word) ? query : result.Word;
            DictWordText.Text = word;
            DictPhoneticText.Text = result.Phonetic;
            ShowDictPronunciation(word, result.UsAudioUrl, result.UkAudioUrl, result.SpeakAudioUrl);
            DictStatusText.Text = $"{sourceLabel} · 英汉词典 · 在线查询";
            foreach (var line in result.Meanings)
                AddDictText(line, DictPrimaryBrush, 13, wrap: true);

            if (result.Suggestions.Count > 0)
            {
                AddDictText("相关词条（点击可查）：", DictSecondaryBrush, 12, wrap: false);
                foreach (var (entry, explain) in result.Suggestions)
                    AddDictRelatedWord(entry, explain);
            }
            return;
        }

        if (result.Suggestions.Count > 0)
        {
            DictStatusText.Text = "未找到精确词条，为你推荐：";
            foreach (var (entry, explain) in result.Suggestions)
                AddDictRelatedWord(entry, explain);
            return;
        }

        DictStatusText.Text = $"未找到“{query}”的相关词条";
        AddDictText("试试更短的英文单词，例如 hello、apple。", DictSecondaryBrush, 12, wrap: true);
    }

    /// <summary>相关/推荐词条：点击把词填回输入框并立即用当前来源查询。</summary>
    private void AddDictRelatedWord(string entry, string explain)
    {
        var content = new StackPanel { Spacing = 1 };
        content.Children.Add(new TextBlock
        {
            Text = entry,
            FontSize = 13,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = DictLinkBrush,
            TextWrapping = TextWrapping.Wrap,
        });
        if (!string.IsNullOrWhiteSpace(explain))
        {
            content.Children.Add(new TextBlock
            {
                Text = explain,
                FontSize = 12,
                Foreground = DictSecondaryBrush,
                TextWrapping = TextWrapping.Wrap,
            });
        }
        var link = new HyperlinkButton
        {
            Padding = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Left,
            Content = content,
            Tag = entry,
        };
        link.Click += DictRelatedWord_Click;
        DictResultPanel.Children.Add(link);
    }

    private async void DictRelatedWord_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not string word || word.Length == 0) return;
        DictQueryBox.Text = word;
        await RunDictQueryAsync();
    }

    /// <summary>隐藏所有发音按钮（查询中 / 无结果 / 切换来源时）。</summary>
    private void HideDictPronunciation()
    {
        _dictPronounceWord = "";
        _dictUsAudioUrl = "";
        _dictUkAudioUrl = "";
        _dictSpeakAudioUrl = "";
        if (DictUsBtn is not null) DictUsBtn.Visibility = Visibility.Collapsed;
        if (DictUkBtn is not null) DictUkBtn.Visibility = Visibility.Collapsed;
        if (DictSpeakBtn is not null) DictSpeakBtn.Visibility = Visibility.Collapsed;
    }

    /// <summary>
    /// 显示发音按钮：美 / 英 两个（有道、必应词典；必应自带 mp3，缺失时回退有道发音），
    /// 或单个「发音」（百度翻译只有一种朗读音）。
    /// </summary>
    private void ShowDictPronunciation(string word, string usAudio, string ukAudio, string speakAudio)
    {
        HideDictPronunciation();
        _dictPronounceWord = word ?? "";
        if (_dictPronounceWord.Length == 0) return;

        if (!string.IsNullOrWhiteSpace(speakAudio))
        {
            _dictSpeakAudioUrl = speakAudio;
            if (DictSpeakBtn is not null)
            {
                DictSpeakBtn.Visibility = Visibility.Visible;
                ToolTipService.SetToolTip(DictSpeakBtn, $"发音：{_dictPronounceWord}");
            }
            return;
        }

        _dictUsAudioUrl = usAudio ?? "";
        _dictUkAudioUrl = ukAudio ?? "";
        if (DictUsBtn is not null)
        {
            DictUsBtn.Visibility = Visibility.Visible;
            ToolTipService.SetToolTip(DictUsBtn, $"美式发音：{_dictPronounceWord}");
        }
        if (DictUkBtn is not null)
        {
            DictUkBtn.Visibility = Visibility.Visible;
            ToolTipService.SetToolTip(DictUkBtn, $"英式发音：{_dictPronounceWord}");
        }
    }

    private async void DictPronounceBtn_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_dictPronounceWord)) return;
        var us = (sender as FrameworkElement)?.Tag as string != "uk";
        // 优先用词典页自带的 mp3（必应），没有就用有道发音
        var url = us ? _dictUsAudioUrl : _dictUkAudioUrl;
        if (string.IsNullOrWhiteSpace(url)) url = DictionaryService.VoiceUrl(_dictPronounceWord, us);
        await PlayDictAudioAsync(url);
    }

    private async void DictSpeakBtn_Click(object sender, RoutedEventArgs e)
    {
        var url = _dictSpeakAudioUrl;
        if (string.IsNullOrWhiteSpace(url) && !string.IsNullOrWhiteSpace(_dictPronounceWord))
            url = DictionaryService.VoiceUrl(_dictPronounceWord, true);
        if (!string.IsNullOrWhiteSpace(url)) await PlayDictAudioAsync(url);
    }

    /// <summary>
    /// 先用自己的 HttpClient 把音频下载到内存流里再交给 MediaPlayer 播放。
    /// 直接把 URL 交给 MediaPlayer 时，部分发音源（中文词的有道发音）会静默不出声，
    /// 下载失败也能给出明确提示。
    /// </summary>
    private async Task PlayDictAudioAsync(string url)
    {
        var gen = ++_dictAudioGen;
        try
        {
            var (bytes, contentType) = await DictionaryService.DownloadAudioAsync(url);
            if (gen != _dictAudioGen) return;   // 期间又点了别的发音，丢弃旧结果

            _dictPlayer ??= CreateDictPlayer();
            try { _dictPlayer.Pause(); } catch { }

            var stream = new InMemoryRandomAccessStream();
            await stream.WriteAsync(bytes.AsBuffer());
            stream.Seek(0);
            _dictAudioStream = stream;          // 播放期间保持引用，避免内存流被回收
            _dictPlayer.Source = MediaSource.CreateFromStream(stream, contentType);
            _dictPlayer.Play();
        }
        catch (Exception ex)
        {
            if (gen != _dictAudioGen) return;
            if (DictStatusText is not null) DictStatusText.Text = "发音播放失败：" + ex.Message;
        }
    }

    private MediaPlayer CreateDictPlayer()
    {
        var player = new MediaPlayer { AutoPlay = false };
        try { player.CommandManager.IsEnabled = false; } catch { }
        try { player.SystemMediaTransportControls.IsEnabled = false; } catch { }
        player.MediaFailed += (_, args) => DispatcherQueue.TryEnqueue(() =>
        {
            if (DictStatusText is not null && DictPanel is not null && IsPanelOpen(DictPanel))
                DictStatusText.Text = "发音播放失败，请稍后重试";
        });
        return player;
    }

    private void AddDictText(string text, SolidColorBrush brush, double fontSize, bool wrap)
    {
        DictResultPanel.Children.Add(new TextBlock
        {
            Text = text,
            FontSize = fontSize,
            Foreground = brush,
            IsTextSelectionEnabled = true,
            TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap,
            LineHeight = fontSize <= 12 ? 18 : 20,
        });
    }

    private SolidColorBrush DictPrimaryBrush => new(_isDarkTheme
        ? UiColor.FromArgb(255, 0xF2, 0xF2, 0xF2)
        : UiColor.FromArgb(255, 0x1A, 0x1A, 0x1A));

    private SolidColorBrush DictSecondaryBrush => new(_isDarkTheme
        ? UiColor.FromArgb(255, 0xAA, 0xAA, 0xAA)
        : UiColor.FromArgb(255, 0x60, 0x60, 0x60));

    /// <summary>相关词条链接文字色：深浅色下都清晰可点。</summary>
    private SolidColorBrush DictLinkBrush => new(_isDarkTheme
        ? UiColor.FromArgb(255, 0x6C, 0xB4, 0xFF)
        : UiColor.FromArgb(255, 0x00, 0x5F, 0xB8));

    // ---------- 笔二级菜单 → 三级菜单：调色板（参考 Windows 画图「编辑颜色」） ----------

    private void OpenPaletteBtn_Click(object sender, RoutedEventArgs e)
    {
        if (PalettePanel is null) return;
        if (IsPanelOpen(PalettePanel))
        {
            HidePanel(PalettePanel);
            return;
        }
        CancelClosingAnimation(PalettePanel);
        _paletteMode = PaletteMode.Ink;

        // 以当前笔色作为调色板初值
        var (ph, ps, pv) = RgbToHsv(_inkColor.R, _inkColor.G, _inkColor.B);
        _paletteHue = ph; _paletteSat = ps; _paletteVal = pv;
        RefreshPaletteView(syncInputs: true);

        PalettePanel.Opacity = 0;
        PalettePanelTransform.ScaleX = PalettePanelTransform.ScaleY = 1;
        PalettePanelTransform.TranslateY = 16;
        PalettePanel.Visibility = Visibility.Visible;
        PalettePanel.UpdateLayout();

        var w = PalettePanel.ActualWidth > 0 ? PalettePanel.ActualWidth : 480d;
        var h = PalettePanel.ActualHeight > 0 ? PalettePanel.ActualHeight : 300d;
        var inkLeft = Canvas.GetLeft(InkOptionsPanel);
        var inkTop = Canvas.GetTop(InkOptionsPanel);
        var inkW = InkOptionsPanel.ActualWidth > 0 ? InkOptionsPanel.ActualWidth : 240d;
        var inkH = InkOptionsPanel.ActualHeight > 0 ? InkOptionsPanel.ActualHeight : 300d;
        if (double.IsNaN(inkLeft)) inkLeft = (RootGrid.ActualWidth - inkW) / 2;
        if (double.IsNaN(inkTop)) inkTop = Math.Max(8, RootGrid.ActualHeight - 140 - inkH);
        // 三级菜单：与笔二级菜单并排（优先放右侧，右侧放不下就放左侧），垂直居中对齐
        const double gap = 10;
        var left = inkLeft + inkW + gap;
        if (left + w > RootGrid.ActualWidth - 8) left = inkLeft - gap - w;
        left = Math.Clamp(left, 8, Math.Max(8, RootGrid.ActualWidth - w - 8));
        var top = Math.Max(8, inkTop + (inkH - h) / 2);
        Canvas.SetLeft(PalettePanel, left);
        Canvas.SetTop(PalettePanel, top);
        RefreshPaletteMarkers();   // 布局完成后再摆一次标记，确保用的是实际尺寸
        AnimatePanelIn(PalettePanel, PalettePanelTransform);
    }

    /// <summary>
    /// 首次向导里的调色板入口：同一个调色板面板（PaletteLayer 顶层），目标改为主题色，
    /// 以当前主题色初始化 HSV，居中弹出。
    /// </summary>
    private void WizardOpenPaletteBtn_Click(object sender, RoutedEventArgs e)
    {
        if (PalettePanel is null) return;
        if (IsPanelOpen(PalettePanel))
        {
            HidePanel(PalettePanel);
            return;
        }
        CancelClosingAnimation(PalettePanel);
        _paletteMode = PaletteMode.Accent;

        var accent = _accentBrush?.Color ?? GetSystemAccentColor();
        var (ph, ps, pv) = RgbToHsv(accent.R, accent.G, accent.B);
        _paletteHue = ph; _paletteSat = ps; _paletteVal = pv;
        RefreshPaletteView(syncInputs: true);

        PalettePanel.Opacity = 0;
        PalettePanelTransform.ScaleX = PalettePanelTransform.ScaleY = 1;
        PalettePanelTransform.TranslateY = 16;
        PalettePanel.Visibility = Visibility.Visible;
        PalettePanel.UpdateLayout();

        var w = PalettePanel.ActualWidth > 0 ? PalettePanel.ActualWidth : 480d;
        var h = PalettePanel.ActualHeight > 0 ? PalettePanel.ActualHeight : 300d;
        // 锚定在色块行末尾的调色板按钮下方弹出，水平居中对齐按钮，超出屏幕时自动回退
        double left = (RootGrid.ActualWidth - w) / 2;
        double top = (RootGrid.ActualHeight - h) / 2;
        if (sender is Button anchor)
        {
            var pt = anchor.TransformToVisual(RootGrid).TransformPoint(new WinPoint(0, 0));
            var aw = anchor.ActualWidth > 0 ? anchor.ActualWidth : 34d;
            var ah = anchor.ActualHeight > 0 ? anchor.ActualHeight : 34d;
            left = pt.X + aw / 2 - w / 2;
            top = pt.Y + ah + 10;
            // 下方空间不足时改为向上弹出
            if (top + h > RootGrid.ActualHeight - 8) top = pt.Y - h - 10;
        }
        Canvas.SetLeft(PalettePanel, Math.Clamp(left, 8, Math.Max(8, RootGrid.ActualWidth - w - 8)));
        Canvas.SetTop(PalettePanel, Math.Clamp(top, 8, Math.Max(8, RootGrid.ActualHeight - h - 8)));
        RefreshPaletteMarkers();
        AnimatePanelIn(PalettePanel, PalettePanelTransform);
    }

    /// <summary>按当前 HSV 刷新色域底色、两个标记、预览色块；syncInputs=true 时同步写十六进制/RGB 输入框。</summary>
    private void RefreshPaletteView(bool syncInputs)
    {
        if (PaletteSvBox is null) return;

        var (r, g, b) = HsvToRgb(_paletteHue, _paletteSat, _paletteVal);

        // 色域方块底色 = 当前色相的全饱和全亮色
        var hueRgb = HsvToRgb(_paletteHue, 1, 1);
        PaletteSvBox.Background = new SolidColorBrush(UiColor.FromArgb(255, hueRgb.R, hueRgb.G, hueRgb.B));

        if (PalettePreviewSwatch is not null)
            PalettePreviewSwatch.Background = new SolidColorBrush(UiColor.FromArgb(255, r, g, b));

        RefreshPaletteMarkers();

        if (syncInputs && !_suppressPaletteInputs)
        {
            _suppressPaletteInputs = true;
            try
            {
                var hex = $"#{r:X2}{g:X2}{b:X2}";
                if (!string.Equals(PaletteHexBox.Text, hex, StringComparison.OrdinalIgnoreCase))
                    PaletteHexBox.Text = hex;
                var rs = r.ToString();
                if (PaletteRBox.Text != rs) PaletteRBox.Text = rs;
                var gs = g.ToString();
                if (PaletteGBox.Text != gs) PaletteGBox.Text = gs;
                var bs = b.ToString();
                if (PaletteBBox.Text != bs) PaletteBBox.Text = bs;
            }
            finally { _suppressPaletteInputs = false; }
        }
    }

    /// <summary>把色域标记和色相条标记摆到当前 S/V/H 对应的位置。</summary>
    private void RefreshPaletteMarkers()
    {
        if (PaletteSvBox is null || PaletteHueBar is null) return;

        var w = PaletteSvBox.ActualWidth > 0 ? PaletteSvBox.ActualWidth : 224;
        var h = PaletteSvBox.ActualHeight > 0 ? PaletteSvBox.ActualHeight : 176;
        var x = _paletteSat * w - 9;
        var y = (1 - _paletteVal) * h - 9;
        Canvas.SetLeft(PaletteSvMarkerOuter, x);
        Canvas.SetTop(PaletteSvMarkerOuter, y);
        Canvas.SetLeft(PaletteSvMarker, x + 2);
        Canvas.SetTop(PaletteSvMarker, y + 2);

        var hh = PaletteHueBar.ActualHeight > 0 ? PaletteHueBar.ActualHeight : 176;
        Canvas.SetTop(PaletteHueMarker, _paletteHue / 360.0 * hh - 2);
    }

    private void PaletteSv_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (PaletteSvBox is null) return;
        var p = e.GetCurrentPoint(PaletteSvBox);
        if (e.Pointer.PointerDeviceType == PointerDeviceType.Mouse
            && !p.Properties.IsLeftButtonPressed) return;
        _paletteSvDragging = true;
        _paletteSvPointerId = e.Pointer.PointerId;
        PaletteSvBox.CapturePointer(e.Pointer);
        UpdatePaletteFromSv(p.Position);
        e.Handled = true;
    }

    private void PaletteSv_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_paletteSvDragging || e.Pointer.PointerId != _paletteSvPointerId || PaletteSvBox is null) return;
        UpdatePaletteFromSv(e.GetCurrentPoint(PaletteSvBox).Position);
        e.Handled = true;
    }

    private void PaletteSv_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_paletteSvDragging || e.Pointer.PointerId != _paletteSvPointerId) return;
        _paletteSvDragging = false;
        PaletteSvBox?.ReleasePointerCaptures();
        e.Handled = true;
    }

    private void PaletteSv_Cancelled(object sender, PointerRoutedEventArgs e)
    {
        if (!_paletteSvDragging) return;
        _paletteSvDragging = false;
        PaletteSvBox?.ReleasePointerCaptures();
    }

    private void UpdatePaletteFromSv(WinPoint p)
    {
        var w = PaletteSvBox.ActualWidth > 0 ? PaletteSvBox.ActualWidth : 224;
        var h = PaletteSvBox.ActualHeight > 0 ? PaletteSvBox.ActualHeight : 176;
        _paletteSat = Math.Clamp(p.X / w, 0, 1);
        _paletteVal = Math.Clamp(1 - p.Y / h, 0, 1);
        RefreshPaletteView(syncInputs: true);
    }

    private void PaletteHue_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (PaletteHueBar is null) return;
        var p = e.GetCurrentPoint(PaletteHueBar);
        if (e.Pointer.PointerDeviceType == PointerDeviceType.Mouse
            && !p.Properties.IsLeftButtonPressed) return;
        _paletteHueDragging = true;
        _paletteHuePointerId = e.Pointer.PointerId;
        PaletteHueBar.CapturePointer(e.Pointer);
        UpdatePaletteFromHue(p.Position);
        e.Handled = true;
    }

    private void PaletteHue_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_paletteHueDragging || e.Pointer.PointerId != _paletteHuePointerId || PaletteHueBar is null) return;
        UpdatePaletteFromHue(e.GetCurrentPoint(PaletteHueBar).Position);
        e.Handled = true;
    }

    private void PaletteHue_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_paletteHueDragging || e.Pointer.PointerId != _paletteHuePointerId) return;
        _paletteHueDragging = false;
        PaletteHueBar?.ReleasePointerCaptures();
        e.Handled = true;
    }

    private void PaletteHue_Cancelled(object sender, PointerRoutedEventArgs e)
    {
        if (!_paletteHueDragging) return;
        _paletteHueDragging = false;
        PaletteHueBar?.ReleasePointerCaptures();
    }

    private void UpdatePaletteFromHue(WinPoint p)
    {
        var hh = PaletteHueBar.ActualHeight > 0 ? PaletteHueBar.ActualHeight : 176;
        _paletteHue = Math.Clamp(p.Y / hh, 0, 1) * 360;
        RefreshPaletteView(syncInputs: true);
    }

    /// <summary>输入 #RRGGBB（# 可省略）：完整 6 位后立即更新色域/滑块/RGB 框。</summary>
    private void PaletteHexBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressPaletteInputs || PaletteHexBox is null) return;
        var raw = (PaletteHexBox.Text ?? string.Empty).Trim().TrimStart('#');
        if (raw.Length != 6) return;
        if (!byte.TryParse(raw.AsSpan(0, 2), NumberStyles.HexNumber, null, out var r) ||
            !byte.TryParse(raw.AsSpan(2, 2), NumberStyles.HexNumber, null, out var g) ||
            !byte.TryParse(raw.AsSpan(4, 2), NumberStyles.HexNumber, null, out var b)) return;

        var (h, s, v) = RgbToHsv(r, g, b);
        _paletteHue = h; _paletteSat = s; _paletteVal = v;
        RefreshPaletteView(syncInputs: true);
    }

    /// <summary>R/G/B 三个输入框任意一个变化：三者都能解析成 0-255 时立即生效。</summary>
    private void PaletteRgbBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressPaletteInputs || PaletteRBox is null) return;
        if (!byte.TryParse((PaletteRBox.Text ?? string.Empty).Trim(), out var r) ||
            !byte.TryParse((PaletteGBox.Text ?? string.Empty).Trim(), out var g) ||
            !byte.TryParse((PaletteBBox.Text ?? string.Empty).Trim(), out var b)) return;

        var (h, s, v) = RgbToHsv(r, g, b);
        _paletteHue = h; _paletteSat = s; _paletteVal = v;
        RefreshPaletteView(syncInputs: true);
    }

    private void PaletteApplyBtn_Click(object sender, RoutedEventArgs e)
    {
        var (r, g, b) = HsvToRgb(_paletteHue, _paletteSat, _paletteVal);

        if (_paletteMode == PaletteMode.Accent)
        {
            // 向导模式：把选的颜色应用为主题色
            var accentHex = $"#FF{r:X2}{g:X2}{b:X2}";
            BridgeSetAccent(accentHex);
            WizardSelectSwatch(accentHex);
            HidePanel(PalettePanel);
            return;
        }

        _inkColor = UiColor.FromArgb(255, r, g, b);
        if (InkPreviewPath is not null) InkPreviewPath.Stroke = new SolidColorBrush(_inkColor);
        // 自定义颜色不在预设网格里，清掉色块选中框
        foreach (var btn in ColorGrid.Children.OfType<Button>()) btn.BorderBrush = NoBrush;
        HidePanel(PalettePanel);
        StatusText.Text = $"已设置画笔颜色 #{r:X2}{g:X2}{b:X2}";
    }

    private void PaletteCancelBtn_Click(object sender, RoutedEventArgs e) => HidePanel(PalettePanel);

    /// <summary>HSV → RGB（h 0-360，s/v 0-1）。</summary>
    private static (byte R, byte G, byte B) HsvToRgb(double h, double s, double v)
    {
        h = ((h % 360) + 360) % 360;
        double c = v * s;
        double x = c * (1 - Math.Abs((h / 60.0) % 2 - 1));
        double m = v - c;
        double r, g, b;
        if (h < 60) { r = c; g = x; b = 0; }
        else if (h < 120) { r = x; g = c; b = 0; }
        else if (h < 180) { r = 0; g = c; b = x; }
        else if (h < 240) { r = 0; g = x; b = c; }
        else if (h < 300) { r = x; g = 0; b = c; }
        else { r = c; g = 0; b = x; }
        return ((byte)Math.Round((r + m) * 255), (byte)Math.Round((g + m) * 255), (byte)Math.Round((b + m) * 255));
    }

    /// <summary>RGB → HSV（h 0-360，s/v 0-1）。</summary>
    private static (double H, double S, double V) RgbToHsv(byte r8, byte g8, byte b8)
    {
        double r = r8 / 255.0, g = g8 / 255.0, b = b8 / 255.0;
        double max = Math.Max(r, Math.Max(g, b));
        double min = Math.Min(r, Math.Min(g, b));
        double d = max - min;
        double h = 0;
        if (d > 1e-9)
        {
            if (max == r) h = 60 * (((g - b) / d) % 6);
            else if (max == g) h = 60 * ((b - r) / d + 2);
            else h = 60 * ((r - g) / d + 4);
        }
        if (h < 0) h += 360;
        return (h, max <= 1e-9 ? 0 : d / max, max);
    }

    private static UiColor ParseColor(string hex)
    {
        hex = hex.TrimStart('#');
        return UiColor.FromArgb(
            Convert.ToByte(hex[..2], 16), Convert.ToByte(hex[2..4], 16),
            Convert.ToByte(hex[4..6], 16), Convert.ToByte(hex[6..8], 16));
    }

    // ---------- 批注：每个画面独立 ----------

    /// <summary>当前画面的笔画集合（实时画面用独立字段，图片用自己的那份）。</summary>
    private List<InkStrokeData> CurrentInkStore => _activeCapture?.InkStrokes ?? _liveInk;

    /// <summary>
    /// 把「固定输入层」上的坐标换算成「批注层内容」坐标。
    /// 批注层带了缩放/平移/旋转变换，而输入层始终铺满视口不受变换影响。
    /// TransformToVisual 会把两个元素之间的 RenderTransform 都算进去，
    /// 所以画面缩小、平移、移出屏幕后，黑色区域的点也能正确映射回画面内容坐标。
    /// </summary>
    private WinPoint ToInkContentPoint(WinPoint inputPoint)
    {
        try
        {
            return InputSurface.TransformToVisual(InkSurface).TransformPoint(inputPoint);
        }
        catch
        {
            return inputPoint;
        }
    }

    /// <summary>
    /// 清掉所有进行中的指针交互状态。切换工具/切换画面/复位/指针捕获丢失时都调用，
    /// 避免上一状态残留导致「箭头和笔叠加」「松手后还跟着移动」这类问题。
    /// 注意：只在画到一半（点数 &lt; 2，没有可见长度）的笔画会被丢弃；已成形的笔画保留。
    /// </summary>
    private void CancelPointerInteractions()
    {
        foreach (var session in _activeStrokes.Values)
        {
            if (session.Stroke.Points.Count < 2 && session.Stroke.Visual is not null)
            {
                InkSurface.Children.Remove(session.Stroke.Visual);
                session.Store.Remove(session.Stroke);
            }
        }
        _activeStrokes.Clear();
        _isPanning = false;
        _isErasing = false;
        HideEraserCursor();
    }

    /// <summary>把当前画面的笔画重新画到画布上，切换画面时调用。</summary>
    private void LoadInk()
    {
        // 切换画面：清掉正在进行的笔画/平移/擦除，防止旧画面的指针状态串到新画面
        CancelPointerInteractions();

        InkSurface.Children.Clear();
        foreach (var stroke in CurrentInkStore)
        {
            stroke.Visual = CreateInkVisual(stroke);
            InkSurface.Children.Add(stroke.Visual);
        }

        // 换了画面，上一个画面的撤销记录就作废
        _redo.Clear();
    }

    private static Polyline CreateInkVisual(InkStrokeData stroke)
    {
        var line = new Polyline
        {
            Stroke = new SolidColorBrush(stroke.Color),
            StrokeThickness = stroke.Width,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
            // 笔迹不参与命中的话，指针事件会稳定落在 InkSurface 上，橡皮判定不会被拦走
            IsHitTestVisible = false,
        };

        foreach (var pt in stroke.Points)
            line.Points.Add(pt);

        return line;
    }

    private void InkSurface_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        var pointerId = e.Pointer.PointerId;

        if (_toolMode == ToolMode.Select)
        {
            // 触摸交给 Manipulation 处理（双指缩放/平移），鼠标和笔用于拖动画面。
            if (e.Pointer.PointerDeviceType == PointerDeviceType.Touch) return;
            _isPanning = true;
            _panPointerId = pointerId;
            // 平移增量用「视口坐标」即可（ApplyPan 直接改 Translate），不必换算内容坐标。
            _lastPanPoint = e.GetCurrentPoint(InputSurface).Position;
            InputSurface.CapturePointer(e.Pointer);
            e.Handled = true;
            return;
        }

        // 画笔/橡皮都要用「批注层内容坐标」：输入层铺满视口不受变换，
        // 必须把点击位置换算回画面内容坐标，缩放下笔迹才不会错位。
        var p = ToInkContentPoint(e.GetCurrentPoint(InputSurface).Position);

        if (_toolMode == ToolMode.Eraser)
        {
            // 橡皮同一时刻只跟一个指针，避免多指互相改写 _lastErasePoint 导致擦除乱跳
            if (_isErasing) return;
            _isErasing = true;
            _erasePointerId = pointerId;
            _lastErasePoint = p;
            EraseAt(p);
            ShowEraserCursor(e.GetCurrentPoint(InkOverlay).Position);
            InputSurface.CapturePointer(e.Pointer);
            e.Handled = true;
            return;
        }

        // 画笔：每个指针独立建一笔，多指可同时书写。
        // 若该指针已有未结束的笔画（捕获丢失后残留），先按当前点收尾。
        if (_activeStrokes.ContainsKey(pointerId))
            FinishStroke(pointerId);

        var stroke = new InkStrokeData { Color = _inkColor, Width = _inkWidth };
        stroke.Points.Add(new WinPoint(p.X, p.Y));
        stroke.Visual = CreateInkVisual(stroke);
        InkSurface.Children.Add(stroke.Visual);
        var store = CurrentInkStore;
        store.Add(stroke);
        _activeStrokes[pointerId] = new StrokeSession { Stroke = stroke, Store = store };
        _history.Push(DrawAction.Add);

        InputSurface.CapturePointer(e.Pointer);
        e.Handled = true;
    }

    private void InkSurface_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        var pointerId = e.Pointer.PointerId;

        if (_isPanning && _toolMode == ToolMode.Select && pointerId == _panPointerId
            && e.Pointer.PointerDeviceType != PointerDeviceType.Touch)
        {
            // 平移用视口坐标增量（ApplyPan 直接改 Translate）
            var current = e.GetCurrentPoint(InputSurface).Position;
            ApplyPan(current.X - _lastPanPoint.X, current.Y - _lastPanPoint.Y);
            _lastPanPoint = current;
            e.Handled = true;
            return;
        }

        // 画笔/橡皮用批注层内容坐标，与 PointerPressed 保持一致
        var p = ToInkContentPoint(e.GetCurrentPoint(InputSurface).Position);

        if (_toolMode == ToolMode.Eraser)
        {
            // 没按住屏幕就不显示光标；只有发起擦除的那个指针按住时才摆出来
            if (!_isErasing || pointerId != _erasePointerId) return;

            // 借鉴 ShowWrite：两个 PointerMoved 之间按"橡皮半径的一半"为步长插值补点，
            // 再逐点擦除。拖得再快、事件被系统合并，路径上也不会留下没擦到的空隙。
            var dx = p.X - _lastErasePoint.X;
            var dy = p.Y - _lastErasePoint.Y;
            var dist = Math.Sqrt(dx * dx + dy * dy);
            var step = Math.Max(2.0, _eraserRadius * 0.5);
            if (dist < 2.0) return;

            var steps = Math.Max(1, (int)Math.Ceiling(dist / step));
            for (int i = 1; i <= steps; i++)
            {
                var t = (double)i / steps;
                EraseAt(new WinPoint(_lastErasePoint.X + dx * t, _lastErasePoint.Y + dy * t));
            }

            _lastErasePoint = p;
            ShowEraserCursor(e.GetCurrentPoint(InkOverlay).Position);
            e.Handled = true;
            return;
        }

        // 多指书写：按 PointerId 找到这一根手指自己那一笔，各画各的
        if (_toolMode != ToolMode.Pen ||
            !_activeStrokes.TryGetValue(pointerId, out var session) ||
            session.Stroke.Visual is null) return;

        var stroke = session.Stroke;

        // 手指比鼠标抖得多，触摸给更大的采样阈值，线条才不会糊成一团
        var threshold = e.Pointer.PointerDeviceType == PointerDeviceType.Touch ? 1.8 : 1.2;

        var last = stroke.Points[^1];
        if (Math.Abs(p.X - last.X) + Math.Abs(p.Y - last.Y) < threshold) return;

        stroke.Points.Add(new WinPoint(p.X, p.Y));
        stroke.Visual.Points.Add(new WinPoint(p.X, p.Y));
        e.Handled = true;
    }

    /// <summary>结束某一根手指/鼠标指针的那一笔，其它手指不受影响。</summary>
    private void FinishStroke(uint pointerId)
    {
        if (!_activeStrokes.Remove(pointerId, out var session)) return;

        var stroke = session.Stroke;
        // 只点了一下的笔画没有任何可见长度，直接丢掉，免得留下看不见的杂点
        if (stroke.Points.Count < 2 && stroke.Visual is not null)
        {
            InkSurface.Children.Remove(stroke.Visual);
            session.Store.Remove(stroke);
        }
    }

    private void InkSurface_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        var pointerId = e.Pointer.PointerId;

        // 只结束「发起者」那一根指针；别的指针还按着就不能提前收尾
        if (_isPanning && pointerId == _panPointerId)
        {
            _isPanning = false;
            try { InputSurface.ReleasePointerCapture(e.Pointer); } catch { }
            e.Handled = true;
            return;
        }

        if (_isErasing && pointerId == _erasePointerId)
        {
            _isErasing = false;
            HideEraserCursor();
            try { InputSurface.ReleasePointerCapture(e.Pointer); } catch { }
            e.Handled = true;
            return;
        }

        if (_toolMode == ToolMode.Pen && _activeStrokes.ContainsKey(pointerId))
        {
            FinishStroke(pointerId);
            try { InputSurface.ReleasePointerCapture(e.Pointer); } catch { }
            e.Handled = true;
        }
    }

    /// <summary>
    /// 指针捕获被系统收回时（切窗口、别的控件抢焦点、手势打断），按 PointerId 收尾
    /// 这一路交互。用 AddHandler 注册，且只处理自己这一路，不影响其它手指。
    /// </summary>
    private void InkSurface_PointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        var pointerId = e.Pointer.PointerId;

        if (_isPanning && pointerId == _panPointerId) _isPanning = false;
        if (_isErasing && pointerId == _erasePointerId)
        {
            _isErasing = false;
            HideEraserCursor();
        }
        if (_activeStrokes.ContainsKey(pointerId)) FinishStroke(pointerId);
    }

    // ---------- 橡皮：笔画擦除 / 范围擦除 ----------

    /// <summary>范围擦除显示圆环、笔画擦除显示小橡皮，都跟着指针走。</summary>
    private void ShowEraserCursor(WinPoint p)
    {
        _lastEraserCursorPos = p;
        if (_eraserMode == EraserMode.Area)
        {
            EraserCursorIcon.Visibility = Visibility.Collapsed;
            EraserCursorRing.Visibility = Visibility.Visible;

            // 擦除判定在 InkSurface 的内容坐标里做：半径 = 橡皮半径 + 笔画半宽
            // （见 StrokeTouchesPoint）。圆环画在不受 transform 影响的 InkOverlay 上，
            // 所以必须乘上画面缩放，否则放大后圆环会比实际擦除范围小一截。
            var scale = Math.Abs(InkTransform?.ScaleX ?? 1);
            var screenRadius = (_eraserRadius + _inkWidth / 2) * scale;
            var d = Math.Max(6.0, screenRadius * 2);
            EraserCursorRing.Width = d;
            EraserCursorRing.Height = d;
            Canvas.SetLeft(EraserCursorRing, p.X - d / 2);
            Canvas.SetTop(EraserCursorRing, p.Y - d / 2);
        }
        else
        {
            EraserCursorRing.Visibility = Visibility.Collapsed;
            EraserCursorIcon.Visibility = Visibility.Visible;
            Canvas.SetLeft(EraserCursorIcon, p.X - EraserCursorIcon.Width / 2);
            Canvas.SetTop(EraserCursorIcon, p.Y - EraserCursorIcon.Height / 2);
        }
    }

    private void HideEraserCursor()
    {
        if (EraserCursorRing is not null) EraserCursorRing.Visibility = Visibility.Collapsed;
        if (EraserCursorIcon is not null) EraserCursorIcon.Visibility = Visibility.Collapsed;
    }

    private void EraseAt(WinPoint p)
    {
        var store = CurrentInkStore;
        for (int i = store.Count - 1; i >= 0; i--)
        {
            if (!StrokeTouchesPoint(store[i], p)) continue;

            if (_eraserMode == EraserMode.Stroke)
                RemoveStroke(store, i);
            else
                SplitStrokeByEraser(store, i, p);
        }
    }

    private static double Distance(WinPoint a, WinPoint b)
    {
        var dx = a.X - b.X;
        var dy = a.Y - b.Y;
        return Math.Sqrt(dx * dx + dy * dy);
    }

    /// <summary>橡皮圆有没有碰到这一笔（笔迹有粗细，判定半径要把线宽算进去）。
    /// 必须按整段线判定，不能只看采样点：画得快的笔画点很稀，圆压在两点之间时
    /// 没有任何点落在圆里，只看点就会漏擦。</summary>
    private bool StrokeTouchesPoint(InkStrokeData stroke, WinPoint p)
    {
        var r = _eraserRadius + stroke.Width / 2;
        var pts = stroke.Points;
        if (pts.Count == 0) return false;

        for (int i = 0; i < pts.Count; i++)
        {
            if (Distance(pts[i], p) <= r) return true;
            if (i > 0 && SegmentTouchesCircle(pts[i - 1], pts[i], p, r)) return true;
        }
        return false;
    }

    /// <summary>线段和圆是否相交（标准点到线段最短距离判定）。</summary>
    private static bool SegmentTouchesCircle(WinPoint a, WinPoint b, WinPoint c, double r)
    {
        var dx = b.X - a.X;
        var dy = b.Y - a.Y;
        var len2 = dx * dx + dy * dy;
        if (len2 < 1e-9) return Distance(a, c) <= r;

        var t = ((c.X - a.X) * dx + (c.Y - a.Y) * dy) / len2;
        t = Math.Clamp(t, 0, 1);
        var qx = a.X + t * dx - c.X;
        var qy = a.Y + t * dy - c.Y;
        return qx * qx + qy * qy <= r * r;
    }

    private void RemoveStroke(List<InkStrokeData> store, int index)
    {
        var stroke = store[index];
        store.RemoveAt(index);
        if (stroke.Visual is not null)
            InkSurface.Children.Remove(stroke.Visual);
    }

    /// <summary>范围擦除：把笔画落在橡皮圆内的部分真正切掉，圆外部分保留成新段。
    /// 关键改进：按线段和圆求交（而不是只看采样点），否则画得快的笔画点很稀，
    /// 圆压在两点之间时一条线都删不掉，看起来像"图标移上去字还在"。</summary>
    private void SplitStrokeByEraser(List<InkStrokeData> store, int index, WinPoint p)
    {
        var stroke = store[index];
        var r = _eraserRadius + stroke.Width / 2;
        var pts = stroke.Points;

        var segments = new List<List<WinPoint>>();
        List<WinPoint>? current = null;

        void Flush()
        {
            if (current is { Count: >= 2 }) segments.Add(current);
            current = null;
        }

        for (int i = 1; i < pts.Count; i++)
        {
            var a = pts[i - 1];
            var b = pts[i];
            var outside = CircleOutsideIntervals(a, b, p, r);

            if (outside.Count == 0)
            {
                // 整段都在圆内
                Flush();
                continue;
            }

            foreach (var (s, e) in outside)
            {
                if (s > 0)
                {
                    // 段首在圆内，从上一个交点重新开始一段
                    Flush();
                    current = new List<WinPoint> { PointOnSegment(a, b, s) };
                }
                else
                {
                    // 从上一段延续（s==0 即 a 点），current 已有 a 就别重复加
                    current ??= new List<WinPoint> { a };
                }

                current.Add(PointOnSegment(a, b, e));
                if (e < 1) Flush();   // 这段在 b 之前进了圆，到此断开
            }
        }
        Flush();

        store.RemoveAt(index);
        if (stroke.Visual is not null) InkSurface.Children.Remove(stroke.Visual);

        var insertAt = index;
        foreach (var seg in segments)
        {
            var piece = new InkStrokeData { Color = stroke.Color, Width = stroke.Width };
            piece.Points.AddRange(seg);
            piece.Visual = CreateInkVisual(piece);
            InkSurface.Children.Add(piece.Visual);
            store.Insert(insertAt++, piece);
        }
    }

    /// <summary>线段上参数 t 处的点。</summary>
    private static WinPoint PointOnSegment(WinPoint a, WinPoint b, double t)
        => new(a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t);

    /// <summary>线段 a→b 上落在圆外的参数区间（0~2 段，均已夹在 [0,1]）。
    /// 圆内区间被挖掉，剩下的区间就是要保留的笔画。</summary>
    private static List<(double Start, double End)> CircleOutsideIntervals(
        WinPoint a, WinPoint b, WinPoint c, double r)
    {
        var dx = b.X - a.X;
        var dy = b.Y - a.Y;
        var A = dx * dx + dy * dy;
        var fx = a.X - c.X;
        var fy = a.Y - c.Y;

        if (A < 1e-9)
            return fx * fx + fy * fy > r * r ? new() { (0, 1) } : new();

        var B = 2 * (fx * dx + fy * dy);
        var C = fx * fx + fy * fy - r * r;
        var disc = B * B - 4 * A * C;
        if (disc <= 0)
            return C > 0 ? new() { (0, 1) } : new();   // 整段在圆外 / 整段在圆内

        var sqrt = Math.Sqrt(disc);
        var t1 = (-B - sqrt) / (2 * A);
        var t2 = (-B + sqrt) / (2 * A);

        var lo = Math.Max(0, t1);   // 进入圆的起点
        var hi = Math.Min(1, t2);   // 离开圆的终点
        if (lo >= hi) return new() { (0, 1) };   // 圆内区间为空

        var res = new List<(double, double)>();
        if (lo > 0) res.Add((0, lo));
        if (hi < 1) res.Add((hi, 1));
        return res;
    }

    // ---------- 点别处自动收起浮层 ----------

    private void RootGrid_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        var src = e.OriginalSource as DependencyObject;

        // 批注 / 橡皮浮层 + 三级调色板
        if (IsPanelOpen(InkOptionsPanel)
            && !IsWithin(src, InkOptionsPanel) && !IsWithin(src, PenToolBtn) && !IsWithin(src, PalettePanel))
        {
            HidePanel(InkOptionsPanel);
            HidePanel(PalettePanel);
        }
        if (IsPanelOpen(PalettePanel)
            && !IsWithin(src, PalettePanel) && !IsWithin(src, InkOptionsPanel))
        {
            HidePanel(PalettePanel);
        }

        if (IsPanelOpen(EraserOptionsPanel)
            && !IsWithin(src, EraserOptionsPanel) && !IsWithin(src, EraserToolBtn))
        {
            HidePanel(EraserOptionsPanel);
            ResetClearSlide();
        }

        // "更多"画面功能浮层：点浮层内部或"更多"按钮之外都收起
        if (FxOptionsPanel is not null && IsPanelOpen(FxOptionsPanel)
            && !IsWithin(src, FxOptionsPanel) && !IsWithinFxMoreButton(src))
        {
            HidePanel(FxOptionsPanel);
        }

        // 词典浮层：点面板和"词典"按钮之外收起
        if (DictPanel is not null && IsPanelOpen(DictPanel)
            && !IsWithin(src, DictPanel) && !IsWithin(src, DictToolBtn))
        {
            HidePanel(DictPanel);
        }

        // 预览栏（侧栏按钮和它互斥，点侧栏时应把它收掉）
        if (_previewRailOpen
            && !IsWithin(src, PreviewRail) && !IsWithin(src, PreviewToggleBtn))
        {
            TogglePreviewRail(false);
        }

        // 设置现在是独立窗口，由系统管理，主界面无需处理点击外部关闭
    }

    private static bool IsWithin(DependencyObject? node, DependencyObject container)
    {
        while (node is not null)
        {
            if (ReferenceEquals(node, container)) return true;
            node = VisualTreeHelper.GetParent(node);
        }

        return false;
    }

    /// <summary>沿祖先链判断这个元素是否位于某个 Tag=fx_more 的"更多"按钮内。</summary>
    private static bool IsWithinFxMoreButton(DependencyObject? node)
    {
        while (node is not null)
        {
            if (node is Button b && b.Tag as string == "fx_more") return true;
            node = VisualTreeHelper.GetParent(node);
        }
        return false;
    }

    // ---------- 全部画面：Ctrl + 滚轮缩放 ----------

    private void TaskViewScroller_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        // 缩放默认关闭（固定布局翻页），只在设置里打开后才响应 Ctrl+滚轮
        if (!_taskViewZoomEnabled) return;

        var ctrl = InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Control);
        if (!ctrl.HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down)) return;

        var delta = e.GetCurrentPoint(TaskViewScroller).Properties.MouseWheelDelta;
        var factor = delta > 0 ? 1.1 : 1 / 1.1;
        var target = Math.Clamp(TaskViewScroller.ZoomFactor * factor, 0.6, 2.5);

        TaskViewScroller.ChangeView(null, null, (float)target);
        e.Handled = true;
    }

    // ---------- 全部画面：鼠标拖拽平移（放大后也能拖着走） ----------

    private bool _tvDragging;
    private bool _tvMoved;
    private bool _suppressNextItemClick;
    private WinPoint _tvDragStart;
    private double _tvStartH;
    private double _tvStartV;

    private void TaskViewScroller_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (e.Pointer.PointerDeviceType != PointerDeviceType.Mouse) return;

        // 固定布局模式下交给 ScrollViewer 原生滚动，只有开了缩放才需要拖拽平移
        if (!_taskViewZoomEnabled) return;

        // 判断"有没有东西可拖"：内容比视口大，或放大后（zoom>1）总会有可平移的空间。
        // 注意别用 ScrollableWidth/Height：它们不把 zoom 算进去，放大后可能仍是 0。
        var z = TaskViewScroller.ZoomFactor > 0 ? TaskViewScroller.ZoomFactor : 1;
        var maxH = TaskViewScroller.ExtentWidth - TaskViewScroller.ViewportWidth / z;
        var maxV = TaskViewScroller.ExtentHeight - TaskViewScroller.ViewportHeight / z;
        if (maxH <= 0 && maxV <= 0) return;

        _tvDragging = true;
        _tvMoved = false;
        _tvDragStart = e.GetCurrentPoint(TaskViewScroller).Position;
        _tvStartH = TaskViewScroller.HorizontalOffset;
        _tvStartV = TaskViewScroller.VerticalOffset;
    }

    private void TaskViewScroller_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_tvDragging || e.Pointer.PointerDeviceType != PointerDeviceType.Mouse) return;

        var p = e.GetCurrentPoint(TaskViewScroller).Position;
        var dx = p.X - _tvDragStart.X;
        var dy = p.Y - _tvDragStart.Y;

        // 移动超过阈值才算拖拽（否则还是点击）
        if (Math.Abs(dx) + Math.Abs(dy) < 6) return;

        _tvMoved = true;

        var z = TaskViewScroller.ZoomFactor > 0 ? TaskViewScroller.ZoomFactor : 1;
        var maxH = Math.Max(0, TaskViewScroller.ExtentWidth - TaskViewScroller.ViewportWidth / z);
        var maxV = Math.Max(0, TaskViewScroller.ExtentHeight - TaskViewScroller.ViewportHeight / z);

        // 屏幕拖动 dx 像素 = 内容坐标 dx / z；再夹到有效范围里
        var newH = Math.Clamp(_tvStartH - dx / z, 0, maxH);
        var newV = Math.Clamp(_tvStartV - dy / z, 0, maxV);
        TaskViewScroller.ChangeView(newH, newV, null, disableAnimation: true);
        e.Handled = true;
    }

    private void TaskViewScroller_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_tvDragging) return;
        _tvDragging = false;

        // 真的拖过就吞掉接下来的 ItemClick，避免拖完松手反而切到了某张画面
        if (_tvMoved) _suppressNextItemClick = true;
        _tvMoved = false;
    }

    // ==================== 设置浮层：事件处理（子窗口） ====================
    private bool _suppressColumns;
    private bool _suppressRotation;
    private bool _suppressSoundToggle = true;
    private bool _suppressAutoClean;
    private bool _suppressSettingsNavSelection;

    private void SelectSettingsTab(string tag)
    {
        // 同步左侧 NavigationView 的选中项：原生选中指示条（左侧强调竖条 + 背景）
        // 只跟随 SelectedItem。以前只切右侧页面可见性、从没设过 SelectedItem，
        // 所以首次打开设置时侧栏没有任何选中指示，点过一次分类后才出现。
        var navItem = SettingsNav.MenuItems
            .OfType<NavigationViewItem>()
            .FirstOrDefault(i => (i.Tag as string) == tag);
        if (navItem is not null && !ReferenceEquals(SettingsNav.SelectedItem, navItem))
        {
            _suppressSettingsNavSelection = true;
            try { SettingsNav.SelectedItem = navItem; }
            finally { _suppressSettingsNavSelection = false; }
        }

        var pages = new[] { SettingsPageDisplay, SettingsPagePersonalize, SettingsPageData,
                            SettingsPageLinkage, SettingsPageAbout };
        var target = tag switch
        {
            "personalize" => SettingsPagePersonalize,
            "data" => SettingsPageData,
            "linkage" => SettingsPageLinkage,
            "about" => SettingsPageAbout,
            _ => SettingsPageDisplay,
        };
        foreach (var page in pages)
            page.Visibility = page == target ? Visibility.Visible : Visibility.Collapsed;

        if (tag == "about") RefreshAboutInfo();

        // 分页切换：淡入 + 轻微上移，Fluent 缓动曲线
        try
        {
            var transform = new TranslateTransform { Y = 10 };
            target.RenderTransform = transform;
            target.Opacity = 0;
            var sb = new Storyboard();
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            var duration = TimeSpan.FromMilliseconds(180);

            var op = new DoubleAnimation { From = 0, To = 1, Duration = duration, EasingFunction = ease };
            Storyboard.SetTarget(op, target);
            Storyboard.SetTargetProperty(op, "Opacity");
            sb.Children.Add(op);

            var ty = new DoubleAnimation { From = 10, To = 0, Duration = duration, EasingFunction = ease };
            Storyboard.SetTarget(ty, transform);
            Storyboard.SetTargetProperty(ty, "Y");
            sb.Children.Add(ty);
            sb.Begin();
        }
        catch { target.Opacity = 1; }
    }

    private void SettingsNav_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        // SelectSettingsTab 内部程序化设置 SelectedItem 时由它自己完成页面切换，这里不重复处理
        if (_suppressSettingsNavSelection) return;
        if (args.SelectedItem is not NavigationViewItem item) return;
        if (item.Tag is string tag) SelectSettingsTab(tag);
    }

    // ---------- 主题色 ----------


    private void BuildThemeSwatches()
    {
        ThemeColorPanel.Children.Clear();

        var white = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 255, 255, 255));
        var sys = new Button
        {
            Tag = "__system__",
            Style = (Style)SettingsContentGrid.Resources["ThemeSwatchBtn"],
            Background = new SolidColorBrush(GetSystemAccentColor()),
            BorderBrush = white,
            Content = new FontIcon { Glyph = "\uE7F8", FontSize = 14, Foreground = white },
        };
        ToolTipService.SetToolTip(sys, "跟随系统主题色");
        sys.Click += ThemeSwatch_Click;
        ThemeColorPanel.Children.Add(sys);

        foreach (var hex in ThemeColors)
        {
            var dot = new Button
            {
                Tag = hex,
                Style = (Style)SettingsContentGrid.Resources["ThemeSwatchBtn"],
                Background = new SolidColorBrush(ParseColor(hex)),
                BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(0, 0, 0, 0)),
            };
            ToolTipService.SetToolTip(dot, "主题色 " + hex);
            dot.Click += ThemeSwatch_Click;
            ThemeColorPanel.Children.Add(dot);
        }
    }

    private void ThemeSwatch_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string hex) return;
        var isSystem = hex == "__system__";
        BridgeSetAccent(isSystem ? "__system__" : hex);
        SelectSwatch(hex);
        ShowStatus(isSystem ? "已跟随系统主题色" : "已切换主题色");
    }

    private void SelectSwatch(string tag)
    {
        var transparent = new SolidColorBrush(Windows.UI.Color.FromArgb(0, 0, 0, 0));
        var white = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 255, 255, 255));
        foreach (var b in ThemeColorPanel.Children.OfType<Button>())
            b.BorderBrush = (b.Tag as string) == tag ? white : transparent;
    }

    // ---------- 显示 ----------

    private void FullScreenSwitch_Toggled(object sender, RoutedEventArgs e)
        => BridgeSetFullScreen(FullScreenSwitch.IsOn);

    private void TaskViewZoomSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_suppressColumns) return;
        BridgeSetTaskViewZoom(TaskViewZoomSwitch.IsOn);
    }

    private void TaskViewColumnsCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressColumns || TaskViewColumnsCombo.SelectedItem is not ComboBoxItem item) return;
        var value = item.Tag as string ?? item.Tag?.ToString();
        if (int.TryParse(value, out var columns))
            BridgeSetTaskViewColumns(columns);
    }

    private void SharpenAmountSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_suppressSharpenSlider) return;

        _sharpenAmount = Math.Clamp(e.NewValue, 1, 10);
        ApplicationData.Current.LocalSettings.Values["SharpenAmount"] = _sharpenAmount;
        if (SharpenAmountText is not null) SharpenAmountText.Text = _sharpenAmount.ToString("0.0");
        ShowStatus($"锐化强度：{_sharpenAmount:0.0}");

        // 已经开着锐化时，拖动滑块立即看到效果；版本号机制会丢掉旧强度的结果。
        if (_fxSharpen && _activeCapture is not null)
            _ = ApplyFxToCurrentCapture(reportStatus: true);
    }

    private static double ReadSharpenAmount()
    {
        var values = ApplicationData.Current.LocalSettings.Values;
        if (values.TryGetValue("SharpenAmount", out var raw))
        {
            double v = raw switch
            {
                double d => d,
                int i => i,
                long l => l,
                float f => f,
                string s when double.TryParse(s, out var sd) => sd,
                _ => 5.0,
            };
            if (double.IsFinite(v)) return Math.Clamp(v, 1, 10);
        }
        return 5.0;
    }

    private void CameraRotationCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressRotation || CameraRotationCombo.SelectedItem is not ComboBoxItem item) return;
        var value = item.Tag as string ?? item.Tag?.ToString();
        if (int.TryParse(value, out var degrees))
            BridgeSetCameraRotation(degrees);
    }

    private async void SettingsCameraCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressCamera || SettingsCameraCombo.SelectedItem is not ComboBoxItem item) return;
        if (item.Tag is not string deviceId) return;
        await BridgeSwitchCameraAsync(deviceId);
    }
    private bool _suppressCamera;

    // ---------- 音效 ----------

    private void ShutterSoundSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_suppressSoundToggle) return;
        BridgeSetShutterSound(ShutterSoundSwitch.IsOn);
        ShowStatus(ShutterSoundSwitch.IsOn ? "拍照音效：开" : "拍照音效：关");
    }

    private async void ChooseShutterSoundBtn_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FileOpenPicker();
            picker.FileTypeFilter.Add(".mp3");
            picker.FileTypeFilter.Add(".wav");
            picker.FileTypeFilter.Add(".m4a");
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(App.MainWin!);
            WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);
            var file = await picker.PickSingleFileAsync();
            if (file is null) return;
            BridgeSetCustomSound(file);
            UpdateShutterSoundText();
            ShowStatus($"拍照音效：{file.Name}");
        }
        catch (Exception ex) { ShowStatus($"设置音效失败：{ex.Message}"); }
    }

    private void ResetShutterSoundBtn_Click(object sender, RoutedEventArgs e)
    {
        BridgeResetShutterSound();
        UpdateShutterSoundText();
        ShowStatus("拍照音效：已恢复默认");
    }

    private void UpdateShutterSoundText()
    {
        var settings = ApplicationData.Current.LocalSettings;
        ShutterSoundText.Text = settings.Values.TryGetValue(ShutterSoundNameKey, out var n) && n is string name
            ? name
            : "默认音效";
    }

    // ---------- 数据 ----------

    private async void ChangeSaveFolderBtn_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FolderPicker();
            picker.FileTypeFilter.Add("*");
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(App.MainWin!);
            WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);
            var folder = await picker.PickSingleFolderAsync();
            if (folder is null) return;
            var path = CameraService.SetSaveFolder(folder);
            SavePathBox.Text = path;
            ShowStatus("保存位置已更新");
        }
        catch (Exception ex) { ShowStatus($"设置保存位置失败：{ex.Message}"); }
    }

    private void SavePathBox_GotFocus(object sender, RoutedEventArgs e) => SavePathBox.SelectAll();

    private void SavePathBox_KeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        if (e.Key != Windows.System.VirtualKey.Enter) return;
        e.Handled = true;
        _ = ApplySavePathAsync();
    }

    private void ApplySavePathBtn_Click(object sender, RoutedEventArgs e) => _ = ApplySavePathAsync();

    private async Task ApplySavePathAsync()
    {
        var typed = SavePathBox.Text.Trim();
        if (typed.Length == 0)
        {
            CameraService.ResetSaveFolder();
            SavePathBox.Text = CameraService.GetSaveFolderDisplay();
            ShowStatus("保存位置：已恢复默认");
            return;
        }
        try
        {
            var folder = await StorageFolder.GetFolderFromPathAsync(typed);
            var path = CameraService.SetSaveFolder(folder);
            SavePathBox.Text = path;
            ShowStatus($"保存位置：{path}");
        }
        catch (Exception ex) { ShowStatus($"路径无效：{ex.Message}"); }
    }

    private void AutoCleanCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressAutoClean || AutoCleanCombo.SelectedItem is not ComboBoxItem item || item.Tag is not int days)
            return;
        BridgeSetAutoClean(days);
    }

    // ---------- 加载当前状态 ----------

    private void LoadAllSettings()
    {
        var settings = ApplicationData.Current.LocalSettings.Values;

        // 全屏
        FullScreenSwitch.IsOn = App.MainWin?.IsFullScreen ?? true;

        // 手势缩放
        _suppressColumns = true;
        TaskViewZoomSwitch.IsOn = settings.TryGetValue("TaskViewZoomEnabled", out var zv) && zv is bool zb && zb;
        TaskViewColumnsCombo.SelectedItem = TaskViewColumnsCombo.Items
            .OfType<ComboBoxItem>()
            .FirstOrDefault(i => (i.Tag as string ?? i.Tag?.ToString()) == BridgeGetTaskViewColumns().ToString());
        _suppressColumns = false;

        // 锐化强度
        _suppressSharpenSlider = true;
        _sharpenAmount = ReadSharpenAmount();
        SharpenAmountSlider.Value = _sharpenAmount;
        SharpenAmountText.Text = _sharpenAmount.ToString("0.0");
        _suppressSharpenSlider = false;

        // 摄像头方向
        _suppressRotation = true;
        var rot = settings.TryGetValue("CameraRotation", out var rv) && rv is int ri ? ri : 0;
        CameraRotationCombo.SelectedItem = CameraRotationCombo.Items
            .OfType<ComboBoxItem>()
            .FirstOrDefault(i => (i.Tag as string ?? i.Tag?.ToString()) == rot.ToString())
            ?? CameraRotationCombo.Items[0];
        _suppressRotation = false;

        // 摄像头列表
        _suppressCamera = true;
        SettingsCameraCombo.Items.Clear();
        var cameras = BridgeGetCameras();
        foreach (var (id, name) in cameras)
            SettingsCameraCombo.Items.Add(new ComboBoxItem { Content = name, Tag = id });
        var currentId = BridgeGetCurrentCameraId();
        var idx = cameras.FindIndex(c => c.Id == currentId);
        SettingsCameraCombo.SelectedIndex = idx >= 0 ? idx : (cameras.Count > 0 ? 0 : -1);
        _suppressCamera = false;

        // 主题色选中态
        var accent = settings.TryGetValue("AccentChoice", out var ac) && ac is string s ? s : "system";
        SelectSwatch(accent == "system" ? "__system__" : accent);

        // 外观模式（跟随系统 / 浅色 / 深色）
        _suppressThemeMode = true;
        var themeMode = settings.TryGetValue(ThemeModeKey, out var tm) && tm is string tms ? tms : "system";
        ThemeModeCombo.SelectedItem = ThemeModeCombo.Items
            .OfType<ComboBoxItem>()
            .FirstOrDefault(i => (i.Tag as string) == themeMode) ?? ThemeModeCombo.Items[0];
        _suppressThemeMode = false;

        // 音效
        _suppressSoundToggle = true;
        var on = true;
        if (settings.TryGetValue(ShutterSoundOnKey, out var son))
        {
            on = son switch
            {
                bool b => b,
                int i => i != 0,
                long l => l != 0,
                string s2 when bool.TryParse(s2, out var sb) => sb,
                _ => true,
            };
        }
        ShutterSoundSwitch.IsOn = on;
        _suppressSoundToggle = false;
        UpdateShutterSoundText();

        // 保存位置
        SavePathBox.Text = CameraService.GetSaveFolderDisplay();

        // 自动清理
        _suppressAutoClean = true;
        if (AutoCleanCombo.Items.Count == 0)
        {
            AutoCleanCombo.Items.Add(new ComboBoxItem { Content = "关闭", Tag = 0 });
            AutoCleanCombo.Items.Add(new ComboBoxItem { Content = "7 天", Tag = 7 });
            AutoCleanCombo.Items.Add(new ComboBoxItem { Content = "30 天", Tag = 30 });
            AutoCleanCombo.Items.Add(new ComboBoxItem { Content = "90 天", Tag = 90 });
        }
        var days = BridgeGetAutoCleanDays();
        foreach (ComboBoxItem it in AutoCleanCombo.Items)
            if (it.Tag is int d && d == days) { AutoCleanCombo.SelectedItem = it; break; }
        _suppressAutoClean = false;

        // 展台联动（共享 JSON 配置，托盘程序每次轮询都会重新读）
        LoadLauncherSettings();

        // 关于页：版本号 / 自动检查更新开关 / 上次检查结果
        RefreshAboutInfo();
    }

    // ---------- 关于 / 自动更新（GitHub Releases） ----------

    private const string AutoCheckUpdateKey = "AutoCheckUpdate";
    private const string UpdateLastCheckKey = "UpdateLastCheck";

    private bool _suppressAutoCheckUpdate = true;
    private bool _updateChecking;
    private bool _updateInstalling;
    private CancellationTokenSource? _updateInstallCts;
    private UpdateCheckResult? _latestUpdate;
    private DispatcherQueueTimer? _startupUpdateTimer;

    private static string GetCurrentVersionFull()
    {
        try
        {
            var v = Windows.ApplicationModel.Package.Current.Id.Version;
            return $"{v.Major}.{v.Minor}.{v.Build}.{v.Revision}";
        }
        catch { return "1.0.1.0"; }
    }

    private static bool ReadAutoCheckUpdate()
    {
        // 默认开启；兼容 LocalSettings 里存成 bool / int / string 的情况
        var v = ApplicationData.Current.LocalSettings.Values;
        if (!v.TryGetValue(AutoCheckUpdateKey, out var o) || o is null) return true;
        return o switch
        {
            bool b => b,
            int i => i != 0,
            long l => l != 0,
            string s when bool.TryParse(s, out var sb) => sb,
            _ => true,
        };
    }

    /// <summary>刷新"关于"页上的动态内容：版本号、自动检查更新开关、更新状态。</summary>
    private void RefreshAboutInfo()
    {
        if (AboutAppVersionText is null) return;

        var full = GetCurrentVersionFull();
        var shortVer = full.EndsWith(".0") ? full[..^2] : full;
        if (SettingsHeaderVersionText is not null)
            SettingsHeaderVersionText.Text = $"青柠展台 · {shortVer}";

        var arch = "";
        try
        {
            arch = " · " + Windows.ApplicationModel.Package.Current.Id.Architecture.ToString().ToLowerInvariant();
        }
        catch { }
        AboutAppVersionText.Text = $"版本 {full}{arch} · WinUI 3";

        _suppressAutoCheckUpdate = true;
        AutoCheckUpdateSwitch.IsOn = ReadAutoCheckUpdate();
        _suppressAutoCheckUpdate = false;

        if (_latestUpdate is not null)
        {
            ApplyUpdateResultToAbout(_latestUpdate);
        }
        else
        {
            var last = ReadLastUpdateCheckText();
            AboutUpdateStatusText.Text = string.IsNullOrEmpty(last)
                ? "点击「检查更新」获取最新版本"
                : $"当前版本 v{UpdateService.FormatVersion(UpdateService.GetCurrentVersion())} · 上次检查：{last}";
        }
    }

    private static string ReadLastUpdateCheckText()
    {
        var v = ApplicationData.Current.LocalSettings.Values;
        return v.TryGetValue(UpdateLastCheckKey, out var o) && o is string s ? s : "";
    }

    /// <summary>启动后延迟几秒静默检查更新；窗口加载完成时调用。</summary>
    private void StartStartupUpdateCheck()
    {
        if (!ReadAutoCheckUpdate()) return;
        _startupUpdateTimer ??= DispatcherQueue.CreateTimer();
        _startupUpdateTimer.Stop();
        _startupUpdateTimer.Interval = TimeSpan.FromSeconds(4);
        _startupUpdateTimer.IsRepeating = false;
        _startupUpdateTimer.Tick -= StartupUpdateTimer_Tick;
        _startupUpdateTimer.Tick += StartupUpdateTimer_Tick;
        _startupUpdateTimer.Start();
    }

    private async void StartupUpdateTimer_Tick(DispatcherQueueTimer sender, object args)
    {
        sender.Stop();
        if (_updateChecking || _updateInstalling) return;
        await CheckForUpdatesAsync(manual: false);
    }

    private async void CheckUpdateBtn_Click(object sender, RoutedEventArgs e)
        => await CheckForUpdatesAsync(manual: true);

    private void AutoCheckUpdateSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_suppressAutoCheckUpdate) return;
        var on = AutoCheckUpdateSwitch.IsOn;
        ApplicationData.Current.LocalSettings.Values[AutoCheckUpdateKey] = on;
        ShowStatus(on ? "已开启启动时自动检查更新" : "已关闭启动时自动检查更新");
        if (on && _latestUpdate is null && !_updateChecking) _ = CheckForUpdatesAsync(manual: false);
    }

    private void OpenReleasePage_Click(object sender, RoutedEventArgs e)
    {
        var url = _latestUpdate is not null && !string.IsNullOrWhiteSpace(_latestUpdate.ReleaseUrl)
            ? _latestUpdate.ReleaseUrl
            : UpdateService.ReleasesPageUrl;
        OpenInBrowser(url);
    }

    private static void OpenInBrowser(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
    }

    private async Task CheckForUpdatesAsync(bool manual)
    {
        if (_updateChecking || _updateInstalling) return;
        _updateChecking = true;

        if (CheckUpdateBtn is not null)
        {
            CheckUpdateBtn.IsEnabled = false;
            CheckUpdateBtn.Content = "检查中…";
        }
        if (manual && AboutUpdateStatusText is not null)
            AboutUpdateStatusText.Text = "正在检查更新…";

        try
        {
            var result = await UpdateService.CheckAsync();
            _latestUpdate = result;
            var stamp = DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm");
            ApplicationData.Current.LocalSettings.Values[UpdateLastCheckKey] = stamp;
            ApplyUpdateResultToAbout(result);

            if (result.HasUpdate)
            {
                var ver = UpdateService.FormatVersion(result.LatestVersion!);
                StatusText.Text = result.HasDownload
                    ? $"发现新版本 v{ver}，可在 设置 → 关于 中下载更新"
                    : $"发现新版本 v{ver}，请前往 GitHub 发布页下载";
            }
            else if (manual)
            {
                var cur = UpdateService.FormatVersion(result.CurrentVersion);
                StatusText.Text = result.HasRelease ? $"当前已是最新版本 v{cur}" : "暂无可用发布版本";
            }
        }
        catch (Exception ex)
        {
            LogDiag("CheckUpdate", ex);
            if (manual)
            {
                if (AboutUpdateStatusText is not null)
                    AboutUpdateStatusText.Text = "检查更新失败，请检查网络连接后重试";
                ShowStatus("检查更新失败，请检查网络连接");
            }
        }
        finally
        {
            _updateChecking = false;
            if (CheckUpdateBtn is not null)
            {
                CheckUpdateBtn.IsEnabled = true;
                CheckUpdateBtn.Content = "检查更新";
            }
        }
    }

    private void ApplyUpdateResultToAbout(UpdateCheckResult result)
    {
        if (AboutUpdateStatusText is null || AboutUpdatePanel is null) return;

        var cur = UpdateService.FormatVersion(result.CurrentVersion);
        var stamp = ReadLastUpdateCheckText();
        var stampSuffix = string.IsNullOrEmpty(stamp) ? "" : $" · 检查于 {stamp}";

        if (!result.HasRelease || result.LatestVersion is null)
        {
            AboutUpdateStatusText.Text = $"当前版本 v{cur}{stampSuffix} · 仓库暂未发布可用版本";
            AboutUpdatePanel.Visibility = Visibility.Collapsed;
            return;
        }

        if (!result.HasUpdate)
        {
            AboutUpdateStatusText.Text = $"当前版本 v{cur}，已是最新版本{stampSuffix}";
            AboutUpdatePanel.Visibility = Visibility.Collapsed;
            return;
        }

        var latest = UpdateService.FormatVersion(result.LatestVersion);
        AboutUpdateStatusText.Text = $"发现新版本 v{latest}（当前 v{cur}）{stampSuffix}";
        AboutUpdateTitleText.Text = $"v{latest} 更新内容";
        var notes = string.IsNullOrWhiteSpace(result.Notes) ? "该版本没有附更新说明，可直接下载安装。" : result.Notes.Trim();
        if (notes.Length > 800) notes = notes[..800] + "…";
        AboutUpdateNotesText.Text = notes;

        InstallUpdateBtn.Content = result.HasDownload ? "下载并安装" : "打开发布页";
        InstallUpdateBtn.IsEnabled = !_updateInstalling;
        AboutReleasePageBtn.IsEnabled = !_updateInstalling;
        if (!_updateInstalling)
        {
            UpdateProgressBar.Visibility = Visibility.Collapsed;
            UpdateProgressBar.Value = 0;
        }
        AboutUpdatePanel.Visibility = Visibility.Visible;
    }

    private async void InstallUpdateBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_updateInstalling) return;
        var upd = _latestUpdate;
        if (upd is null || !upd.HasUpdate) return;

        if (!upd.HasDownload)
        {
            OpenInBrowser(string.IsNullOrWhiteSpace(upd.ReleaseUrl) ? UpdateService.ReleasesPageUrl : upd.ReleaseUrl);
            return;
        }

        _updateInstalling = true;
        InstallUpdateBtn.IsEnabled = false;
        InstallUpdateBtn.Content = "正在下载…";
        AboutReleasePageBtn.IsEnabled = false;
        UpdateProgressBar.Visibility = Visibility.Visible;
        UpdateProgressBar.Value = 0;
        AboutUpdateStatusText.Text = "正在下载更新安装包…";

        _updateInstallCts?.Cancel();
        var cts = new CancellationTokenSource();
        _updateInstallCts = cts;
        string? filePath = null;
        var installed = false;

        try
        {
            var dir = System.IO.Path.Combine(ApplicationData.Current.LocalFolder.Path, "updates");
            System.IO.Directory.CreateDirectory(dir);
            foreach (var old in System.IO.Directory.GetFiles(dir))
            {
                try { System.IO.File.Delete(old); } catch { }
            }

            var fileName = string.IsNullOrWhiteSpace(upd.AssetName)
                ? "LimeStage-update.msix"
                : System.IO.Path.GetFileName(upd.AssetName);
            filePath = System.IO.Path.Combine(dir, fileName);

            var progress = new Progress<double>(p => DispatcherQueue.TryEnqueue(() =>
            {
                if (!_updateInstalling) return;
                var pct = Math.Clamp(p * 100, 0, 100);
                UpdateProgressBar.Value = pct;
                AboutUpdateStatusText.Text = $"正在下载更新安装包… {pct:0}%";
            }));
            var status = new Progress<string>(s => DispatcherQueue.TryEnqueue(() =>
            {
                if (!_updateInstalling) return;
                InstallUpdateBtn.Content = s;
            }));

            await UpdateService.DownloadAsync(upd.DownloadUrl, filePath, upd.AssetSize, progress, status, cts.Token);

            var info = new System.IO.FileInfo(filePath);
            if (!info.Exists || info.Length < 1024)
                throw new InvalidDataException("下载的更新包不完整");
            if (upd.AssetSize > 0 && info.Length != upd.AssetSize)
                throw new InvalidDataException($"更新包大小不一致（{info.Length} / {upd.AssetSize}）");

            UpdateProgressBar.Value = 100;
            InstallUpdateBtn.Content = "正在安装…";
            AboutUpdateStatusText.Text = "下载完成，正在安装更新（应用可能会自动关闭）…";
            cts.Token.ThrowIfCancellationRequested();

            await UpdateService.InstallAsync(filePath, cts.Token);
            installed = true;

            // 正常情况下系统会在安装时关闭本应用；还能走到这里说明需要手动重启
            InstallUpdateBtn.Content = "已安装";
            AboutUpdateStatusText.Text = "更新已安装，请重新启动青柠展台";
            StatusText.Text = "更新已安装，请重新启动青柠展台";
        }
        catch (OperationCanceledException)
        {
            AboutUpdateStatusText.Text = "已取消更新";
        }
        catch (AggregateException aex)
        {
            // 所有下载源（直连+镜像）都失败：此时本地只有残缺文件，绝不能拿去安装
            LogDiag("DownloadUpdate", aex);
            var inner = aex.InnerExceptions.Count > 0 ? aex.InnerExceptions[^1].Message : aex.Message;
            AboutUpdateStatusText.Text = "下载失败，直连与镜像源均不可用：" + inner;
            InstallUpdateBtn.Content = "重新下载并安装";
        }
        catch (Exception ex)
        {
            LogDiag("InstallUpdate", ex);
            // 静默部署失败（如开发版/权限受限）→ 退回系统安装界面，由用户在安装窗口确认
            var opened = false;
            try
            {
                if (filePath is not null && System.IO.File.Exists(filePath))
                {
                    Process.Start(new ProcessStartInfo(filePath) { UseShellExecute = true });
                    opened = true;
                }
            }
            catch { }

            AboutUpdateStatusText.Text = opened
                ? "自动安装未成功，已打开系统安装窗口，请按提示完成更新"
                : "更新安装失败：" + ex.Message;
            InstallUpdateBtn.Content = "重新下载并安装";
        }
        finally
        {
            if (!installed)
            {
                _updateInstalling = false;
                if (InstallUpdateBtn is not null) InstallUpdateBtn.IsEnabled = true;
                if (AboutReleasePageBtn is not null) AboutReleasePageBtn.IsEnabled = true;
            }
        }
    }

    private void ShowStatus(string text)
    {
        SettingsStatusText.Text = text;
        SettingsStatusPill.Visibility = Visibility.Visible;
        _settingsStatusTimer ??= DispatcherQueue.CreateTimer();
        _settingsStatusTimer.Interval = TimeSpan.FromSeconds(6);
        _settingsStatusTimer.Tick += (_, _) =>
        {
            _settingsStatusTimer.Stop();
            SettingsStatusText.Text = "状态实时同步中";
        };
        _settingsStatusTimer.Start();
    }

    // ==================== 设置项状态回传（浮层 -> 主页面状态） ====================

    internal static Windows.UI.Color BridgeGetSystemAccent() => GetSystemAccentColor();
    internal static Windows.UI.Color BridgeParseColor(string hex) => ParseColor(hex);
    internal static int BridgeGetAutoCleanDays() => GetAutoCleanDays();

    internal void BridgeSetAccent(string choice)
    {
        var isSystem = choice == "__system__";
        ApplyAccent(isSystem ? GetSystemAccentColor() : ParseColor(choice));
        ApplicationData.Current.LocalSettings.Values[AccentChoiceKey] = isSystem ? "system" : choice;
        RefreshToolButtonColors();
        StatusText.Text = isSystem ? "已跟随系统主题色" : "已切换主题色";
    }

    internal void BridgeSetFullScreen(bool on) => App.MainWin?.SetFullScreen(on);

    internal void BridgeSetTaskViewZoom(bool on)
    {
        _taskViewZoomEnabled = on;
        ApplicationData.Current.LocalSettings.Values["TaskViewZoomEnabled"] = on;
        TaskViewScroller.ZoomMode = on ? ZoomMode.Enabled : ZoomMode.Disabled;
        TaskViewScroller.HorizontalScrollMode = on ? ScrollMode.Enabled : ScrollMode.Disabled;
        TaskViewScroller.HorizontalScrollBarVisibility = on ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
        if (!on) TaskViewScroller.ChangeView(0, null, 1, disableAnimation: true);
        UpdateTaskViewCenterHeight();
        StatusText.Text = on ? "已开启总览缩放" : "已关闭总览缩放（固定布局）";
    }

    internal void BridgeSetTaskViewColumns(int columns)
    {
        _taskViewColumns = Math.Clamp(columns, 2, 5);
        ApplicationData.Current.LocalSettings.Values["TaskViewColumns"] = _taskViewColumns;
        UpdateTaskViewItemSize();
        StatusText.Text = $"全部画面：一行 {_taskViewColumns} 个";
    }

    internal void BridgeSetCameraRotation(int degrees)
    {
        _cameraRotation = RotationFromDegrees(degrees);
        ApplicationData.Current.LocalSettings.Values["CameraRotation"] = degrees;
        _camera.SetRotation(_cameraRotation);
        _rotation = degrees;
        ApplyRotation();
        StatusText.Text = degrees == 0 ? "摄像头方向：默认" : $"摄像头方向：旋转 {degrees}°";
    }

    internal async Task BridgeSwitchCameraAsync(string deviceId)
    {
        if (deviceId == _camera.CurrentDeviceId) return;
        try
        {
            await _camera.SwitchDeviceAsync(deviceId);
            _camera.SetRotation(_cameraRotation);
            var source = _camera.CreatePreviewSource();
            if (source is not null) SetPreviewSource(source);
            FrozenImage.Visibility = Visibility.Collapsed;
            _isFrozen = false;
            SetFreezeLabel("锁定");
            _liveThumbHasFrame = false;
            UpdateLiveThumbTimer();
            StatusText.Text = "已切换摄像头";
        }
        catch (Exception ex) { StatusText.Text = $"切换摄像头失败：{ex.Message}"; }
    }

    internal void BridgeSetShutterSound(bool on)
    {
        _shutterSoundOn = on;
        ApplicationData.Current.LocalSettings.Values[ShutterSoundOnKey] = on;
    }

    internal void BridgeSetCustomSound(StorageFile file)
    {
        var token = StorageApplicationPermissions.FutureAccessList.Add(file);
        var settings = ApplicationData.Current.LocalSettings;
        settings.Values[ShutterSoundTokenKey] = token;
        settings.Values[ShutterSoundNameKey] = file.Name;
        _customSoundLoaded = false;
        _defaultSoundLoaded = false;
        if (_shutterPlayer is not null) _shutterPlayer.Source = null;
    }

    internal void BridgeResetShutterSound()
    {
        var settings = ApplicationData.Current.LocalSettings;
        if (settings.Values.TryGetValue(ShutterSoundTokenKey, out var token) && token is string t)
        {
            try { StorageApplicationPermissions.FutureAccessList.Remove(t); } catch { }
        }
        settings.Values.Remove(ShutterSoundTokenKey);
        settings.Values.Remove(ShutterSoundNameKey);
        _customSoundLoaded = false;
        _defaultSoundLoaded = false;
        if (_shutterPlayer is not null) _shutterPlayer.Source = null;
    }

    internal int BridgeGetTaskViewColumns() => _taskViewColumns;

    internal List<(string Id, string Name)> BridgeGetCameras()
        => _cameras.Select(c => (c.Id, c.Name)).ToList();

    internal string? BridgeGetCurrentCameraId() => _camera.CurrentDeviceId;

    internal void BridgeSetAutoClean(int days)
    {
        ApplicationData.Current.LocalSettings.Values["AutoCleanDays"] = days;
        if (days > 0) _ = RunAutoCleanupAsync(days);
    }

    // ==================== 展台联动（共享 JSON 配置 + 独立托盘程序） ====================
    // XAML 里 ToggleSwitch 的初始值会在初始化时触发事件，抑制掉，
    // 否则会把刚从配置文件读出来的值覆盖回去。
    private bool _suppressLauncherToggle = true;
    private DispatcherQueueTimer? _launcherStatusTimer;
    private DispatcherQueueTimer? _settingsStatusTimer;
    private string _lastLauncherStatusKey = string.Empty;

    /// <summary>取当前打包身份的 AUMID（PackageFamilyName!AppId），未打包运行返回空。</summary>
    private static string GetCurrentAumid()
    {
        try
        {
            var family = Windows.ApplicationModel.Package.Current.Id.FamilyName;
            return string.IsNullOrWhiteSpace(family) ? string.Empty : family + "!App";
        }
        catch { return string.Empty; }
    }

    private void LoadLauncherSettings()
    {
        var cfg = LauncherConfig.Load();

        _suppressLauncherToggle = true;
        LauncherAutoStartSwitch.IsOn = cfg.StartWithWindows;
        _suppressLauncherToggle = false;

            RefreshLauncherTargetsUI(cfg);
            CleanupOldStageDirs();
            RefreshLauncherStatus();
        }

    /// <summary>按当前配置重建检测目标列表。行数不多，直接代码生成，避免容器复用串味。</summary>
    private void RefreshLauncherTargetsUI(LauncherConfig? cfg = null)
    {
        cfg ??= LauncherConfig.Load();
        LauncherTargetsPanel.Children.Clear();

        if (cfg.Targets.Count == 0)
        {
            LauncherTargetsPanel.Children.Add(new TextBlock
            {
                Text = "暂无检测目标",
                FontSize = 12,
                Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
            });
            return;
        }

        for (var i = 0; i < cfg.Targets.Count; i++)
        {
            var index = i;
            var row = new Grid { ColumnSpacing = 8 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var name = new TextBlock
            {
                Text = cfg.Targets[i],
                FontSize = 12,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["TextFillColorPrimaryBrush"],
            };
            Grid.SetColumn(name, 0);

            var delete = new Button
            {
                Content = "删除",
                Tag = index,
                Height = 28,
                Padding = new Thickness(10, 0, 10, 0),
            };
            delete.Click += LauncherTargetDelete_Click;
            Grid.SetColumn(delete, 1);

            row.Children.Add(name);
            row.Children.Add(delete);
            LauncherTargetsPanel.Children.Add(row);
        }
    }

    private void LauncherTargetDelete_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not int index) return;
        var cfg = LauncherConfig.Load();
        if (index < 0 || index >= cfg.Targets.Count) return;
        cfg.Targets.RemoveAt(index);
        cfg.Save();
        RefreshLauncherTargetsUI(cfg);
        ShowStatus("已删除检测目标");
    }

    private void AddLauncherTarget_Click(object sender, RoutedEventArgs e)
    {
        var text = LauncherTargetInput.Text.Trim().Trim('"');
        if (string.IsNullOrWhiteSpace(text))
        {
            ShowStatus("请先输入检测目标，或点浏览选择程序");
            return;
        }
        var cfg = LauncherConfig.Load();
        if (cfg.Targets.Any(t => string.Equals(t, text, StringComparison.OrdinalIgnoreCase)))
        {
            ShowStatus("该检测目标已存在");
            return;
        }
        cfg.Targets.Add(text);
        cfg.Save();
        LauncherTargetInput.Text = string.Empty;
        RefreshLauncherTargetsUI(cfg);
        ShowStatus("已添加检测目标");
    }

    private async void BrowseLauncherTarget_Click(object sender, RoutedEventArgs e)
    {
        var file = await PickExeFileAsync("选择要检测的展台程序");
        if (file is not null) LauncherTargetInput.Text = file.Path;
    }

    private void LauncherAutoStartSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_suppressLauncherToggle) return;
        var cfg = LauncherConfig.Load();
        cfg.StartWithWindows = LauncherAutoStartSwitch.IsOn;
        cfg.Save();
        // 打包后 MSIX 会虚拟化注册表，托盘程序下次同步会用真实路径纠正；
        // 未打包运行时这里直接写真实 Run 键，方便立刻验证。
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                LauncherConfig.AutoStartRegistryKey, true);
            if (key is not null)
            {
                var launcher = System.IO.Path.Combine(
                    LauncherConfig.ExternalLauncherDir, LauncherConfig.LauncherExeName);
                if (cfg.StartWithWindows && System.IO.File.Exists(launcher))
                    key.SetValue(LauncherConfig.AutoStartValueName, $"\"{launcher}\"");
                else
                    key.DeleteValue(LauncherConfig.AutoStartValueName, false);
            }
        }
        catch { }
        ShowStatus(cfg.StartWithWindows
            ? "已开启开机自启动检测（开机只启动托盘程序）"
            : "已关闭开机自启动检测");
    }

    private async Task<Windows.Storage.StorageFile?> PickExeFileAsync(string title)
    {
        try
        {
            var picker = new FileOpenPicker
            {
                ViewMode = PickerViewMode.List,
                SuggestedStartLocation = PickerLocationId.ComputerFolder,
                CommitButtonText = "选择",
            };
            picker.FileTypeFilter.Add(".exe");
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(App.MainWin!);
            WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);
            var file = await picker.PickSingleFileAsync();
            if (file is not null) ShowStatus(title + "：" + file.Name);
            return file;
        }
        catch (Exception ex)
        {
            ShowStatus("选择文件失败：" + ex.Message);
            return null;
        }
    }

    /// <summary>托盘程序（net48）的全部运行文件：exe、依赖 dll、exe.config。</summary>
    private static IEnumerable<string> EnumerateLauncherRuntimeFiles(string dir)
    {
        if (!System.IO.Directory.Exists(dir)) yield break;
        foreach (var file in System.IO.Directory.EnumerateFiles(dir))
        {
            var ext = System.IO.Path.GetExtension(file);
            if (ext.Equals(".exe", StringComparison.OrdinalIgnoreCase) ||
                ext.Equals(".dll", StringComparison.OrdinalIgnoreCase) ||
                ext.Equals(".config", StringComparison.OrdinalIgnoreCase))
                yield return file;
        }
    }

    private void InstallLauncherBtn_Click(object sender, RoutedEventArgs e)
    {
        var targetExe = System.IO.Path.Combine(
            LauncherConfig.ExternalLauncherDir, LauncherConfig.LauncherExeName);
        if (System.IO.File.Exists(targetExe)) _ = UninstallLauncherAsync();
        else InstallLauncher();
    }

    /// <summary>
    /// 把随包携带的最新 Launcher\ 复制到独立的暂存目录 _stage_时间戳\。
    /// 每次操作都用新目录，避免上一次卸载的延迟清理误删这一次安装的文件。
    /// 暂存目录里的 exe 靠自身 manifest 弹 UAC，提权后再结束旧托盘、替换/删除正式文件。
    /// </summary>
    private string? StageLauncherUpdate()
    {
        var sourceDir = System.IO.Path.Combine(AppContext.BaseDirectory, "Launcher");
        if (!System.IO.File.Exists(System.IO.Path.Combine(sourceDir, LauncherConfig.LauncherExeName)))
        {
            ShowStatus("安装包内未找到检测程序文件（Launcher\\），请确认安装包完整");
            return null;
        }

        var stageDir = System.IO.Path.Combine(
            LauncherConfig.ExternalLauncherDir,
            "_stage_" + DateTime.Now.ToString("yyyyMMddHHmmssfff"));
        System.IO.Directory.CreateDirectory(stageDir);
        foreach (var src in EnumerateLauncherRuntimeFiles(sourceDir))
            System.IO.File.Copy(src, System.IO.Path.Combine(stageDir, System.IO.Path.GetFileName(src)), overwrite: true);
        return stageDir;
    }

    /// <summary>清理超过 10 分钟的旧暂存目录，避免反复安装/卸载留下垃圾。</summary>
    private static void CleanupOldStageDirs()
    {
        try
        {
            var root = LauncherConfig.ExternalLauncherDir;
            if (!System.IO.Directory.Exists(root)) return;
            foreach (var dir in System.IO.Directory.EnumerateDirectories(root, "_stage_*"))
            {
                try
                {
                    if (System.IO.Directory.GetLastWriteTimeUtc(dir) < DateTime.UtcNow.AddMinutes(-10))
                        System.IO.Directory.Delete(dir, recursive: true);
                }
                catch { }
            }
        }
        catch { }
    }

    /// <summary>由主进程兜底删除释放目录（文件已被提权卸载器释放）。</summary>
    private static void DeleteLauncherFiles()
    {
        var dir = LauncherConfig.ExternalLauncherDir;
        if (!System.IO.Directory.Exists(dir)) return;
        foreach (var file in EnumerateLauncherRuntimeFiles(dir))
        {
            try { System.IO.File.Delete(file); }
            catch { }
        }
        try
        {
            if (System.IO.Directory.GetFileSystemEntries(dir).Length == 0)
                System.IO.Directory.Delete(dir);
        }
        catch { }
    }

    private static int GetLauncherTrayCount()
    {
        try { return Process.GetProcessesByName(LauncherConfig.LauncherProcessName).Length; }
        catch { return 0; }
    }

    /// <summary>
    /// 从随包携带的 Launcher\ 释放到固定的包外目录，并启动提权版完成替换与首次运行。
    /// 位置固定，不需要用户选择；释放后由提权 exe 自行注册到系统「应用和功能」。
    /// </summary>
    private void InstallLauncher()
    {
        var targetExe = System.IO.Path.Combine(
            LauncherConfig.ExternalLauncherDir, LauncherConfig.LauncherExeName);
        try
        {
            var stageDir = StageLauncherUpdate();
            if (stageDir is null) return;

            var cfg = LauncherConfig.Load();
            cfg.LauncherPath = targetExe;
            cfg.Enabled = true;
            cfg.Save();

            // 暂存目录里的新版 exe 靠 manifest 弹一次 UAC，由它结束旧托盘、替换正式文件并启动
            var stagedExe = System.IO.Path.Combine(stageDir, LauncherConfig.LauncherExeName);
            Process.Start(new ProcessStartInfo(stagedExe,
                $"--install-update --stage-dir \"{stageDir}\"") { UseShellExecute = true });
            ShowStatus("检测程序已安装，按提示确认管理员权限即可生效");
        }
        catch (Exception ex)
        {
            ShowStatus("安装检测程序失败：" + ex.Message);
        }
    }

    /// <summary>
    /// 启动暂存目录里的新版 exe 执行 --uninstall /quiet（靠 manifest 弹一次 UAC）：
    /// 提权后结束旧托盘、清理自启与 ARP、删除正式文件，并派生延迟清理删除暂存 exe。
    /// </summary>
    private async Task UninstallLauncherAsync()
    {
        var targetExe = System.IO.Path.Combine(
            LauncherConfig.ExternalLauncherDir, LauncherConfig.LauncherExeName);
        if (!InstallLauncherBtn.IsEnabled) return;
        InstallLauncherBtn.IsEnabled = false;
        try
        {
            var stageDir = StageLauncherUpdate();
            if (stageDir is null) return;
            var stageExe = System.IO.Path.Combine(stageDir, LauncherConfig.LauncherExeName);

            ShowStatus("正在卸载检测程序，请在弹窗中确认管理员权限…");
            Process.Start(new ProcessStartInfo(stageExe,
                $"--uninstall /quiet --stage-dir \"{stageDir}\"") { UseShellExecute = true });

            // 以正式目录 exe 删除且托盘进程退出为完成标志（暂存目录由延迟清理稍后自删）
            var removed = false;
            for (var i = 0; i < 40; i++)
            {
                if (!System.IO.File.Exists(targetExe) && GetLauncherTrayCount() == 0)
                {
                    removed = true;
                    break;
                }
                await Task.Delay(500);
            }
            if (!removed)
            {
                ShowStatus("卸载未完成，请确认管理员权限弹窗，或右键托盘图标退出后重试");
                return;
            }

            DeleteLauncherFiles();
            CleanupOldStageDirs();
            var cfg = LauncherConfig.Load();
            cfg.StartWithWindows = false;
            cfg.LauncherPath = string.Empty;
            cfg.Save();
            ShowStatus("检测程序已卸载");
        }
        catch (Exception ex)
        {
            ShowStatus("卸载失败：" + ex.Message);
        }
        finally
        {
            InstallLauncherBtn.IsEnabled = true;
            RefreshLauncherStatus();
        }
    }

    /// <summary>手动启动 / 停止检测程序（已安装但未运行时可直接启动，无需重新安装）。</summary>
    private async void LauncherRunBtn_Click(object sender, RoutedEventArgs e)
    {
        var targetExe = System.IO.Path.Combine(
            LauncherConfig.ExternalLauncherDir, LauncherConfig.LauncherExeName);
        if (!System.IO.File.Exists(targetExe))
        {
            ShowStatus("请先安装检测程序");
            RefreshLauncherStatus();
            return;
        }

        try
        {
            if (GetLauncherTrayCount() > 0)
            {
                var stageDir = StageLauncherUpdate();
                if (stageDir is null) return;
                var stageExe = System.IO.Path.Combine(stageDir, LauncherConfig.LauncherExeName);
                Process.Start(new ProcessStartInfo(stageExe,
                    $"--stop --stage-dir \"{stageDir}\"") { UseShellExecute = true });
                ShowStatus("正在停止检测程序，请确认管理员权限…");
                for (var i = 0; i < 20 && GetLauncherTrayCount() > 0; i++)
                    await Task.Delay(500);
                CleanupOldStageDirs();
                ShowStatus("检测程序已停止");
            }
            else
            {
                // 正式 exe 靠 manifest 弹一次 UAC 启动托盘
                Process.Start(new ProcessStartInfo(targetExe) { UseShellExecute = true });
                ShowStatus("正在启动检测程序，请确认管理员权限…");
                for (var i = 0; i < 20 && GetLauncherTrayCount() == 0; i++)
                    await Task.Delay(500);
                ShowStatus(GetLauncherTrayCount() > 0 ? "检测程序已启动" : "检测程序未能启动，请确认管理员权限弹窗");
            }
        }
        catch (Exception ex)
        {
            ShowStatus("操作检测程序失败：" + ex.Message);
        }
        RefreshLauncherStatus();
    }

    private void RefreshLauncherStatus()
    {
        if (LauncherStatusText is null) return;
        var targetExe = System.IO.Path.Combine(
            LauncherConfig.ExternalLauncherDir, LauncherConfig.LauncherExeName);
        var installed = System.IO.File.Exists(targetExe);
        var count = GetLauncherTrayCount();
        var key = installed + "|" + count;
        if (key == _lastLauncherStatusKey) return;
        _lastLauncherStatusKey = key;

        if (!installed)
        {
            InstallLauncherBtn.Content = "安装";
            LauncherRunBtn.Visibility = Visibility.Collapsed;
            LauncherStatusText.Text = "未安装 · 点击安装以启用展台联动";
            LauncherStatusText.Foreground =
                (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["TextFillColorSecondaryBrush"];
            LauncherInstallPathText.Text = string.Empty;
        }
        else
        {
            InstallLauncherBtn.Content = "卸载";
            LauncherRunBtn.Visibility = Visibility.Visible;
            LauncherRunBtn.Content = count > 0 ? "停止" : "启动";
            LauncherStatusText.Text = count > 0 ? "已安装 · 正在运行" : "已安装 · 未运行";
            LauncherStatusText.Foreground = count > 0
                ? new SolidColorBrush(UiColor.FromArgb(255, 0x0E, 0x7C, 0x17))
                : (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["TextFillColorSecondaryBrush"];
            LauncherInstallPathText.Text = "安装位置：" + LauncherConfig.ExternalLauncherDir;
        }
    }

    // ==================== 开发者信息（QQ 头像实时同步 + 本地缓存兜底） ====================

    private const string DevNickNameKey = "DevNickName";
    private const string DevQQ = "1916867480";
    private bool _devInfoRefreshing;

    /// <summary>开发者显示名：LocalSettings 可覆盖，默认 GitHub 用户名。</summary>
    private string DevNickName
    {
        get
        {
            var v = ApplicationData.Current.LocalSettings.Values;
            return v.TryGetValue(DevNickNameKey, out var o) && o is string s && s.Length > 0 ? s : "lwk0";
        }
    }

    private string DevAvatarCachePath
    {
        get
        {
            var dir = ApplicationData.Current.LocalFolder.Path;
            return System.IO.Path.Combine(dir, "dev_avatar.png");
        }
    }

    /// <summary>
    /// 先用本地缓存立即显示开发者名/头像，再后台从 QQ 头像接口（免登录）拉最新头像；
    /// 没联网时静默继续用上次的缓存（首次没缓存则用包内默认图）。
    /// </summary>
    private async void InitDeveloperInfo()
    {
        try
        {
            var name = DevNickName;
            AboutDevNameText.Text = name;
            WizDevNameText.Text = name;

            var cache = DevAvatarCachePath;
            if (System.IO.File.Exists(cache))
                await SetDeveloperAvatarAsync(await System.IO.File.ReadAllBytesAsync(cache));
        }
        catch { }

        if (_devInfoRefreshing) return;
        _devInfoRefreshing = true;
        try
        {
            using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("LimeStage/1.0");
            var bytes = await http.GetByteArrayAsync($"https://q1.qlogo.cn/g?b=qq&nk={DevQQ}&s=640");
            if (bytes is { Length: > 512 })
            {
                System.IO.File.WriteAllBytes(DevAvatarCachePath, bytes);
                await SetDeveloperAvatarAsync(bytes);
            }
        }
        catch
        {
            // 网络不可用：保持缓存/默认图
        }
        finally
        {
            _devInfoRefreshing = false;
        }
    }

    private async Task SetDeveloperAvatarAsync(byte[] bytes)
    {
        try
        {
            var ras = new Windows.Storage.Streams.InMemoryRandomAccessStream();
            await ras.WriteAsync(bytes.AsBuffer());
            ras.Seek(0);
            var bmp = new BitmapImage();
            await bmp.SetSourceAsync(ras);
            AboutDevImage.Source = bmp;
            WizDevImage.Source = bmp;
        }
        catch { }
    }

    // ==================== 首次启动全屏初始化向导 ====================

    private const string FirstRunDoneKey = "FirstRunDone";
    private int _wizardStep;
    private bool _wizardInitializing;

    private bool NeedsFirstRunWizard()
    {
        try
        {
            var s = ApplicationData.Current.LocalSettings.Values;
            return !(s.TryGetValue(FirstRunDoneKey, out var v) && v is bool b && b);
        }
        catch { return false; }
    }

    /// <summary>应用内 logo 按深浅主题切换：浅色用白底版，深色用深底版（与任务栏图标逻辑一致）。</summary>
    private void UpdateLogoImages()
    {
        try
        {
            var light = ActualTheme != ElementTheme.Dark;
            var bmp = new BitmapImage(new Uri("ms-appx:///Assets/" + (light ? "LogoLight.png" : "LogoDark.png")));
            if (AboutLogoImage is not null) AboutLogoImage.Source = bmp;
            if (WizLogoImage is not null) WizLogoImage.Source = bmp;
        }
        catch { }
    }

    /// <summary>首次启动（FirstRunDone 未写入）时，在开屏淡出后弹出全屏初始化向导。</summary>
    private void MaybeShowFirstRunWizard()
    {
        try
        {
            var settings = ApplicationData.Current.LocalSettings.Values;
            if (settings.TryGetValue(FirstRunDoneKey, out var v) && v is bool b && b) return;

            // 从主设置 UI 当前值初始化向导控件（Loaded 时已 LoadAllSettings）
            _wizardInitializing = true;
            WizardFullScreenSwitch.IsOn = FullScreenSwitch.IsOn;
            WizardZoomSwitch.IsOn = TaskViewZoomSwitch.IsOn;
            WizardColumnsCombo.SelectedItem = WizardColumnsCombo.Items
                .OfType<ComboBoxItem>()
                .FirstOrDefault(i => (i.Tag as string ?? i.Tag?.ToString()) == BridgeGetTaskViewColumns().ToString());
            var mainMode = (ThemeModeCombo.SelectedItem as ComboBoxItem)?.Tag as string;
            WizardThemeModeCombo.SelectedItem = WizardThemeModeCombo.Items
                .OfType<ComboBoxItem>()
                .FirstOrDefault(i => (i.Tag as string) == mainMode)
                ?? WizardThemeModeCombo.Items[0];
            WizardShutterSoundSwitch.IsOn = ShutterSoundSwitch.IsOn;
            _wizardInitializing = false;

            UpdateLogoImages();
            WizardGoToStep(0);
            FirstRunOverlay.Visibility = Visibility.Visible;
        }
        catch
        {
            _wizardInitializing = false;
        }
    }

    private void WizardGoToStep(int step) => WizardGoToStep(step, forward: true);

    private void WizardGoToStep(int step, bool forward)
    {
        var from = _wizardStep;
        _wizardStep = Math.Clamp(step, 0, 3);
        var to = _wizardStep;

        WizPage1.Visibility = to == 0 ? Visibility.Visible : Visibility.Collapsed;
        // 页面内容与外层宿主容器都要切换（宿主 Collapsed 会把整页藏掉）
        WizPage2Host.Visibility = WizPage2.Visibility = to == 1 ? Visibility.Visible : Visibility.Collapsed;
        WizPage3Host.Visibility = WizPage3.Visibility = to == 2 ? Visibility.Visible : Visibility.Collapsed;
        WizPage4Host.Visibility = WizPage4.Visibility = to == 3 ? Visibility.Visible : Visibility.Collapsed;

        var active = new SolidColorBrush(UiColor.FromArgb(255, 0x7E, 0xD3, 0x21));
        var idle = new SolidColorBrush(UiColor.FromArgb(255, 0x60, 0x60, 0x60));
        WizDot1.Fill = to == 0 ? active : idle;
        WizDot2.Fill = to == 1 ? active : idle;
        WizDot3.Fill = to == 2 ? active : idle;
        WizDot4.Fill = to == 3 ? active : idle;

        WizardBackBtn.Visibility = to == 0 ? Visibility.Collapsed : Visibility.Visible;
        WizardNextBtn.Content = to switch
        {
            0 => "开始设置",
            3 => "开始使用",
            _ => "下一步",
        };

        if (from != to) WizardAnimateStep(from, to, forward);

        if (to == 1)
        {
            InitWizardCameraControls();
            StartWizardCameraPreview();
        }
        else
        {
            StopWizardCameraPreview();
        }
        if (to == 2)
        {
            WizardBuildSwatches();
            UpdateWizardShutterSoundText();
        }
    }

    /// <summary>
    /// 向导翻页动画：旧页淡出并沿切换方向滑出，新页从反方向滑入淡入（前进从右进，后退从左进）。
    /// </summary>
    private void WizardAnimateStep(int fromStep, int toStep, bool forward)
    {
        try
        {
            const double shift = 40.0;
            var outDur = TimeSpan.FromMilliseconds(90);
            var inDur = TimeSpan.FromMilliseconds(140);
            var inDelay = TimeSpan.FromMilliseconds(20);
            EasingFunctionBase EasingIn() => new CubicEase { EasingMode = EasingMode.EaseIn };
            EasingFunctionBase EasingOut() => new CubicEase { EasingMode = EasingMode.EaseOut };

            UIElement? Host(int s) => s switch
            {
                0 => WizPage1Host,
                1 => WizPage2Host,
                2 => WizPage3Host,
                _ => (UIElement?)WizPage4Host,
            };

            var fromHost = Host(fromStep);
            var toHost = Host(toStep);

            if (fromHost is not null && !ReferenceEquals(fromHost, toHost))
            {
                var oldT = fromHost.RenderTransform;
                fromHost.RenderTransform = new CompositeTransform();
                var sb = new Storyboard();
                var fade = new DoubleAnimation { To = 0, Duration = outDur, EnableDependentAnimation = true, EasingFunction = EasingIn() };
                var slide = new DoubleAnimation { To = forward ? -shift : shift, Duration = outDur, EnableDependentAnimation = true, EasingFunction = EasingIn() };
                Storyboard.SetTarget(fade, fromHost);
                Storyboard.SetTargetProperty(fade, "Opacity");
                Storyboard.SetTarget(slide, fromHost);
                Storyboard.SetTargetProperty(slide, "(UIElement.RenderTransform).(CompositeTransform.TranslateX)");
                sb.Children.Add(fade);
                sb.Children.Add(slide);
                sb.Completed += (_, _) =>
                {
                    fromHost.Opacity = 1;
                    fromHost.RenderTransform = oldT;
                };
                sb.Begin();
            }

            if (toHost is not null)
            {
                toHost.Opacity = 0;
                toHost.RenderTransform = new CompositeTransform { TranslateX = forward ? shift : -shift };
                var sb2 = new Storyboard();
                var fade2 = new DoubleAnimation { To = 1, Duration = inDur, BeginTime = inDelay, EnableDependentAnimation = true, EasingFunction = EasingOut() };
                var slide2 = new DoubleAnimation { To = 0, Duration = inDur, BeginTime = inDelay, EnableDependentAnimation = true, EasingFunction = EasingOut() };
                Storyboard.SetTarget(fade2, toHost);
                Storyboard.SetTargetProperty(fade2, "Opacity");
                Storyboard.SetTarget(slide2, toHost);
                Storyboard.SetTargetProperty(slide2, "(UIElement.RenderTransform).(CompositeTransform.TranslateX)");
                sb2.Children.Add(fade2);
                sb2.Children.Add(slide2);
                sb2.Completed += (_, _) =>
                {
                    toHost.Opacity = 1;
                    toHost.RenderTransform = null;
                };
                sb2.Begin();
            }
        }
        catch { }
    }

    private void WizardBackBtn_Click(object sender, RoutedEventArgs e)
        => WizardGoToStep(_wizardStep - 1, forward: false);

    private void WizardNextBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_wizardStep < 3)
        {
            WizardGoToStep(_wizardStep + 1, forward: true);
            return;
        }

        // 完成：标记已初始化，收起向导，把向导里的选择同步回主设置 UI
        StopWizardCameraPreview();
        ApplicationData.Current.LocalSettings.Values[FirstRunDoneKey] = true;
        FirstRunOverlay.Visibility = Visibility.Collapsed;
        LoadAllSettings();
        ShowStatus("欢迎使用青柠展台！所有设置随时可在设置中修改");
    }

    // ---------- 第 2 页：基本设置 + 效果预览 ----------

    private void WizardFullScreen_Toggled(object sender, RoutedEventArgs e)
    {
        if (_wizardInitializing) return;
        BridgeSetFullScreen(WizardFullScreenSwitch.IsOn);
    }

    private void WizardZoom_Toggled(object sender, RoutedEventArgs e)
    {
        if (_wizardInitializing) return;
        BridgeSetTaskViewZoom(WizardZoomSwitch.IsOn);
    }

    private void WizardColumns_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_wizardInitializing) return;
        if (WizardColumnsCombo.SelectedItem is ComboBoxItem item
            && int.TryParse(item.Tag?.ToString(), out var cols) && cols >= 2)
        {
            BridgeSetTaskViewColumns(cols);
        }
    }

    // ---------- 第 2 页：摄像头预览 / 选择摄像头 / 方向 ----------
    // ---------- 第 2 页：摄像头预览 / 选择摄像头 / 方向 ----------

    private MediaPlayer? _wizardPlayer;
    private MediaSource? _wizardSource;
    private bool _wizardCamControlsReady;

    private void InitWizardCameraControls()
    {
        if (_wizardCamControlsReady) return;
        _wizardCamControlsReady = true;

        try
        {
            var currentId = BridgeGetCurrentCameraId();
            var items = BridgeGetCameras();
            var idx = -1;
            for (int i = 0; i < items.Count; i++)
            {
                WizardCameraCombo.Items.Add(new ComboBoxItem { Content = items[i].Name, Tag = items[i].Id });
                if (items[i].Id == currentId) idx = i;
            }
            WizardCameraCombo.SelectedIndex = idx >= 0 ? idx : (items.Count > 0 ? 0 : -1);
        }
        catch { }

        try
        {
            var rot = ApplicationData.Current.LocalSettings.Values.TryGetValue("CameraRotation", out var rv) && rv is int ri ? ri : 0;
            WizardPreviewTransform.Angle = rot;
            WizardRotationCombo.SelectedIndex = rot switch { 90 => 1, 180 => 2, 270 => 3, _ => 0 };
        }
        catch { }
    }

    private async void WizardCamera_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_wizardInitializing || !_wizardCamControlsReady) return;
        if (WizardCameraCombo.SelectedItem is not ComboBoxItem item || item.Tag is not string id) return;
        try
        {
            StopWizardCameraPreview();
            await BridgeSwitchCameraAsync(id);
        }
        catch { }
        StartWizardCameraPreview();
    }

    private void WizardRotation_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_wizardInitializing || !_wizardCamControlsReady) return;
        if (WizardRotationCombo.SelectedItem is not ComboBoxItem item) return;
        if (!int.TryParse(item.Tag?.ToString(), out var deg)) return;
        BridgeSetCameraRotation(deg);
        WizardPreviewTransform.Angle = deg;
    }

    private void StartWizardCameraPreview()
    {
        if (WizardPreviewPlayer is null) return;
        try
        {
            var aux = _camera.CreateAuxPreviewSource();
            if (aux is null)
            {
                ShowWizardCameraHint("摄像头尚未就绪，稍后再翻回本页会自动重试");
                return;
            }
            var player = new MediaPlayer { AutoPlay = true };
            try { player.CommandManager.IsEnabled = false; } catch { }
            try { player.SystemMediaTransportControls.IsEnabled = false; } catch { }
            player.MediaFailed += (_, e) =>
                DispatcherQueue.TryEnqueue(() => ShowWizardCameraHint($"摄像头预览不可用：{e.ErrorMessage}"));
            player.Source = aux;
            WizardPreviewPlayer.SetMediaPlayer(player);
            _wizardPlayer = player;
            _wizardSource = aux;
            WizardCameraHintText.Visibility = Visibility.Collapsed;
        }
        catch (Exception ex)
        {
            ShowWizardCameraHint("摄像头预览不可用：" + ex.Message);
        }
    }

    private void StopWizardCameraPreview()
    {
        try { _wizardPlayer?.Dispose(); } catch { }
        try { _wizardSource?.Dispose(); } catch { }
        _wizardPlayer = null;
        _wizardSource = null;
    }

    private void ShowWizardCameraHint(string text)
    {
        WizardCameraHintText.Text = text;
        WizardCameraHintText.Visibility = Visibility.Visible;
    }

    // ---------- 第 3 页：个性化 ----------

    private void WizardThemeMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_wizardInitializing) return;
        if (WizardThemeModeCombo.SelectedItem is not ComboBoxItem item) return;
        var mode = item.Tag as string ?? "system";
        ApplicationData.Current.LocalSettings.Values[ThemeModeKey] = mode;
        RequestedTheme = mode switch
        {
            "light" => ElementTheme.Light,
            "dark" => ElementTheme.Dark,
            _ => ElementTheme.Default,
        };
        DispatcherQueue.TryEnqueue(ApplyTheme);
    }

    private void WizardBuildSwatches()
    {
        WizardThemeColorPanel.Children.Clear();
        var white = new SolidColorBrush(UiColor.FromArgb(255, 255, 255, 255));
        var sys = new Button
        {
            Tag = "__system__",
            Style = (Style)FirstRunOverlay.Resources["WizSwatchBtn"],
            Background = new SolidColorBrush(GetSystemAccentColor()),
            BorderBrush = white,
            Content = new FontIcon { Glyph = "\uE7F8", FontSize = 14, Foreground = white },
        };
        ToolTipService.SetToolTip(sys, "跟随系统主题色");
        sys.Click += WizardSwatch_Click;
        WizardThemeColorPanel.Children.Add(sys);

        foreach (var hex in ThemeColors)
        {
            var dot = new Button
            {
                Tag = hex,
                Style = (Style)FirstRunOverlay.Resources["WizSwatchBtn"],
                Background = new SolidColorBrush(ParseColor(hex)),
                BorderBrush = new SolidColorBrush(UiColor.FromArgb(0, 0, 0, 0)),
            };
            ToolTipService.SetToolTip(dot, "主题色 " + hex);
            dot.Click += WizardSwatch_Click;
            WizardThemeColorPanel.Children.Add(dot);
        }
        var palette = new Button
        {
            Tag = "__palette__",
            Style = (Style)FirstRunOverlay.Resources["WizSwatchBtn"],
            Background = new SolidColorBrush(UiColor.FromArgb(0, 0, 0, 0)),
            BorderBrush = new SolidColorBrush(UiColor.FromArgb(0, 0, 0, 0)),
            Content = new FontIcon { Glyph = "\uE790", FontSize = 16 },
        };
        ToolTipService.SetToolTip(palette, "自定义颜色（调色板）");
        palette.Click += WizardOpenPaletteBtn_Click;
        WizardThemeColorPanel.Children.Add(palette);

        WizardSelectSwatch(ReadAccentChoice());
    }

    private void WizardSwatch_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string hex) return;
        var isSystem = hex == "__system__";
        BridgeSetAccent(isSystem ? "__system__" : hex);
        WizardSelectSwatch(hex);
    }

    private void WizardSelectSwatch(string tag)
    {
        var transparent = new SolidColorBrush(UiColor.FromArgb(0, 0, 0, 0));
        var white = new SolidColorBrush(UiColor.FromArgb(255, 255, 255, 255));
        foreach (var b in WizardThemeColorPanel.Children.OfType<Button>())
        {
            if ((b.Tag as string) == "__palette__") continue;
            b.BorderBrush = (b.Tag as string) == tag ? white : transparent;
        }

        var color = tag == "__system__" || string.IsNullOrWhiteSpace(tag)
            ? GetSystemAccentColor()
            : ParseColor(tag);
        WizardAccentPreview.Background = new SolidColorBrush(color);
    }

    private string ReadAccentChoice()
    {
        var v = ApplicationData.Current.LocalSettings.Values;
        return v.TryGetValue(AccentChoiceKey, out var o) && o is string s && s.Length > 0 ? s : "__system__";
    }

    private void WizardShutterSound_Toggled(object sender, RoutedEventArgs e)
    {
        if (_wizardInitializing) return;
        BridgeSetShutterSound(WizardShutterSoundSwitch.IsOn);
    }

    private async void WizardCustomSoundBtn_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FileOpenPicker();
            picker.FileTypeFilter.Add(".mp3");
            picker.FileTypeFilter.Add(".wav");
            picker.FileTypeFilter.Add(".m4a");
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(App.MainWin!);
            WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);
            var file = await picker.PickSingleFileAsync();
            if (file is null) return;
            BridgeSetCustomSound(file);
            UpdateWizardShutterSoundText();
        }
        catch (Exception ex) { ShowStatus($"设置音效失败：{ex.Message}"); }
    }

    private void WizardResetSoundBtn_Click(object sender, RoutedEventArgs e)
    {
        BridgeResetShutterSound();
        UpdateWizardShutterSoundText();
    }

    private void UpdateWizardShutterSoundText()
    {
        var settings = ApplicationData.Current.LocalSettings.Values;
        WizardShutterSoundText.Text = settings.TryGetValue(ShutterSoundNameKey, out var n) && n is string name
            ? name
            : "默认音效";
    }

    // ---------- 第 4 页：开发者信息 + 捐赠 ----------

    private async void DonateBtn_Click(object sender, RoutedEventArgs e)
    {
        try { await DonateDialog.ShowAsync(); } catch { }
    }

    private void WizardOpenSite_Click(object sender, RoutedEventArgs e)
        => OpenInBrowser("https://lwk-homepage.cc.cd/");

    private void WizardOpenGitHub_Click(object sender, RoutedEventArgs e)
        => OpenInBrowser("https://github.com/lwk0");

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        _camera.Dispose();
        base.OnNavigatedFrom(e);
    }
}
