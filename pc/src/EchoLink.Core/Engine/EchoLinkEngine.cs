using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using EchoLink.Core.Audio;
using EchoLink.Core.Protocol;
using EchoLink.Core.Transport;
using EchoLink.Core.Wasapi;
using NAudio.Wave;

namespace EchoLink.Core.Engine;

public enum EchoLinkLinkState
{
    Idle,
    Starting,
    Probing,
    StreamingAwaitingReport,
    Connected,
    Stopped,
    Faulted,
}

public sealed class EchoLinkSnapshot
{
    public EchoLinkLinkState LinkState { get; init; }
    public string LinkDescription { get; init; } = string.Empty;
    public string Target { get; init; } = "-";
    public string DeviceName { get; init; } = "-";
    public string CaptureFormat { get; init; } = "-";
    public string CaptureMode { get; init; } = "-";
    public string KeepAliveMode { get; init; } = "-";
    public double CaptureEnginePeriodMs { get; init; }
    public double KeepAliveEnginePeriodMs { get; init; }
    public int CaptureBufferFrames { get; init; }
    public int CaptureSampleRate { get; init; }
    public int MinFramesPerCallback { get; init; }
    public int MaxFramesPerCallback { get; init; }
    public int LastFramesPerCallback { get; init; }
    public long Callbacks { get; init; }
    public long FramesCaptured { get; init; }
    public double CapturedSeconds { get; init; }
    public long PacketsSent { get; init; }
    public double MaxSendIntervalMs { get; init; }
    public long SendStalls { get; init; }
    public double PacketsPerSecond { get; init; }
    public long SendErrors { get; init; }
    public long SilentCallbacks { get; init; }
    public long Discontinuities { get; init; }
    public double PeakLevel { get; init; }
    public double RmsLevel { get; init; }
    public string? LastError { get; init; }
    public IReadOnlyList<string> Candidates { get; init; } = Array.Empty<string>();
    public PhoneReport? Phone { get; init; }
    public double SecondsSincePhoneReport { get; init; }

    // ---- 上行麦克风 ----
    /// <summary>手机端是否支持音量控制（回报版本 ≥ 4）。</summary>
    public bool VolumeControlSupported { get; init; }

    public bool MicEnabled { get; init; }
    public string MicDeviceName { get; init; } = "-";
    public string? MicError { get; init; }
    public long MicPackets { get; init; }

    /// <summary>收到过的非回报数据报数：区分"包根本没到"与"到了但没认出来"。</summary>
    public long UplinkDatagramsSeen { get; init; }

    /// <summary>上面那些里被丢弃的数量。</summary>
    public long UplinkDatagramsRejected { get; init; }
    public double MicWaterMs { get; init; }
    public double MicRatio { get; init; }
    public long MicUnderruns { get; init; }
    public long MicDrops { get; init; }
}

/// <summary>
/// 发送端引擎：环回抓取 → 立体声 float → 48 kHz 重采样 → 240 帧分包 → UDP。
/// 整条热路径跑在 WASAPI 抓取线程上，不排队、不加锁、不分配（缓冲一次性预分配）。
/// </summary>
public sealed class EchoLinkEngine : ILoopbackSink, IPacketSink, IDisposable
{
    /// <summary>不可变的链路状态快照，整体替换以保证状态与描述一致。</summary>
    private sealed record LinkStatus(EchoLinkLinkState State, string Description)
    {
        public static readonly LinkStatus Initial = new(EchoLinkLinkState.Idle, "未启动");
    }

    private static double ReadDoubleBits(ref long bits) => BitConverter.Int64BitsToDouble(Interlocked.Read(ref bits));

    private static void WriteDoubleBits(ref long bits, double value)
        => Interlocked.Exchange(ref bits, BitConverter.DoubleToInt64Bits(value));

    /// <summary>把 value 并入「最大值」槽（值恒为非负，可以直接比大小）。</summary>
    private static void MergeMax(ref long bits, double value)
    {
        if (double.IsNaN(value) || value <= 0)
        {
            return;
        }

        var candidate = BitConverter.DoubleToInt64Bits(value);
        while (true)
        {
            var current = Interlocked.Read(ref bits);
            if (value <= BitConverter.Int64BitsToDouble(current))
            {
                return;
            }

            if (Interlocked.CompareExchange(ref bits, candidate, current) == current)
            {
                return;
            }
        }
    }

    private readonly EchoLinkOptions _options;
    private readonly Stopwatch _clock = new();
    private double _lastSendMs;
    private double _maxSendIntervalMs;
    private long _sendStalls;
    /// <summary>
    /// 内存日志：固定容量环形缓冲。
    /// 旧实现用 List 加 RemoveRange(0, 100)，每次裁剪都要搬移 300 个元素；
    /// 环形缓冲没有搬移，容量也稳定在 500 行。
    /// </summary>
    private const int LogCapacity = 500;

    private readonly string[] _logRing = new string[LogCapacity];
    private readonly object _logLock = new();
    private int _logHead;
    private int _logCount;

