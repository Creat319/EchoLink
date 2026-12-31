using System.Collections.ObjectModel;
using System.IO;
using System.Reflection;
using System.Text;
using EchoLink.Core;
using EchoLink.Core.Audio;
using EchoLink.Core.Engine;
using EchoLink.Core.Protocol;
using EchoLink.Core.Transport;
using EchoLink.Core.Update;
using EchoLink.Core.Wasapi;
using EchoLink.App.Models;
using NAudio.CoreAudioApi;

namespace EchoLink.App.ViewModels;

/// <summary>
/// 主窗口 ViewModel：把手里的 <see cref="EchoLinkEngine"/> 状态映射成一组可绑定属性。
///
/// 线程约定：
///  - 引擎的 LogEmitted 在 WASAPI/链路/监控线程上触发 → 这里只入队，靠 Dispatcher 回流到 UI；
///  - 快照由 250 ms 的 DispatcherTimer 在 UI 线程拉取，不做反向推送，天然无竞态。
/// </summary>
public sealed class MainViewModel : ObservableObject, IDisposable
{
    private const string ConnectedColor = "#7EE2B8";
    private const string PendingColor = "#FFC46B";
    private const string ErrorColor = "#FF7A7A";
    private const string NeutralColor = "#A8B6C6";
    private const string ValueColor = "#E4EBF2";

    private const int MaxLogLines = 500;

    private readonly UiTimer _timer;
    private readonly AppSettings _settings;
    private readonly object _logLock = new();
    private readonly Queue<string> _pendingLog = new();
    private readonly List<string> _logLines = new();
    private int _flushPosted;

    private EchoLinkEngine? _engine;

    // ---------------- 配置项 ----------------
    private DeviceItem? _selectedDevice;
    private int _modeIndex;
    private bool _preferSmallPeriod = true;
    private bool _enableKeepAlive = true;
    private bool _autoDiscover = true;
    private bool _wirelessMode;
    private string _manualTarget = string.Empty;
    private int _audioPort = PacketFormat.DefaultAudioPort;
    private int _reportPort = PacketFormat.DefaultReportPort;
    private bool _wavDumpEnabled;
    private string _wavDumpPath = string.Empty;

    /// <summary>手机端音量，百分比（0–150）。100 = 原始音量。</summary>
    private double _phoneVolumePercent = 100;
    private bool _isVolumeControlSupported = true;
    private long _lastVolumeSaveMs;

    /// <summary>关闭窗口时收进托盘。</summary>
        private bool _closeToTray = true;

        // ---------------- 首次启动引导 ----------------
        private bool _showOnboarding;
        private int _onboardingStep;

    // ---------------- 上行麦克风 ----------------
    private bool _enableMic;
    private DeviceItem? _selectedMicDevice;
    private string _micStatusText = "未启用";
    private string _micWaterText = "-";
    private bool _hasVirtualMic;
    private string _micRoutingText = string.Empty;
    private string _micPhoneHintText = string.Empty;
    private DateTime? _micZeroSince;
    private UiTimer? _micRescanTimer;
    private int _micRescanCount;

    // ---------------- 运行时状态 ----------------
    private bool _isRunning;
    private string _linkStateText = "未启动";
    private string _linkStateColor = NeutralColor;
    private string _linkDescription = "选择输出设备后点「启动」";
    private string _targetText = "-";
    private string _deviceFormatText = "-";
    private string _captureModeText = "-";
    private string _keepAliveModeText = "-";
    private string _enginePeriodText = "-";
    private string _enginePeriodHint = "决定抓取延迟下限";
    private string _bufferText = "-";
    private string _framesPerCallbackText = "-";
    private string _packetsSentText = "0";
    private string _packetsPerSecondText = "0.0";
    private string _capturedText = "0.0 s";
    private string _peakText = "0.000";
    private string _rmsText = "0.000";
    private double _peakLevel;
    private string _silentCallbacksText = "0";
    private string _discontinuitiesText = "0";
    private string _sendErrorsText = "0";
    private string _captureDelayText = "-";
    private string _endToEndText = "-";
    private string _endToEndBreakdown = "等待手机回报";
    private string _wavDumpStatusText = "未写入";
    private bool _hasPhoneReport;
    private string _phoneWaterText = "-";
    private string _phoneTargetText = "-";
    private string _phoneJitterText = "-";
    private string _phoneUnderrunsText = "-";
    private string _phoneLostText = "-";
    private string _phoneLatencyText = "-";
    private string _phoneAgeText = "-";
    private string _candidatesText = "（未扫描）";
    private string _logText = string.Empty;
    private bool _showCandidates;

        public MainViewModel()
        {
            _settings = AppSettings.Load();
            _showOnboarding = !_settings.OnboardingDone;

        Devices = new ObservableCollection<DeviceItem>();
        Candidates = new ObservableCollection<string>();

        StartCommand = new RelayCommand(Start, () => !IsRunning);
        StopCommand = new RelayCommand(Stop, () => IsRunning);
        TestToneCommand = new RelayCommand(PlayTestTone);
        ClickTrainCommand = new RelayCommand(PlayClickTrain);
        RefreshDevicesCommand = new RelayCommand(RefreshDevices);
        RescanCandidatesCommand = new RelayCommand(RescanCandidates);
        ScanLanCommand = new RelayCommand(ScanLan);
        SelectPhoneCommand = new RelayCommand(SelectPhone);
        SelectPhoneCommand = new RelayCommand(SelectPhone, p => p is DiscoveredPhone && IsRunning);
        BrowseWavCommand = new RelayCommand(BrowseWav);
        ToggleCandidatesCommand = new RelayCommand(() => ShowCandidates = !ShowCandidates);
        CheckUpdateCommand = new RelayCommand(() => _ = CheckUpdatesAsync());
        InstallVirtualAudioCommand = new RelayCommand(OpenVirtualAudioDownload);
        RescanMicCommand = new RelayCommand(ConfigureMic);
            OpenDownloadCommand = new RelayCommand(OpenDownloadPage);
            ViewUpdateCommand = new RelayCommand(ShowUpdateNotes);
            OnboardingInstalledCommand = new RelayCommand(OnboardingInstalled);
            OnboardingNotInstalledCommand = new RelayCommand(OnboardingNotInstalled);
            OnboardingBackCommand = new RelayCommand(OnboardingBack);
            OnboardingDownloadPhoneCommand = new RelayCommand(OpenAndroidDownloadPage);
            OnboardingFinishCommand = new RelayCommand(FinishOnboarding);
            OnboardingSkipCommand = new RelayCommand(FinishOnboarding);

        ApplySettingsToState();
        RefreshDevices();
        RescanCandidates();

        // 上次退出时麦克风是开着的：启动就自动配好，不用用户再点
        if (_enableMic)
        {
            ConfigureMic();
        }
        else
        {
            // 没开麦克风时也要探一下虚拟声卡在不在，否则卡片会对着已装好 VB-Cable
            // 的机器显示"需要安装虚拟声卡"——那是纯误导。
            // 只设标志，不自动选中端点（用户没启用，不该改他的输出设备）。
            HasVirtualMic = VirtualMicLocator.LocateBest() is { Usable: true };
        }

        _timer = new UiTimer(TimeSpan.FromMilliseconds(250), RefreshSnapshot);
        _timer.Start();

        // 启动后静默查一次版本；失败不打扰（离线是常态）
        _ = CheckUpdatesAsync(quiet: true);
    }

    public RelayCommand CheckUpdateCommand { get; }

    /// <summary>打开 VB-Cable 下载页（虚拟麦克风必须靠驱动，应用装不了）。</summary>
    public RelayCommand InstallVirtualAudioCommand { get; }

    /// <summary>重新扫描虚拟声卡。</summary>
    public RelayCommand RescanMicCommand { get; }

    public RelayCommand OpenDownloadCommand { get; }

    /// <summary>
    /// 侧边栏「有新版本 · 查看更新内容」命令：有更新内容时请求宿主弹窗展示，
    /// 用户确认后再下载；没有更新内容（旧服务端）时直接打开下载页。
    /// </summary>
        public RelayCommand ViewUpdateCommand { get; }

        // ---------------- 首次启动引导 ----------------

