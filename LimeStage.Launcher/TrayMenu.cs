using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Microsoft.Win32;

namespace LimeStage.Launcher;

/// <summary>
/// 托盘右键菜单：WinForms ContextMenuStrip + 自绘渲染器。
/// - 点菜单外任意位置自动收起（ContextMenuStrip 失焦即关，不再出现"菜单一直挂着"）；
/// - 跟随系统深浅色：背景/文字/图标/勾选一起换色，整窗圆角用 DWM 处理；
/// - 菜单只建一次、图标预渲染两套，右键秒开，不卡轮询。
/// </summary>
internal sealed class TrayMenu : ContextMenuStrip
{
    public readonly ToolStripMenuItem OpenAppItem;
    public readonly ToolStripMenuItem OpenConfigItem;
    public readonly ToolStripMenuItem AutoStartItem;
    public readonly ToolStripMenuItem UninstallItem;
    public readonly ToolStripMenuItem ExitItem;

    /// <summary>由 TrayAppContext 提供"开机自启是否开启"的实时查询。</summary>
    public Func<bool>? IsAutoStartEnabled { get; set; }

    private readonly TrayMenuRenderer _darkRenderer;
    private readonly TrayMenuRenderer _lightRenderer;

    public TrayMenu()
    {
        DoubleBuffered = true;
        ShowImageMargin = true;
        ShowCheckMargin = false;

        _darkRenderer = new TrayMenuRenderer(dark: true);
        _lightRenderer = new TrayMenuRenderer(dark: false);
        Renderer = _lightRenderer;

        OpenAppItem = AddItem("打开青柠展台", "\uE7F4");
        OpenConfigItem = AddItem("打开配置位置", "\uE838");
        AutoStartItem = AddItem("开机自动启动检测", "\uE768");
        Items.Add(new ToolStripSeparator());
        UninstallItem = AddItem("卸载检测程序", "\uE74D");
        ExitItem = AddItem("退出", "\uE711");

        // 每次打开前按当前深浅色刷新配色、图标和勾选状态
        Opening += (_, e) =>
        {
            if (!RefreshTheme()) e.Cancel = true;
        };
        // 弹出后给窗口加 Win11 圆角（DWMWA_WINDOW_CORNER_PREFERENCE）
        Opened += (_, _) => ApplyWindowChrome();
    }

    private ToolStripMenuItem AddItem(string text, string glyph)
    {
        var item = new ToolStripMenuItem(text)
        {
            Tag = glyph,
            ImageScaling = ToolStripItemImageScaling.None,
            Padding = new Padding(0, 5, 8, 5),
        };
        item.Image = TrayMenuRenderer.GetGlyph(glyph, dark: false);
        Items.Add(item);
        return item;
    }

    /// <summary>按当前系统深浅色设置渲染器、文字/图标颜色，并刷新勾选状态。</summary>
    private bool RefreshTheme()
    {
        var dark = IsSystemDarkMode();
        Renderer = dark ? _darkRenderer : _lightRenderer;

        foreach (ToolStripItem it in Items)
        {
            if (it is not ToolStripMenuItem mi || mi.Tag is not string glyph) continue;
            mi.ForeColor = dark ? TrayMenuColors.TextDark : TrayMenuColors.TextLight;
            mi.Image = TrayMenuRenderer.GetGlyph(glyph, dark);
        }
        AutoStartItem.Checked = IsAutoStartEnabled?.Invoke() ?? false;
        return true;
    }

    private void ApplyWindowChrome()
    {
        try
        {
            var hwnd = Handle;
            // 整窗圆角：DWMWA_WINDOW_CORNER_PREFERENCE = 33，DWMWCP_ROUND = 2
            var round = 2;
            DwmSetWindowAttribute(hwnd, 33, ref round, sizeof(int));
            // 深色阴影：DWMWA_USE_IMMERSIVE_DARK_MODE = 20
            var dark = IsSystemDarkMode() ? 1 : 0;
            DwmSetWindowAttribute(hwnd, 20, ref dark, sizeof(int));
        }
        catch { }
    }

    public static bool IsSystemDarkMode()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is int v && v == 0;
        }
        catch { return false; }
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
}

/// <summary>托盘菜单配色（深浅两套）。</summary>
internal static class TrayMenuColors
{
    // 深色
    public static readonly Color BackDark = Color.FromArgb(255, 43, 43, 43);
    public static readonly Color BorderDark = Color.FromArgb(255, 62, 62, 62);
    public static readonly Color HoverDark = Color.FromArgb(255, 62, 62, 62);
    public static readonly Color SeparatorDark = Color.FromArgb(255, 72, 72, 72);
    public static readonly Color TextDark = Color.FromArgb(255, 245, 245, 245);
    public static readonly Color IconDark = Color.FromArgb(255, 225, 225, 225);