    /// <summary>落盘日志的队列与写线程（热路径只入队，不碰磁盘）。</summary>
    private BlockingCollection<string>? _logFileQueue;
    private Thread? _logFileThread;

    private UdpAudioTransport? _transport;
    private LoopbackCapture? _capture;
    private KeepAliveRenderer? _keepAlive;
    private MicUplinkPlayer? _micPlayer;
    private CaptureConverter? _converter;
    private Packetizer? _packetizer;

    private byte[] _dumpScratch = [];
    private WaveFileWriter? _waveWriter;

    private Thread? _linkThread;
    private Thread? _monitorThread;
    private volatile bool _stop;

    private long _framesCaptured;
    private long _silentCallbacks;

    /// <summary>
    /// 最近一秒内的峰值 / RMS（读后用 Interlocked 取走并归零）。
    ///
    /// 用 long 存 double 的位：double 字段没有 volatile 语义，
    /// 而抓取线程写、监控线程读写，原先是 `_peakHold *= 0.75` 这种跨线程读-改-写，
    /// 会和抓取线程的更新互相覆盖（电平表偶发跳变）。
    /// 现在抓取线程只做「最大值合并」，衰减完全由监控线程在自己的副本上算。
    /// </summary>
    private long _peakLatestBits;
    private long _rmsLatestBits;

    /// <summary>监控线程持有的显示值（衰减在此进行，不与抓取线程共享）。</summary>
    private double _peakDisplay;
    private double _rmsDisplay;

    private long _lastSentPackets;

    /// <summary>每秒包数（监控线程写、UI 读）。用位存储保证 64 位读写原子。</summary>
    private long _packetsPerSecondBits;

    private volatile string? _lastError;

    /// <summary>
    /// 链路状态与描述必须**一起**更新。
    /// 分成两个字段时，UI 可能读到「新的状态 + 旧的描述」，出现自相矛盾的界面。
    /// </summary>
    private LinkStatus _status = LinkStatus.Initial;
    private sealed record TimedReport(PhoneReport Value, long Timestamp)
    {
        public double Age => Stopwatch.GetElapsedTime(Timestamp).TotalSeconds;
    }

    private const double ReportTimeoutSeconds = 5;
    private volatile TimedReport? _lastReport;
    private CancellationTokenSource? _shutdown;
    private bool _warnedVolumeUnsupported;
    private bool _warnedPhoneVersion;
    private IReadOnlyList<TargetCandidate> _candidates = Array.Empty<TargetCandidate>();

    public EchoLinkEngine(EchoLinkOptions options)
    {
        _options = options;
    }

    public event Action<string>? LogEmitted;

    /// <summary>整体替换链路状态，保证 UI 读到的状态与描述是同一时刻的。</summary>
    private void SetStatus(EchoLinkLinkState state, string description)
    {
        Volatile.Write(ref _status, new LinkStatus(state, description));
    }

    private EchoLinkLinkState CurrentLinkState => Volatile.Read(ref _status).State;

    public event Action<PhoneReport>? PhoneReportReceived;

    public bool IsRunning => !_stop && _monitorThread is { IsAlive: true };

    public IReadOnlyList<TargetCandidate> Candidates => _candidates;

