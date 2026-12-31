using Windows.Devices.Enumeration;
using Windows.Media.Capture;
using Windows.Media.Capture.Frames;
using Windows.Media.Core;
using Windows.Media.MediaProperties;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.AccessCache;
using Windows.Storage.Streams;

namespace LimeStage.Services;

/// <summary>
/// 摄像头服务：封装 MediaCapture 的初始化、实时预览、拍照、冻结帧与旋转。
/// 预览采用 WinUI 3 官方推荐的 MediaFrameSource -> MediaSource 方式。
/// 所有设备 I/O 均为异步，不阻塞 UI 线程。
/// </summary>
public sealed class CameraService : IDisposable
{
    private MediaCapture? _capture;
    private bool _initialized;

    // 实时缩略图用的轻量帧读取器：复用预览帧源，不触发完整的 CapturePhoto 流程。
    // 用轮询方式取最新帧（TryAcquireLatestFrame），不走事件订阅。
    private MediaFrameReader? _thumbReader;
    // 帧读取器启动是异步的：快速开关预览栏时可能"启动中又被要求停止"，
    // 用 wanted + generation 保证过期的启动结果会被立即停掉，不会留下泄漏的 reader。
    private bool _thumbWanted;
    private int _thumbGen;
    private bool _thumbStarting;

    /// <summary>预览媒体源，交给 MediaPlayerElement 显示（硬件解码，低延迟）。</summary>
    public MediaSource? Source { get; private set; }

    public MediaCapture? Capture => _capture;

    /// <summary>当前正在使用的摄像头设备 ID。</summary>
    public string? CurrentDeviceId { get; private set; }

    /// <summary>枚举本机视频采集设备。</summary>
    public static async Task<IReadOnlyList<DeviceInformation>> GetCamerasAsync()
        => await DeviceInformation.FindAllAsync(DeviceClass.VideoCapture);

    /// <summary>当前使用的设备名（显示在状态条上，方便判断连了哪个相机）。</summary>
    public string? CurrentDeviceName { get; private set; }

    /// <summary>
    /// 挑一个适合取景的摄像头。
    /// 本机常见会枚举出 3 个设备：Integrated Camera / Integrated RGB Camera / Integrated IR Camera，
    /// 其中 IR（红外）是给 Windows Hello 用的，画面几乎是全黑——直接取 cameras[0] 很容易撞上它，
    /// 表现就是"摄像头已就绪但画面一片黑"。
    /// </summary>
    public static DeviceInformation? PickPreferred(IReadOnlyList<DeviceInformation> cameras)
    {
        if (cameras.Count == 0) return null;

        static bool IsAuxiliary(string name)
        {
            var n = name.ToLowerInvariant();
            return n.Contains("infrared") || n.Contains(" ir ") || n.EndsWith(" ir")
                || n.Contains("ir camera") || n.Contains("hello") || n.Contains("depth")
                || n.Contains("tof") || n.Contains("windows hello");
        }

        // 名字里明确写了 RGB / Color 的优先（通常就是正常的彩色取景相机）
        var color = cameras.FirstOrDefault(c =>
            c.Name.Contains("RGB", StringComparison.OrdinalIgnoreCase) ||
            c.Name.Contains("Color", StringComparison.OrdinalIgnoreCase));
        if (color is not null) return color;

        var plain = cameras.FirstOrDefault(c => !IsAuxiliary(c.Name));
        return plain ?? cameras[0];
    }

    /// <summary>初始化摄像头（不启动预览）。</summary>
    public async Task InitializeAsync(string? deviceId = null)
    {
        if (_initialized) return;

        var cameras = await GetCamerasAsync();
        if (cameras.Count == 0)
            throw new InvalidOperationException("未检测到摄像头设备，请连接摄像头后重试。");

        var device = deviceId is null
            ? PickPreferred(cameras)
            : cameras.FirstOrDefault(c => c.Id == deviceId) ?? PickPreferred(cameras);

        _capture = new MediaCapture();
        var settings = new MediaCaptureInitializationSettings
        {
            VideoDeviceId = deviceId ?? device!.Id,
            StreamingCaptureMode = StreamingCaptureMode.Video,
        };
        await _capture.InitializeAsync(settings);
        CurrentDeviceId = settings.VideoDeviceId;
        CurrentDeviceName = cameras.FirstOrDefault(c => c.Id == CurrentDeviceId)?.Name;
        _initialized = true;
    }

