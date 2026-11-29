using System;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace AudioSplitter;

/// <summary>
/// Thread-safe float ring buffer acting as a pull-driven ISampleProvider with:
/// - Jitter cushion pre-buffering (prevents startup and Bluetooth micro-underruns)
/// - Smooth 5ms fade-in on start/resume (prevents clicks)
/// - Gradual single-frame clock-drift nudging (keeps BT &amp; HDMI aligned without dropping packets)
/// </summary>
internal sealed class JitterRingSampleProvider : ISampleProvider
{
    private readonly float[] _ring;
    private readonly int _capacitySamples; // stereo floats (frames * 2)
    private readonly int _targetSamples;
    private readonly int _primeSamples;
    private readonly int _highWaterSamples;
    private readonly int _lowWaterSamples;
    private readonly int _fadeFrames;
    private readonly object _lock = new();

    private int _writePos;
    private int _readPos;
    private int _bufferedSamples;
    private bool _primed;
    private int _fadeRemaining;
    private int _driftStepCounter;
    private float _lastL;
    private float _lastR;

    public WaveFormat WaveFormat { get; }

    public double BufferedMs
    {
        get
        {
            lock (_lock)
            {
                return (_bufferedSamples / 2.0) * 1000.0 / WaveFormat.SampleRate;
            }
        }
    }

    public JitterRingSampleProvider(int sampleRate, int targetBufferMs = 65)
    {
        WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, 2);

        // 1.2s capacity gives massive headroom against Bluetooth bursts
        _capacitySamples = ((sampleRate * 1200) / 1000) * 2;
        _ring = new float[_capacitySamples];

        _targetSamples = ((sampleRate * targetBufferMs) / 1000) * 2;
        _primeSamples = ((sampleRate * Math.Max(35, targetBufferMs - 15)) / 1000) * 2;
        _highWaterSamples = ((sampleRate * (targetBufferMs + 75)) / 1000) * 2;
        _lowWaterSamples = ((sampleRate * Math.Max(15, targetBufferMs - 40)) / 1000) * 2;
        _fadeFrames = Math.Max(1, (sampleRate * 5) / 1000);
    }

    public void Write(float[] samples, int count)
    {
        if (count <= 0) return;

        lock (_lock)
        {
            // Safety cap if consumer stalled completely: advance read pointer to keep within 400ms
            int hardCap = ((WaveFormat.SampleRate * 400) / 1000) * 2;
            if (_bufferedSamples + count > hardCap)
            {
                int drop = (_bufferedSamples + count) - _targetSamples;
                // Keep frame alignment (even float count)
                drop &= ~1;
                drop = Math.Min(drop, _bufferedSamples);
                _readPos = (_readPos + drop) % _capacitySamples;
                _bufferedSamples -= drop;
            }

            for (int i = 0; i < count; i++)
            {
                _ring[_writePos] = samples[i];
                _writePos++;
                if (_writePos >= _capacitySamples)
                {
                    _writePos = 0;
                }
            }

            _bufferedSamples += count;
        }
    }

    public int Read(float[] buffer, int offset, int count)
    {
        lock (_lock)
        {
            if (!_primed)
            {
                if (_bufferedSamples < _primeSamples)
                {
                    Array.Clear(buffer, offset, count);
                    return count;
                }

                _primed = true;
                _fadeRemaining = _fadeFrames;
            }

            int outIdx = offset;
            int endIdx = offset + count;

            while (outIdx + 1 < endIdx)
            {
                if (_bufferedSamples < 2)
                {
                    // Buffer drained (audio paused): decay smoothly toward 0 and wait for next prime
                    _lastL *= 0.85f;
                    _lastR *= 0.85f;
                    buffer[outIdx++] = _lastL;
                    buffer[outIdx++] = _lastR;
                    _primed = false;
                    continue;
                }

                float l = _ring[_readPos];
                _readPos = (_readPos + 1) % _capacitySamples;
                float r = _ring[_readPos];
                _readPos = (_readPos + 1) % _capacitySamples;
                _bufferedSamples -= 2;

                // Gentle clock-drift control: nudge by 1 stereo frame every 160 frames (~0.6% rate)
                // when buffer drifts outside target window—no packet drops, no stutters.
                _driftStepCounter++;
                if (_driftStepCounter >= 160)
                {
                    _driftStepCounter = 0;
                    if (_bufferedSamples > _highWaterSamples && _bufferedSamples >= 2)
                    {
                        // Skip 1 frame to gently catch up
                        _readPos = (_readPos + 2) % _capacitySamples;
                        _bufferedSamples -= 2;
                    }
                    else if (_bufferedSamples < _lowWaterSamples)
                    {
                        // Repeat 1 frame to gently let capture fill back up
                        if (outIdx + 3 < endIdx)
                        {
                            buffer[outIdx++] = l;
                            buffer[outIdx++] = r;
                        }
                    }
                }

                if (_fadeRemaining > 0)
                {
                    float gain = 1.0f - ((float)_fadeRemaining / _fadeFrames);
                    l *= gain;
                    r *= gain;
                    _fadeRemaining--;
                }

                _lastL = l;
                _lastR = r;
                buffer[outIdx++] = l;
                buffer[outIdx++] = r;
            }

            while (outIdx < endIdx)
            {
                buffer[outIdx++] = 0f;
            }

            return count;
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            Array.Clear(_ring, 0, _ring.Length);
            _writePos = 0;
            _readPos = 0;
            _bufferedSamples = 0;
            _primed = false;
            _fadeRemaining = 0;
            _lastL = 0f;
            _lastR = 0f;
        }
    }
}

