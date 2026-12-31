namespace EchoLink.Core.Audio;

/// <summary>每次开流使用独立的滤波历史。输出缓冲以目标采样率计算，生命周期到下次 Convert。</summary>
internal sealed class CaptureConverter
{
    private readonly DeviceFormat _format;
    private readonly StreamingResampler? _resampler;
    private float[] _stereo = [];
    private float[] _output = [];

    internal CaptureConverter(DeviceFormat format, int bufferFrames)
    {
        _format = format;
        if (format.NeedsResampling)
        {
            _resampler = new StreamingResampler(format.SampleRate);
        }

        EnsureCapacity(bufferFrames);
    }

    internal ReadOnlySpan<float> Convert(ReadOnlySpan<byte> data, int frames, bool silent)
    {
        if (frames <= 0) return [];
        if (frames > _stereo.Length / 2) EnsureCapacity(frames);
        if (silent)
        {
            // 即使缓冲为空也要推进重采样器，保留滤波器尾音及采样时钟。
            _stereo.AsSpan(0, frames * 2).Clear();
        }
        else
        {
            frames = SampleConverter.ToStereoFloat(_format, data, frames, _stereo);
        }

        if (_resampler is null) return _stereo.AsSpan(0, frames * 2);
        var produced = _resampler.Process(_stereo, frames, _output);
        return _output.AsSpan(0, produced * 2);
    }

    private void EnsureCapacity(int frames)
    {
        _stereo = new float[checked(frames * 2)];
        if (_resampler is not null)
        {
            _output = new float[checked(_resampler.EstimateMaxOutput(frames) * 2)];
        }
    }
}