    /// <summary>
    /// 从颜色帧源创建预览媒体源。WinUI 3 没有 UWP 的 CaptureElement，
    /// 官方做法是通过 MediaFrameSource 把相机帧喂给 MediaPlayerElement。
    /// </summary>
    public MediaSource? CreatePreviewSource()
    {
        if (_capture is null) return null;

        var entry = _capture.FrameSources.FirstOrDefault(
            s => s.Value.Info.MediaStreamType == MediaStreamType.VideoPreview
              || s.Value.Info.SourceKind == MediaFrameSourceKind.Color);

        if (entry.Value is null) return null;

        Source?.Dispose();
        Source = MediaSource.CreateFromMediaFrameSource(entry.Value);
        return Source;
    }

    /// <summary>
    /// 为预览栏的“实时画面”卡片创建第二路预览源：和主预览共用同一个摄像头帧源，
    /// 各自独立播放（真·实时视频），不用抓帧转码。
    /// </summary>
    public MediaSource? CreateAuxPreviewSource()
    {
        if (_capture is null) return null;

        var entry = _capture.FrameSources.FirstOrDefault(
            s => s.Value.Info.MediaStreamType == MediaStreamType.VideoPreview
              || s.Value.Info.SourceKind == MediaFrameSourceKind.Color);
        if (entry.Value is null) return null;

        try { return MediaSource.CreateFromMediaFrameSource(entry.Value); }
        catch { return null; }
    }

    /// <summary>
    /// 启动实时缩略图帧读取器。从预览帧源持续取帧，只缓存最新一帧。
    /// 相比每 700ms 调一次 CapturePhotoToStreamAsync（完整拍照+全分辨率编码），
    /// 这条路径复用预览流、不打断摄像头管线，主线程不会被大图解码卡住。
    /// </summary>
    public async Task<bool> StartThumbReaderAsync()
    {
        _thumbWanted = true;
        if (_capture is null) return false;
        if (_thumbReader is not null) return true;
        if (_thumbStarting) return false;

        var entry = _capture.FrameSources.FirstOrDefault(
            s => s.Value.Info.MediaStreamType == MediaStreamType.VideoPreview
              || s.Value.Info.SourceKind == MediaFrameSourceKind.Color);
        if (entry.Value is null) return false;

        _thumbStarting = true;
        var gen = _thumbGen;
        MediaFrameReader? reader = null;
        try
        {
            reader = await _capture.CreateFrameReaderAsync(entry.Value);
            // 只要最新帧：读得慢时直接丢旧帧，不让读取器内部堆缓冲拖慢预览
            reader.AcquisitionMode = MediaFrameReaderAcquisitionMode.Realtime;
            var status = await reader.StartAsync();
            if (status != MediaFrameReaderStartStatus.Success)
            {
                reader.Dispose();
                return false;
            }
            // 启动期间被要求停止了：立刻收掉，不覆盖 _thumbReader
            if (!_thumbWanted || gen != _thumbGen)
            {
                _ = StopReaderAsync(reader);
                return false;
            }
            _thumbReader = reader;
            return true;
        }
        catch
        {
            try { reader?.Dispose(); } catch { }
            return false;
        }
        finally { _thumbStarting = false; }
    }

    public void StopThumbReader()
    {
        _thumbWanted = false;
        _thumbGen++;
        if (_thumbReader is null) return;
        var reader = _thumbReader;
        _thumbReader = null;
        // StopAsync 是 WinRT 异步方法，这里 fire-and-forget，不阻塞调用方
        _ = StopReaderAsync(reader);
    }

