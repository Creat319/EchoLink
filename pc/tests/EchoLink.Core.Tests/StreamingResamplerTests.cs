using System;
using System.Collections.Generic;
using EchoLink.Core.Audio;
using Xunit;

namespace EchoLink.Core.Tests;

/// <summary>
/// 重采样器的质量回归。
///
/// 背景：2026-12 用户反馈"刺啦刺啦"。查出来是相位表只用 256 行、按 `(i+1) % 256`
/// 取插值端点，frac→1.0 时会拿 frac=0 的滤波器顶替（二者差一个抽头）。
/// 44.1k→48k、每块 10 ms 时，这个错误样本每块都落在同一位置，
/// 表现为每 10 ms 一次、幅度 0.27 的跳变 —— 听感是持续的 100 Hz 咔哒。
///
/// 这组测试锁住"相邻样本跳变不应超过正弦的理论斜率"这条性质。
/// </summary>
public sealed class StreamingResamplerTests
{
    private static (double snrDb, double maxJump, double peakError, int frames) Measure(int inRate)
    {
        const int OutRate = 48000;
        const double Freq = 1000.0;
        var chunk = inRate / 100;
        var total = inRate * 2;

        var resampler = new StreamingResampler(inRate, OutRate, 2);
        var input = new float[chunk * 2];
        var output = new float[chunk * 4];
        var producedList = new List<float>();

        double phase = 0;
        for (var block = 0; block < total / chunk; block++)
        {
            for (var i = 0; i < chunk; i++)
            {
                var v = (float)Math.Sin(phase);
                phase += 2 * Math.PI * Freq / inRate;
                input[i * 2] = v;
                input[i * 2 + 1] = v;
            }

            var n = resampler.Process(input, chunk, output);
            for (var i = 0; i < n * 2; i++)
            {
                producedList.Add(output[i]);
            }
        }

        var produced = producedList;
        var frames = produced.Count / 2;

        // 找群延迟后对齐比较
        var bestDelay = 0;
        var bestCorr = double.MinValue;
        for (var d = 0; d < 64; d++)
        {
            double corr = 0;
            for (var i = 0; i < 4000; i++)
            {
                var idx = 5000 + i + d;
                if (idx >= frames)
                {
                    break;
                }

                corr += produced[idx * 2] * Math.Sin(2 * Math.PI * Freq * (5000 + i) / OutRate);
            }

            if (corr > bestCorr)
            {
                bestCorr = corr;
                bestDelay = d;
            }
        }

        double err = 0, sig = 0, peak = 0;
        for (var i = 5000; i < frames - bestDelay; i++)
        {
            var ideal = Math.Sin(2 * Math.PI * Freq * i / OutRate);
            var diff = Math.Abs(produced[(i + bestDelay) * 2] - ideal);
            if (diff > peak)
            {
                peak = diff;
            }

            err += diff * diff;
            sig += ideal * ideal;
        }

        var maxJump = 0.0;
        for (var i = 5001; i < frames - bestDelay; i++)
        {
            var jump = Math.Abs(produced[(i + bestDelay) * 2] - produced[(i - 1 + bestDelay) * 2]);
            if (jump > maxJump)
            {
                maxJump = jump;
            }
        }

        var snr = 10 * Math.Log10(sig / Math.Max(err, 1e-30));
        return (snr, maxJump, peak, frames);
    }

    [Theory]
    [InlineData(44100)]
    [InlineData(48000)]
    [InlineData(96000)]
    public void NoDiscontinuityBetweenChunks(int inRate)
    {
        var limit = 2 * Math.PI * 1000.0 / 48000;   // 1 kHz 正弦每样本最大斜率
        var (snr, maxJump, _, _) = Measure(inRate);

        // 修复前 44.1k 是 0.2726（约两倍上限），会听成 100 Hz 咔哒
        Assert.True(
            maxJump <= limit * 1.02,
            $"{inRate}Hz：相邻样本最大跳变 {maxJump:F4} 超过理论上限 {limit:F4}（SNR {snr:F1} dB）");
    }

    [Theory]
    [InlineData(44100)]
    [InlineData(96000)]
    public void ResamplingKeepsHighSignalToNoise(int inRate)
    {
        var (snr, _, peak, _) = Measure(inRate);

        // 修复前 44.1k 只有 39 dB、峰值误差 0.14
        Assert.True(snr >= 70, $"{inRate}Hz：SNR 只有 {snr:F1} dB，低于 70 dB");
        Assert.True(peak <= 0.01, $"{inRate}Hz：峰值误差 {peak:F5} 过大");
    }
}