    public void Start()
    {
        if (IsRunning)
        {
            return;
        }

        _stop = false;
        _lastError = null;
        _lastReport = null;
        _lastSentPackets = 0;
        WriteDoubleBits(ref _packetsPerSecondBits, 0);
        StartLogFile();
        Log($"引擎启动 | 版本 {typeof(EchoLinkEngine).Assembly.GetName().Version} | " +
            $"系统 {Environment.OSVersion.Version} | 设备「{_options.CaptureDeviceName}」| " +
            $"端口 {_options.AudioPort}→{_options.ReportPort}");
        _clock.Restart();
        _lastSendMs = _maxSendIntervalMs = 0;
        _sendStalls = 0;
        _framesCaptured = 0;
        _silentCallbacks = 0;
        _peakDisplay = 0;
        _rmsDisplay = 0;
        WriteDoubleBits(ref _peakLatestBits, 0);
        WriteDoubleBits(ref _rmsLatestBits, 0);
        SetStatus(EchoLinkLinkState.Starting, "正在打开音频端点…");

        _transport = new UdpAudioTransport(_options.ReportPort);
        _transport.ReportReceived += OnReportReceived;

        // 上行：把手机送来的麦克风播放到虚拟麦克风端点。
        // 与保活流/环回完全独立，失败不影响下行。
        if (_options.EnableMic)
        {
            _micPlayer = new MicUplinkPlayer(_options.MicDeviceId, _options.MicDeviceName);
            try
            {
                _micPlayer.Start();
                if (_micPlayer.FatalError is { Length: > 0 } micError)
                {
                    Log($"上行播放启动失败：{micError}");
                }
                else
                {
                    _transport.UplinkSink = _micPlayer;
                    Log($"上行播放已启动：{_micPlayer.DeviceName}");
                }
            }
            catch (Exception ex)
            {
                Log("上行播放启动失败（下行不受影响）: " + ex.Message);
            }
        }

        // 保活流要先于环回抓取启动：路径 B 是“只要有一个应用请求小缓冲，引擎就按它传输”，
        // 所以必须先有这个客户端在，再把环回流的引擎周期带下来。
        if (_options.EnableKeepAlive)
        {
            _keepAlive = new KeepAliveRenderer(_options.CaptureDeviceId, _options.PreferSmallPeriodKeepAlive, _options.CaptureDeviceName);
            try
            {
                _keepAlive.Start();

                // 非致命告警（设备被拔出后回退到默认输出等）单独写日志，
                // 不要混进 FatalError——那会让 Start() 把成功的启动判成失败
                foreach (var warning in _keepAlive.DrainWarnings())
                {
                    Log(warning);
                }

                Log($"保活流已启动：{_keepAlive.EngineInfo}");
            }
            catch (Exception ex)
            {
                Log("保活流启动失败（静音时会没有数据，但播放仍然工作）: " + ex.Message);
                _keepAlive.Dispose();
                _keepAlive = null;
            }
        }

        // 用真实发送时刻（QPC 微秒）而非 sampleCount 的名义时间。首个回调前就要准备好。
        _packetizer = new Packetizer(this, _ => (uint)(_clock.Elapsed.TotalMilliseconds * 1000.0));
        _capture = CreateCapture();
        _capture.Start();

        var info = _capture.EngineInfo ?? throw new InvalidOperationException("环回抓取没有返回引擎信息");

        // 明确记录"是否经过重采样"：排查爆音时这是第一个要看的分叉点。
        // 设备是 48 kHz 就走直通，重采样器完全不参与；不是 48 kHz 才走多相重采样。
        // （v0.7.3 修的相位表回绕 bug 只在后一种情况下出现）
        Log(info.Format.SampleRate == PacketFormat.SampleRate
            ? $"采样率一致（{info.Format.SampleRate} Hz），音频直通，不经过重采样"
            : $"重采样已启用：{info.Format.SampleRate} Hz → {PacketFormat.SampleRate} Hz");

        if (!string.IsNullOrWhiteSpace(_options.WavDumpPath))
        {
            StartWavDump(_options.WavDumpPath!);
        }

        _shutdown = new CancellationTokenSource();
        SetStatus(EchoLinkLinkState.Probing, "正在查找接收端…");

        _linkThread = new Thread(LinkThread) { IsBackground = true, Name = "EchoLink-Link" };
        _linkThread.Start();

        _monitorThread = new Thread(MonitorThread) { IsBackground = true, Name = "EchoLink-Monitor" };
        _monitorThread.Start();

        Log($"引擎已启动：{info}");
    }

    public void Stop()
    {
        if (_capture is null && _transport is null && _monitorThread is null)
        {
            // 幂等：Stop() 之后 Dispose() 还会再调一次，不要在日志里重复打“引擎已停止”
            return;
        }

        _stop = true;
        _shutdown?.Cancel();
        _linkThread?.Join(TimeSpan.FromSeconds(2));
        _monitorThread?.Join(TimeSpan.FromSeconds(2));
        _shutdown?.Dispose();
        _shutdown = null;
        _linkThread = null;
        _monitorThread = null;

        _capture?.Dispose();
        _capture = null;

        _keepAlive?.Dispose();
        _keepAlive = null;

        _micPlayer?.Dispose();
        _micPlayer = null;

        if (_transport is not null)
        {
            _transport.ReportReceived -= OnReportReceived;
            _transport.Dispose();
            _transport = null;
        }

        StopWavDump();

        SetStatus(EchoLinkLinkState.Stopped, "已停止");
        Log("引擎已停止");
        StopLogFile();
    }

    public void PlayTestTone()
    {
        _keepAlive?.EnqueueTone(1000, 600, 0.3);
        Log("已排入 1 kHz / 600 ms 测试音（经设备混音与环回路径）");
    }

    public void PlayClickTrain(int clicks = 10, int intervalMs = 1000)
    {
        _keepAlive?.EnqueueClickTrain(clicks, intervalMs, 0.5);
        Log($"已排入 {clicks} 次点击声（间隔 {intervalMs} ms），用于第三方录音测延迟");
    }

    public void StartWavDump(string path)
    {
        StopWavDump();
        try
        {
            var directory = Path.GetDirectoryName(Path.GetFullPath(path));
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            _waveWriter = new WaveFileWriter(path, new WaveFormat(PacketFormat.SampleRate, 16, PacketFormat.Channels));
            Log($"开始写诊断 WAV：{path}");
        }
        catch (Exception ex)
        {
            Log("诊断 WAV 打开失败: " + ex.Message);
        }
    }

    public void StopWavDump()
    {
        var writer = Interlocked.Exchange(ref _waveWriter, null);
        if (writer is null)
        {
            return;
        }

        try
        {
            writer.Flush();
            writer.Dispose();
            Log("诊断 WAV 已关闭");
        }
        catch (Exception ex)
        {
            Log("诊断 WAV 关闭失败: " + ex.Message);
        }
    }