        public RelayCommand OnboardingInstalledCommand { get; }
        public RelayCommand OnboardingNotInstalledCommand { get; }
        public RelayCommand OnboardingBackCommand { get; }
        public RelayCommand OnboardingDownloadPhoneCommand { get; }
        public RelayCommand OnboardingFinishCommand { get; }
        public RelayCommand OnboardingSkipCommand { get; }

        public bool ShowOnboarding
        {
            get => _showOnboarding;
            private set
            {
                if (!Set(ref _showOnboarding, value))
                {
                    return;
                }

                OnPropertyChanged(nameof(OnboardingAskVisible));
                OnPropertyChanged(nameof(OnboardingInstallVisible));
                OnPropertyChanged(nameof(OnboardingGuideVisible));
            }
        }

        public bool OnboardingAskVisible => _showOnboarding && _onboardingStep == 0;
        public bool OnboardingInstallVisible => _showOnboarding && _onboardingStep == 1;
        public bool OnboardingGuideVisible => _showOnboarding && _onboardingStep == 2;

        private void SetOnboardingStep(int step)
        {
            _onboardingStep = step;
            OnPropertyChanged(nameof(OnboardingAskVisible));
            OnPropertyChanged(nameof(OnboardingInstallVisible));
            OnPropertyChanged(nameof(OnboardingGuideVisible));
        }

        private void OnboardingInstalled() => SetOnboardingStep(2);
        private void OnboardingNotInstalled() => SetOnboardingStep(1);
        private void OnboardingBack() => SetOnboardingStep(0);

        private void FinishOnboarding()
        {
            _settings.OnboardingDone = true;
            SaveSettings();
            ShowOnboarding = false;
        }

