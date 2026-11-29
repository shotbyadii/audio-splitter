using System;

namespace AudioSplitter;

/// <summary>
/// Zero-delay psychoacoustic surround processor tailored for a 3-speaker room setup
/// (Front L/R stereo + Rear mono/stereo):
/// 1. 120 Hz 2nd-order Butterworth high-pass crossover (protects small 5W rear driver)
/// 2. Dynamic vocal-band dialogue ducking (keeps speech anchored on the front screen)
/// 3. Mid/Side spatial separation (no added pre-delay so calibrated sync timing stays exact)
/// </summary>
internal sealed class SurroundAmbientProcessor
{
    private readonly int _sampleRate;

    // 120 Hz 2nd-order Butterworth HPF
    private readonly float _hpB0, _hpB1, _hpB2, _hpA1, _hpA2;
    private float _hpZ1L, _hpZ2L, _hpZ1R, _hpZ2R;

    // 9 kHz 1-pole LPF
    private readonly float _lpAlpha;
    private float _lpL, _lpR;

    // Vocal-band BPF (~1050 Hz, Q=0.65) on Mid for dialogue ducking
    private readonly float _bpB0, _bpB1, _bpB2, _bpA1, _bpA2;
    private float _bpZ1, _bpZ2;
    private readonly float _envAttack;
    private readonly float _envRelease;
    private readonly float _duckAttack;
    private readonly float _duckRelease;
    private float _vocalEnv;
    private float _sideEnv;
    private float _duckGain = 1.0f;

    public SurroundAmbientProcessor(int sampleRate)
    {
        _sampleRate = Math.Max(8000, sampleRate);
        float dt = 1.0f / _sampleRate;

        // 120 Hz 2nd-order HPF (Q = 0.7071)
        ComputeHighPass(120f, 0.7071f, out _hpB0, out _hpB1, out _hpB2, out _hpA1, out _hpA2);

        // 9 kHz 1-pole LPF
        float rcLp = 1.0f / (2.0f * MathF.PI * 9000f);
        _lpAlpha = dt / (rcLp + dt);

        // Vocal bandpass ~1050 Hz (covers ~350 Hz - 3 kHz speech formants)
        ComputeBandPass(1050f, 0.65f, out _bpB0, out _bpB1, out _bpB2, out _bpA1, out _bpA2);

        _envAttack = 1.0f - MathF.Exp(-1.0f / (0.010f * _sampleRate));
        _envRelease = 1.0f - MathF.Exp(-1.0f / (0.140f * _sampleRate));
        _duckAttack = 1.0f - MathF.Exp(-1.0f / (0.018f * _sampleRate));
        _duckRelease = 1.0f - MathF.Exp(-1.0f / (0.260f * _sampleRate));
    }

    public (float OutL, float OutR) ProcessStereoAmbient(
        float l,
        float r,
        float spatialScale,
        bool rearIsMono,
        bool enhancedCinemaDsp)
    {
        float mid = (l + r) * 0.5f;
        float diff = (l - r) * 0.707f;

        if (!enhancedCinemaDsp)
        {
            if (rearIsMono)
            {
                float raw = 0.35f * mid + (0.90f * spatialScale) * diff;
                float hp = RunHpfLeft(raw);
                _lpL += _lpAlpha * (hp - _lpL);
                return (_lpL, _lpL);
            }
            else
            {
                float hpL = RunHpfLeft(0.30f * mid + (0.85f * spatialScale) * diff);
                float hpR = RunHpfRight(0.30f * mid - (0.85f * spatialScale) * diff);
                _lpL += _lpAlpha * (hpL - _lpL);
                _lpR += _lpAlpha * (hpR - _lpR);
                return (_lpL, _lpR);
            }
        }

        // Dynamic dialogue ducking: measure speech-band Mid energy vs. stereo Side energy
        float vocalMid = _bpB0 * mid + _bpZ1;
        _bpZ1 = _bpB1 * mid - _bpA1 * vocalMid + _bpZ2;
        _bpZ2 = _bpB2 * mid - _bpA2 * vocalMid;

        float absVocal = MathF.Abs(vocalMid);
        float absSide = MathF.Abs(diff);
        _vocalEnv += (absVocal > _vocalEnv ? _envAttack : _envRelease) * (absVocal - _vocalEnv);
        _sideEnv += (absSide > _sideEnv ? _envAttack : _envRelease) * (absSide - _sideEnv);

        float targetDuck = 1.0f;
        if (_vocalEnv > 0.004f && _vocalEnv > _sideEnv * 1.35f)
        {
            float ratio = (_sideEnv * 1.35f) / _vocalEnv;
            targetDuck = Math.Clamp(0.35f + 0.65f * ratio, 0.35f, 1.0f);
        }
        _duckGain += (targetDuck < _duckGain ? _duckAttack : _duckRelease) * (targetDuck - _duckGain);

        if (rearIsMono)
        {
            float raw = (0.14f * mid + (1.05f * spatialScale) * diff) * _duckGain;
            float hp = RunHpfLeft(raw);
            _lpL += _lpAlpha * (hp - _lpL);
            return (_lpL, _lpL);
        }
        else
        {
            float hpL = RunHpfLeft((0.12f * mid + (1.00f * spatialScale) * diff) * _duckGain);
            float hpR = RunHpfRight((0.12f * mid - (1.00f * spatialScale) * diff) * _duckGain);
            _lpL += _lpAlpha * (hpL - _lpL);
            _lpR += _lpAlpha * (hpR - _lpR);
            return (_lpL, _lpR);
        }
    }

    public (float OutL, float OutR) ProcessDiscreteRear(float l, float r, bool enhancedCinemaDsp)
    {
        if (!enhancedCinemaDsp) return (l, r);
        return (RunHpfLeft(l), RunHpfRight(r));
    }

    private float RunHpfLeft(float x)
    {
        float y = _hpB0 * x + _hpZ1L;
        _hpZ1L = _hpB1 * x - _hpA1 * y + _hpZ2L;
        _hpZ2L = _hpB2 * x - _hpA2 * y;
        return y;
    }

    private float RunHpfRight(float x)
    {
        float y = _hpB0 * x + _hpZ1R;
        _hpZ1R = _hpB1 * x - _hpA1 * y + _hpZ2R;
        _hpZ2R = _hpB2 * x - _hpA2 * y;
        return y;
    }

    private void ComputeHighPass(float freq, float q, out float b0, out float b1, out float b2, out float a1, out float a2)
    {
        float w0 = 2f * MathF.PI * Math.Min(freq, _sampleRate * 0.4f) / _sampleRate;
        float cosW0 = MathF.Cos(w0);
        float alpha = MathF.Sin(w0) / (2f * q);
        float a0 = 1f + alpha;
        b0 = ((1f + cosW0) * 0.5f) / a0;
        b1 = (-(1f + cosW0)) / a0;
        b2 = ((1f + cosW0) * 0.5f) / a0;
        a1 = (-2f * cosW0) / a0;
        a2 = (1f - alpha) / a0;
    }

    private void ComputeBandPass(float freq, float q, out float b0, out float b1, out float b2, out float a1, out float a2)
    {
        float w0 = 2f * MathF.PI * Math.Min(freq, _sampleRate * 0.4f) / _sampleRate;
        float cosW0 = MathF.Cos(w0);
        float alpha = MathF.Sin(w0) / (2f * q);
        float a0 = 1f + alpha;
        b0 = alpha / a0;
        b1 = 0f;
        b2 = -alpha / a0;
        a1 = (-2f * cosW0) / a0;
        a2 = (1f - alpha) / a0;
    }
}
