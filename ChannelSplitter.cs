using System;
using NAudio.Wave;

namespace AudioSplitter;

public enum RearChannelMode
{
    /// <summary>
    /// Uses discrete rear channels for 5.1/7.1 sources, and a presence-balanced Hafler
    /// surround mix for 2.0 stereo sources.
    /// </summary>
    AmbientSurround,

    /// <summary>
    /// Mirrors Front audio to the rear speaker (useful for music, checking sync, or max volume).
    /// </summary>
    StereoMirror
}

/// <summary>
/// Converts raw WASAPI capture buffers into normalized floats and splits/upmixes channels
/// into Front (Edifier 1700BT) and Rear (Lumio Arc 5 HDMI), supporting independent
/// Stereo or Mono output layouts, high-headroom gain, and optional upward loudness boost.
/// </summary>
public sealed class ChannelSplitter
{
    private float _lpL;
    private float _lpR;
    private float _hpPrevInL;
    private float _hpPrevInR;
    private float _hpPrevOutL;
    private float _hpPrevOutR;

    private readonly float _lpAlpha;
    private readonly float _hpAlpha;
    private readonly float _envAttack;
    private readonly float _envRelease;
    private readonly int _rearFallbackThresholdFrames;
    private int _silentRearFrames;
    private float _rearEnv;

    public ChannelSplitter(int sampleRate)
    {
        // Low-pass ~9 kHz and High-pass ~95 Hz so the 5W projector stays loud & crisp without sub-bass rattle
        float dt = 1.0f / sampleRate;
        float rcLp = 1.0f / (2.0f * MathF.PI * 9000.0f);
        _lpAlpha = dt / (rcLp + dt);

        float rcHp = 1.0f / (2.0f * MathF.PI * 95.0f);
        _hpAlpha = rcHp / (rcHp + dt);

        _envAttack = 1.0f - MathF.Exp(-1.0f / (0.008f * sampleRate));  // ~8 ms attack
        _envRelease = 1.0f - MathF.Exp(-1.0f / (0.180f * sampleRate)); // ~180 ms release
        _rearFallbackThresholdFrames = sampleRate / 4; // 250 ms
    }

    private static readonly Guid IeeeFloatSubFormat = new("00000003-0000-0010-8000-00aa00389b71");

    public static int DecodeToFloat(byte[] raw, int bytesRecorded, WaveFormat format, float[] destination)
    {
        bool isFloat = format.Encoding == WaveFormatEncoding.IeeeFloat
            || (format is WaveFormatExtensible ext && ext.SubFormat == IeeeFloatSubFormat);

        if (isFloat && format.BitsPerSample == 32)
        {
            int floatCount = bytesRecorded / 4;
            Buffer.BlockCopy(raw, 0, destination, 0, floatCount * 4);
            return floatCount;
        }

        int bytesPerSample = format.BitsPerSample / 8;
        int sampleCount = bytesRecorded / bytesPerSample;

        if (format.BitsPerSample == 16)
        {
            for (int i = 0; i < sampleCount; i++)
            {
                short s = BitConverter.ToInt16(raw, i * 2);
                destination[i] = s / 32768f;
            }
        }
        else if (format.BitsPerSample == 24)
        {
            for (int i = 0; i < sampleCount; i++)
            {
                int idx = i * 3;
                int val = (raw[idx] << 8) | (raw[idx + 1] << 16) | (raw[idx + 2] << 24);
                destination[i] = val / 2147483648f;
            }
        }
        else if (format.BitsPerSample == 32)
        {
            for (int i = 0; i < sampleCount; i++)
            {
                int val = BitConverter.ToInt32(raw, i * 4);
                destination[i] = val / 2147483648f;
            }
        }
        else
        {
            throw new NotSupportedException($"Unsupported capture format: {format.Encoding} {format.BitsPerSample}-bit");
        }

        return sampleCount;
    }

