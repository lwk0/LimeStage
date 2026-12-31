using System;
using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading.Tasks;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace LimeStage.Services;

/// <summary>
/// 画面滤镜（只对拍照/导入的静态图片生效）：黑白 / 锐化 / 文档增强。
///
/// 用 WinRT 原生 BitmapDecoder/Encoder 做像素处理，不用 System.Drawing(GDI+)，
/// 也不用 SoftwareBitmap.LockBuffer 的 unsafe 指针——在 WinUI/MSIX 下更稳。
/// 效果链：原图字节 -> (可选黑白) -> (可选文档增强) -> (可选 USM 锐化) -> BitmapImage。
/// 三个开关彼此独立、可叠加；纯 CPU 只处理单张静态图一次，不碰摄像头实时帧。
/// </summary>
public static class PictureFxService
{
    /// <summary>按当前开关对原图字节生成处理后的 BitmapImage。都不开时返回 null（调用方用原图）。</summary>
    public static async Task<BitmapImage?> ProcessAsync(byte[]? sourceBytes, bool blackWhite, bool sharpen, double sharpenAmount = 5.0, bool documentEnhance = false)
    {
        if (sourceBytes is null || sourceBytes.Length == 0 || (!blackWhite && !sharpen && !documentEnhance)) return null;

        try
        {
            using var ms = new InMemoryRandomAccessStream();
            await ms.WriteAsync(sourceBytes.AsBuffer());
            ms.Seek(0);

            var decoder = await BitmapDecoder.CreateAsync(ms);
            var transform = new BitmapTransform();
            var provider = await decoder.GetPixelDataAsync(
                BitmapPixelFormat.Bgra8,
                BitmapAlphaMode.Premultiplied,
                transform,
                ExifOrientationMode.IgnoreExifOrientation,
                ColorManagementMode.DoNotColorManage);

            byte[] pixels = provider.DetachPixelData();
            int w = (int)decoder.PixelWidth;
            int h = (int)decoder.PixelHeight;

            if (blackWhite) ApplyBlackWhite(pixels);
            if (documentEnhance) ApplyDocumentEnhance(pixels, w, h);
            if (sharpen) UnsharpMask(pixels, w, h, sharpenAmount);

            return await ToBitmapImageAsync(pixels, w, h);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>原地灰度化：0.299R + 0.587G + 0.114B，Alpha 保持。</summary>
    private static void ApplyBlackWhite(byte[] pixels)
    {
        for (int i = 0; i + 3 < pixels.Length; i += 4)
        {
            byte b = pixels[i], g = pixels[i + 1], r = pixels[i + 2];
            byte gray = (byte)(0.299 * r + 0.587 * g + 0.114 * b);
            pixels[i] = pixels[i + 1] = pixels[i + 2] = gray;
        }
    }

    /// <summary>
    /// 文档扫描增强：模拟小米平板相机里的"增强"——先估计每张图的低频光照，
    /// 再用 pixel / illumination * 245 做局部归一化，让纸面逼近纯白、文字保持灰度，
    /// 同时消掉暖黄偏色和阴影渐变。输出统一转成中性灰，不再保留纸张底色。
    /// 光照图在 1/8 分辨率上算，避免全尺寸大半径模糊拖慢处理。
    /// </summary>
    private static void ApplyDocumentEnhance(byte[] pixels, int w, int h)
    {
        int stride = w * 4;
        if (stride <= 0 || h <= 0 || pixels.Length < stride * h) return;

        const int factor = 8;
        int sw = Math.Max(1, (w + factor - 1) / factor);
        int sh = Math.Max(1, (h + factor - 1) / factor);
        byte[] small = new byte[sw * sh];

        // 1/8 分辨率区域平均，得到粗略亮度图
        for (int sy = 0; sy < sh; sy++)
        {
            int y0 = sy * factor;
            int y1 = Math.Min(h, y0 + factor);
            for (int sx = 0; sx < sw; sx++)
            {
                int x0 = sx * factor;
                int x1 = Math.Min(w, x0 + factor);
                long sum = 0;
                int n = 0;
                for (int y = y0; y < y1; y++)
                {
                    int p = (y * w + x0) * 4;
                    for (int x = x0; x < x1; x++, p += 4)
                    {
                        sum += (long)(0.299 * pixels[p + 2] + 0.587 * pixels[p + 1] + 0.114 * pixels[p]);
                        n++;
                    }
                }
                small[sy * sw + sx] = (byte)(sum / Math.Max(1, n));
            }
        }

        // 对低分辨率亮度图做盒式模糊，得到更平滑的光照底
        byte[] tmp = new byte[small.Length];
        byte[] illum = new byte[small.Length];
        BoxBlurGray(small, tmp, illum, sw, sh, 5);

        const double target = 245.0;
        for (int y = 0; y < h; y++)
        {
            int sy = Math.Min(sh - 1, y / factor);
            int row = y * stride;
            for (int x = 0; x < w; x++)
            {
                int sx = Math.Min(sw - 1, x / factor);
                int p = row + x * 4;
                double lum = 0.299 * pixels[p + 2] + 0.587 * pixels[p + 1] + 0.114 * pixels[p];
                double baseLevel = Math.Max(40.0, illum[sy * sw + sx]);
                byte v = (byte)Math.Clamp(lum * target / baseLevel, 0, 255);
                pixels[p] = pixels[p + 1] = pixels[p + 2] = v;
            }
        }
    }

    private static void BoxBlurGray(byte[] src, byte[] tmp, byte[] dst, int w, int h, int radius)
    {
        for (int y = 0; y < h; y++)
        {
            int row = y * w;
            for (int x = 0; x < w; x++)
            {
                int sum = 0, n = 0;
                for (int dx = -radius; dx <= radius; dx++)
                {
                    int xx = Math.Clamp(x + dx, 0, w - 1);
                    sum += src[row + xx];
                    n++;
                }
                tmp[row + x] = (byte)(sum / n);
            }
        }

        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int sum = 0, n = 0;
                for (int dy = -radius; dy <= radius; dy++)
                {
                    int yy = Math.Clamp(y + dy, 0, h - 1);
                    sum += tmp[yy * w + x];
                    n++;
                }
                dst[y * w + x] = (byte)(sum / n);
            }
        }
    }