    public void Dispose()
    {
        Stop();
    }

    public EchoLinkSnapshot GetSnapshot()
    {
        var capture = _capture;
        var keepAlive = _keepAlive;
        var transport = _transport;
        var info = capture?.EngineInfo;
        var counters = capture?.Counters;
        var lastReport = _lastReport;
        var reportAge = lastReport?.Age ?? double.MaxValue;
        var status = Volatile.Read(ref _status);

        return new EchoLinkSnapshot
        {
            LinkState = status.State,
            LinkDescription = status.Description,
            Target = transport?.Remote?.ToString() ?? "-",
            DeviceName = _options.CaptureDeviceName,
            CaptureFormat = info?.Format.ToString() ?? "-",
            CaptureMode = info?.Mode ?? "-",
            KeepAliveMode = keepAlive?.EngineInfo?.Mode ?? (_options.EnableKeepAlive ? "未启动" : "已禁用"),
            CaptureEnginePeriodMs = info?.EnginePeriodMs ?? 0,
            KeepAliveEnginePeriodMs = keepAlive?.EngineInfo?.EnginePeriodMs ?? 0,
            CaptureBufferFrames = (int)(info?.BufferFrames ?? 0),
            CaptureSampleRate = info?.Format.SampleRate ?? 0,
            MinFramesPerCallback = counters?.MinFramesPerCallback is > 0 and < int.MaxValue ? counters.MinFramesPerCallback : 0,
            MaxFramesPerCallback = counters?.MaxFramesPerCallback ?? 0,
            LastFramesPerCallback = counters?.LastFramesPerCallback ?? 0,
            Callbacks = counters?.Callbacks ?? 0,
            FramesCaptured = Interlocked.Read(ref _framesCaptured),
            CapturedSeconds = Interlocked.Read(ref _framesCaptured) / (double)PacketFormat.SampleRate,
            PacketsSent = transport?.PacketsSent ?? 0,
            MaxSendIntervalMs = _maxSendIntervalMs,
            SendStalls = Interlocked.Read(ref _sendStalls),
            PacketsPerSecond = ReadDoubleBits(ref _packetsPerSecondBits),
            SendErrors = transport?.SendErrors ?? 0,
            SilentCallbacks = Interlocked.Read(ref _silentCallbacks),
            Discontinuities = counters?.Discontinuities ?? 0,
            PeakLevel = _peakDisplay,
            RmsLevel = _rmsDisplay,
            LastError = _lastError,
            Candidates = _candidates.Select(c => c.ToString()).ToList(),
            Phone = reportAge <= ReportTimeoutSeconds && !_stop ? lastReport?.Value : null,
            SecondsSincePhoneReport = reportAge,
            VolumeControlSupported = reportAge <= ReportTimeoutSeconds && lastReport?.Value.Version >= PhoneReport.MinControlVersion,
            MicEnabled = _micPlayer is not null,
            MicDeviceName = _micPlayer?.DeviceName ?? "-",
            MicError = _micPlayer?.FatalError,
            MicPackets = _micPlayer?.PacketsReceived ?? 0,
            UplinkDatagramsSeen = _transport?.UplinkDatagramsSeen ?? 0,
            UplinkDatagramsRejected = _transport?.UplinkDatagramsRejected ?? 0,
            MicWaterMs = _micPlayer?.WaterMs ?? 0,
            MicRatio = _micPlayer?.Ratio ?? 1.0,
            MicUnderruns = _micPlayer?.Underruns ?? 0,
            MicDrops = _micPlayer?.Drops ?? 0,
        };
    }

    // ------------------------------------------------------------------ 抓取回调（热路径）

    private LoopbackCapture CreateCapture()
        => new(_options.CaptureDeviceId, _options.CaptureMode, this, _options.CaptureDeviceName)
        {
            FormatReady = (format, frames) => _converter = new CaptureConverter(format, frames),
        };

    void ILoopbackSink.OnLoopbackData(ReadOnlySpan<byte> data, int frames, bool silent, ulong devicePosition)
    {
        try
        {
            if (silent)
            {
                Interlocked.Increment(ref _silentCallbacks);
            }

            var converter = _converter;
            var packetizer = _packetizer;
            if (_stop || converter is null || packetizer is null)
            {
                return;
            }

            var stereo = converter.Convert(data, frames, silent);
            var resampled = stereo.Length / PacketFormat.Channels;
            if (resampled <= 0)
            {
                return;
            }

            Interlocked.Add(ref _framesCaptured, resampled);

            // 电平台
            double peak = 0;
            double sumSquares = 0;
            var length = resampled * 2;
            for (var i = 0; i < length; i++)
            {
                var value = stereo[i];
                var magnitude = Math.Abs(value);
                if (magnitude > peak)
                {
                    peak = magnitude;
                }

                sumSquares += (double)value * value;
            }

            // 电平只做「合并最大值」，衰减交给监控线程在它自己的副本上算。
            // 直接在共享字段上比较并赋值会和监控线程的 `*= 0.75` 互相覆盖。
            MergeMax(ref _peakLatestBits, peak);
            WriteDoubleBits(ref _rmsLatestBits, Math.Sqrt(sumSquares / Math.Max(1, length)));

            packetizer.Push(stereo, resampled);
            // 每次抓取回调结束就把尾巴发出去：包长跟着抓取粒度走（S/PDIF 上 128 帧 ≈ 2.67 ms），
            // 而不是固定攒满 240 帧再发——后者在 2.67 ms 粒度下会多等 0–5 ms。
            packetizer.Flush();

            TrackSendInterval();
            if (_waveWriter is not null)
            {
                WriteDump(stereo);
            }
        }
        catch (Exception ex)
        {
            _lastError = "抓取回调异常: " + ex.Message;
            Log("抓取回调异常: " + ex);
        }
    }

