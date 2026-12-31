using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace LimeStage.Shared;

/// <summary>
/// 主程序与托盘检测程序共享的配置。
/// 用 JSON 文件而不是 ApplicationData.LocalSettings，因为托盘程序是独立进程，
/// 读不到 MSIX 包内的 LocalSettings（打包后两者的数据目录是隔离的）。
/// </summary>
public sealed class LauncherConfig
{
    /// <summary>是否启用展台联动检测。</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>开机自启动（注册表 Run 键由托盘程序负责写入，主程序只改这个值）。</summary>
    public bool StartWithWindows { get; set; }

    /// <summary>轮询间隔，毫秒。</summary>
    public int PollIntervalMs { get; set; } = 1000;

    /// <summary>
    /// 青柠展台主程序的 AUMID（PackageFamilyName!AppId），打包应用必须用这个启动。
    /// 由主程序启动时把当前包身份写进来，避免硬编码发布者哈希（换证书会变）。
    /// </summary>
    public string MainAppAumid { get; set; } = string.Empty;

    /// <summary>青柠展台主程序 exe 路径，仅作未打包/回退场景使用。</summary>
    public string MainAppPath { get; set; } = string.Empty;

    /// <summary>托盘检测程序 exe 路径（主程序用来启动/停止它）。</summary>
    public string LauncherPath { get; set; } = string.Empty;

    /// <summary>检测目标：exe 完整路径或进程名（不带 .exe）。</summary>
    public List<string> Targets { get; set; } = new();

    // —— 两个进程共用的常量 ——
    public const string LauncherProcessName = "LimeStage.Launcher";
    public const string AutoStartValueName = "LimeStage.Launcher";
    public const string AutoStartRegistryKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    // 「设置 → 应用 → 应用和功能」里的独立卸载条目。
    // MSIX 卸载只会删掉主程序，包外释放的检测程序需要用户能单独卸载。
    public const string ArpKeyName = "LimeStage.Launcher";
    public const string ArpRegistryKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall";
    public const string ArpDisplayName = "青柠展台 · 展台联动检测";
    public const string ArpDisplayVersion = "1.0.1";

    private static readonly JsonSerializerOptions SerializeOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = null,
    };

    private static readonly JsonSerializerOptions DeserializeOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    /// <summary>
    /// 当前进程自己的配置目录（保存时写这里）。
    /// 打包主程序的 LocalApplicationData 在 MSIX 包内，未打包托盘程序的是真实 AppData。
    /// </summary>
    public static string ConfigDir
    {
        get
        {
            var overrideDir = Environment.GetEnvironmentVariable("LIMESTAGE_LAUNCHER_CONFIG_DIR");
            if (!string.IsNullOrWhiteSpace(overrideDir)) return overrideDir;
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "LimeStage");
        }
    }

    public static string ConfigPath => Path.Combine(ConfigDir, "launcher-config.json");

    /// <summary>
    /// 包外的托盘程序释放目录。打包主程序必须把提权 exe 释放到沙箱外才能正常运行。
    /// 不能放 %LOCALAPPDATA%——MSIX 会把写入静默重定向回包内虚拟目录；
    /// 用户主目录下的自定义文件夹不在重定向上，写进去的就是真实文件。
    /// </summary>
    public static string ExternalLauncherDir
    {
        get
        {
            var profile = Environment.GetEnvironmentVariable("USERPROFILE")
                ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return Path.Combine(profile, "LimeStageLauncher");
        }
    }

    /// <summary>新版检测程序的暂存目录：先用不同路径提权启动，再替换正在运行的旧 exe。</summary>
    public static string ExternalUpdateDir => Path.Combine(ExternalLauncherDir, "_update");

    public const string LauncherExeName = "LimeStage.Launcher.exe";

    /// <summary>
    /// 读取时把所有可能的位置都看一遍，取最新修改的那份。
    /// 打包的主程序（配置写在包内）与未打包的托盘程序（配置写在真实 AppData）
    /// 靠这个共享同一份设置：谁最后改的谁生效。
    /// </summary>
    private static IEnumerable<string> CandidatePaths()
    {
        yield return ConfigPath; // 当前进程自己的位置（打包=包内，未打包=真实 AppData）

        var ownLocal = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var marker = Path.DirectorySeparatorChar + "Packages" + Path.DirectorySeparatorChar;
        var idx = ownLocal.IndexOf(marker, StringComparison.OrdinalIgnoreCase);

        // MSIX 重定向后的路径形如 ...\AppData\Local\Packages\<PFN>\LocalCache\Local
        var realLocal = idx >= 0 ? ownLocal.Substring(0, idx) : ownLocal;

        if (!string.Equals(realLocal, ownLocal, StringComparison.OrdinalIgnoreCase))
            yield return Path.Combine(realLocal, "LimeStage", "launcher-config.json");

        // 无论当前进程是否打包，都要去真实 Packages 目录枚举包内配置：
        // 托盘程序（未打包）要读主程序（打包）写的配置，AUMID 就在那里。
        var packed = new List<string>();
        try
        {
            var packages = Path.Combine(realLocal, "Packages");
            foreach (var dir in Directory.EnumerateDirectories(packages, "7B4E9C21-*"))
                packed.Add(Path.Combine(dir, "LocalCache", "Local", "LimeStage", "launcher-config.json"));
        }
        catch { }
        foreach (var p in packed) yield return p;
    }

    public static LauncherConfig Load()
    {
        try
        {
            var existing = CandidatePaths()
                .Where(File.Exists)
                .Select(p => new { Path = p, Time = File.GetLastWriteTimeUtc(p) })
                .OrderByDescending(x => x.Time);

            foreach (var item in existing)
            {
                try
                {
                    var cfg = JsonSerializer.Deserialize<LauncherConfig>(
                        File.ReadAllText(item.Path), DeserializeOptions);
                    if (cfg is null) continue;
                    cfg.Targets ??= new List<string>();
                    cfg.PollIntervalMs = cfg.PollIntervalMs < 200 ? 200
                        : (cfg.PollIntervalMs > 10000 ? 10000 : cfg.PollIntervalMs);
                    cfg.MainAppAumid ??= string.Empty;
                    cfg.MainAppPath ??= string.Empty;
                    cfg.LauncherPath ??= string.Empty;
                    return cfg;
                }
                catch { }
            }
        }
        catch { }
        return new LauncherConfig();
    }

    public void Save()
    {
        var json = JsonSerializer.Serialize(this, SerializeOptions);
        // 主程序（打包）和托盘程序（未打包）各有一份 LocalApplicationData，
        // 保存时同步写到所有候选位置，否则一方改的设置另一方读不到（AUMID 就丢过）。
        foreach (var path in CandidatePaths().Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                var dir = Path.GetDirectoryName(path);
                if (string.IsNullOrEmpty(dir)) continue;
                Directory.CreateDirectory(dir);
                var tmp = path + ".tmp";
                File.WriteAllText(tmp, json);
                // 先写临时文件再原子替换，避免两边同时读写时读到半截 JSON。
                if (File.Exists(path)) File.Delete(path);
                File.Move(tmp, path);
            }
            catch
            {
                // 某个位置写不进去（如包目录权限）不影响其它位置
            }
        }
    }
}
