using System.Runtime.InteropServices;

namespace EchoLink.Core.Wasapi;

/// <summary>把当前线程提升到 MMCSS "Pro Audio" 实时优先级，并缩短系统定时器分辨率。</summary>
internal sealed class RealtimeScope : IDisposable
{
    private readonly IntPtr _mmcssHandle;
    private readonly uint _timerPeriod;

    private RealtimeScope(IntPtr handle, uint timerPeriod)
    {
        _mmcssHandle = handle;
        _timerPeriod = timerPeriod;
    }

    public bool MmcssEnabled => _mmcssHandle != IntPtr.Zero;

    public static RealtimeScope EnterProAudio()
    {
        var handle = IntPtr.Zero;
        var taskIndex = 0u;
        try
        {
            handle = AvSetMmThreadCharacteristicsW("Pro Audio", out taskIndex);
        }
        catch (DllNotFoundException)
        {
        }
        catch (EntryPointNotFoundException)
        {
        }

        uint period = 0;
        try
        {
            period = timeBeginPeriod(1);
        }
        catch (DllNotFoundException)
        {
        }

        return new RealtimeScope(handle, period);
    }

    public void Dispose()
    {
        if (_mmcssHandle != IntPtr.Zero)
        {
            AvRevertMmThreadCharacteristics(_mmcssHandle);
        }

        if (_timerPeriod == 0)
        {
            timeEndPeriod(1);
        }
    }