    void ILoopbackSink.OnLoopbackLog(string message) => Log(message);

    /// <summary>
    /// 记录相邻两次抓取回调（≈相邻两个发包时刻）的间隔。
    /// 用途：把"停顿发生在发送之前还是之后"分开——真实的发送间隔放大说明 PC 侧卡了，
    /// 而手机端 |Δ到达 − Δ时间戳| 变大说明延迟在 sendto 之后。
    /// </summary>
    private void TrackSendInterval()
    {
        var now = _clock.Elapsed.TotalMilliseconds;
        var previous = _lastSendMs;
        _lastSendMs = now;

        if (previous <= 0)
        {
            return;
        }

        var interval = now - previous;
        if (interval > _maxSendIntervalMs)
        {
            _maxSendIntervalMs = interval;
        }

        if (interval > 50)
        {
            Interlocked.Increment(ref _sendStalls);
        }
    }

    private void WriteDump(ReadOnlySpan<float> samples)
    {
        var writer = _waveWriter;
        if (writer is null)
        {
            return;
        }

        var bytes = samples.Length * sizeof(short);
        if (_dumpScratch.Length < bytes) _dumpScratch = new byte[bytes];
        var pcm = MemoryMarshal.Cast<byte, short>(_dumpScratch.AsSpan(0, bytes));
        for (var i = 0; i < samples.Length; i++)
        {
            pcm[i] = SampleConverter.ToPcm16(samples[i]);
        }

        writer.Write(_dumpScratch, 0, bytes);
    }

    // ------------------------------------------------------------------ UDP 出口

    void IPacketSink.Send(ReadOnlySpan<byte> packet, uint sequence, ulong sampleCount)
        => _transport?.Send(packet);

    // ------------------------------------------------------------------ 手机音量

    private volatile float _phoneVolume = 1.0f;

    /// <summary>
    /// 是否允许下发控制包。只有手机端声明它认识控制包（回报版本 ≥ 4）才发——
    /// 否则 28 B 的控制包会被旧版 APK 当成 2 帧音频播出来（每秒一下咔哒声）。
    /// </summary>
    private bool CanSendControl => _lastReport is { Age: <= ReportTimeoutSeconds, Value.Version: >= PhoneReport.MinControlVersion };

    /// <summary>手机端播放增益（1.0 = 原始音量）。拖动滑条时立即下发。</summary>
    public float PhoneVolume
    {
        get => _phoneVolume;
        set
        {
            var clamped = Math.Clamp(value, 0f, 2f);
            if (Math.Abs(clamped - _phoneVolume) < 0.0005f)
            {
                return;
            }

            _phoneVolume = clamped;
            // 立即发一次，拖动时手感是实时的；掉包也无所谓，监控线程每秒会重发。
            if (CanSendControl)
            {
                _transport?.SendControl(PacketFormat.ControlSetGain, clamped);
            }
            else if (!_warnedVolumeUnsupported && _lastReport is { Age: <= ReportTimeoutSeconds } latest)
            {
                // 别让用户以为滑条坏了：明确说是手机端版本太旧
                _warnedVolumeUnsupported = true;
                Log($"⚠ 手机端回报版本 {latest.Value.Version} 不支持音量控制（需要 ≥ {PhoneReport.MinControlVersion}），" +
                    "请更新新版 APK。音频不受影响。");
            }
        }
    }

    // ------------------------------------------------------------------ 链路与监控

