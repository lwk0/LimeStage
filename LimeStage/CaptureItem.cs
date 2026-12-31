using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media.Imaging;

namespace LimeStage;

/// <summary>
/// 一个「画面」条目：可以是摄像头实时画面，也可以是拍摄/导入的图片。
/// 竖状预览栏和任务视图共用同一份数据源。
/// </summary>
public sealed class CaptureItem
{
    /// <summary>缩略图/原图。</summary>
    public BitmapImage? Image { get; init; }

    /// <summary>
    /// 缩略图专用（按拍摄那一刻的画面方向转正，之后不再变）；为空时退回 <see cref="Image"/>。
    /// 画面菜单 / 全部画面的卡片直接显示图片、不叠加主画面的旋转变换，
    /// 所以拍摄时画面旋转过就必须用这张转正的图定格下来——用户要求「拍它的时候是什么方向就是什么方向」。
    /// </summary>
    public BitmapImage? Thumb { get; set; }

    /// <summary>角标文字，例如「实时」或序号。</summary>
    public string Label { get; set; } = string.Empty;

    /// <summary>卡片下方的说明文字。</summary>
    public string Title { get; set; } = string.Empty;

    /// <summary>是否允许删除（实时画面不可删）。</summary>
    public bool CanDelete { get; init; } = true;

    /// <summary>是否为摄像头实时画面。</summary>
    public bool IsLive { get; init; }

    /// <summary>若来自拍摄，记录原始 PNG 字节，便于「保存照片」。</summary>
    public byte[]? PngBytes { get; init; }

    /// <summary>
    /// 这张画面上画的批注。每个画面各存一份，切换画面时互不影响。
    /// 实时画面的笔画存在 MainPage 的独立字段里（因为实时项每次都是新建的临时对象）。
    /// </summary>
    public List<InkStrokeData> InkStrokes { get; } = new();

    // 供 DataTemplate 直接绑定 Visibility（避免额外写转换器）
    // 实时项有缩略图时显示图片，没抓到帧时退回相机图标占位。
    public Visibility ImageVisibility => Image is not null ? Visibility.Visible : Visibility.Collapsed;
    public Visibility LivePlaceholderVisibility => Image is null ? Visibility.Visible : Visibility.Collapsed;
    public Visibility DeleteVisibility => CanDelete ? Visibility.Visible : Visibility.Collapsed;

    public static CaptureItem CreateLive(BitmapImage? thumb = null) => new()
    {
        Image = thumb,
        Label = "实时",
        Title = "摄像头实时画面",
        CanDelete = false,
        IsLive = true,
    };
}
