using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.InteropServices;

namespace EchoLink.Core.Audio;

/// <summary>设备混音格式 ↔ 交错立体声 float。声道矩阵只在打开设备时构建。</summary>
public static class SampleConverter
{
    /// <summary>转换缓冲中可用的完整帧，返回实际写入的帧数。</summary>
    public static int ToStereoFloat(DeviceFormat format, ReadOnlySpan<byte> source, int frames, Span<float> destination)
    {
        if (format.Encoding == SampleEncoding.Unsupported || frames <= 0)
        {
            return 0;
        }

        frames = Math.Min(frames, Math.Min(source.Length / format.BlockAlign, destination.Length / 2));
        if (format.Encoding == SampleEncoding.Float32 && format.IsStereo)
        {
            var floats = MemoryMarshal.Cast<byte, float>(source[..(frames * 8)]);
            for (var i = 0; i < floats.Length; i++)
            {
                // 防止单个 NaN/Inf 污染整个重采样窗口和电平表；有限值保留浮点余量。
                destination[i] = FiniteOrZero(floats[i]);
            }

            return frames;
        }

        if (format.Encoding == SampleEncoding.Pcm16 && format.IsStereo)
        {
            var pcm = MemoryMarshal.Cast<byte, short>(source[..(frames * 4)]);
            for (var i = 0; i < pcm.Length; i++)
            {
                destination[i] = pcm[i] / 32768f;
            }

            return frames;
        }

        var bytesPerSample = format.BitsPerSample / 8;
        var matrix = format.Downmix;
        for (var i = 0; i < frames; i++)
        {
            var offset = i * format.BlockAlign;
            float left, right;
            if (format.Channels <= 2)
            {
                left = ReadSample(format, source, offset);
                right = format.IsStereo ? ReadSample(format, source, offset + bytesPerSample) : left;
            }
            else
            {
                left = right = 0;
                foreach (var (l, r) in matrix)
                {
                    var sample = ReadSample(format, source, offset);
                    left += sample * l;
                    right += sample * r;
                    offset += bytesPerSample;
                }
            }

            destination[i * 2] = Math.Clamp(left, -1f, 1f);
            destination[i * 2 + 1] = Math.Clamp(right, -1f, 1f);
        }

        return frames;
    }

    /// <summary>诊断音写到前置左右声道，单声道取平均，其他声道不重复放大。</summary>
    public static int FromStereoFloat(DeviceFormat format, ReadOnlySpan<float> source, int frames, Span<byte> destination)
    {
        if (format.Encoding == SampleEncoding.Unsupported || frames <= 0 || frames > source.Length / 2
            || frames > destination.Length / format.BlockAlign)
        {
            return 0;
        }

        if (format.Channels > 2)
        {
            destination[..(frames * format.BlockAlign)].Fill(SilenceByte(format));
        }

        for (var i = 0; i < frames; i++)
        {
            var frame = destination[(i * format.BlockAlign)..];
            var left = FiniteOrZero(source[i * 2]);
            var right = FiniteOrZero(source[i * 2 + 1]);
            if (format.Channels == 1)
            {
                WriteSample(format, frame, (left + right) * 0.5f);
            }
            else
            {
                WriteSample(format, frame, left);
                WriteSample(format, frame[(format.BitsPerSample / 8)..], right);
            }
        }

        return frames;
    }

    internal static byte SilenceByte(DeviceFormat format) => format.Encoding == SampleEncoding.Pcm8 ? (byte)128 : (byte)0;

    private static float FiniteOrZero(float value) => float.IsFinite(value) ? value : 0f;

    // 解码除以 32768；反向使用相同标度并舍入，避免所有非零 PCM16 样本都损失 1 LSB。
    internal static short ToPcm16(float value)
        => (short)Math.Clamp(MathF.Round(FiniteOrZero(value) * 32768f), short.MinValue, short.MaxValue);

    private static void WriteSample(DeviceFormat format, Span<byte> output, float value)
    {
        if (format.Encoding == SampleEncoding.Float32)
        {
            BinaryPrimitives.WriteSingleLittleEndian(output, value);
            return;
        }

        // WAVEFORMATEXTENSIBLE: 有效位在容器内左对齐（含 24-in-32）。
        var scale = 1L << (format.ValidBits - 1);
        var pcm = (int)Math.Clamp(Math.Round((double)value * scale), -scale, scale - 1)
                  << (format.BitsPerSample - format.ValidBits);
        switch (format.Encoding)
        {
            case SampleEncoding.Pcm8:
                output[0] = (byte)(pcm + 128);
                break;
            case SampleEncoding.Pcm16:
                BinaryPrimitives.WriteInt16LittleEndian(output, (short)pcm);
                break;
            case SampleEncoding.Pcm24:
                output[0] = (byte)pcm;
                output[1] = (byte)(pcm >> 8);
                output[2] = (byte)(pcm >> 16);
                break;
            case SampleEncoding.Pcm32:
                BinaryPrimitives.WriteInt32LittleEndian(output, pcm);
                break;
        }
    }

    private static float ReadSample(DeviceFormat format, ReadOnlySpan<byte> source, int offset) => format.Encoding switch
    {
        SampleEncoding.Pcm8 => (source[offset] - 128) / 128f,
        SampleEncoding.Pcm16 => BitConverter.ToInt16(source.Slice(offset, 2)) / 32768f,
        SampleEncoding.Pcm24 => ((source[offset] | (source[offset + 1] << 8) | (source[offset + 2] << 16)) << 8) / 2147483648f,
        SampleEncoding.Pcm32 => BitConverter.ToInt32(source.Slice(offset, 4)) / 2147483648f,
        SampleEncoding.Float32 => FiniteOrZero(BitConverter.ToSingle(source.Slice(offset, 4))),
        _ => 0f,
    };

    /// <summary>WAVE 按扬声器位升序排列。沿用原有 -3 dB 折叠和丢弃 LFE 的策略。</summary>
    internal static (float Left, float Right)[] BuildDownmix(int channels, uint mask)
    {
        if (BitOperations.PopCount(mask) != channels || (mask & ~0x3ffffu) != 0)
        {
            // 无掩码或驱动报告的位数不符：沿用传统声道顺序，不猜测 7.1 之后的布局。
            mask = channels switch
            {
                3 => 0x007, // FL FR FC
                4 => 0x033, // quad
                5 => 0x037, // 5.0
                6 => 0x03f, // 5.1
                7 => 0x70f, // 6.1 (BC SL SR)
                _ => 0x63f, // 7.1
            };
        }

        const float fold = 0.70710678f;
        var matrix = new (float, float)[BitOperations.PopCount(mask)];
        for (var i = 0; mask != 0; i++, mask &= mask - 1)
        {
            matrix[i] = BitOperations.TrailingZeroCount(mask) switch
            {
                0 => (1f, 0f),                    // FL
                1 => (0f, 1f),                    // FR
                3 => (0f, 0f),                    // LFE
                4 or 6 or 9 or 12 or 15 => (fold, 0f),  // BL FLC SL TFL TBL
                5 or 7 or 10 or 14 or 17 => (0f, fold), // BR FRC SR TFR TBR
                _ => (fold, fold),                // FC BC TC TFC TBC
            };
        }

        return matrix;
    }
}
