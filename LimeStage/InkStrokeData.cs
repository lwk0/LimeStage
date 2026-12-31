using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using UiColor = Windows.UI.Color;

namespace LimeStage;

/// <summary>
/// 一笔批注的数据模型。
/// 之所以不直接存 Polyline，是因为「每个画面独立批注」需要能在不依赖视觉树的情况下
/// 保存/恢复笔画，而且范围擦除要把一笔切成好几段、橡皮要按点做距离判定。
/// </summary>
public sealed class InkStrokeData
{
    public UiColor Color { get; init; } = UiColor.FromArgb(255, 244, 67, 54);
    public double Width { get; init; } = 4;

    /// <summary>笔迹经过的点，坐标相对 InkSurface（未叠加画面缩放）。</summary>
    public List<Point> Points { get; } = new();

    /// <summary>这一笔在画布上对应的元素，范围擦除切段时要就地换掉。</summary>
    public Polyline? Visual { get; set; }

    public InkStrokeData Clone()
    {
        var copy = new InkStrokeData { Color = Color, Width = Width };
        copy.Points.AddRange(Points);
        return copy;
    }
}
