using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace AudioSplitter;

public sealed record BranchCalibrationMeasurement(
    CalibrationTarget Target,
    double MeasuredLatencyMs,
    float CorrelationConfidence,
    int AssignedDelayMs);

public sealed record CalibrationResult(
    bool Success,
    string Summary,
    IReadOnlyList<BranchCalibrationMeasurement> Measurements);

/// <summary>
/// Uses a microphone placed at the listening position to measure the real-world
/// acoustic + Bluetooth/WASAPI latency of each active speaker branch via
/// sequential chirp cross-correlation, then computes relative delay compensation.
/// </summary>
public static class MicSyncCalibrator
{
    private const double ChirpDurationSec = 0.045;
    private const double StartFreqHz = 800.0;
    private const double EndFreqHz = 4000.0;

    public static async Task<CalibrationResult> RunAsync(
        AudioRouterEngine engine,
        MMDevice micDevice,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        var targets = new List<CalibrationTarget> { CalibrationTarget.Front };
        if (engine.HasCenterBranch) targets.Add(CalibrationTarget.Center);
        targets.Add(CalibrationTarget.Rear);

        using var micCapture = new WasapiCapture(micDevice);
        var micFormat = micCapture.WaveFormat;
        int micRate = micFormat.SampleRate;
        int micChannels = micFormat.Channels;

        var bufferLock = new object();
        var recordedMono = new List<float>(micRate * 2);
        var decodeScratch = new float[micRate * micChannels];
        bool capturingPass = false;

        micCapture.DataAvailable += (_, e) =>
        {
            if (!capturingPass || e.BytesRecorded <= 0) return;

            int decodedCount = ChannelSplitter.DecodeToFloat(e.Buffer, e.BytesRecorded, micFormat, decodeScratch);
            int frames = decodedCount / micChannels;

            lock (bufferLock)
            {
                for (int f = 0; f < frames; f++)
                {
                    float sum = 0f;
                    int baseIdx = f * micChannels;
                    for (int c = 0; c < micChannels; c++)
                    {
                        sum += decodeScratch[baseIdx + c];
                    }
                    recordedMono.Add(sum / micChannels);
                }
            }
        };

        int playRate = engine.CaptureSampleRate;
        float[] playWakeup = GenerateWakeupStereo(playRate, 250);
        float[] playChirp = GenerateChirpStereo(playRate, ChirpDurationSec, StartFreqHz, EndFreqHz, 0.35f);
        float[] micRefChirp = GenerateChirpMono(micRate, ChirpDurationSec, StartFreqHz, EndFreqHz);

        var rawLatencies = new Dictionary<CalibrationTarget, (double LatencyMs, float Confidence)>();

        engine.SetCalibrationMode(true);
        try
        {
            micCapture.StartRecording();
            await Task.Delay(220, ct);

            foreach (var target in targets)
            {
                ct.ThrowIfCancellationRequested();
                progress?.Report($"Calibrating {target} speaker...");

                // Wake up Bluetooth A2DP link before measuring
                engine.PushCalibrationSignal(target, playWakeup, playWakeup.Length);
                await Task.Delay(320, ct);

                var passResults = new List<(double LatencyMs, float Confidence)>();

                for (int pass = 0; pass < 2; pass++)
                {
                    ct.ThrowIfCancellationRequested();
                    lock (bufferLock)
                    {
                        recordedMono.Clear();
                        capturingPass = true;
                    }

                    long passStartTicks = Stopwatch.GetTimestamp();
                    await Task.Delay(20, ct);

                    long chirpPushTicks = engine.PushCalibrationSignal(target, playChirp, playChirp.Length);
                    double prePushMs = Stopwatch.GetElapsedTime(passStartTicks, chirpPushTicks).TotalMilliseconds;

                    await Task.Delay(720, ct);

                    float[] micSamples;
                    lock (bufferLock)
                    {
                        capturingPass = false;
                        micSamples = recordedMono.ToArray();
                    }

                    (int bestLag, float corr) = FindBestChirpLag(micSamples, micRefChirp, micRate, maxSearchMs: 650);
                    double rawMs = (bestLag * 1000.0 / micRate) - prePushMs;
                    if (rawMs >= 0 && rawMs <= 650 && corr >= 0.18f)
                    {
                        passResults.Add((rawMs, corr));
                    }

                    await Task.Delay(120, ct);
                }

                if (passResults.Count == 0)
                {
                    return new CalibrationResult(
                        false,
                        $"Could not hear {target} speaker clearly on mic. Check volume/mic placement and retry.",
                        Array.Empty<BranchCalibrationMeasurement>());
                }

                var bestPass = passResults.OrderByDescending(p => p.Confidence).First();
                rawLatencies[target] = bestPass;
            }
        }
        finally
        {
            try { micCapture.StopRecording(); } catch { /* ignore */ }
            engine.SetCalibrationMode(false);
        }

        double maxLatencyMs = rawLatencies.Values.Max(v => v.LatencyMs);
        int rearHaasOffsetMs = engine.RearMode switch
        {
            RearChannelMode.AmbientSurround => engine.CinemaSurroundDsp ? 12 : 0,
            RearChannelMode.NearDeskFill => 4,
            _ => 0
        };
        int centerHaasOffsetMs = engine.CenterRole switch
        {
            CenterChannelRole.NearDeskFill => 4,
            CenterChannelRole.RearSurround => engine.CinemaSurroundDsp ? 12 : 8,
            _ => 0
        };
        var measurements = new List<BranchCalibrationMeasurement>();

        foreach (var target in targets)
        {
            (double lat, float conf) = rawLatencies[target];
            int baseDelay = Math.Clamp((int)Math.Round(maxLatencyMs - lat), 0, 600);
            int extraHaas = target switch
            {
                CalibrationTarget.Rear => rearHaasOffsetMs,
                CalibrationTarget.Center => centerHaasOffsetMs,
                _ => 0
            };
            int delayMs = Math.Clamp(baseDelay + extraHaas, 0, 600);
            measurements.Add(new BranchCalibrationMeasurement(target, Math.Round(lat, 1), conf, delayMs));
        }

        string haasNote = rearHaasOffsetMs > 0 ? " (Cinema +12ms Rear Haas)" : string.Empty;
        string summary = string.Join(" | ", measurements.Select(m => $"{m.Target}: {m.MeasuredLatencyMs:F0}ms -> +{m.AssignedDelayMs}ms"));
        return new CalibrationResult(true, $"Synced{haasNote}! {summary}", measurements);
    }

