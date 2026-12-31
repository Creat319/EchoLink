using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using EchoLink.Core.Protocol;
using EchoLink.Core.Transport;
using Xunit;

namespace EchoLink.Core.Tests;

public class ReceiverRouteTests
{
    private static readonly DiscoveredPhone Wifi = new(IPAddress.Parse("192.168.1.15"), "Phone", "局域网");
    private static readonly DiscoveredPhone Usb = new(IPAddress.Parse("192.168.42.129"), "Tablet", "局域网");
    private static readonly TargetCandidate Router = new("Wi-Fi", "Wireless NDIS", null, IPAddress.Parse("192.168.1.1"), 15, "");
    private static readonly TargetCandidate Tether = new("Ethernet", "Remote NDIS", null, Usb.Address, 95, "");

    [Fact]
    public void OnlyRespondingPhonesCanBeSelected()
    {
        Assert.Null(LanDiscovery.SelectReceiver([], [Router, Tether]));
        Assert.Equal(Wifi, LanDiscovery.SelectReceiver([Wifi], [Router, Tether]));
        Assert.Equal(Usb.Address, LanDiscovery.SelectReceiver([Wifi, Usb], [Router, Tether])?.Address);
    }

    [Fact]
    public void MultiplePhonesWithoutUniqueUsbNeedExplicitSelection()
    {
        Assert.Null(LanDiscovery.SelectReceiver([Wifi, Usb], [Router with { Gateway = Wifi.Address }]));
        Assert.Null(LanDiscovery.SelectReceiver([Wifi, Usb], [Tether, Tether with { Gateway = Wifi.Address }]));
    }

    [Fact]
    public async Task FeedbackIsAcceptedOnlyFromSelectedAudioEndpoint()
    {
        using var receiver = new UdpAudioTransport(0);
        using var other = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var selected = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var destination = new IPEndPoint(IPAddress.Loopback, receiver.BindPort);
        receiver.Remote = (IPEndPoint)selected.Client.LocalEndPoint!;
        var first = new TaskCompletionSource<uint>(TaskCreationOptions.RunContinuationsAsynchronously);
        receiver.ReportReceived += (report, _) => first.TrySetResult(report.ReportSeq);
        byte[] packet = new byte[PhoneReport.Size];
        BinaryPrimitives.WriteUInt32LittleEndian(packet, PhoneReport.Magic);
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(4), PhoneReport.CurrentVersion);
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(6), PhoneReport.TypeStatus);
        await other.SendAsync(packet, destination);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(8), 17);
        await selected.SendAsync(packet, destination);
        Assert.Equal(17u, await first.Task.WaitAsync(TimeSpan.FromSeconds(3)));
    }
}
