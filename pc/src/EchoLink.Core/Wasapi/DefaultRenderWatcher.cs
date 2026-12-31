using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;

namespace EchoLink.Core.Wasapi;

/// <summary>
/// WASAPI 不会让已打开的环回流随默认端点切换。通知线程只更新目标，
/// 由引擎监控线程合并短时间内的多次切换，绝不在 COM 回调里停流或等锁。
/// </summary>
[ComVisible(true), ClassInterface(ClassInterfaceType.None)]
internal sealed class DefaultRenderWatcher : IMMNotificationClient
{
    private volatile string? _latestId;

    public void OnDefaultDeviceChanged(DataFlow flow, Role role, string deviceId)
    {
        if (flow == DataFlow.Render && role == Role.Multimedia)
        {
            _latestId = deviceId;
        }
    }

    internal bool NeedsReopen(string currentId)
    {
        var latest = _latestId;
        return !string.IsNullOrWhiteSpace(latest)
               && !string.Equals(currentId, latest, StringComparison.OrdinalIgnoreCase);
    }

    public void OnDeviceStateChanged(string deviceId, DeviceState newState) { }
    public void OnDeviceAdded(string deviceId) { }
    public void OnDeviceRemoved(string deviceId) { }
    public void OnPropertyValueChanged(string deviceId, NAudio.CoreAudioApi.PropertyKey key) { }
}
