using System.Drawing;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Microsoft.Win32;

namespace LimeStage.Launcher;

/// <summary>
/// 直接用 Win32 原生弹出菜单（TrackPopupMenuEx），由 Windows 11 自身渲染：
/// 圆角、阴影、Fluent 悬停高亮、Segoe UI 字体与原生勾选，和系统托盘菜单完全一致。
/// </summary>
internal static class NativeTrayMenu
{
    public const int CmdOpenApp = 1001;
    public const int CmdOpenConfig = 1002;
    public const int CmdAutoStart = 1003;
    public const int CmdUninstall = 1004;
    public const int CmdExit = 1005;

    private const uint MF_STRING = 0x0000;
    private const uint MF_SEPARATOR = 0x0800;
    private const uint MF_CHECKED = 0x0008;
    private const uint MIIM_BITMAP = 0x00000080;
    private const uint TPM_LEFTALIGN = 0x0000;
    private const uint TPM_TOPALIGN = 0x0000;
    private const uint TPM_RETURNCMD = 0x0100;
    private const uint TPM_NONOTIFY = 0x0080;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MENUITEMINFO
    {
        public uint cbSize;
        public uint fMask;
        public uint fType;
        public uint fState;
        public uint wID;
        public IntPtr hSubMenu;
        public IntPtr hbmpChecked;
        public IntPtr hbmpUnchecked;
        public IntPtr dwItemData;
        public string? dwTypeData;
        public uint cch;
        public IntPtr hbmpItem;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool AppendMenu(IntPtr hMenu, uint uFlags, uint uIDNewItem, string? lpNewItem);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool SetMenuItemInfo(IntPtr hMenu, uint uItem, bool fByPosition, ref MENUITEMINFO lpmii);

    [DllImport("user32.dll")]
    private static extern int TrackPopupMenuEx(IntPtr hMenu, uint uFlags, int x, int y, IntPtr hwnd, IntPtr lptpm);

    [DllImport("user32.dll")]
    private static extern bool DestroyMenu(IntPtr hMenu);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr hObject);

    /// <summary>提供菜单归属窗口句柄的隐藏窗口，不需要显示出来。</summary>
    internal sealed class MenuHost : NativeWindow
    {
        public MenuHost()
        {
            var cp = new CreateParams
            {
                ClassName = "Static",
                Caption = "LimeStageTrayMenuHost",
                Style = 0,
                ExStyle = 0,
                X = 0, Y = 0, Width = 0, Height = 0,
            };
            CreateHandle(cp);
        }
    }

    public static int Show(IntPtr hwnd, Point pos, bool autoStart)
    {
        var dark = IsSystemDarkMode();
        var hMenu = CreatePopupMenu();
        if (hMenu == IntPtr.Zero) return 0;

        var bitmaps = new System.Collections.Generic.List<IntPtr>();
        try
        {
            AddItem(hMenu, CmdOpenApp, "打开青柠展台", "\uE7F4", dark, false, bitmaps);
            AddItem(hMenu, CmdOpenConfig, "打开配置位置", "\uE838", dark, false, bitmaps);
            AddItem(hMenu, CmdAutoStart, "开机自动启动检测", "\uE768", dark, autoStart, bitmaps);
            AppendMenu(hMenu, MF_SEPARATOR, 0, null);
            AddItem(hMenu, CmdUninstall, "卸载检测程序", "\uE74D", dark, false, bitmaps);
            AddItem(hMenu, CmdExit, "退出", "\uE711", dark, false, bitmaps);

            return TrackPopupMenuEx(hMenu,
                TPM_RETURNCMD | TPM_NONOTIFY | TPM_LEFTALIGN | TPM_TOPALIGN,
                pos.X, pos.Y, hwnd, IntPtr.Zero);
        }
        finally
        {
            DestroyMenu(hMenu);
            foreach (var hbmp in bitmaps) DeleteObject(hbmp);
        }
    }

    private static void AddItem(IntPtr hMenu, uint id, string text, string glyph,
        bool dark, bool check, System.Collections.Generic.List<IntPtr> bitmaps)
    {
        AppendMenu(hMenu, MF_STRING | (check ? MF_CHECKED : 0), id, text);
        var index = MenuItemIndex(hMenu, id);
        if (index < 0) return;

        var hbmp = CreateGlyphBitmap(glyph, dark);
        if (hbmp == IntPtr.Zero) return;
        bitmaps.Add(hbmp);

        var info = new MENUITEMINFO { cbSize = (uint)Marshal.SizeOf<MENUITEMINFO>() };
        info.fMask = MIIM_BITMAP;
        info.hbmpItem = hbmp;
        SetMenuItemInfo(hMenu, (uint)index, true, ref info);
    }

    private static int MenuItemIndex(IntPtr hMenu, uint id)
    {
        var count = GetMenuItemCount(hMenu);
        for (var i = 0; i < count; i++)
            if (GetMenuItemID(hMenu, i) == id) return i;
        return -1;
    }

    [DllImport("user32.dll")]
    private static extern int GetMenuItemCount(IntPtr hMenu);

    [DllImport("user32.dll")]
    private static extern uint GetMenuItemID(IntPtr hMenu, int nPos);

    private static IntPtr CreateGlyphBitmap(string glyph, bool dark)
    {
        using var bmp = new Bitmap(20, 20, PixelFormat.Format32bppArgb);
        try
        {
            using var g = Graphics.FromImage(bmp);
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            using var font = new Font("Segoe Fluent Icons", 12f, FontStyle.Regular, GraphicsUnit.Pixel);
            using var brush = new SolidBrush(dark ? Color.FromArgb(235, 235, 235) : Color.FromArgb(38, 38, 38));
            g.DrawString(glyph, font, brush, 1, 1);
            return bmp.GetHbitmap(Color.FromArgb(0, 0, 0, 0));
        }
        catch { return IntPtr.Zero; }
    }

    private static bool IsSystemDarkMode()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is int v && v == 0;
        }
        catch { return false; }
    }
}