    private void LinkThread()
    {
        var token = _shutdown!.Token;
        var transport = _transport!;
        if (!_options.AutoDiscoverTarget)
        {
            if (!IPAddress.TryParse(_options.ManualTargetAddress, out var address) ||
                address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
            {
                SetStatus(EchoLinkLinkState.Faulted, "请填写手机的 IPv4 地址");
                return;
            }
            WarnIfLoopback(address);
            Connect(address, "手动指定");
            return;
        }

        // 手机可以晚于电脑启动。未选定前只发发现包，选定后不因短时断流改投另一台手机。
        while (!token.IsCancellationRequested)
        {
            string hint;
            try
            {
                _candidates = TargetDiscovery.DiscoverCandidates();
                IReadOnlyList<DiscoveredPhone> replies;
                if (_options.WirelessMode)
                {
                    replies = LanDiscovery.Discover(transport, _options.AudioPort, _options.ProbeTimeoutMs, _candidates, token);
                    if (token.IsCancellationRequested) return;
                }
                else
                {
                    replies = Array.Empty<DiscoveredPhone>();
                    var tether = _candidates.FirstOrDefault(a => a.IsTethered && a.Gateway is not null);
                    if (tether?.Gateway is not null)
                    {
                        Connect(tether.Gateway, "USB 共享");
                        return;
                    }
                    hint = "未发现 USB 网络共享手机。请开启手机「USB 网络共享」，或在此切换 Wi-Fi 并扫描。";
                    goto UpdateHint;
                }
                var phone = LanDiscovery.SelectReceiver(replies, _candidates);
                if (phone is not null)
                {
                    Connect(phone.Address, $"{phone.Via} · {phone.Name ?? "Android"}");
                    return;
                }
                hint = replies.Count > 1
                    ? "发现多台手机。停止发送，点「查找手机」选择接收端。"
                    : "未找到手机，正在重试。请点「开始接收」或手动填写手机 IP。";
            }
            catch (Exception ex) when (ex is System.Net.NetworkInformation.NetworkInformationException or System.Net.Sockets.SocketException)
            {
                hint = "网络发生变化，正在重试：" + ex.Message;
            }
        UpdateHint:
            if (CurrentLinkState != EchoLinkLinkState.Faulted && Volatile.Read(ref _status).Description != hint)
            {
                SetStatus(EchoLinkLinkState.Probing, hint);
                Log(hint);
            }
            if (token.WaitHandle.WaitOne(2000)) return;
        }

        void Connect(IPAddress address, string label)
        {
            var target = new IPEndPoint(address, _options.AudioPort);
            var message = $"{label} · {target}，等待手机回报";
            if (CurrentLinkState != EchoLinkLinkState.Faulted) SetStatus(EchoLinkLinkState.StreamingAwaitingReport, message);
            transport.Remote = target;
            Log(message);
        }
    }

    /// <summary>
    /// 回环地址永远到不了手机，但收发都"成功"，症状是两端都显示正常却没有回报。
    /// 骗过一次人，所以显式提示。
    /// </summary>
    private void WarnIfLoopback(IPAddress address)
    {
        if (IPAddress.IsLoopback(address))
        {
            Log($"⚠ 目标 {address} 是本机回环地址，音频不会离开这台电脑。" +
                "如果手机没连上，请改成「自动发现」或填手机实际 IP（手机界面会显示）。");
        }
    }

    /// <summary>
    /// 重建「保活流 + 环回抓取」这一组。
    ///
    /// 顺序不能反：环回的引擎周期是蹭保活流建立起来的（路径 B）。
    /// 早期恢复代码只重开其中一条，结果是抓取粒度悄悄从 2.67 ms 退回 10 ms，
    /// 延迟变大，而界面上完全看不出来。
    /// </summary>
    private void RecoverCaptureGroup(string reason, int attempt)
    {
        if (_stop)
        {
            return;
        }

        Log($"音频链路中断（{reason}），第 {attempt + 1} 次重建…");

        // 1) 先停环回：释放端点，避免和新的保活流抢同一台设备
        try
        {
            _capture?.Dispose();
        }
        catch (Exception ex)
        {
            Log("关闭环回抓取失败: " + ex.Message);
        }

        _capture = null;

        // 2) 再重建保活流
        if (_options.EnableKeepAlive)
        {
            try
            {
                _keepAlive?.Dispose();
            }
            catch (Exception)
            {
                // 已经死掉的流，Dispose 失败无所谓
            }

            _keepAlive = null;

            var renderer = new KeepAliveRenderer(
                _options.CaptureDeviceId,
                _options.PreferSmallPeriodKeepAlive,
                _options.CaptureDeviceName);

            try
            {
                renderer.Start();
                foreach (var warning in renderer.DrainWarnings())
                {
                    Log(warning);
                }

                _keepAlive = renderer;
                Log($"保活流已重建：{renderer.EngineInfo?.EnginePeriodMs:F2} ms 引擎周期");
            }
            catch (Exception ex)
            {
                renderer.Dispose();
                _lastError = ex.Message;
                Log("重建保活流失败: " + ex.Message);
            }
        }

        // 3) 最后起环回
        try
        {
            var capture = new LoopbackCapture(
                _options.CaptureDeviceId,
                _options.CaptureMode,
                this,
                _options.CaptureDeviceName);

            capture.Start();
            var info = capture.EngineInfo ?? throw new InvalidOperationException("环回抓取没有返回引擎信息");

            _capture = capture;
            _lastError = null;
            Log($"环回抓取已重建：{info}");
        }
        catch (Exception ex)
        {
            _lastError = ex.Message;
            Log("重建环回抓取失败: " + ex.Message);
            SetStatus(EchoLinkLinkState.Faulted, "音频端点重建失败，正在按退避重试（详见日志）");
        }
    }

    private void MonitorThread()
    {
        var lastTick = Stopwatch.GetTimestamp();

        // 恢复策略：指数退避（1/2/4/8/16 秒，封顶 30 秒）。
        // 旧实现固定每秒重试、5 次后永久放弃 —— 拔插设备超过 5 秒就需要用户手动重启。
        var recoveryAttempts = 0;
        var nextRecoveryMs = 0.0;
        var stableSinceMs = -1.0;

        while (!_stop)
        {
            if (_shutdown!.Token.WaitHandle.WaitOne(1000)) break;

            // 回报超时与音频设备是否健康无关；健康分支也必须检查。
            if (CurrentLinkState == EchoLinkLinkState.Connected && _lastReport is { Age: > ReportTimeoutSeconds })
            {
                SetStatus(EchoLinkLinkState.StreamingAwaitingReport, "手机回报中断，仍在向原地址发送。请检查手机接收状态和 IP。");
                Log(Volatile.Read(ref _status).Description);
            }

            var now = Stopwatch.GetTimestamp();
            var elapsed = (now - lastTick) / (double)Stopwatch.Frequency;
            lastTick = now;
            var nowMs = _clock.Elapsed.TotalMilliseconds;

            var sent = _transport?.PacketsSent ?? 0;
            WriteDoubleBits(ref _packetsPerSecondBits, elapsed > 0 ? (sent - _lastSentPackets) / elapsed : 0);
            _lastSentPackets = sent;

            // 每秒重发一次音量：手机重连/丢包后也能自动追平，不用用户再动滑条
            if (CanSendControl)
            {
                _transport?.SendControl(PacketFormat.ControlSetGain, _phoneVolume);
            }

            // 电平：取走抓取线程在本秒内合并出的峰值，再在显示副本上衰减
            var peakNow = ReadDoubleBits(ref _peakLatestBits);
            WriteDoubleBits(ref _peakLatestBits, 0);
            _peakDisplay = Math.Max(peakNow, _peakDisplay * 0.75);

            var rmsNow = ReadDoubleBits(ref _rmsLatestBits);
            WriteDoubleBits(ref _rmsLatestBits, 0);
            _rmsDisplay = Math.Max(rmsNow, _rmsDisplay * 0.5);

            var captureDead = _capture is { IsRunning: false };
            var keepAliveDead = _options.EnableKeepAlive && _keepAlive is { IsRunning: false };

            if (!captureDead && !keepAliveDead)
            {
                // 连续稳定运行 10 秒才算真的恢复。
                // 否则设备接触不良时每次"成功一瞬间"都会把退避计数清零，变成无限快速重建。
                if (stableSinceMs < 0)
                {
                    stableSinceMs = nowMs;
                }
                else if (nowMs - stableSinceMs >= 10_000 && recoveryAttempts > 0)
                {
                    recoveryAttempts = 0;
                    nextRecoveryMs = 0;
                }

                if (CurrentLinkState == EchoLinkLinkState.Faulted)
                {
                    SetStatus(EchoLinkLinkState.StreamingAwaitingReport, "音频链路已恢复，等待手机回报…");
                }

                if (_capture is { IsRunning: true })
                {
                    if (_options.CaptureDeviceId is null && _capture.DefaultOutputChanged && nowMs >= nextRecoveryMs)
                    {
                        RecoverCaptureGroup("系统默认播放设备已切换", recoveryAttempts);
                        stableSinceMs = -1;
                        recoveryAttempts = 0;
                        nextRecoveryMs = nowMs + 250;
                        continue;
                    }
                    continue;
                }
            }

            stableSinceMs = -1;

            // 退避期内不再尝试，避免设备被拔掉时每秒重建一次把日志刷满
            if (nowMs < nextRecoveryMs)
            {
                continue;
            }

            var reason = captureDead
                ? _capture?.FatalError ?? "环回抓取已停止"
                : "保活流已停止";

            RecoverCaptureGroup(reason, recoveryAttempts);

            recoveryAttempts++;
            var backoffSeconds = Math.Min(30.0, Math.Pow(2, recoveryAttempts - 1));
            nextRecoveryMs = nowMs + (backoffSeconds * 1000.0);
        }
    }

    private void OnReportReceived(PhoneReport report, IPEndPoint source)
    {
        var first = _lastReport is null or { Age: > 1.0 };
        _lastReport = new TimedReport(report, Stopwatch.GetTimestamp());

        // 版本不匹配时**声音是完全没有的**（旧 APK 会把变长包全判成畸形丢掉），
        // 而且从手机端看不出任何异常，所以这里必须大声报出来，否则很难排查。
        if (report.Version < PhoneReport.MinVariablePacketVersion && !_warnedPhoneVersion)
        {
            _warnedPhoneVersion = true;
            Log($"⚠ 手机端协议版本 {report.Version} 低于 {PhoneReport.MinVariablePacketVersion}：" +
                "旧版 APK 无法解析变长音频包（会全部丢弃，表现为完全没声音）。请重装新版 APK。");
        }

        if (CurrentLinkState is EchoLinkLinkState.Probing or EchoLinkLinkState.StreamingAwaitingReport)
        {
            SetStatus(EchoLinkLinkState.Connected, $"已连通 {source}");
            Log($"手机回报到达：来自 {source}，水位 {report.WaterMs}ms / 目标 {report.TargetWaterMs}ms");
        }
        else if (first)
        {
            Log($"收到手机回报：{source}, water={report.WaterMs}ms target={report.TargetWaterMs}ms jitterP99={report.JitterP99Us}us");
        }

        PhoneReportReceived?.Invoke(report);
    }

    private void Log(string message)
    {
        var line = $"{DateTime.Now:HH:mm:ss.fff}  {message}";
        lock (_logLock)
        {
            _logRing[_logHead] = line;
            _logHead = (_logHead + 1) % LogCapacity;
            if (_logCount < LogCapacity)
            {
                _logCount++;
            }
        }

        // 队列满了（磁盘慢/被杀）就丢掉这条，绝不阻塞调用线程
        if (_logFileQueue is { } queue && !queue.IsAddingCompleted)
        {
            try
            {
                queue.TryAdd(line);
            }
            catch (Exception)
            {
                // 关闭竞态，忽略
            }
        }

        LogEmitted?.Invoke(line);
    }

    public IReadOnlyList<string> GetLog()
    {
        lock (_logLock)
        {
            var result = new string[_logCount];
            var start = (_logHead - _logCount + LogCapacity) % LogCapacity;
            for (var i = 0; i < _logCount; i++)
            {
                result[i] = _logRing[(start + i) % LogCapacity];
            }

            return result;
        }
    }

    /// <summary>日志目录（界面上的「打开日志目录」用它）。</summary>
    public static string LogDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "EchoLink",
        "logs");