    // 浅色
    public static readonly Color BackLight = Color.FromArgb(255, 249, 249, 249);
    public static readonly Color BorderLight = Color.FromArgb(255, 224, 224, 224);
    public static readonly Color HoverLight = Color.FromArgb(255, 233, 233, 233);
    public static readonly Color SeparatorLight = Color.FromArgb(255, 224, 224, 224);
    public static readonly Color TextLight = Color.FromArgb(255, 27, 27, 27);
    public static readonly Color IconLight = Color.FromArgb(255, 60, 60, 60);
}

/// <summary>
/// 自绘渲染器：Win11 风格——纯色背景、圆角悬停高亮、细分隔线、
/// 勾选换成 Segoe 字形（系统勾在深色背景下几乎看不见）。
/// </summary>
internal sealed class TrayMenuRenderer : ToolStripProfessionalRenderer
{
    /// <summary>字形位图缓存（深浅各一张），TrayMenu 与勾选共用。</summary>
    private static readonly Dictionary<string, (Image Dark, Image Light)> GlyphCache = new();

    /// <summary>勾选标记字形。</summary>
    public const string CheckGlyph = "\uE73E";

    /// <summary>图标边长。</summary>
    public const int GlyphSize = 16;

    private readonly bool _dark;

    public TrayMenuRenderer(bool dark)
        : base(new TrayMenuColorTable(dark))
    {
        _dark = dark;
    }

    private Color Back => _dark ? TrayMenuColors.BackDark : TrayMenuColors.BackLight;
    private Color Border => _dark ? TrayMenuColors.BorderDark : TrayMenuColors.BorderLight;
    private Color Hover => _dark ? TrayMenuColors.HoverDark : TrayMenuColors.HoverLight;
    private Color Separator => _dark ? TrayMenuColors.SeparatorDark : TrayMenuColors.SeparatorLight;
    private Color Text => _dark ? TrayMenuColors.TextDark : TrayMenuColors.TextLight;

    public static Image GetGlyph(string glyph, bool dark)
    {
        lock (GlyphCache)
        {
            if (!GlyphCache.TryGetValue(glyph, out var pair))
            {
                pair = (CreateGlyphImage(glyph, dark: true), CreateGlyphImage(glyph, dark: false));
                GlyphCache[glyph] = pair;
            }
            return dark ? pair.Dark : pair.Light;
        }
    }

    /// <summary>
    /// 把 Segoe Fluent Icons 字形画成 16×16 透明位图，颜色随深浅色。
    /// 不同字形的视觉重心不一样（GDI 字符串居中不等于视觉居中），
    /// 所以先在大画布上画出字形、扫描实际像素包围盒，再按视觉中心重摆到 16×16，
    /// 同时用高质量缩放让边缘更平滑。
    /// </summary>
    private static Image CreateGlyphImage(string glyph, bool dark)
    {
        const int FinalSize = GlyphSize;
        const int Canvas = 48; // 3 倍超采样，缩小后更平滑
        try
        {
            using var big = new Bitmap(Canvas, Canvas, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(big))
            {
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                using var font = new Font("Segoe Fluent Icons", 30f, FontStyle.Regular, GraphicsUnit.Pixel);
                using var brush = new SolidBrush(dark ? TrayMenuColors.IconDark : TrayMenuColors.IconLight);
                var sf = new StringFormat
                {
                    Alignment = StringAlignment.Center,
                    LineAlignment = StringAlignment.Center,
                };
                g.DrawString(glyph, font, brush, new RectangleF(0, 0, Canvas, Canvas), sf);
            }

            // 扫描字形实际像素包围盒（按 alpha 判定）
            int minX = Canvas, minY = Canvas, maxX = -1, maxY = -1;
            for (int y = 0; y < Canvas; y++)
            {
                for (int x = 0; x < Canvas; x++)
                {
                    if (big.GetPixel(x, y).A > 16)
                    {
                        if (x < minX) minX = x;
                        if (x > maxX) maxX = x;
                        if (y < minY) minY = y;
                        if (y > maxY) maxY = y;
                    }
                }
            }

            var bmp = new Bitmap(FinalSize, FinalSize, PixelFormat.Format32bppArgb);
            if (maxX < 0)
            {
                return bmp; // 空字形兜底：纯透明图
            }

            using (var g = Graphics.FromImage(bmp))
            {
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.SmoothingMode = SmoothingMode.AntiAlias;

                int gw = maxX - minX + 1, gh = maxY - minY + 1;
                float scale = (float)FinalSize / Canvas;
                int dw = Math.Max(1, (int)Math.Round(gw * scale));
                int dh = Math.Max(1, (int)Math.Round(gh * scale));
                int dx = (FinalSize - dw) / 2;
                int dy = (FinalSize - dh) / 2;
                g.DrawImage(big, new Rectangle(dx, dy, dw, dh), minX, minY, gw, gh, GraphicsUnit.Pixel);
            }
            return bmp;
        }
        catch
        {
            return new Bitmap(FinalSize, FinalSize);
        }
    }

    protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
    {
        using var brush = new SolidBrush(Back);
        e.Graphics.FillRectangle(brush, e.AffectedBounds);
    }

    protected override void OnRenderImageMargin(ToolStripRenderEventArgs e)
    {
        // 不要左侧渐变竖条，跟背景融为一体
    }

    protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
    {
        // 圆角描边（半径与 DWM ROUND 一致，避免四角突出）
        var rect = new Rectangle(0, 0, e.ToolStrip.Width - 1, e.ToolStrip.Height - 1);
        using var path = RoundedPath(rect, 8);
        using var pen = new Pen(Border, 1f);
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        e.Graphics.DrawPath(pen, path);
    }

    protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
    {
        var item = e.Item;
        if (!item.Selected && !item.Pressed) return;
        if (!item.Enabled) return;

        // 绘制时图形坐标已平移到该项左上角（局部坐标），见基类实现
        var rect = new Rectangle(4, 2, item.Width - 8, item.Height - 4);
        using var path = RoundedPath(rect, 5);
        using var brush = new SolidBrush(Hover);
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        e.Graphics.FillPath(brush, path);
    }

    protected override void OnRenderItemImage(ToolStripItemImageRenderEventArgs e)
    {
        // 图标垂直位置不信任布局给的 ImageRectangle，强制对齐整行中心
        var img = e.Item.Image;
        if (img is null) return;
        int x = e.ImageRectangle.X;
        int y = (e.Item.Height - GlyphSize) / 2;
        e.Graphics.DrawImage(img, x, y);
    }

    protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
    {
        // 系统自带的勾是深色位图，深色背景下看不清；用预渲染的 CheckMark 字形位图代替，
        // 与普通图标同样按整行垂直居中（勾选项不会走 OnRenderItemImage）
        var img = GetGlyph(CheckGlyph, _dark);
        int x = e.ImageRectangle.X;
        int y = (e.Item.Height - GlyphSize) / 2;
        e.Graphics.DrawImage(img, x, y);
    }

    protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
    {
        // 文字对齐是关键修复：基类不垂直居中，GDI 从矩形顶部按拉丁字体度量画，
        // CJK 墨迹整体偏高 3~5px，造成"图标/高亮对不齐"的观感。
        // 这里改用 TextRenderer 在整行高度上 VerticalCenter，与系统原生菜单同款做法。
        var item = e.Item;
        int x = e.TextRectangle.X;
        var rect = new Rectangle(x, 0, Math.Max(1, item.Width - x - 10), item.Height);
        TextRenderer.DrawText(e.Graphics, e.Text, e.TextFont, rect, e.TextColor,
            TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter |
            TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);
    }

    protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
    {
        var y = e.Item.Height / 2;
        using var pen = new Pen(Separator, 1f);
        e.Graphics.DrawLine(pen, 12, y, e.Item.Width - 12, y);
    }

    private static GraphicsPath RoundedPath(Rectangle rect, int radius)
    {
        var path = new GraphicsPath();
        if (radius <= 0 || rect.Width <= 0 || rect.Height <= 0)
        {
            path.AddRectangle(rect);
            return path;
        }
        var d = radius * 2;
        path.AddArc(rect.X, rect.Y, d, d, 180, 90);
        path.AddArc(rect.Right - d, rect.Y, d, d, 270, 90);
        path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
        path.AddArc(rect.X, rect.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }
}

/// <summary>ProfessionalColorTable：把基类会用到的颜色全部对齐到我们的配色。</summary>
internal sealed class TrayMenuColorTable : ProfessionalColorTable
{
    private readonly bool _dark;

    public TrayMenuColorTable(bool dark) => _dark = dark;

    private Color Back => _dark ? TrayMenuColors.BackDark : TrayMenuColors.BackLight;
    private Color Border => _dark ? TrayMenuColors.BorderDark : TrayMenuColors.BorderLight;
    private Color Hover => _dark ? TrayMenuColors.HoverDark : TrayMenuColors.HoverLight;

    public override Color ToolStripDropDownBackground => Back;
    public override Color ImageMarginGradientBegin => Back;
    public override Color ImageMarginGradientMiddle => Back;
    public override Color ImageMarginGradientEnd => Back;
    public override Color MenuBorder => Border;
    public override Color MenuItemBorder => Color.Transparent;
    public override Color MenuItemSelected => Hover;
    public override Color MenuItemSelectedGradientBegin => Hover;
    public override Color MenuItemSelectedGradientEnd => Hover;
    public override Color MenuItemPressedGradientBegin => Hover;
    public override Color MenuItemPressedGradientEnd => Hover;
    public override Color CheckBackground => Hover;
    public override Color CheckSelectedBackground => Hover;
    public override Color CheckPressedBackground => Hover;
    public override Color SeparatorDark => Separator();
    public override Color SeparatorLight => Separator();

    private Color Separator() => _dark ? TrayMenuColors.SeparatorDark : TrayMenuColors.SeparatorLight;
}
