using System.Runtime.InteropServices;
using EchoLink.Core.Audio;
using EchoLink.Core.Protocol;
using Xunit;

namespace EchoLink.Core.Tests;

public sealed class AudioConversionTests
{
    // Real WAVEFORMATEXTENSIBLE layout; use the same parser as GetMixFormat.
    internal static unsafe DeviceFormat Format(int channels, int bits = 32, bool floating = true,
        uint mask = 0, int rate = 48000, int? align = null, int? validBits = null)
    {
        Span<byte> bytes = stackalloc byte[40];
        bytes.Clear();
        BitConverter.TryWriteBytes(bytes, (ushort)0xfffe);
        BitConverter.TryWriteBytes(bytes[2..], (ushort)channels);
        BitConverter.TryWriteBytes(bytes[4..], rate);
        BitConverter.TryWriteBytes(bytes[12..], (ushort)(align ?? channels * bits / 8));
        BitConverter.TryWriteBytes(bytes[14..], (ushort)bits);
        BitConverter.TryWriteBytes(bytes[16..], (ushort)22);
        BitConverter.TryWriteBytes(bytes[18..], (ushort)(validBits ?? bits));
        BitConverter.TryWriteBytes(bytes[20..], mask);
        var subtype = floating ? "00000003" : "00000001";
        new Guid(subtype + "-0000-0010-8000-00aa00389b71").TryWriteBytes(bytes[24..]);
        fixed (byte* p = bytes)
        {
            return DeviceFormat.FromPointer((IntPtr)p);
        }
    }

    [Theory]
    [InlineData(3, 0x0b, 2, 0, 0)] // 2.1: LFE is not a center speaker
    [InlineData(4, 0x107, 2, 1, 1)] // surround: FC
    [InlineData(4, 0x107, 3, 1, 1)] // surround: BC
    [InlineData(6, 0x3f, 3, 0, 0)] // 5.1: LFE
    [InlineData(6, 0x60f, 4, 1, 0)] // 5.1 side: SL
    [InlineData(8, 0x63f, 7, 0, 1)] // 7.1: SR
    [InlineData(10, 0x563f, 8, 1, 0)] // 7.1.2: TFL
    [InlineData(4, 0, 2, 1, 0)] // unspecified: quad
    [InlineData(6, 3, 2, 1, 1)] // incomplete mask: conventional 5.1
    public void DownmixRoutesBySpeakerPosition(int channels, uint mask, int index, int left, int right)
    {
        var input = new float[channels];
        input[index] = 1f;
        var stereo = new float[2];
        Assert.Equal(1, SampleConverter.ToStereoFloat(Format(channels, mask: mask),
            MemoryMarshal.AsBytes(input.AsSpan()), 1, stereo));
        Assert.Equal(left * MathF.Sqrt(0.5f), stereo[0], 6);
        Assert.Equal(right * MathF.Sqrt(0.5f), stereo[1], 6);
    }

    [Theory]
    [InlineData(1, 32, true)]
    [InlineData(2, 8, false)]
    [InlineData(2, 24, false)]
    [InlineData(6, 16, false)]
    [InlineData(8, 32, true)]
    [InlineData(8, 32, false)]
    public void DiagnosticOutputUsesOnlyFrontChannelsAndWritesSilence(int channels, int bits, bool floating)
    {
        var format = Format(channels, bits, floating);
        float[] input = [0.75f, -0.25f, 0, 0];
        var bytes = new byte[format.BlockAlign * 2];
        Array.Fill(bytes, (byte)0xff);
        Assert.Equal(2, SampleConverter.FromStereoFloat(format, input, 2, bytes));
        var stereo = new float[4];
        Assert.Equal(2, SampleConverter.ToStereoFloat(format, bytes, 2, stereo));
        Assert.Equal(channels == 1 ? 0.25f : 0.75f, stereo[0], 5);
        Assert.Equal(channels == 1 ? 0.25f : -0.25f, stereo[1], 5);
        Assert.All(bytes.Skip(Math.Min(channels, 2) * bits / 8), b => Assert.Equal(bits == 8 ? 128 : 0, b));
    }

    [Fact]
    public void Pcm24In32IsLeftAligned()
    {
        var format = Format(2, 32, false, validBits: 24);
        var bytes = new byte[8];
        Assert.Equal(1, SampleConverter.FromStereoFloat(format, [0.3f, -0.3f], 1, bytes));
        Assert.Equal(0, bytes[0]);
        Assert.Equal(0, bytes[4]);
    }

    [Fact]
    public void BadFormatOrShortDataCannotReadPastFrame()
    {
        Assert.Equal(SampleEncoding.Unsupported, Format(2, align: 4).Encoding);
        Assert.Equal(SampleEncoding.Unsupported, Format(2, rate: 0).Encoding);
        Assert.Equal(SampleEncoding.Unsupported, Format(0).Encoding);
        var format = Format(2);
        Assert.Equal(0, SampleConverter.ToStereoFloat(format, new byte[7], int.MaxValue, new float[2]));
        Assert.Equal(0, SampleConverter.FromStereoFloat(format, [1], 1, new byte[8]));
    }

    [Fact]
    public void InvalidFloatsCannotContaminateNeighbours()
    {
        float[] input = [float.NaN, 0.125f, float.PositiveInfinity, float.NegativeInfinity];
        var stereo = new float[4];
        SampleConverter.ToStereoFloat(Format(2), MemoryMarshal.AsBytes(input.AsSpan()), 2, stereo);
        Assert.Equal(new float[] { 0, 0.125f, 0, 0 }, stereo);
    }

    [Fact]
    public void Pcm16CaptureToVariablePacketsIsBitExact()
    {
        var input = Enumerable.Range(short.MinValue, 65536).Select(i => (short)i).ToArray();
        var floatSamples = new float[input.Length];
        var frames = SampleConverter.ToStereoFloat(Format(2, 16, false),
            MemoryMarshal.AsBytes(input.AsSpan()), input.Length / 2, floatSamples);
        var sink = new Sink();
        var packetizer = new Packetizer(sink, sample => (uint)sample);
        packetizer.Push(floatSamples, frames);
        packetizer.Flush();
        Assert.Equal((ulong)frames, packetizer.NextSampleCount);
        Assert.Equal(input, sink.Samples);
    }

    private sealed class Sink : IPacketSink
    {
        public readonly List<short> Samples = [];
        private uint _nextSequence;

        public void Send(ReadOnlySpan<byte> packet, uint sequence, ulong sampleCount)
        {
            Assert.True(AudioPacketHeader.TryRead(packet, out var header));
            Assert.Equal(_nextSequence++, header.Sequence);
            Assert.Equal((ulong)Samples.Count / 2, header.SampleCount);
            Assert.Equal((uint)header.SampleCount, header.TimestampMicros);
            Assert.False(header.IsUplink);
            Assert.InRange(packet.Length, PacketFormat.HeaderBytes + PacketFormat.BytesPerFrame, PacketFormat.PacketBytes);
            Samples.AddRange(MemoryMarshal.Cast<byte, short>(packet[PacketFormat.PayloadOffset..]).ToArray());
        }
    }
}