    private void StartLogFile()
    {
        if (_logFileThread is not null)
        {
            return;
        }

        try
        {
            var directory = LogDirectory;
            Directory.CreateDirectory(directory);

            // 只留最近 7 天的日志，避免无限增长
            try
            {
                foreach (var old in Directory.GetFiles(directory, "echolink-*.log"))
                {
                    if (File.GetLastWriteTimeUtc(old) < DateTime.UtcNow.AddDays(-7))
                    {
                        File.Delete(old);
                    }
                }
            }
            catch (Exception)
            {
                // 清理失败不影响记录
            }

            var path = Path.Combine(directory, $"echolink-{DateTime.Now:yyyyMMdd}.log");
            var queue = new BlockingCollection<string>(4096);
            var thread = new Thread(() => LogFileLoop(path, queue))
            {
                IsBackground = true,
                Name = "EchoLink-LogFile",
            };

            thread.Start();
            _logFileQueue = queue;
            _logFileThread = thread;

            Log($"日志文件：{path}");
        }
        catch (Exception ex)
        {
            Log("日志落盘不可用（仅影响排查，不影响播放）: " + ex.Message);
        }
    }

    /// <summary>批量写盘：一次拿到多条就合并写，减少磁盘同步次数。</summary>
    private static void LogFileLoop(string path, BlockingCollection<string> queue)
    {
        try
        {
            using var writer = new StreamWriter(path, append: true) { AutoFlush = false };
            foreach (var line in queue.GetConsumingEnumerable())
            {
                writer.WriteLine(line);
                while (queue.TryTake(out var more))
                {
                    writer.WriteLine(more);
                }

                writer.Flush();
            }
        }
        catch (Exception)
        {
            // 磁盘只读/无权限：放弃落盘，内存日志照常
        }
    }