/// <summary>
/// Manages one WASAPI output device (either Front Bluetooth or Rear HDMI) with
/// automatic channel capability detection (Stereo vs. Mono), per-channel delay compensation,
/// jitter-buffered playback, automatic sample-rate resampling, and smooth drift control.
/// </summary>
public sealed class DelayedOutputBranch : IDisposable
{
    private readonly MMDevice _device;
    private readonly WasapiOut _wasapiOut;
    private readonly JitterRingSampleProvider _ringProvider;
    private readonly StereoDelayLine _delayLine;
    private readonly float[] _delayedScratch;

    public string Name { get; }
    public int CaptureSampleRate { get; }
    public int DeviceSampleRate { get; }
    public int DeviceChannels { get; }
    public bool IsMono { get; set; }
    public string AutoLayoutReason { get; }

    public int DelayMs
    {
        get => _delayLine.DelayMs;
        set => _delayLine.DelayMs = value;
    }

    public float Gain { get; set; }
    public bool HasDelayTail => _delayLine.HasTail;
    public double BufferedMs => _ringProvider.BufferedMs;

    public DelayedOutputBranch(
        MMDevice device,
        int captureSampleRate,
        int initialDelayMs,
        float initialGain,
        bool? monoOverride = null,
        int wasapiLatencyMs = 90,
        int targetJitterMs = 65)
    {
        _device = device;
        Name = device.FriendlyName;
        CaptureSampleRate = captureSampleRate;
        DeviceSampleRate = device.AudioClient.MixFormat.SampleRate;
        DeviceChannels = device.AudioClient.MixFormat.Channels;
        Gain = initialGain;

        (bool autoMono, string reason) = DetectMonoCapability(device);
        AutoLayoutReason = reason;
        IsMono = monoOverride ?? autoMono;

        _delayLine = new StereoDelayLine(captureSampleRate, maxDelayMs: 1500, initialDelayMs: initialDelayMs);
        _delayedScratch = new float[captureSampleRate * 2];

        _ringProvider = new JitterRingSampleProvider(captureSampleRate, targetJitterMs);

        ISampleProvider pipeline = _ringProvider;
        if (DeviceSampleRate != captureSampleRate)
        {
            pipeline = new WdlResamplingSampleProvider(pipeline, DeviceSampleRate);
        }

        if (DeviceChannels == 1)
        {
            pipeline = new StereoToMonoSampleProvider(pipeline)
            {
                LeftVolume = 0.5f,
                RightVolume = 0.5f
            };
        }

        _wasapiOut = new WasapiOut(_device, AudioClientShareMode.Shared, true, wasapiLatencyMs);
        _wasapiOut.Init(new SampleToWaveProvider(pipeline));
        _wasapiOut.Volume = 1.0f;
    }

    public static (bool IsMono, string Reason) DetectMonoCapability(MMDevice device)
    {
        int hwChannels = device.AudioClient.MixFormat.Channels;
        if (hwChannels <= 1)
        {
            return (true, $"Auto: {hwChannels}ch endpoint");
        }

        string name = device.FriendlyName;
        if (name.Contains("Lumio", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Arc 5", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Projector", StringComparison.OrdinalIgnoreCase)
            || name.Contains("JBL Go", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Mono", StringComparison.OrdinalIgnoreCase))
        {
            return (true, $"Auto: single-speaker ({hwChannels}ch link)");
        }

        return (false, $"Auto: {hwChannels}ch stereo");
    }

    public void Start() => _wasapiOut.Play();

    public void PushStereoSamples(float[] stereoSamples, int sampleCount, bool isSilentInput = false)
    {
        if (sampleCount <= 0)
        {
            return;
        }

        _delayLine.Process(stereoSamples, _delayedScratch, sampleCount, isSilentInput);
        _ringProvider.Write(_delayedScratch, sampleCount);
    }

    public void Dispose()
    {
        _wasapiOut.Stop();
        _wasapiOut.Dispose();
        _ringProvider.Clear();
        _delayLine.Clear();
    }
}