        private void OpenAndroidDownloadPage()
        {
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(UpdateChecker.AndroidDownloadUrl)
                {
                    UseShellExecute = true,
                });
                AppendLog("[引导] 已在浏览器打开手机端下载页：" + UpdateChecker.AndroidDownloadUrl);
            }
            catch (Exception ex)
            {
                AppendLog("[引导] 打开手机端下载页失败：" + ex.Message);
            }
        }

    private const string VirtualAudioDownloadUrl = "https://vb-audio.com/Cable/";

    /// <summary>
    /// 自动配置虚拟麦克风。
    ///
    /// 只能"找出已装的驱动并配对"，不能运行时创建：Windows 没有用户态音频驱动框架，
    /// 虚拟麦克风只能是内核驱动。找不到时启动一轮重扫（装完驱动不用重启程序），
    /// 同时给出下载入口。
    /// </summary>
    private void ConfigureMic()
    {
        var best = VirtualMicLocator.LocateBest();

        if (best is null || !best.Usable)
        {
            HasVirtualMic = false;
            SelectedMicDevice = null;
            MicRoutingText = best is null
                ? "未找到虚拟声卡。虚拟麦克风需要安装驱动（Windows 不允许应用运行时创建），" +
                  "点「安装虚拟声卡」装上 VB-Cable，装好后会自动识别。"
                : $"找到「{best.RenderName}」但没有配对的录音端点，会议软件录不到它。请安装 VB-Cable。";

            StartMicRescan();
            return;
        }

        HasVirtualMic = true;
        StopMicRescan();

        var match = Devices.FirstOrDefault(d => d.Id == best.RenderId);
        if (match is not null)
        {
            SelectedMicDevice = match;
        }

        MicRoutingText =
            $"已自动选用：{best.RenderName}\r\n" +
            $"会议软件里把麦克风选成：{best.CaptureName}" +
            (best.IsDefaultCapture ? "（它已是系统默认麦克风）" : string.Empty);

        AppendLog($"[麦克风] 自动配置：{best.RenderName} → {best.CaptureName}（{best.Reason}）");
    }

    /// <summary>
    /// 装完驱动后自动重扫，最多等 1 分钟（每 3 秒一次）。
    /// 设备枚举不开流、不探测周期，代价很低。
    /// </summary>
    private void StartMicRescan()
    {
        if (_micRescanTimer is not null)
        {
            return;
        }

        _micRescanCount = 0;
        _micRescanTimer = new UiTimer(TimeSpan.FromSeconds(3), MicRescanTick);
        _micRescanTimer.Start();
    }

    /// <summary>重扫一次虚拟声卡（装完驱动后自动识别，最多 20 次）。</summary>
    private void MicRescanTick()
    {
        _micRescanCount++;
        if (!_enableMic || _micRescanCount > 20)
        {
            StopMicRescan();
            return;
        }

        var best = VirtualMicLocator.LocateBest();
        if (best is { Usable: true })
        {
            AppendLog("[麦克风] 检测到新装的虚拟声卡，自动配置");
            ConfigureMic();
        }
    }

    private void StopMicRescan()
    {
        _micRescanTimer?.Stop();
        _micRescanTimer = null;
    }

    private void OpenVirtualAudioDownload()
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(VirtualAudioDownloadUrl)
            {
                UseShellExecute = true,
            });
            AppendLog("[麦克风] 已打开 VB-Cable 下载页：" + VirtualAudioDownloadUrl);
        }
        catch (Exception ex)
        {
            AppendLog("[麦克风] 打开下载页失败：" + ex.Message);
        }
    }

    /// <summary>
    /// 版本自检。**只提示 + 打开下载页**，不自动下载、不自动运行：
    /// 更新包是 zip/exe，自动执行等于把更新通道变成远程代码执行入口。
    /// </summary>
    private async Task CheckUpdatesAsync(bool quiet = false)
    {
        if (!quiet)
        {
            UpdateStatusText = "正在检查更新…";
        }

        var info = await UpdateChecker.CheckAsync();
        if (info is null)
        {
            IsUpToDate = false;
            if (!quiet)
            {
                // 服务器到期后版本接口已停用，别再让用户以为是"自己网络不好"
                UpdateStatusText = UpdateChecker.VersionCheckEnabled
                    ? "检查失败（离线或服务不可用）"
                    : "版本检查已停用 · 请用「下载最新版」";
            }

            return;
        }

        if (UpdateChecker.IsNewer(info.Version, LocalVersion))
        {
            IsUpToDate = false;
            _latestVersion = info.Version;
            UpdateNotesText = info.Notes;
            HasUpdate = true;
            UpdateLinkText = string.IsNullOrWhiteSpace(info.Notes)
                ? $"有新版本 {info.Version} · 下载"
                : $"有新版本 {info.Version} · 查看更新内容";
            var notesForLog = string.IsNullOrWhiteSpace(info.Notes)
                ? string.Empty
                : "；更新内容：" + info.Notes.Replace("\r\n", " ").Replace('\r', ' ').Replace('\n', ' ');
            AppendLog($"[更新] 发现新版本 {info.Version}（当前 {LocalVersion}）：{UpdateChecker.WindowsDownloadUrl}{notesForLog}");
        }
        else
        {
            IsUpToDate = true;
            _latestVersion = string.Empty;
            HasUpdate = false;
            UpdateNotesText = string.Empty;
            UpdateStatusText = $"已是最新 v{LocalVersion}";
        }
    }

    /// <summary>
    /// 有新版本且有更新内容时，请各 UI 宿主弹窗展示；参数为（弹窗标题，更新内容）。
    /// 宿主在用户确认后调用 <see cref="OpenDownloadPage"/>。
    /// </summary>
    public event Action<string, string>? UpdateNotesRequested;

    private void ShowUpdateNotes()
    {
        if (HasUpdate && !string.IsNullOrWhiteSpace(UpdateNotesText) && UpdateNotesRequested is not null)
        {
            UpdateNotesRequested($"发现新版本 {_latestVersion}", UpdateNotesText);
            return;
        }

        // 旧服务端没有更新内容 / 没有宿主接手弹窗：保持原来的直接下载行为
        OpenDownloadPage();
    }

    public void OpenDownloadPage()
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(UpdateChecker.WindowsDownloadUrl)
            {
                UseShellExecute = true,
            });
            AppendLog("[更新] 已在浏览器打开下载页：" + UpdateChecker.WindowsDownloadUrl);
        }
        catch (Exception ex)
        {
            AppendLog("[更新] 打开下载页失败：" + ex.Message);
        }
    }

    // ==================================================================== 集合与命令
    public ObservableCollection<DeviceItem> Devices { get; }

    public ObservableCollection<string> Candidates { get; }

    public RelayCommand StartCommand { get; }

    public RelayCommand StopCommand { get; }

    public RelayCommand TestToneCommand { get; }

    public RelayCommand ClickTrainCommand { get; }

    public RelayCommand RefreshDevicesCommand { get; }

    public RelayCommand RescanCandidatesCommand { get; }

    /// <summary>扫描局域网里的手机（无线连接用）。</summary>
    public RelayCommand ScanLanCommand { get; }

    public RelayCommand SelectPhoneCommand { get; }

    public ObservableCollection<DiscoveredPhone> FoundPhones { get; } = new();

    public RelayCommand SelectFoundPhoneCommand => SelectPhoneCommand;

    public int TransportModeIndex
    {
        get => _wirelessMode ? 1 : 0;
        set
        {
            var wireless = value == 1;
            if (!Set(ref _wirelessMode, wireless)) return;
            if (wireless)
            {
                _autoDiscover = false;
                OnPropertyChanged(nameof(AddressModeIndex));
                OnPropertyChanged(nameof(AutoDiscover));
                OnPropertyChanged(nameof(ManualMode));
                LanScanText = "切换 Wi-Fi 后，请点「扫描局域网」并选择手机。确认手机 IP 后再点「启动」。";
            }
            _settings.TransportMode = wireless ? "wifi" : "usb";
            OnPropertyChanged(nameof(TransportModeIndex));
            OnPropertyChanged(nameof(TransportHint));
            OnPropertyChanged(nameof(IsWirelessMode));
            SaveSettings();
        }
    }

    public string TransportHint => _wirelessMode
        ? "Wi-Fi：两端接入同一局域网。延迟与稳定性取决于网络；扫描没找到时可手动填手机 IP。"
        : "USB 低延迟：连接数据线并开启手机「USB 网络共享」。电脑将通过手机网关自动寻找接收端。";

    private void SelectPhone(object? parameter)
    {
        if (parameter is not DiscoveredPhone phone) return;
        ManualTarget = phone.Address.ToString();
        AutoDiscover = false;
        LanScanText = $"已选择 {phone.Name ?? "Android"}（{phone.Address}）。点击「启动」连接。";
        SaveSettings();
    }

    public RelayCommand BrowseWavCommand { get; }

    public RelayCommand ToggleCandidatesCommand { get; }

    // ==================================================================== 版本自检

    /// <summary>"已是最新 0.3.1" / "正在检查更新…" / "检查失败（离线）"。</summary>
    public string UpdateStatusText
    {
        get => _updateStatusText;
        private set => Set(ref _updateStatusText, value);
    }

    /// <summary>"有新版本 0.4.0 · 下载"。</summary>
    public string UpdateLinkText
    {
        get => _updateLinkText;
        private set => Set(ref _updateLinkText, value);
    }

    /// <summary>当前新版本的「更新内容」（纯文本，可含换行）；没有更新内容时为空串。</summary>
    public string UpdateNotesText
    {
        get => _updateNotes;
        private set
        {
            if (Set(ref _updateNotes, value))
            {
                OnPropertyChanged(nameof(HasUpdateNotes));
            }
        }
    }

    public bool HasUpdateNotes => HasUpdate && !string.IsNullOrWhiteSpace(UpdateNotesText);

    // ==================================================================== 导航

    /// <summary>0 = 主控，1 = 高级，2 = 日志，3 = 设置。</summary>
    public int SelectedPageIndex
    {
        get => _selectedPageIndex;
        set
        {
            if (!Set(ref _selectedPageIndex, value))
            {
                return;
            }

            OnPropertyChanged(nameof(IsHomePage));
            OnPropertyChanged(nameof(IsAdvancedPage));
            OnPropertyChanged(nameof(IsLogPage));
            OnPropertyChanged(nameof(IsSettingsPage));
            OnPropertyChanged(nameof(IsContentPage));
        }
    }

    public bool IsHomePage => _selectedPageIndex == 0;

    public bool IsAdvancedPage => _selectedPageIndex == 1;

    public bool IsLogPage => _selectedPageIndex == 2;

    /// <summary>设置页（WinUI 用 NavigationView 的内置设置项，索引固定 3）。</summary>
    public bool IsSettingsPage => _selectedPageIndex == 3;

    /// <summary>日志页占满整块区域，此时隐藏两栏主体；设置页也是整块。</summary>
    public bool IsContentPage => _selectedPageIndex is 0 or 1;

    public bool HasUpdate
    {
        get => _hasUpdate;
        private set
        {
            if (Set(ref _hasUpdate, value))
            {
                OnPropertyChanged(nameof(HasNoUpdate));
                OnPropertyChanged(nameof(HasUpdateNotes));
            }
        }
    }

    /// <summary>最近一次检查已确认当前就是最新版；此时隐藏「下载最新版」入口。</summary>
    public bool IsUpToDate
    {
        get => _isUpToDate;
        private set
        {
            if (Set(ref _isUpToDate, value))
            {
                OnPropertyChanged(nameof(ShowDownloadButton));
            }
        }
    }

    /// <summary>没有确认是最新版（有新版本、尚未检查或检查失败）时保留下载入口。</summary>
    public bool ShowDownloadButton => !IsUpToDate;

    // ---- 端点周期探测：低延迟提示 ----

    /// <summary>
    /// 关于"换一个更快端点"的提示。
    ///
    /// 不做自动切换：**最快周期的端点往往不是音乐正在播放的设备**，
    /// 自动切过去只会变成静音。这里只把事实摆出来，让用户自己决定要不要把默认输出挪过去。
    /// </summary>
    public string FastEndpointHint
    {
        get => _fastEndpointHint;
        private set
        {
            if (Set(ref _fastEndpointHint, value))
            {
                // 可见性绑定在这个派生属性上，必须一起通知，否则文字设了但界面不显示
                OnPropertyChanged(nameof(HasFastEndpointHint));
            }
        }
    }

    public bool HasFastEndpointHint => !string.IsNullOrEmpty(_fastEndpointHint);

    /// <summary>后台探测所有渲染端点的最小周期，算出"还能省多少毫秒"。</summary>
    private async Task ProbeEndpointPeriodsAsync()
    {
        // 探测要逐个开流查周期，重入会刷屏（旧版本在枚举失败的机器上出现过每秒三次的
        // "开始探测/探测完成"循环）。这里直接挡掉重入。
        if (_probingPeriods)
        {
            return;
        }

        _probingPeriods = true;
        try
        {
            await ProbeEndpointPeriodsCoreAsync();
        }
        finally
        {
            _probingPeriods = false;
        }
    }

    private async Task ProbeEndpointPeriodsCoreAsync()
    {
        AppendLog("[端点] 开始探测各端点最小周期…");

        var snapshot = await Task.Run(() =>
        {
            var results = new List<(Core.Wasapi.EndpointPeriods Periods, bool IsCurrent)>();
            foreach (var device in Devices.ToList())
            {
                if (device.Id is null)
                {
                    continue;
                }

                try
                {
                    var periods = Core.Wasapi.EnginePeriodProbe.Probe(device.Id, device.Name);
                    results.Add((periods, device.Id == _selectedDevice?.Id));
                }
                catch
                {
                    // 单个端点探测失败不影响其它
                }
            }

            return results;
        }).ConfigureAwait(true);

        AppendLog($"[端点] 探测完成：{snapshot.Count} 个端点");
        if (snapshot.Count == 0)
        {
            return;
        }

        // 推荐时排除虚拟声卡：把默认输出切到 VB-Cable 只会让电脑彻底没声音，
        // 那不是"更快的端点"，而是"把音频送进了黑洞"。
        static bool IsVirtual(string name)
        {
            var text = name.ToLowerInvariant();
            return text.Contains("cable") || text.Contains("vb-audio") || text.Contains("virtual")
                   || text.Contains("voicemeeter") || name.Contains("虚拟");
        }

        var hardware = snapshot.Where(x => !IsVirtual(x.Periods.FriendlyName)).ToList();
        if (hardware.Count == 0)
        {
            FastEndpointHint = string.Empty;
            return;
        }

        var current = snapshot.FirstOrDefault(x => x.IsCurrent);
        if (current.Periods is null)
        {
            // 界面选的是"系统默认输出"（Id 为 null）时，解析出真实的默认端点再比
            var fallback = Core.Wasapi.EnginePeriodProbe.ProbeDefaultRender();
            if (fallback is { } fb)
            {
                current = (fb.Periods, true);
                AppendLog($"[端点] 当前为系统默认输出，解析到：{fb.Name}");
            }
        }
        var best = hardware.OrderBy(x => x.Periods.MinMs).First();

        if (current.Periods is null || current.Periods.MinMs <= 0)
        {
            AppendLog("[端点] 当前端点没有探测结果，跳过比较");
            return;
        }

        var currentMs = current.Periods.MinMs;
        var bestMs = best.Periods.MinMs;

        // 差距不到 3 ms 就不值得打扰用户
        if (bestMs <= 0 || currentMs - bestMs < 3.0)
        {
            FastEndpointHint = string.Empty;
            return;
        }

        FastEndpointHint =
            $"当前端点抓取粒度 {currentMs:F2} ms；「{best.Periods.FriendlyName}」可到 {bestMs:F2} ms，" +
            $"抓取粒度可再降 {currentMs - bestMs:F1} ms（端到端通常还更多：实测两种端点差过 17 ms）。" +
            "要用它需把 Windows 默认输出切到该设备。";
        AppendLog("[端点] " + FastEndpointHint);
    }

    /// <summary>没有新版本时显示检查结果；有新版本时换成下载链接，两者互斥。</summary>
    public bool HasNoUpdate => !_hasUpdate;

    // ==================================================================== 配置属性
    public DeviceItem? SelectedDevice
    {
        get => _selectedDevice;
        set => Set(ref _selectedDevice, value);
    }

    // ---- 上行麦克风：把手机麦克风渲染到这个端点（通常是虚拟声卡的 CABLE Input）----
    public bool EnableMic
    {
        get => _enableMic;
        set
        {
            if (!Set(ref _enableMic, value))
            {
                return;
            }

            if (value)
            {
                // 一键自动配置：找到虚拟声卡对就选好，找不到就给出安装引导
                ConfigureMic();
            }
            else
            {
                StopMicRescan();
            }
        }
    }

    /// <summary>本机是否找到了可用的虚拟麦克风（渲染侧 + 配对录音侧）。</summary>
    public bool HasVirtualMic
    {
        get => _hasVirtualMic;
        private set
        {
            if (Set(ref _hasVirtualMic, value))
            {
                OnPropertyChanged(nameof(HasNoVirtualMic));
            }
        }
    }

    /// <summary>没找到虚拟声卡时才显示安装引导。</summary>
    public bool HasNoVirtualMic => !_hasVirtualMic;

    /// <summary>自动配置结果：用了哪个渲染端点、会议软件该选哪个麦克风。</summary>
    public string MicRoutingText
    {
        get => _micRoutingText;
        private set => Set(ref _micRoutingText, value);
    }

    /// <summary>启用麦克风但一直没收到上行包时的提示（多半是手机端没开）。</summary>
    public string MicPhoneHintText
    {
        get => _micPhoneHintText;
        private set => Set(ref _micPhoneHintText, value);
    }

    public DeviceItem? SelectedMicDevice
    {
        get => _selectedMicDevice;
        set => Set(ref _selectedMicDevice, value);
    }

    public string MicStatusText
    {
        get => _micStatusText;
        private set => Set(ref _micStatusText, value);
    }

    public string MicWaterText
    {
        get => _micWaterText;
        private set => Set(ref _micWaterText, value);
    }

    public int ModeIndex
    {
        get => _modeIndex;
        set => Set(ref _modeIndex, value);
    }

    public bool PreferSmallPeriod
    {
        get => _preferSmallPeriod;
        set => Set(ref _preferSmallPeriod, value);
    }

    public bool EnableKeepAlive
    {
        get => _enableKeepAlive;
        set => Set(ref _enableKeepAlive, value);
    }

    /// <summary>
    /// 手机端音量（百分比，0–100）。
    /// 拖动时立即下发控制包，手机上不弹系统音量条、也不需要额外权限。
    /// </summary>
    public double PhoneVolumePercent
    {
        get => _phoneVolumePercent;
        set
        {
            if (!Set(ref _phoneVolumePercent, Math.Round(value)))
            {
                return;
            }

            _engine?.PhoneVolume = (float)(_phoneVolumePercent / 100.0);
            OnPropertyChanged(nameof(PhoneVolumeText));

            // 拖动时 PropertyChanged 触发很密，每次都写盘太重；节流到 1.5 s 一次。
            // 这样即使进程被强杀，也只会丢最后一点拖动，不会回到默认值。
            var now = Environment.TickCount64;
            if (now - _lastVolumeSaveMs >= 1500)
            {
                _lastVolumeSaveMs = now;
                SaveSettings();
            }
        }
    }

    /// <summary>滑条旁边的文字，例如「80%」。</summary>
    public string PhoneVolumeText => $"{_phoneVolumePercent:0}%";

    /// <summary>
    /// 手机端是否支持音量控制。旧版 APK（回报版本 &lt; 4）收不到控制包，
    /// 这时候滑条要禁用并说明原因，否则用户会以为滑条坏了。
    /// </summary>
    public bool IsVolumeControlSupported
    {
        get => _isVolumeControlSupported;
        private set
        {
            if (Set(ref _isVolumeControlSupported, value))
            {
                OnPropertyChanged(nameof(VolumeHintText));
                OnPropertyChanged(nameof(HasVolumeWarning));
            }
        }
    }

    public bool HasVolumeWarning => !_isVolumeControlSupported;

    public string VolumeHintText => _isVolumeControlSupported
        ? "拖动即时生效，只改 EchoLink 自己的播放增益"
        : "手机端版本过旧，暂不支持音量控制——请更新手机端 APK";

    /// <summary>
    /// 点关闭时收进托盘（而不是退出）。改了会立刻影响下一次点关闭。
    /// </summary>
    public bool CloseToTray
    {
        get => _closeToTray;
        set
        {
            if (Set(ref _closeToTray, value))
            {
                ShellSettings.CloseToTray = value;
            }
        }
    }

    /// <summary>扫描结果文字（无线连接）。</summary>
    public string LanScanText
    {
        get => _lanScanText;
        private set
        {
            if (Set(ref _lanScanText, value))
            {
                OnPropertyChanged(nameof(HasLanScanResult));
            }
        }
    }

    public bool HasLanScanResult => !string.IsNullOrEmpty(_lanScanText);
    public bool IsWirelessMode => _wirelessMode;

    /// <summary>
    /// 扫一遍局域网：广播探测 → 手机应答 → 拿到 IP 和设备名。
    ///
    /// 用一个**临时 transport**（绑定随机端口），不碰正在跑的引擎：
    /// 扫描是随时想扫就扫的操作，不应该要求先停止接收。
    /// </summary>
    private void ScanLan()
    {
        if (_lanScanning)
        {
            return;
        }

        _lanScanning = true;
        LanScanText = "正在扫描局域网…";
        var port = _audioPort;

        _ = Task.Run(() =>
        {
            IReadOnlyList<DiscoveredPhone> found;
            try
            {
                using var transport = new UdpAudioTransport(0);
                found = LanDiscovery.Discover(transport, port, 1200);
            }
            catch (Exception ex)
            {
                found = Array.Empty<DiscoveredPhone>();
                UiBridge.Current.Post(() =>
                {
                    _lanScanning = false;
                    LanScanText = "扫描失败：" + ex.Message;
                });
                return;
            }

            UiBridge.Current.Post(() =>
            {
                _lanScanning = false;
                FoundPhones.Clear();

                if (found.Count == 0)
                {
                    LanScanText =
                        "没扫到手机。确认手机和电脑在同一个 WiFi、手机 App 已启动；" +
                        "若仍扫不到，多半是 Windows 防火墙拦了入站 UDP，" +
                        "手动填手机 IP 一样能用（手机「设置」页里有本机地址）。";
                    return;
                }

                foreach (var phone in found) FoundPhones.Add(phone);

                LanScanText = "发现 " + string.Join(
                    "、",
                    found.Select(p => $"{p.Name ?? "未命名手机"}（{p.Address}）"));

                // 只发现一台时直接填进地址栏，省一次复制粘贴。
                // 不自动切到手动模式：自动模式本来就会把手动地址当兜底。
                if (found.Count == 1 && string.IsNullOrWhiteSpace(_manualTarget))
                {
                    ManualTarget = found[0].Address.ToString();
                }

                AppendLog($"[无线] 局域网发现 {found.Count} 台：" +
                          string.Join("、", found.Select(p => $"{p.Name ?? "?"}@{p.Address}")));
            });
        });
    }

    private bool _lanScanning;
    private bool _probingPeriods;
    private string _lanScanText = string.Empty;

    /// <summary>
    /// 主题：0 = 跟随系统，1 = 浅色，2 = 深色。
    /// 存的是索引，方便直接绑定 RadioButtons / ComboBox.SelectedIndex。
    /// </summary>
    public int ThemeModeIndex
    {
        get => _themeModeIndex;
        set
        {
            if (!Set(ref _themeModeIndex, Math.Clamp(value, 0, 2)))
            {
                return;
            }

            _settings.ThemeMode = _themeModeIndex switch
            {
                1 => "light",
                2 => "dark",
                _ => "system",
            };
            SaveSettings();
        }
    }

    /// <summary>窗口材质：0 = 自动，1 = 无，2 = 云母（Win11），3 = 毛玻璃。</summary>
    public int BackdropIndex
    {
        get => _backdropIndex;
        set
        {
            if (!Set(ref _backdropIndex, Math.Clamp(value, 0, 3)))
            {
                return;
            }

            _settings.Backdrop = _backdropIndex switch
            {
                1 => "none",
                2 => "mica",
                3 => "acrylic",
                _ => "auto",
            };
            SaveSettings();
        }
    }

    /// <summary>主题设置的持久化字段。</summary>
    private int _themeModeIndex;

    /// <summary>材质设置的持久化字段。</summary>
    private int _backdropIndex;

    /// <summary>
    /// 地址模式的索引形式：0 = 自动发现，1 = 手动指定。
    /// 界面上用 RadioButtons.SelectedIndex 绑定，比两个互斥的 bool 干净。
    /// </summary>
    public int AddressModeIndex
    {
        get => _autoDiscover ? 0 : 1;
        set
        {
            var auto = value == 0;
            if (Set(ref _autoDiscover, auto))
            {
                OnPropertyChanged(nameof(AutoDiscover));
                OnPropertyChanged(nameof(ManualMode));
                OnPropertyChanged(nameof(AddressModeIndex));
            }
        }
    }

    /// <summary>「自动发现」单选按钮。</summary>
    public bool AutoDiscover    {
        get => _autoDiscover;
        set
        {
            if (Set(ref _autoDiscover, value))
            {
                OnPropertyChanged(nameof(ManualMode));
                OnPropertyChanged(nameof(AddressModeIndex));
            }
        }
    }

    /// <summary>「手动指定」单选按钮（与 <see cref="AutoDiscover"/> 互斥）。</summary>
    public bool ManualMode
    {
        get => !_autoDiscover;
        set
        {
            if (value && Set(ref _autoDiscover, false, nameof(AutoDiscover)))
            {
                OnPropertyChanged();
            }
        }
    }

    public string ManualTarget
    {
        get => _manualTarget;
        set => Set(ref _manualTarget, value);
    }

    public int AudioPort
    {
        get => _audioPort;
        set => Set(ref _audioPort, value);
    }

    public int ReportPort
    {
        get => _reportPort;
        set => Set(ref _reportPort, value);
    }

    public bool WavDumpEnabled
    {
        get => _wavDumpEnabled;
        set
        {
            if (!Set(ref _wavDumpEnabled, value))
            {
                return;
            }

            // 运行中切换时立刻生效，不用重启引擎
            var engine = _engine;
            if (engine is { IsRunning: true })
            {
                if (value && !string.IsNullOrWhiteSpace(_wavDumpPath))
                {
                    engine.StartWavDump(_wavDumpPath);
                }
                else if (!value)
                {
                    engine.StopWavDump();
                }
            }
        }
    }

    public string WavDumpPath
    {
        get => _wavDumpPath;
        set => Set(ref _wavDumpPath, value);
    }

    // ==================================================================== 运行时属性
    public bool IsRunning
    {
        get => _isRunning;
        private set
        {
            if (!Set(ref _isRunning, value))
            {
                return;
            }

            StartCommand.RaiseCanExecuteChanged();
            StopCommand.RaiseCanExecuteChanged();
            TestToneCommand.RaiseCanExecuteChanged();
            ClickTrainCommand.RaiseCanExecuteChanged();
        }
    }

    public bool IsIdle => !_isRunning;

    public string LinkStateText
    {
        get => _linkStateText;
        private set => Set(ref _linkStateText, value);
    }

    public string LinkStateColor
    {
        get => _linkStateColor;
        private set => Set(ref _linkStateColor, value);
    }

    public string LinkDescription
    {
        get => _linkDescription;
        private set => Set(ref _linkDescription, value);
    }

    public string TargetText
    {
        get => _targetText;
        private set => Set(ref _targetText, value);
    }

    public string DeviceFormatText
    {
        get => _deviceFormatText;
        private set => Set(ref _deviceFormatText, value);
    }

    public string CaptureModeText
    {
        get => _captureModeText;
        private set => Set(ref _captureModeText, value);
    }

    public string KeepAliveModeText
    {
        get => _keepAliveModeText;
        private set => Set(ref _keepAliveModeText, value);
    }

    public string EnginePeriodText
    {
        get => _enginePeriodText;
        private set => Set(ref _enginePeriodText, value);
    }

    /// <summary>引擎周期这一行的提示文字：端点能给多大粒度直接影响可达延迟。</summary>
    public string EnginePeriodHint
    {
        get => _enginePeriodHint;
        private set => Set(ref _enginePeriodHint, value);
    }

    public string BufferText
    {
        get => _bufferText;
        private set => Set(ref _bufferText, value);
    }

    public string FramesPerCallbackText
    {
        get => _framesPerCallbackText;
        private set => Set(ref _framesPerCallbackText, value);
    }

    public string PacketsSentText
    {
        get => _packetsSentText;
        private set => Set(ref _packetsSentText, value);
    }

    public string PacketsPerSecondText
    {
        get => _packetsPerSecondText;
        private set => Set(ref _packetsPerSecondText, value);
    }

    public string CapturedText
    {
        get => _capturedText;
        private set => Set(ref _capturedText, value);
    }

    public string PeakText
    {
        get => _peakText;
        private set => Set(ref _peakText, value);
    }

    public string RmsText
    {
        get => _rmsText;
        private set => Set(ref _rmsText, value);
    }

    public double PeakLevel
    {
        get => _peakLevel;
        private set => Set(ref _peakLevel, value);
    }

    public string SilentCallbacksText
    {
        get => _silentCallbacksText;
        private set => Set(ref _silentCallbacksText, value);
    }

    public string DiscontinuitiesText
    {
        get => _discontinuitiesText;
        private set => Set(ref _discontinuitiesText, value);
    }

    public string SendErrorsText
    {
        get => _sendErrorsText;
        private set => Set(ref _sendErrorsText, value);
    }

    // ---- 版本自检 ----
    private string _updateStatusText = string.Empty;
    private string _updateLinkText = string.Empty;
    private string _updateNotes = string.Empty;
    private string _latestVersion = string.Empty;
    private bool _hasUpdate;
    private bool _isUpToDate;
    private int _selectedPageIndex;
    private string _fastEndpointHint = string.Empty;

    /// <summary>版本号（来自 Directory.Build.props 的 &lt;Version&gt;），显示在标题右侧便于排查版本不符。</summary>
    public string AppVersionText { get; } = "v" + MainViewModel.LocalVersion;

    /// <summary>纯版本号（无 v 前缀），用于和接口返回值比较。</summary>
    public static string LocalVersion { get; } =
        Assembly.GetExecutingAssembly()
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion.Split('+')[0]
        ?? Assembly.GetExecutingAssembly().GetName().Version?.ToString(3)
        ?? "0.0.0";

    /// <summary>PC 侧抓取延迟（半个抓取周期）。</summary>
    public string CaptureDelayText
    {
        get => _captureDelayText;
        private set => Set(ref _captureDelayText, value);
    }

    /// <summary>端到端平均延迟估算值。</summary>
    public string EndToEndText
    {
        get => _endToEndText;
        private set => Set(ref _endToEndText, value);
    }

    /// <summary>估算值的三段拆解，避免数字被当成实测值。</summary>
    public string EndToEndBreakdown
    {
        get => _endToEndBreakdown;
        private set => Set(ref _endToEndBreakdown, value);
    }

    public string WavDumpStatusText
    {
        get => _wavDumpStatusText;
        private set => Set(ref _wavDumpStatusText, value);
    }

    public bool HasPhoneReport
    {
        get => _hasPhoneReport;
        private set => Set(ref _hasPhoneReport, value);
    }

    public string PhoneWaterText
    {
        get => _phoneWaterText;
        private set => Set(ref _phoneWaterText, value);
    }

    public string PhoneTargetText
    {
        get => _phoneTargetText;
        private set => Set(ref _phoneTargetText, value);
    }

    public string PhoneJitterText
    {
        get => _phoneJitterText;
        private set => Set(ref _phoneJitterText, value);
    }

    public string PhoneUnderrunsText
    {
        get => _phoneUnderrunsText;
        private set => Set(ref _phoneUnderrunsText, value);
    }

    public string PhoneLostText
    {
        get => _phoneLostText;
        private set => Set(ref _phoneLostText, value);
    }

    public string PhoneLatencyText
    {
        get => _phoneLatencyText;
        private set => Set(ref _phoneLatencyText, value);
    }

    public string PhoneAgeText
    {
        get => _phoneAgeText;
        private set => Set(ref _phoneAgeText, value);
    }

    public string CandidatesText
    {
        get => _candidatesText;
        private set => Set(ref _candidatesText, value);
    }

    /// <summary>候选地址面板是否展开（默认收起，让首屏不用滚动）。</summary>
    public bool ShowCandidates
    {
        get => _showCandidates;
        private set => Set(ref _showCandidates, value);
    }

    public string LogText
    {
        get => _logText;
        private set => Set(ref _logText, value);
    }

    // ==================================================================== 行为
    private void Start()
    {
        if (_engine is not null)
        {
            return;
        }

        var options = BuildOptions();
        var engine = new EchoLinkEngine(options);
        engine.LogEmitted += OnEngineLog;

        // 恢复上次的音量：引擎每秒会重发，所以手机连上后能自动追平
        engine.PhoneVolume = (float)(_phoneVolumePercent / 100.0);

        try
        {
            engine.Start();
        }
        catch (Exception ex)
        {
            // 半启动的引擎必须丢掉，否则下次点启动会处于奇怪状态
            engine.LogEmitted -= OnEngineLog;
            engine.Dispose();

            AppendLog("启动失败：" + ex.Message);
            UiBridge.Current.ShowWarning("EchoLink", "启动失败：\n\n" + ex.Message);

            // 启动失败常见原因就是设备变了（拔耳机、停用 HDMI）。
            // 立刻重扫一遍，让界面上的设备列表和真实情况对齐，用户直接重试即可。
            RefreshDevices();
            return;
        }

        _engine = engine;
        IsRunning = true;
        OnPropertyChanged(nameof(IsIdle));
        LinkStateText = "启动中";
        LinkStateColor = PendingColor;

        WavDumpStatusText = !string.IsNullOrWhiteSpace(options.WavDumpPath) ? "写入中" : "未写入";
        SaveSettings();
        RefreshSnapshot();
    }

    private void Stop()
    {
        var engine = _engine;
        if (engine is null)
        {
            return;
        }

        _engine = null;
        engine.LogEmitted -= OnEngineLog;
        try
        {
            engine.Stop();
            engine.Dispose();
        }
        catch (Exception ex)
        {
            AppendLog("停止时出错：" + ex.Message);
        }

        IsRunning = false;
        OnPropertyChanged(nameof(IsIdle));
        LinkStateText = "已停止";
        LinkStateColor = NeutralColor;
        LinkDescription = "已停止";
        ResetRuntimeMetrics();
        SaveSettings();
    }

    /// <summary>停止后把上一次会话的实时数字清干净，避免顶部还挂着 200.0 包/秒这种残留。</summary>
    private void ResetRuntimeMetrics()
    {
        TargetText = "-";
        DeviceFormatText = "-";
        CaptureModeText = "-";
        KeepAliveModeText = "-";
        EnginePeriodText = "-";
        EnginePeriodHint = "决定抓取延迟下限";
        BufferText = "-";
        FramesPerCallbackText = "-";
        PacketsSentText = "0";
        PacketsPerSecondText = "0.0";
        CapturedText = "0.0 s";
        PeakText = "0.000";
        RmsText = "0.000";
        PeakLevel = 0;
        SilentCallbacksText = "0";
        DiscontinuitiesText = "0";
        SendErrorsText = "0";
        CaptureDelayText = "-";
        EndToEndText = "-";
        EndToEndBreakdown = "等待手机回报";
        HasPhoneReport = false;
        PhoneWaterText = "-";
        PhoneTargetText = "-";
        PhoneJitterText = "-";
        PhoneUnderrunsText = "-";
        PhoneLostText = "-";
        PhoneLatencyText = "-";
        PhoneAgeText = "-";
        WavDumpStatusText = "未写入";
    }

    private void PlayTestTone()
    {
        var engine = _engine;
        if (engine is null)
        {
            return;
        }

        if (!EnableKeepAlive)
        {
            AppendLog("测试音是通过保活渲染流发出的，请先勾选「启用保活流」。");
            return;
        }

        engine.PlayTestTone();
    }

    private void PlayClickTrain()
    {
        var engine = _engine;
        if (engine is null)
        {
            return;
        }

        if (!EnableKeepAlive)
        {
            AppendLog("点击声是通过保活渲染流发出的，请先勾选「启用保活流」。");
            return;
        }

        engine.PlayClickTrain(10, 1000);
        AppendLog("已排入 10 次点击声（间隔 1 s），可用于三设备录音测端到端延迟。");
    }

    private void RefreshDevices()
    {
        var previousId = _selectedDevice?.Id ?? _settings.DeviceId;

        Devices.Clear();
        var defaultItem = new DeviceItem("系统默认输出", null);
        Devices.Add(defaultItem);

        string? defaultId = null;
        try
        {
            // 不用 NAudio 的 MMDeviceEnumerator：某些机器上它会抛
            // "Unable to cast object of type 'System.__ComObject' to type
            // 'NAudio.CoreAudioApi.Interfaces.IMMDeviceEnumeratorComObject'"，导致整个
            // 端点列表为空、探测到 0 个端点，最后只能按默认 10 ms 周期抓取。
            // 这里改用项目自己的 COM 封装，与抓取/播放走同一套代码。
            var endpoints = Core.Wasapi.AudioEndpointEnumerator.ListRender();
            defaultId = endpoints.FirstOrDefault(e => e.IsDefault)?.Id;

            foreach (var device in endpoints)
            {
                try
                {
                    var isDefault = device.IsDefault;
                    var isVirtual = LooksVirtual(device.FriendlyName);
                    var name = device.FriendlyName + (isDefault ? "  · 默认" : string.Empty) + (isVirtual ? "  · 虚拟" : string.Empty);
                    // 只读探测该端点的最小引擎周期：它决定抓取粒度，进而决定低延迟上限。
                    // 板载声卡常见 2.67 ms；虚拟声卡与 HDMI 通常只有 10 ms。
                    var probe = EnginePeriodProbe.Probe(device.Id, device.FriendlyName);
                    Devices.Add(new DeviceItem(name, device.Id, isDefault, isVirtual, probe.MinMs, probe.DefaultMs));
                }
                catch (Exception ex)
                {
                    AppendLog("跳过无法读取的端点：" + ex.Message);
                }
            }
        }
        catch (Exception ex)
        {
            AppendLog("枚举音频端点失败：" + ex.Message);
        }

        SelectedDevice = Devices.FirstOrDefault(d => d.Id == previousId) ?? defaultItem;

        // 设备列表就绪后，后台探测一遍各端点能到的最小周期（换端点最多能省 17 ms）
        _ = ProbeEndpointPeriodsAsync();

        // 上行默认挑虚拟声卡的渲染侧（VB-Cable 的 CABLE Input 之类）。
        // 名字里带 cable / virtual / 入梦 的都算候选。
        if (_selectedMicDevice is null || !Devices.Contains(_selectedMicDevice))
        {
            _selectedMicDevice = Devices
                .Where(d => d.Id is not null)
                .FirstOrDefault(d => d.IsVirtual || LooksMicSink(d.Name))
                ?? Devices.FirstOrDefault(d => d.Id is not null);
            OnPropertyChanged(nameof(SelectedMicDevice));
        }
    }

    private static bool LooksMicSink(string name)
    {
        var text = name.ToLowerInvariant();
        return text.Contains("cable") || text.Contains("virtual") || text.Contains("mic") || name.Contains("入梦");
    }

    private static bool LooksVirtual(string friendlyName)
    {
        var text = friendlyName.ToLowerInvariant();
        return text.Contains("cable")
            || text.Contains("virtual")
            || text.Contains("vb-audio")
            || text.Contains("voicemeeter")
            || text.Contains("audi orelay")
            || text.Contains("audiorelay")
            || text.Contains("loopback");
    }

    private void RescanCandidates()
    {
        try
        {
            var candidates = TargetDiscovery.DiscoverCandidates();
            Candidates.Clear();

            if (candidates.Count == 0)
            {
                CandidatesText = "未发现网络适配器候选，请改用「手动指定 IP」。";
                return;
            }

            var builder = new StringBuilder();
            foreach (var candidate in candidates)
            {
                var line = candidate.ToString();
                Candidates.Add(line);
                builder.AppendLine(line);
            }

            CandidatesText = builder.ToString().TrimEnd();
        }
        catch (Exception ex)
        {
            CandidatesText = "扫描失败：" + ex.Message;
        }
    }

    private void BrowseWav()
    {
        var path = UiBridge.Current.PickSaveFile(
            "选择诊断 WAV 保存位置",
            "WAV 音频 (*.wav)|*.wav|所有文件 (*.*)|*.*",
            $"echolink-{DateTime.Now:yyyyMMdd-HHmmss}.wav");

        if (!string.IsNullOrEmpty(path))
        {
            WavDumpPath = path;
            WavDumpEnabled = true;
        }
    }

    private EchoLinkOptions BuildOptions() => new()
    {
        CaptureDeviceId = _selectedDevice?.Id,
        CaptureDeviceName = _selectedDevice?.Name ?? "系统默认输出",
        CaptureMode = _modeIndex switch
        {
            1 => CaptureEngineMode.SmallPeriodLoopback,
            2 => CaptureEngineMode.Legacy,
            _ => CaptureEngineMode.Auto,
        },
        PreferSmallPeriodKeepAlive = _preferSmallPeriod,
        EnableKeepAlive = _enableKeepAlive,
        AudioPort = _audioPort,
        ReportPort = _reportPort,
        AutoDiscoverTarget = _autoDiscover,
        WirelessMode = _wirelessMode,
        // 自动发现时不要把输入框里的残留值交给引擎：界面虽然禁用了该框，
        // 旧值仍会被读出来用，曾因此一直往 127.0.0.1 发包、两端却都显示"正常"。
        ManualTargetAddress = _autoDiscover || string.IsNullOrWhiteSpace(_manualTarget)
            ? null
            : _manualTarget.Trim(),
        ProbeTimeoutMs = 1200,
        WavDumpPath = _wavDumpEnabled && !string.IsNullOrWhiteSpace(_wavDumpPath) ? _wavDumpPath : null,
        // 上行麦克风暂时关闭（见 FeatureFlags）：界面已隐藏，这里再兜一道
        EnableMic = FeatureFlags.MicUplink && _enableMic,
        MicDeviceId = _selectedMicDevice?.Id,
        MicDeviceName = _selectedMicDevice?.Name ?? "（未选择虚拟麦克风）",
    };

    // ==================================================================== 状态刷新
    private void RefreshSnapshot()
    {
        var engine = _engine;
        if (engine is null)
        {
            return;
        }

        EchoLinkSnapshot snapshot;
        try
        {
            snapshot = engine.GetSnapshot();
        }
        catch (Exception ex)
        {
            AppendLog("读取状态失败：" + ex.Message);
            return;
        }

        IsVolumeControlSupported = snapshot.VolumeControlSupported;

        LinkStateText = snapshot.LinkState switch
        {
            EchoLinkLinkState.Connected => "已连通",
            EchoLinkLinkState.Probing => "探测中",
            EchoLinkLinkState.StreamingAwaitingReport => "发送中",
            EchoLinkLinkState.Starting => "启动中",
            EchoLinkLinkState.Faulted => "故障",
            EchoLinkLinkState.Stopped => "已停止",
            _ => "未启动",
        };

        LinkStateColor = snapshot.LinkState switch
        {
            EchoLinkLinkState.Connected => ConnectedColor,
            EchoLinkLinkState.Probing or EchoLinkLinkState.StreamingAwaitingReport => PendingColor,
            EchoLinkLinkState.Faulted => ErrorColor,
            _ => NeutralColor,
        };

        LinkDescription = snapshot.LastError is { Length: > 0 } error
            ? snapshot.LinkDescription + " ｜ " + error
            : snapshot.LinkDescription;

        TargetText = snapshot.Target;
        DeviceFormatText = snapshot.CaptureFormat;
        CaptureModeText = snapshot.CaptureMode;
        KeepAliveModeText = snapshot.KeepAliveMode;
        // 显示**实际观测到的**投递粒度，而不是我们请求的周期：
        // 板载声卡上请求 10 ms 兜底、实际却按 2.67 ms 投递（路径 B 把引擎周期拉低了），
        // 只报请求值会严重误导调参。
        var observedPeriodMs = snapshot.MaxFramesPerCallback > 0 && snapshot.CaptureSampleRate > 0
            ? snapshot.MaxFramesPerCallback * 1000.0 / snapshot.CaptureSampleRate
            : 0;
        EnginePeriodText = observedPeriodMs > 0
            ? $"{observedPeriodMs:F2} ms"
            : snapshot.CaptureEnginePeriodMs > 0
                ? $"{snapshot.CaptureEnginePeriodMs:F2} ms"
                : "-";

        EnginePeriodHint = observedPeriodMs > 0 && observedPeriodMs <= 3.0
            ? "板载小周期"
            : observedPeriodMs > 9.0
                ? "该端点仅 10 ms；换板载声卡可更低"
                : "决定抓取延迟下限";
        BufferText = snapshot.CaptureBufferFrames > 0
            ? $"{snapshot.CaptureBufferFrames} 帧"
            : "-";
        FramesPerCallbackText = snapshot.MaxFramesPerCallback > 0
            ? $"{snapshot.MinFramesPerCallback} ~ {snapshot.MaxFramesPerCallback} 帧"
            : "-";

        PacketsSentText = snapshot.PacketsSent.ToString("N0");
        PacketsPerSecondText = snapshot.PacketsPerSecond.ToString("F1");
        CapturedText = $"{snapshot.CapturedSeconds:F1} s";
        PeakText = snapshot.PeakLevel.ToString("F3");
        RmsText = snapshot.RmsLevel.ToString("F3");
        PeakLevel = Math.Clamp(snapshot.PeakLevel, 0, 1);
        SilentCallbacksText = snapshot.SilentCallbacks.ToString("N0");
        DiscontinuitiesText = snapshot.Discontinuities.ToString("N0");
        SendErrorsText = snapshot.SendErrors.ToString("N0");
        // PC 侧抓取延迟：环回按引擎周期成批投递，一帧数据平均多等半个周期。
        // 不能把"抓取缓冲"算进来——我们每次回调都把可用数据读空，那 22 ms 缓冲并不构成延迟，
        // 旧公式把 EnginePeriod + BufferFrames 相加，在 S/PDIF 上直接虚报了近 30 ms。
        var captureDelayMs = observedPeriodMs > 0 ? observedPeriodMs * 0.5 : 0;
        CaptureDelayText = captureDelayMs > 0 ? $"{captureDelayMs:F2} ms" : "-";

        if (_wavDumpEnabled && snapshot.PacketsSent > 0)
        {
            WavDumpStatusText = "写入中";
        }

        var phone = snapshot.Phone;
        HasPhoneReport = phone is not null;

        // ---- 上行麦克风 ----
        if (!snapshot.MicEnabled)
        {
            MicStatusText = _enableMic ? "未启动（引擎未运行）" : "未启用";
            MicWaterText = "-";
        }
        else if (snapshot.MicError is { Length: > 0 } micError)
        {
            MicStatusText = "失败：" + micError;
            MicWaterText = "-";
        }
        else
        {
            MicStatusText = snapshot.MicPackets > 0 ? "收包中" : "已打开，等待手机上行";
            MicWaterText = snapshot.MicPackets > 0
                ? $"{snapshot.MicWaterMs:F0} ms / {snapshot.MicPackets} 包"
                : "-";

            // 链路在跑、PC 侧也开了麦克风，但一直收不到上行包 —— 十有八九是手机端没开。
            // 不提示的话用户会以为是 PC 这边没配好。
            if (snapshot.MicPackets == 0 && phone is not null)
            {
                _micZeroSince ??= DateTime.UtcNow;
                var silent = (DateTime.UtcNow - _micZeroSince.Value).TotalSeconds >= 5;
                MicPhoneHintText = !silent
                    ? string.Empty
                    : snapshot.UplinkDatagramsSeen == 0
                        // 一个包都没到：网络层问题（防火墙/网卡/手机没发）
                        ? "一个上行包都没收到：如果手机端「上行已发送」在涨，多半是 Windows 防火墙" +
                          "拦了入站 UDP——把「允许应用通过防火墙」里给 EchoLink 放行，或临时关掉防火墙验证。"
                        // 包到了但被丢弃
                        : $"收到 {snapshot.UplinkDatagramsSeen} 个陌生数据报但都不是有效上行包" +
                          $"（丢弃 {snapshot.UplinkDatagramsRejected}）：多半是两端版本不一致，请把手机端 App 也升到同版本。";
            }
            else
            {
                _micZeroSince = null;
                MicPhoneHintText = string.Empty;
            }
        }
        if (phone is { } report)
        {
            PhoneWaterText = $"{report.WaterMs} ms";
            PhoneTargetText = $"{report.TargetWaterMs} ms";
            PhoneJitterText = $"{report.JitterP99Us} µs";
            PhoneUnderrunsText = report.Underruns.ToString("N0");
            PhoneLostText = report.PacketsLost.ToString("N0");
            PhoneLatencyText = $"{report.LatencyMs} ms";
            PhoneAgeText = snapshot.SecondsSincePhoneReport > 600
                ? "-"
                : $"{snapshot.SecondsSincePhoneReport:F1} s";

            // 端到端平均 ≈ PC 抓取（半周期） + 环水位（算法延迟） + 手机输出延迟（Oboe/HAL）。
            // 不含单向网络延迟：两端无时钟同步，量不出来；USB 上约 1 ms，量级上可忽略。
            var e2e = captureDelayMs + report.WaterMs + report.LatencyMs;
            EndToEndText = e2e > 0 ? $"{e2e:F0} ms" : "-";
            EndToEndBreakdown = captureDelayMs > 0
                ? $"抓取 {captureDelayMs:F1} + 水位 {report.WaterMs} + 输出 {report.LatencyMs}"
                : $"水位 {report.WaterMs} + 输出 {report.LatencyMs}";
        }
        else
        {
            PhoneWaterText = "-";
            PhoneTargetText = "-";
            PhoneJitterText = "-";
            PhoneUnderrunsText = "-";
            PhoneLostText = "-";
            PhoneLatencyText = "-";
            PhoneAgeText = "-";
            EndToEndText = "-";
            EndToEndBreakdown = "等待手机回报";
        }
    }

    // ==================================================================== 日志
    private void OnEngineLog(string line)
    {
        lock (_logLock)
        {
            _pendingLog.Enqueue(line);
        }

        // 合并刷屏：一批日志只投递一次 UI 调用
        if (Interlocked.Exchange(ref _flushPosted, 1) == 0)
        {
            UiBridge.Current.Post(FlushLog);
        }
    }

    private void AppendLog(string message) => OnEngineLog($"{DateTime.Now:HH:mm:ss.fff}  {message}");

    private void FlushLog()
    {
        Interlocked.Exchange(ref _flushPosted, 0);

        List<string> batch;
        lock (_logLock)
        {
            if (_pendingLog.Count == 0)
            {
                return;
            }

            batch = new List<string>(_pendingLog);
            _pendingLog.Clear();
        }

        _logLines.AddRange(batch);
        if (_logLines.Count > MaxLogLines)
        {
            _logLines.RemoveRange(0, _logLines.Count - MaxLogLines);
        }

        LogText = string.Join(Environment.NewLine, _logLines);
        LogUpdated?.Invoke();
    }

    /// <summary>日志更新事件，供视图把滚动条拉到底。</summary>
    public event Action? LogUpdated;

    /// <summary>清空日志面板（只影响显示，不影响引擎）。</summary>
    public void ClearLog()
    {
        lock (_logLock)
        {
            _pendingLog.Clear();
        }

        _logLines.Clear();
        LogText = string.Empty;
    }

    // ==================================================================== 设置持久化
    private void ApplySettingsToState()
    {
        _modeIndex = _settings.ModeIndex;
        _preferSmallPeriod = _settings.PreferSmallPeriodKeepAlive;
        _enableKeepAlive = _settings.EnableKeepAlive;
        _autoDiscover = _settings.AutoDiscoverTarget;
        _wirelessMode = string.Equals(_settings.TransportMode, "wifi", StringComparison.OrdinalIgnoreCase);
        _manualTarget = _settings.ManualTargetAddress;
        _audioPort = _settings.AudioPort;
        _reportPort = _settings.ReportPort;
        _wavDumpEnabled = _settings.WavDumpEnabled;
        _wavDumpPath = _settings.WavDumpPath;
        _phoneVolumePercent = Math.Clamp(_settings.PhoneVolumePercent, 0, 100);
        _closeToTray = _settings.CloseToTray;
        ShellSettings.CloseToTray = _settings.CloseToTray;
        _themeModeIndex = _settings.ThemeMode switch
        {
            "light" => 1,
            "dark" => 2,
            _ => 0,
        };
        _backdropIndex = _settings.Backdrop switch
        {
            "none" => 1,
            "mica" => 2,
            "acrylic" => 3,
            _ => 0,
        };
        _enableMic = _settings.EnableMic;

        SelectedDevice = null;
        OnPropertyChanged(nameof(ModeIndex));
        OnPropertyChanged(nameof(PreferSmallPeriod));
        OnPropertyChanged(nameof(EnableKeepAlive));
        OnPropertyChanged(nameof(AutoDiscover));
        OnPropertyChanged(nameof(TransportModeIndex));
        OnPropertyChanged(nameof(TransportHint));
        OnPropertyChanged(nameof(IsWirelessMode));
        OnPropertyChanged(nameof(ManualMode));
        OnPropertyChanged(nameof(ManualTarget));
        OnPropertyChanged(nameof(AudioPort));
        OnPropertyChanged(nameof(ReportPort));
        OnPropertyChanged(nameof(WavDumpEnabled));
        OnPropertyChanged(nameof(WavDumpPath));
        OnPropertyChanged(nameof(PhoneVolumePercent));
        OnPropertyChanged(nameof(PhoneVolumeText));
    }

    private void SaveSettings()
    {
        _settings.DeviceId = _selectedDevice?.Id;
        _settings.DeviceName = _selectedDevice?.Name ?? "系统默认输出";
        _settings.ModeIndex = _modeIndex;
        _settings.PreferSmallPeriodKeepAlive = _preferSmallPeriod;
        _settings.EnableKeepAlive = _enableKeepAlive;
        _settings.AutoDiscoverTarget = _autoDiscover;
        _settings.TransportMode = _wirelessMode ? "wifi" : "usb";
        _settings.ManualTargetAddress = _manualTarget;
        _settings.AudioPort = _audioPort;
        _settings.ReportPort = _reportPort;
        _settings.WavDumpEnabled = _wavDumpEnabled;
        _settings.WavDumpPath = _wavDumpPath;
        _settings.PhoneVolumePercent = _phoneVolumePercent;
        _settings.CloseToTray = _closeToTray;
        _settings.ThemeMode = _themeModeIndex switch
        {
            1 => "light",
            2 => "dark",
            _ => "system",
        };
        _settings.Backdrop = _backdropIndex switch
        {
            1 => "none",
            2 => "mica",
            3 => "acrylic",
            _ => "auto",
        };
        _settings.EnableMic = _enableMic;
        _settings.MicDeviceId = _selectedMicDevice?.Id;
        _settings.MicDeviceName = _selectedMicDevice?.Name ?? "（未选择虚拟麦克风）";
        _settings.Save();
    }

    public void Shutdown()
    {
        _timer.Stop();
        Stop();
        SaveSettings();
    }

    public void Dispose() => Shutdown();
}
