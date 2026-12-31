using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace EchoLink.App;

/// <summary>
/// 用户设置的持久化模型，落在 %APPDATA%\EchoLink\settings.json。
/// 设计原则：读写都"尽量不抛"——设置文件损坏/无权限时静默回退默认值，
/// 绝不因为一个 json 文件让界面起不来。
/// </summary>
public sealed class AppSettings
{
    // Relaxed 编码：中文按原字符写盘，用户自己打开 settings.json 也能看懂
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    // ---------------- 输出设备 ----------------
    public string? DeviceId { get; set; }

    public string DeviceName { get; set; } = "系统默认输出";

    // ---------------- 引擎 ----------------
    /// <summary>引擎模式下拉框序号：0=自动，1=路径 A，2=仅兜底 legacy。</summary>
    public int ModeIndex { get; set; }

    public bool PreferSmallPeriodKeepAlive { get; set; } = true;

    public bool EnableKeepAlive { get; set; } = true;

    /// <summary>点关闭时收进托盘而不是退出。默认开：这是个长时间挂着的音频工具。</summary>
        public bool CloseToTray { get; set; } = true;

        /// <summary>PC 端首次启动引导是否已看过（含跳过）；老设置里没有这个字段时按 false 处理。</summary>
        public bool OnboardingDone { get; set; }

        /// <summary>主题：system / light / dark。</summary>
    public string ThemeMode { get; set; } = "system";

    /// <summary>窗口材质：auto / none / mica / acrylic。</summary>
    public string Backdrop { get; set; } = "auto";

    /// <summary>手机端音量百分比（0–100）。100 = 原始音量。</summary>
    public double PhoneVolumePercent { get; set; } = 100;

    // ---------------- 手机地址 ----------------
    public bool AutoDiscoverTarget { get; set; } = true;

    /// <summary>usb / wifi；旧设置默认优先 USB 低延迟。</summary>
    public string TransportMode { get; set; } = "usb";

    public string ManualTargetAddress { get; set; } = string.Empty;

    public int AudioPort { get; set; } = 47810;

    public int ReportPort { get; set; } = 47811;

    // ---------------- 诊断 ----------------
    public bool WavDumpEnabled { get; set; }

    public string WavDumpPath { get; set; } = string.Empty;

    // ---------------- 上行麦克风 ----------------
    /// <summary>是否把手机麦克风渲染到虚拟麦克风端点。</summary>
    public bool EnableMic { get; set; }

    /// <summary>上行渲染目标（通常是 VB-Cable 的 CABLE Input）。</summary>
    public string? MicDeviceId { get; set; }

    public string MicDeviceName { get; set; } = "（未选择虚拟麦克风）";

    public static string SettingsDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "EchoLink");

    public static string SettingsFilePath => Path.Combine(SettingsDirectory, "settings.json");

    public static AppSettings Load()
    {
        try
        {
            var path = SettingsFilePath;
            if (!File.Exists(path))
            {
                return new AppSettings();
            }

            var json = File.ReadAllText(path);
            if (string.IsNullOrWhiteSpace(json))
            {
                return new AppSettings();
            }

            return JsonSerializer.Deserialize<AppSettings>(json, SerializerOptions) ?? new AppSettings();
        }
        catch
        {
            // 损坏、被别的进程占用、权限不足……一律当作"没有设置"
            return new AppSettings();
        }
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(SettingsDirectory);
            var json = JsonSerializer.Serialize(this, SerializerOptions);
            File.WriteAllText(SettingsFilePath, json);
        }
        catch
        {
            // 保存失败不上抛：关窗时再弹错误框只会让用户更困惑
        }
    }
}