    [DllImport("avrt.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr AvSetMmThreadCharacteristicsW(string taskName, out uint taskIndex);

    [DllImport("avrt.dll", SetLastError = true)]
    private static extern bool AvRevertMmThreadCharacteristics(IntPtr taskHandle);

    [DllImport("winmm.dll", EntryPoint = "timeBeginPeriod")]
    private static extern uint timeBeginPeriod(uint period);

    [DllImport("winmm.dll", EntryPoint = "timeEndPeriod")]
    private static extern uint timeEndPeriod(uint period);
}

/// <summary>Win32 自动重置事件。</summary>
internal sealed class WaitableEvent : IDisposable
{
    private const uint EventAllAccess = 0x1F0003;
    private const uint WaitObject0 = 0;
    private const uint WaitTimeout = 258;

    public WaitableEvent(string? name = null, bool manualReset = false)
    {
        Handle = CreateEventExW(IntPtr.Zero, name, manualReset ? 1u : 0u, EventAllAccess);
        if (Handle == IntPtr.Zero)
        {
            throw new InvalidOperationException("CreateEventEx failed: " + Marshal.GetLastWin32Error());
        }
    }

    public IntPtr Handle { get; private set; }

    public bool Wait(int milliseconds)
    {
        var result = WaitForSingleObject(Handle, (uint)milliseconds);
        return result is WaitObject0 or 0x80 /*WAIT_ABANDONED*/;
    }

    public void Set() => SetEvent(Handle);

    public void Dispose()
    {
        if (Handle != IntPtr.Zero)
        {
            CloseHandle(Handle);
            Handle = IntPtr.Zero;
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateEventExW(IntPtr attributes, string? name, uint flags, uint desiredAccess);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetEvent(IntPtr handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);
}

internal static class Com
{
    public const int CoinitMultithreaded = 0x0;

    [DllImport("ole32.dll")]
    public static extern int CoInitializeEx(IntPtr reserved, int coinit);

    [DllImport("ole32.dll")]
    public static extern void CoUninitialize();

    [DllImport("ole32.dll")]
    public static extern void CoTaskMemFree(IntPtr pv);

    public static IMMDeviceEnumerator CreateDeviceEnumerator()
    {
        var type = Type.GetTypeFromCLSID(AudioClientFlags.ClsidMmDeviceEnumerator, throwOnError: true)!;
        return (IMMDeviceEnumerator)Activator.CreateInstance(type)!;
    }

    /// <summary>取渲染端点；<paramref name="deviceId"/> 为空时取系统默认输出。</summary>
    /// <remarks>
    /// 用户报过错：「打开渲染端点失败: 0x80070490」。
    /// 0x80070490 = ERROR_NOT_FOUND，表示**这个端点 ID 已经解析不到设备**了——
    /// 最常见的是上次选中的耳机/HDMI 被拔掉、被停用，或驱动换掉了。
    ///
    /// 这种事不该直接把用户挡回去，所以：
    /// 1. 指定设备找不到 → 自动退回系统默认输出，并把原因写进日志；
    /// 2. 连默认输出都找不到 → 说明系统里根本没有可用播放设备，给出可操作的提示；
    /// 3. 错误信息里说明是「哪条路径」失败的，不再只给一个光秃秃的 HRESULT。
    /// </remarks>
    public static IMMDevice OpenRenderDevice(
        IMMDeviceEnumerator enumerator,
        string? deviceId,
        string? deviceName = null,
        Action<string>? log = null,
        bool allowDefault = true)
    {
        const int ErrorNotFound = unchecked((int)0x80070490);

        if (!string.IsNullOrWhiteSpace(deviceId))
        {
            var hr = enumerator.GetDevice(deviceId, out var device);
            if (hr == 0 && device is not null)
            {
                return device;
            }

            var label = string.IsNullOrWhiteSpace(deviceName) ? "指定的输出设备" : $"输出设备「{deviceName}」";

            if (!allowDefault)
            {
                throw new WasapiException($"虚拟麦克风的{label}不可用，请重新选择（不会改用系统扬声器）", hr);
            }

            if (hr == ErrorNotFound)
            {
                // 设备没了，退回系统默认，别让用户卡在启动失败上
                var hrDefault = enumerator.GetDefaultAudioEndpoint(EDataFlow.Render, ERole.Multimedia, out device);
                if (hrDefault == 0 && device is not null)
                {
                    log?.Invoke($"{label}已不存在（可能被拔出、停用或驱动被卸载），已自动改用系统默认输出");
                    return device;
                }

                if (hrDefault == ErrorNotFound)
                {
                    throw new WasapiException(
                        $"{label}已不存在，且系统里也没有可用的默认播放设备。" +
                        "请到「声音设置」确认至少有一个输出设备处于启用状态",
                        hr);
                }

                throw new WasapiException($"{label}已不存在，改用系统默认输出也失败", hrDefault);
            }

            throw new WasapiException($"打开{label}失败", hr);
        }

        if (!allowDefault)
        {
            throw new WasapiException("未选择虚拟麦克风，请先选择虚拟声卡的播放端点", ErrorNotFound);
        }

        var hrDef = enumerator.GetDefaultAudioEndpoint(EDataFlow.Render, ERole.Multimedia, out var defaultDevice);
        if (hrDef == 0 && defaultDevice is not null)
        {
            return defaultDevice;
        }

        if (hrDef == ErrorNotFound)
        {
            throw new WasapiException(
                "系统里没有找到可用的播放设备。" +
                "请到「声音设置」确认输出设备没有被全部停用、HDMI/耳机线已接好",
                hrDef);
        }

        throw new WasapiException("打开系统默认输出失败", hrDef);
    }

    public static object Activate(IMMDevice device, Guid iid)
    {
        var hr = device.Activate(ref iid, AudioClientFlags.ClsCtxAll, IntPtr.Zero, out var activated);
        if (hr != 0 || activated is null)
        {
            // 错误码由 WasapiException 统一追加，这里不再重复拼一遍
            throw new WasapiException("激活音频接口失败（设备可能已被禁用或驱动异常）", hr);
        }

        return activated;
    }
}

public sealed class WasapiException : Exception
{
    public WasapiException(string message, int hresult)
        : base($"{message} [HRESULT {AudioClientFlags.FormatHResult(hresult)}]")
    {
        HResult = hresult;
    }
}