    /// <summary>
    /// USM 锐化：原图 + (原图 - 模糊) * amount。
    /// 用 5×5 盒式模糊（横竖两趟）做底，amount 由设置页滑块提供（默认 5），
    /// 数值越大边缘轮廓越强。
    /// </summary>
    private static void UnsharpMask(byte[] src, int w, int h, double amount)
    {
        int stride = w * 4;
        if (stride <= 0 || h <= 0 || src.Length < stride * h) return;

        const int radius = 2;
        byte[] tmp = new byte[src.Length];
        byte[] blur = new byte[src.Length];

        // 横向 5 点平均
        for (int y = 0; y < h; y++)
        {
            int row = y * stride;
            for (int x = 0; x < w; x++)
            {
                long b = 0, g = 0, r = 0, a = 0;
                int n = 0;
                for (int dx = -radius; dx <= radius; dx++)
                {
                    int xx = Math.Clamp(x + dx, 0, w - 1);
                    int i = row + xx * 4;
                    b += src[i]; g += src[i + 1]; r += src[i + 2]; a += src[i + 3];
                    n++;
                }
                int o = row + x * 4;
                tmp[o] = (byte)(b / n);
                tmp[o + 1] = (byte)(g / n);
                tmp[o + 2] = (byte)(r / n);
                tmp[o + 3] = (byte)(a / n);
            }
        }

        // 纵向 5 点平均
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                long b = 0, g = 0, r = 0, a = 0;
                int n = 0;
                for (int dy = -radius; dy <= radius; dy++)
                {
                    int yy = Math.Clamp(y + dy, 0, h - 1);
                    int i = yy * stride + x * 4;
                    b += tmp[i]; g += tmp[i + 1]; r += tmp[i + 2]; a += tmp[i + 3];
                    n++;
                }
                int o = y * stride + x * 4;
                blur[o] = (byte)(b / n);
                blur[o + 1] = (byte)(g / n);
                blur[o + 2] = (byte)(r / n);
                blur[o + 3] = (byte)(a / n);
            }
        }

        byte[] result = new byte[src.Length];
        for (int i = 0; i < src.Length; i += 4)
        {
            for (int c = 0; c < 3; c++)
            {
                int v = (int)Math.Round(src[i + c] + amount * (src[i + c] - blur[i + c]));
                result[i + c] = (byte)Math.Clamp(v, 0, 255);
            }
            result[i + 3] = src[i + 3];
        }

        Array.Copy(result, src, src.Length);
    }

    private static async Task<BitmapImage> ToBitmapImageAsync(byte[] pixels, int w, int h)
    {
        using var ms = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, ms);
        encoder.SetPixelData(
            BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Premultiplied,
            (uint)w,
            (uint)h,
            96,
            96,
            pixels);
        await encoder.FlushAsync();
        ms.Seek(0);

        var bi = new BitmapImage();
        await bi.SetSourceAsync(ms);
        return bi;
    }
}