    private static float[] GenerateWakeupStereo(int sampleRate, int durationMs)
    {
        int frames = (sampleRate * durationMs) / 1000;
        var buf = new float[frames * 2];
        for (int f = 0; f < frames; f++)
        {
            float v = 0.0005f * MathF.Sin(2f * MathF.PI * 60f * f / sampleRate);
            buf[f * 2] = v;
            buf[f * 2 + 1] = v;
        }
        return buf;
    }

    private static float[] GenerateChirpStereo(int sampleRate, double durationSec, double f0, double f1, float amplitude)
    {
        float[] mono = GenerateChirpMono(sampleRate, durationSec, f0, f1);
        var stereo = new float[mono.Length * 2];
        for (int i = 0; i < mono.Length; i++)
        {
            float v = mono[i] * amplitude;
            stereo[i * 2] = v;
            stereo[i * 2 + 1] = v;
        }
        return stereo;
    }

    private static float[] GenerateChirpMono(int sampleRate, double durationSec, double f0, double f1)
    {
        int n = Math.Max(64, (int)Math.Round(sampleRate * durationSec));
        var chirp = new float[n];
        double k = Math.Log(f1 / f0) / durationSec;

        for (int i = 0; i < n; i++)
        {
            double t = (double)i / sampleRate;
            double phase = 2.0 * Math.PI * f0 * (Math.Exp(k * t) - 1.0) / k;
            double hann = 0.5 * (1.0 - Math.Cos(2.0 * Math.PI * i / (n - 1)));
            chirp[i] = (float)(Math.Sin(phase) * hann);
        }

        return chirp;
    }

    private static (int BestLag, float BestCorr) FindBestChirpLag(float[] mic, float[] refChirp, int sampleRate, int maxSearchMs)
    {
        int m = refChirp.Length;
        if (mic.Length <= m + 16)
        {
            return (0, 0f);
        }

        double refEnergy = 0.0;
        for (int i = 0; i < m; i++)
        {
            refEnergy += refChirp[i] * refChirp[i];
        }
        if (refEnergy <= 1e-9) return (0, 0f);

        int maxLag = Math.Min(mic.Length - m, (sampleRate * maxSearchMs) / 1000);
        int bestLag = 0;
        float bestCorr = 0f;

        // Coarse search (step 2) then fine refine around peak for fast, responsive UI
        for (int lag = 0; lag < maxLag; lag += 2)
        {
            float corr = ComputeNormalizedCorrelation(mic, lag, refChirp, refEnergy);
            if (corr > bestCorr)
            {
                bestCorr = corr;
                bestLag = lag;
            }
        }

        int fineStart = Math.Max(0, bestLag - 4);
        int fineEnd = Math.Min(maxLag - 1, bestLag + 4);
        for (int lag = fineStart; lag <= fineEnd; lag++)
        {
            float corr = ComputeNormalizedCorrelation(mic, lag, refChirp, refEnergy);
            if (corr > bestCorr)
            {
                bestCorr = corr;
                bestLag = lag;
            }
        }

        return (bestLag, bestCorr);
    }

    private static float ComputeNormalizedCorrelation(float[] mic, int lag, float[] refChirp, double refEnergy)
    {
        double dot = 0.0;
        double micEnergy = 0.0;
        int m = refChirp.Length;

        for (int i = 0; i < m; i++)
        {
            float s = mic[lag + i];
            dot += s * refChirp[i];
            micEnergy += s * s;
        }

        double denom = Math.Sqrt(refEnergy * micEnergy);
        if (denom <= 1e-9) return 0f;
        return (float)(Math.Abs(dot) / denom);
    }
}
