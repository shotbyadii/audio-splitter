using System;

namespace AudioSplitter;

/// <summary>
/// Zero-allocation stereo biquad tone processor (110 Hz Low-Shelf Bass, 6.5 kHz High-Shelf Treble)
/// plus Mid/Side spatial width. Bypassed cleanly when Bass=0, Treble=0, and Width=100%.
/// </summary>
public sealed class ToneEqProcessor
{
    private readonly int _sampleRate;
    private readonly object _lock = new();

    private float _bassDb;
    private float _trebleDb;
    private float _width = 1.0f;

    private bool _bassActive;
    private bool _trebleActive;

    // Low-shelf coefficients & state
    private float _lsB0 = 1f, _lsB1, _lsB2, _lsA1, _lsA2;
    private float _lsZ1L, _lsZ2L, _lsZ1R, _lsZ2R;

    // High-shelf coefficients & state
    private float _hsB0 = 1f, _hsB1, _hsB2, _hsA1, _hsA2;
    private float _hsZ1L, _hsZ2L, _hsZ1R, _hsZ2R;

    public float BassDb
    {
        get { lock (_lock) return _bassDb; }
        set
        {
            lock (_lock)
            {
                _bassDb = Math.Clamp(value, -12f, 12f);
                _bassActive = MathF.Abs(_bassDb) >= 0.1f;
                if (_bassActive)
                {
                    ComputeLowShelf(110f, _bassDb, 0.707f, out _lsB0, out _lsB1, out _lsB2, out _lsA1, out _lsA2);
                }
            }
        }
    }

    public float TrebleDb
    {
        get { lock (_lock) return _trebleDb; }
        set
        {
            lock (_lock)
            {
                _trebleDb = Math.Clamp(value, -12f, 12f);
                _trebleActive = MathF.Abs(_trebleDb) >= 0.1f;
                if (_trebleActive)
                {
                    ComputeHighShelf(6500f, _trebleDb, 0.707f, out _hsB0, out _hsB1, out _hsB2, out _hsA1, out _hsA2);
                }
            }
        }
    }

    public float Width
    {
        get { lock (_lock) return _width; }
        set { lock (_lock) _width = Math.Clamp(value, 0f, 2.0f); }
    }

    public ToneEqProcessor(int sampleRate)
    {
        _sampleRate = Math.Max(8000, sampleRate);
    }

    /// <summary>
    /// Applies Mid/Side width (if <paramref name="applyStereoWidth"/>) and Bass/Treble shelving EQ in place.
    /// </summary>
    public void ProcessInPlace(float[] stereoSamples, int sampleCount, bool applyStereoWidth)
    {
        bool bassOn;
        bool trebleOn;
        float width;
        float lsB0, lsB1, lsB2, lsA1, lsA2;
        float hsB0, hsB1, hsB2, hsA1, hsA2;

        lock (_lock)
        {
            bassOn = _bassActive;
            trebleOn = _trebleActive;
            width = _width;
            lsB0 = _lsB0; lsB1 = _lsB1; lsB2 = _lsB2; lsA1 = _lsA1; lsA2 = _lsA2;
            hsB0 = _hsB0; hsB1 = _hsB1; hsB2 = _hsB2; hsA1 = _hsA1; hsA2 = _hsA2;
        }

        bool widthOn = applyStereoWidth && MathF.Abs(width - 1.0f) >= 0.01f;
        if (!bassOn && !trebleOn && !widthOn)
        {
            return;
        }

        for (int i = 0; i + 1 < sampleCount; i += 2)
        {
            float l = stereoSamples[i];
            float r = stereoSamples[i + 1];

            if (widthOn)
            {
                float mid = 0.5f * (l + r);
                float side = 0.5f * (l - r) * width;
                l = mid + side;
                r = mid - side;
            }

            if (bassOn)
            {
                float outL = lsB0 * l + _lsZ1L;
                _lsZ1L = lsB1 * l - lsA1 * outL + _lsZ2L;
                _lsZ2L = lsB2 * l - lsA2 * outL;
                l = outL;

                float outR = lsB0 * r + _lsZ1R;
                _lsZ1R = lsB1 * r - lsA1 * outR + _lsZ2R;
                _lsZ2R = lsB2 * r - lsA2 * outR;
                r = outR;
            }

            if (trebleOn)
            {
                float outL = hsB0 * l + _hsZ1L;
                _hsZ1L = hsB1 * l - hsA1 * outL + _hsZ2L;
                _hsZ2L = hsB2 * l - hsA2 * outL;
                l = outL;

                float outR = hsB0 * r + _hsZ1R;
                _hsZ1R = hsB1 * r - hsA1 * outR + _hsZ2R;
                _hsZ2R = hsB2 * r - hsA2 * outR;
                r = outR;
            }

            stereoSamples[i] = SoftLimit(l);
            stereoSamples[i + 1] = SoftLimit(r);
        }
    }