    private static async Task StopReaderAsync(MediaFrameReader reader)
    {
        try { await reader.StopAsync(); } catch { }
        try { reader.Dispose(); } catch { }
    }

    /// <summary>
    /// 从预览帧源取最新一帧，缩成小尺寸 JPEG，返回字节数组（没有新帧时返回 null）。
    /// 纯 CPU 编码，不碰 UI 线程，调用方可以放到线程池上跑，避免拖累主预览。
    /// </summary>
    public async Task<byte[]?> GetLatestThumbJpegAsync(uint maxWidth = 320)
    {
        var reader = _thumbReader;
        if (reader is null) return null;

        MediaFrameReference? frame = null;
        try { frame = reader.TryAcquireLatestFrame(); }
        catch { return null; }
        if (frame?.VideoMediaFrame?.SoftwareBitmap is null)
        {
            frame?.Dispose();
            return null;
        }

        try
        {
            using (frame)
            using (var bitmap = frame.VideoMediaFrame.SoftwareBitmap)
            {
                var scale = Math.Min(1.0, (double)maxWidth / bitmap.PixelWidth);
                var w = Math.Max(1, (uint)(bitmap.PixelWidth * scale));
                var h = Math.Max(1, (uint)(bitmap.PixelHeight * scale));

                using var converted = SoftwareBitmap.Convert(
                    bitmap, BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore);
                using var stream = new InMemoryRandomAccessStream();
                var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, stream);
                encoder.SetSoftwareBitmap(converted);
                encoder.BitmapTransform.ScaledWidth = w;
                encoder.BitmapTransform.ScaledHeight = h;
                encoder.BitmapTransform.InterpolationMode = BitmapInterpolationMode.Linear;
                await encoder.FlushAsync();

                stream.Seek(0);
                var size = (uint)stream.Size;
                if (size == 0) return null;
                var bytes = new byte[size];
                using (var dr = new DataReader(stream.GetInputStreamAt(0)))
                {
                    await dr.LoadAsync(size);
                    dr.ReadBytes(bytes);
                }
                return bytes;
            }
        }
        catch { return null; }
    }

    public async Task StartPreviewAsync()
    {
        if (_capture is not null) await _capture.StartPreviewAsync();
    }

    public async Task StopPreviewAsync()
    {
        if (_capture is not null) await _capture.StopPreviewAsync();
    }

    /// <summary>当前预览分辨率（宽 x 高）。</summary>
    public (uint Width, uint Height)? GetPreviewResolution()
    {
        if (_capture is null) return null;
        var props = _capture.VideoDeviceController.GetMediaStreamProperties(MediaStreamType.VideoPreview)
            as VideoEncodingProperties;
        return props is null ? null : (props.Width, props.Height);
    }

    /// <summary>
    /// 设置摄像头预览方向。当前预览走 MediaFrameSource -> MediaSource，
    /// 会绕过 MediaCapture 的预览旋转，画面实际由主界面 UI 层的 PreviewTransform 处理。
    /// 这里只设置预览旋转供直接捕获路径使用，不设置记录旋转，
    /// 以免照片在 CaptureFrameAsync 抓帧后被重复旋转。
    /// </summary>
    public void SetRotation(VideoRotation rotation)
    {
        if (_capture is null) return;
        try { _capture.SetPreviewRotation(rotation); }
        catch { /* 部分设备不支持预览旋转，主界面 UI 层旋转仍然有效 */ }
    }

    /// <summary>
    /// 从常驻帧读取器（_thumbReader）缓存的最新一帧编码出 JPEG 流；没有读取器或还没出帧返回 null。
    /// 几十毫秒就能出图，是“锁定画面”要“点了立刻锁住”的快路径。
    /// </summary>
    private async Task<IRandomAccessStream?> TryGrabFromThumbReaderAsync()
    {
        var existing = _thumbReader;
        if (existing is null) return null;

        MediaFrameReference? frame = null;
        try { frame = existing.TryAcquireLatestFrame(); } catch { }
        if (frame is null) return null;

        using (frame)
        {
            var sb0 = frame.VideoMediaFrame?.SoftwareBitmap;
            if (sb0 is null) return null;
            using (sb0)
                return await EncodeJpegStreamAsync(sb0);
        }
    }

    /// <summary>
    /// 从预览帧源直接抓一帧并编码成 JPEG 流（位置在 0）。
    /// 不走 CapturePhotoToStreamAsync 拍照管线：预览走 MediaFrameSource 播放时，
    /// 拍照管线在部分设备上会和正在播放的 MediaPlayer/帧读取器抢摄像头，
    /// 抛 0x80070490（中文提示“没有检测到已安装的组件。”）。
    /// 注意：帧对象 / SoftwareBitmap 有线程亲和性，调用方必须在 UI 线程且 await 后回到 UI 线程。
    /// 失败返回 null。
    /// </summary>
    private async Task<IRandomAccessStream?> TryGrabPreviewFrameStreamAsync()
    {
        if (_capture is null) return null;

        // 常驻帧读取器若已在运行，直接拿它最新一帧，零开销
        var cached = await TryGrabFromThumbReaderAsync();
        if (cached is not null) return cached;

        var entry = _capture.FrameSources.FirstOrDefault(
            s => s.Value is not null &&
                 (s.Value.Info.MediaStreamType == MediaStreamType.VideoPreview
                  || s.Value.Info.SourceKind == MediaFrameSourceKind.Color));
        if (entry.Value is null) return null;

        // 临时起一个专属帧读取器，取到一帧就停掉，避免长期占用帧源
        MediaFrameReader? reader = null;
        try
        {
            reader = await _capture.CreateFrameReaderAsync(entry.Value);
            reader.AcquisitionMode = MediaFrameReaderAcquisitionMode.Realtime;
            if (await reader.StartAsync() != MediaFrameReaderStartStatus.Success) return null;

            // 兜底路径：最多等约 0.4 秒（20 × 20ms）让第一帧到达，不要拖长锁定等待
            for (var i = 0; i < 20; i++)
            {
                MediaFrameReference? frame = null;
                try { frame = reader.TryAcquireLatestFrame(); } catch { }
                if (frame is not null)
                {
                    using (frame)
                    {
                        var sb = frame.VideoMediaFrame?.SoftwareBitmap;
                        if (sb is not null)
                        {
                            using (sb)
                            {
                                var encoded = await EncodeJpegStreamAsync(sb);
                                if (encoded is not null) return encoded;
                            }
                        }
                    }
                }
                await Task.Delay(20);
            }
            return null;
        }
        catch { return null; }
        finally
        {
            if (reader is not null) await StopReaderAsync(reader);
        }
    }

    private static async Task<IRandomAccessStream?> EncodeJpegStreamAsync(SoftwareBitmap source)
    {
        try
        {
            using var converted = SoftwareBitmap.Convert(source, BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore);
            var stream = new InMemoryRandomAccessStream();
            var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, stream);
            encoder.SetSoftwareBitmap(converted);
            await encoder.FlushAsync();
            stream.Seek(0);
            return stream;
        }
        catch { return null; }
    }

    /// <summary>
    /// 抓一帧到内存流，用于冻结画面、拍照或合成批注截图。
    /// </summary>
    /// <param name="preferPreviewFrame">
    /// 保留参数兼容旧调用；抓帧顺序统一为“拍照管线优先、失败退回预览抓帧”——
    /// 拍照管线是原厂全分辨率路径，延迟最低（这是最初的锁定速度）。
    /// </param>
    public async Task<IRandomAccessStream> CaptureFrameAsync(bool preferPreviewFrame = false)
    {
        if (_capture is null) throw new InvalidOperationException("摄像头未初始化。");

        // 拍照管线：全分辨率、原厂路径。锁定画面/拍照/截图都直接走这里——
        // 之前改成“先临时起帧读取器等第一帧”要空等最多 1 秒，锁定明显慢半拍。
        var stream = new InMemoryRandomAccessStream();
        try
        {
            await _capture.CapturePhotoToStreamAsync(ImageEncodingProperties.CreateJpeg(), stream);
            stream.Seek(0);
            return stream;
        }
        catch
        {
            try { stream.Dispose(); } catch { }

            // 拍照管线失败（设备被预览占用时的典型报错“没有检测到已安装的组件”）：退回预览抓帧
            var grabbed = await TryGrabPreviewFrameStreamAsync();
            if (grabbed is not null) return grabbed;
            throw;
        }
    }

    /// <summary>拍摄保存目录：图片\青柠展台（不存在则创建）。</summary>
    public static async Task<StorageFolder> GetCaptureFolderAsync()
        => await KnownFolders.PicturesLibrary.CreateFolderAsync(
            "青柠展台", CreationCollisionOption.OpenIfExists);

    private const string SaveFolderTokenKey = "SaveFolderToken";
    private const string SaveFolderDisplayKey = "SaveFolderDisplay";

    /// <summary>
    /// 实际保存目录：优先用用户在设置里选的文件夹（FutureAccessList token），
    /// 没选过（或 token 失效）就回退到 图片\青柠展台。
    /// </summary>
    public static async Task<StorageFolder> GetSaveFolderAsync()
    {
        var settings = ApplicationData.Current.LocalSettings;
        if (settings.Values.TryGetValue(SaveFolderTokenKey, out var v) && v is string token)
        {
            try { return await StorageApplicationPermissions.FutureAccessList.GetFolderAsync(token); }
            catch { /* token 失效：清掉并回退默认 */ }
        }

        return await GetCaptureFolderAsync();
    }

    /// <summary>记录用户选择的保存目录，返回其显示路径。</summary>
    public static string SetSaveFolder(StorageFolder folder)
    {
        var token = StorageApplicationPermissions.FutureAccessList.Add(folder);
        var settings = ApplicationData.Current.LocalSettings;
        settings.Values[SaveFolderTokenKey] = token;
        settings.Values[SaveFolderDisplayKey] = folder.Path;
        return folder.Path;
    }

    /// <summary>设置面板里显示的保存位置文字。</summary>
    public static string GetSaveFolderDisplay()
    {
        var settings = ApplicationData.Current.LocalSettings;
        return settings.Values.TryGetValue(SaveFolderDisplayKey, out var v) && v is string s
            ? s
            : "图片\\青柠展台";
    }

    /// <summary>清空用户选择的保存目录，回到 图片\青柠展台。</summary>
    public static void ResetSaveFolder()
    {
        var settings = ApplicationData.Current.LocalSettings;
        if (settings.Values.TryGetValue(SaveFolderTokenKey, out var v) && v is string token)
        {
            try { StorageApplicationPermissions.FutureAccessList.Remove(token); } catch { }
        }
        settings.Values.Remove(SaveFolderTokenKey);
        settings.Values.Remove(SaveFolderDisplayKey);
    }

    /// <summary>拍照并保存到用户选择的目录。</summary>
    public async Task<StorageFile> SavePhotoAsync()
    {
        if (_capture is null) throw new InvalidOperationException("摄像头未初始化。");

        var folder = await GetSaveFolderAsync();
        var file = await folder.CreateFileAsync(
            $"展台_{DateTime.Now:yyyyMMdd_HHmmss}.jpg", CreationCollisionOption.GenerateUniqueName);

        await _capture.CapturePhotoToStorageFileAsync(ImageEncodingProperties.CreateJpeg(), file);
        return file;
    }

    /// <summary>切换到另一台摄像头：释放旧实例后重新初始化。</summary>
    public async Task SwitchDeviceAsync(string deviceId)
    {
        Dispose();
        await InitializeAsync(deviceId);
    }

    public void Dispose()
    {
        StopThumbReader();
        Source?.Dispose();
        Source = null;
        _capture?.Dispose();
        _capture = null;
        CurrentDeviceId = null;
        _initialized = false;
    }
}