    private void StopLogFile()
    {
        try
        {
            _logFileQueue?.CompleteAdding();
        }
        catch (Exception)
        {
            // 忽略
        }

        _logFileThread?.Join(TimeSpan.FromSeconds(2));
        _logFileQueue = null;
        _logFileThread = null;
    }
}

public sealed class EchoLinkOptions
{
    public string? CaptureDeviceId { get; set; }

    public string CaptureDeviceName { get; set; } = "系统默认输出";

    public CaptureEngineMode CaptureMode { get; set; } = CaptureEngineMode.Auto;

    /// <summary>是否让保活渲染流去请求最小引擎周期（路径 B）。</summary>
    public bool PreferSmallPeriodKeepAlive { get; set; } = true;

    public bool EnableKeepAlive { get; set; } = true;

    public int ReportPort { get; set; } = PacketFormat.DefaultReportPort;

    public int AudioPort { get; set; } = PacketFormat.DefaultAudioPort;

    public bool AutoDiscoverTarget { get; set; } = true;

    public bool WirelessMode { get; set; }

    public string? ManualTargetAddress { get; set; }

    public int ProbeTimeoutMs { get; set; } = 1200;

    public string? WavDumpPath { get; set; }

    /// <summary>启用上行：把手机麦克风播放到本机一个录音端点（虚拟麦克风）。</summary>
    public bool EnableMic { get; set; }

    /// <summary>上行渲染目标端点 ID（通常是 VB-Cable 的 CABLE Input）。</summary>
    public string? MicDeviceId { get; set; }

    public string MicDeviceName { get; set; } = "（未选择虚拟麦克风）";
}