    private static float SoftLimit(float sample)
    {
        float abs = MathF.Abs(sample);
        if (abs <= 0.96f) return sample;
        float compressed = 0.96f + 0.039f * MathF.Tanh((abs - 0.96f) / 0.039f);
        return sample >= 0f ? compressed : -compressed;
    }

    private void ComputeLowShelf(float freq, float gainDb, float q, out float b0, out float b1, out float b2, out float a1, out float a2)
    {
        float clampedFreq = Math.Min(freq, _sampleRate * 0.4f);
        float a = MathF.Pow(10f, gainDb / 40f);
        float w0 = 2f * MathF.PI * clampedFreq / _sampleRate;
        float cosW0 = MathF.Cos(w0);
        float sinW0 = MathF.Sin(w0);
        float alpha = sinW0 / (2f * q);
        float twoSqrtAAlpha = 2f * MathF.Sqrt(a) * alpha;

        float a0 = (a + 1f) + (a - 1f) * cosW0 + twoSqrtAAlpha;
        b0 = (a * ((a + 1f) - (a - 1f) * cosW0 + twoSqrtAAlpha)) / a0;
        b1 = (2f * a * ((a - 1f) - (a + 1f) * cosW0)) / a0;
        b2 = (a * ((a + 1f) - (a - 1f) * cosW0 - twoSqrtAAlpha)) / a0;
        a1 = (-2f * ((a - 1f) + (a + 1f) * cosW0)) / a0;
        a2 = ((a + 1f) + (a - 1f) * cosW0 - twoSqrtAAlpha) / a0;
    }

    private void ComputeHighShelf(float freq, float gainDb, float q, out float b0, out float b1, out float b2, out float a1, out float a2)
    {
        float clampedFreq = Math.Min(freq, _sampleRate * 0.4f);
        float a = MathF.Pow(10f, gainDb / 40f);
        float w0 = 2f * MathF.PI * clampedFreq / _sampleRate;
        float cosW0 = MathF.Cos(w0);
        float sinW0 = MathF.Sin(w0);
        float alpha = sinW0 / (2f * q);
        float twoSqrtAAlpha = 2f * MathF.Sqrt(a) * alpha;

        float a0 = (a + 1f) - (a - 1f) * cosW0 + twoSqrtAAlpha;
        b0 = (a * ((a + 1f) + (a - 1f) * cosW0 + twoSqrtAAlpha)) / a0;
        b1 = (-2f * a * ((a - 1f) + (a + 1f) * cosW0)) / a0;
        b2 = (a * ((a + 1f) + (a - 1f) * cosW0 - twoSqrtAAlpha)) / a0;
        a1 = (2f * ((a - 1f) - (a + 1f) * cosW0)) / a0;
        a2 = ((a + 1f) - (a - 1f) * cosW0 - twoSqrtAAlpha) / a0;
    }
}