    public int Split(
        float[] inputSamples,
        int inputSampleCount,
        int inputChannels,
        float[] frontOut,
        float[] rearOut,
        RearChannelMode rearMode,
        float frontGain,
        float rearGain,
        bool frontIsMono,
        bool rearIsMono,
        bool rearLoudnessBoost,
        float rearSpatialScale = 1.0f)
    {
        int frames = inputSampleCount / inputChannels;

        if (inputChannels >= 6)
        {
            bool hasSide = inputChannels >= 8;

            for (int f = 0; f < frames; f++)
            {
                int src = f * inputChannels;
                int dst = f * 2;

                float fl = inputSamples[src];
                float fr = inputSamples[src + 1];
                float fc = inputSamples[src + 2];
                float lfe = inputSamples[src + 3];
                float bl = inputSamples[src + 4];
                float br = inputSamples[src + 5];

                if (hasSide)
                {
                    bl = (bl + inputSamples[src + 6]) * 0.707f;
                    br = (br + inputSamples[src + 7]) * 0.707f;
                }

                float centerPlusSub = 0.707f * fc + 0.35f * lfe;
                WriteStereoOrMono(frontOut, dst, (fl + centerPlusSub) * frontGain, (fr + centerPlusSub) * frontGain, frontIsMono);

                bool hasDiscreteRear = MathF.Abs(bl) > 1e-5f || MathF.Abs(br) > 1e-5f;
                if (hasDiscreteRear)
                {
                    _silentRearFrames = 0;
                }
                else if (_silentRearFrames < _rearFallbackThresholdFrames)
                {
                    _silentRearFrames++;
                }

                if (rearMode == RearChannelMode.StereoMirror)
                {
                    WriteRearOutput(rearOut, dst, fl + centerPlusSub, fr + centerPlusSub, rearGain, rearIsMono, rearLoudnessBoost);
                }
                else if (_silentRearFrames >= _rearFallbackThresholdFrames)
                {
                    WriteAmbientRear(fl, fr, rearOut, dst, rearGain, rearIsMono, rearLoudnessBoost, rearSpatialScale);
                }
                else
                {
                    WriteRearOutput(rearOut, dst, bl, br, rearGain, rearIsMono, rearLoudnessBoost);
                }
            }
        }
        else if (inputChannels == 2)
        {
            for (int f = 0; f < frames; f++)
            {
                int i = f * 2;
                float l = inputSamples[i];
                float r = inputSamples[i + 1];

                WriteStereoOrMono(frontOut, i, l * frontGain, r * frontGain, frontIsMono);

                if (rearMode == RearChannelMode.StereoMirror)
                {
                    WriteRearOutput(rearOut, i, l, r, rearGain, rearIsMono, rearLoudnessBoost);
                }
                else
                {
                    WriteAmbientRear(l, r, rearOut, i, rearGain, rearIsMono, rearLoudnessBoost, rearSpatialScale);
                }
            }
        }
        else
        {
            for (int f = 0; f < frames; f++)
            {
                float mono = inputSamples[f * inputChannels];
                int dst = f * 2;

                float fVal = SoftLimit(mono * frontGain);
                frontOut[dst] = fVal;
                frontOut[dst + 1] = fVal;

                if (rearMode == RearChannelMode.StereoMirror)
                {
                    WriteRearOutput(rearOut, dst, mono, mono, rearGain, rearIsMono, rearLoudnessBoost);
                }
                else
                {
                    rearOut[dst] = 0f;
                    rearOut[dst + 1] = 0f;
                }
            }
        }

        return frames * 2;
    }

    private void WriteAmbientRear(float l, float r, float[] rearOut, int index, float rearGain, bool rearIsMono, bool rearLoudnessBoost, float spatialScale)
    {
        float mid = (l + r) * 0.5f;
        float diffL = (l - r) * 0.707f;

        if (rearIsMono)
        {
            // Spatial slider scales stereo ambience vs. center presence on mono projector
            float rawRear = 0.35f * mid + (0.90f * spatialScale) * diffL;
            float hp = _hpAlpha * (_hpPrevOutL + rawRear - _hpPrevInL);
            _hpPrevInL = rawRear;
            _hpPrevOutL = hp;
            _lpL += _lpAlpha * (hp - _lpL);

            WriteRearOutput(rearOut, index, _lpL, _lpL, rearGain, rearIsMono: true, rearLoudnessBoost);
        }
        else
        {
            float rawL = 0.30f * mid + 0.85f * diffL;
            float rawR = 0.30f * mid - 0.85f * diffL;

            float hpL = _hpAlpha * (_hpPrevOutL + rawL - _hpPrevInL);
            _hpPrevInL = rawL;
            _hpPrevOutL = hpL;
            _lpL += _lpAlpha * (hpL - _lpL);

            float hpR = _hpAlpha * (_hpPrevOutR + rawR - _hpPrevInR);
            _hpPrevInR = rawR;
            _hpPrevOutR = hpR;
            _lpR += _lpAlpha * (hpR - _lpR);

            WriteRearOutput(rearOut, index, _lpL, _lpR, rearGain, rearIsMono: false, rearLoudnessBoost);
        }
    }

    private void WriteRearOutput(float[] target, int index, float left, float right, float rearGain, bool rearIsMono, bool loudnessBoost)
    {
        float l = left;
        float r = right;
        if (rearIsMono)
        {
            float mono = (left + right) * 0.5f;
            l = mono;
            r = mono;
        }

        float effectiveGain = rearGain;
        if (loudnessBoost)
        {
            float peak = MathF.Max(MathF.Abs(l), MathF.Abs(r));
            _rearEnv = peak > _rearEnv
                ? _rearEnv + _envAttack * (peak - _rearEnv)
                : _rearEnv + _envRelease * (peak - _rearEnv);

            // Upward loudness maximizer with noise-floor gate (< 0.002 stays unboosted)
            if (_rearEnv > 0.002f)
            {
                float targetLevel = 0.42f;
                float autoGain = Math.Clamp(targetLevel / _rearEnv, 1.0f, 3.0f);
                effectiveGain *= autoGain;
            }
        }

        target[index] = SoftLimit(l * effectiveGain);
        target[index + 1] = SoftLimit(r * effectiveGain);
    }

    private static void WriteStereoOrMono(float[] target, int index, float left, float right, bool asMono)
    {
        if (asMono)
        {
            float mono = SoftLimit((left + right) * 0.5f);
            target[index] = mono;
            target[index + 1] = mono;
        }
        else
        {
            target[index] = SoftLimit(left);
            target[index + 1] = SoftLimit(right);
        }
    }

    private static float SoftLimit(float sample)
    {
        // Keep 0.0 - 0.96 completely linear & uncolored for bit-transparent Hi-Res FLAC pass-through
        float abs = MathF.Abs(sample);
        if (abs <= 0.96f)
        {
            return sample;
        }

        float compressed = 0.96f + 0.039f * MathF.Tanh((abs - 0.96f) / 0.039f);
        return sample >= 0f ? compressed : -compressed;
    }
}
