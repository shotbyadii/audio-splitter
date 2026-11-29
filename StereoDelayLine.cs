using System;

namespace AudioSplitter;

/// <summary>
/// Lock-free-friendly circular ring buffer for stereo interleaved float samples
/// with dynamic millisecond delay adjustment and zero runtime allocations.
/// </summary>
public sealed class StereoDelayLine
{
    private readonly float[] _buffer;
    private readonly int _capacitySamples; // total float elements (frames * 2)
    private readonly int _sampleRate;
    private readonly object _lock = new();

    private int _writeIndex;
    private int _delayMs;
    private int _activeSamplesRemaining;

    public int MaxDelayMs { get; }

    public int DelayMs
    {
        get { lock (_lock) return _delayMs; }
        set
        {
            lock (_lock)
            {
                _delayMs = Math.Clamp(value, 0, MaxDelayMs);
            }
        }
    }

    /// <summary>
    /// Returns true while non-zero audio may still be buffered inside the delay tail.
    /// </summary>
    public bool HasTail
    {
        get { lock (_lock) return _activeSamplesRemaining > 0; }
    }

    public StereoDelayLine(int sampleRate, int maxDelayMs = 1500, int initialDelayMs = 0)
    {
        _sampleRate = sampleRate;
        MaxDelayMs = maxDelayMs;
        // Add small safety margin beyond maxDelayMs
        _capacitySamples = ((sampleRate * (maxDelayMs + 100)) / 1000) * 2;
        _buffer = new float[_capacitySamples];
        _delayMs = Math.Clamp(initialDelayMs, 0, maxDelayMs);
    }

    /// <summary>
    /// Writes stereo interleaved samples and reads the delayed output into <paramref name="output"/>.
    /// <paramref name="input"/> and <paramref name="output"/> may reference the same array.
    /// </summary>
    public void Process(float[] input, float[] output, int sampleCount, bool isSilentInput = false)
    {
        lock (_lock)
        {
            int delaySamples = ((_sampleRate * _delayMs) / 1000) * 2;
            if (delaySamples >= _capacitySamples)
            {
                delaySamples = _capacitySamples - 2;
            }

            if (!isSilentInput)
            {
                _activeSamplesRemaining = delaySamples + sampleCount;
            }
            else if (_activeSamplesRemaining > 0)
            {
                _activeSamplesRemaining = Math.Max(0, _activeSamplesRemaining - sampleCount);
            }

            for (int i = 0; i < sampleCount; i++)
            {
                _buffer[_writeIndex] = input[i];

                int readIndex = _writeIndex - delaySamples;
                if (readIndex < 0)
                {
                    readIndex += _capacitySamples;
                }

                output[i] = _buffer[readIndex];

                _writeIndex++;
                if (_writeIndex >= _capacitySamples)
                {
                    _writeIndex = 0;
                }
            }
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            Array.Clear(_buffer, 0, _buffer.Length);
            _writeIndex = 0;
            _activeSamplesRemaining = 0;
        }
    }
}
