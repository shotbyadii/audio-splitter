using System;
using System.Diagnostics;
using System.Threading;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace AudioSplitter;

public enum CalibrationTarget
{
    Front,
    Center,
    Rear
}

public sealed class AudioRouterEngine : IDisposable
{
    private readonly IWaveIn _capture;
    private readonly WaveFormat _captureFormat;
    private readonly ChannelSplitter _splitter;
    private readonly ToneEqProcessor _frontEq;
    private readonly ToneEqProcessor? _centerEq;
    private readonly ToneEqProcessor _rearEq;
    private readonly DelayedOutputBranch _frontBranch;
    private readonly DelayedOutputBranch? _centerBranch;
    private readonly DelayedOutputBranch _rearBranch;
    private readonly Timer _idleDrainTimer;

    private readonly object _pipelineLock = new();
    private readonly float[] _decodeScratch;
    private readonly float[] _frontScratch;
    private readonly float[] _centerScratch;
    private readonly float[] _rearScratch;
    private readonly float[] _silenceScratch;

    private long _lastAudioTicks;
    private int _pulseSamplesRemaining;
    private int _pulseTotalSamples;
    private float _frontLevel;
    private float _centerLevel;
    private float _rearLevel;
    private float _frontGain = 1.0f;
    private float _centerGain = 1.0f;
    private float _rearGain = 1.0f;
    private float _masterGain = 1.0f;
    private bool _masterMuted;
    private bool _isCalibrating;
    private bool _disposed;

    public RearChannelMode RearMode { get; set; }
    public CenterChannelRole CenterRole { get; set; }
    public bool RearLoudnessBoost { get; set; }
    public bool CinemaSurroundDsp { get; set; }
    public bool HasCenterBranch => _centerBranch != null;

    public int CaptureSampleRate => _captureFormat.SampleRate;
    public int CaptureChannels => _captureFormat.Channels;
    public int CaptureBitsPerSample => _captureFormat.BitsPerSample;
    public int FrontDeviceSampleRate => _frontBranch.DeviceSampleRate;
    public int CenterDeviceSampleRate => _centerBranch?.DeviceSampleRate ?? 0;
    public int RearDeviceSampleRate => _rearBranch.DeviceSampleRate;

    public int FrontDelayMs
    {
        get => _frontBranch.DelayMs;
        set => _frontBranch.DelayMs = value;
    }

    public int CenterDelayMs
    {
        get => _centerBranch?.DelayMs ?? 0;
        set
        {
            if (_centerBranch != null) _centerBranch.DelayMs = value;
        }
    }

    public int RearDelayMs
    {
        get => _rearBranch.DelayMs;
        set => _rearBranch.DelayMs = value;
    }

    public float FrontGain
    {
        get => _frontGain;
        set
        {
            _frontGain = Math.Clamp(value, 0.0f, 3.0f);
            UpdateEffectiveBranchGains();
        }
    }

    public float CenterGain
    {
        get => _centerGain;
        set
        {
            _centerGain = Math.Clamp(value, 0.0f, 3.0f);
            UpdateEffectiveBranchGains();
        }
    }

    public float RearGain
    {
        get => _rearGain;
        set
        {
            _rearGain = Math.Clamp(value, 0.0f, 3.0f);
            UpdateEffectiveBranchGains();
        }
    }

    public float MasterGain
    {
        get => _masterGain;
        set
        {
            _masterGain = Math.Clamp(value, 0.0f, 1.5f);
            UpdateEffectiveBranchGains();
        }
    }

    public bool MasterMuted
    {
        get => _masterMuted;
        set
        {
            _masterMuted = value;
            UpdateEffectiveBranchGains();
        }
    }

    private void UpdateEffectiveBranchGains()
    {
        float effectiveMaster = _masterMuted ? 0.0f : _masterGain;
        _frontBranch.Gain = _frontGain * effectiveMaster;
        if (_centerBranch != null) _centerBranch.Gain = _centerGain * effectiveMaster;
        _rearBranch.Gain = _rearGain * effectiveMaster;
    }

    public bool FrontIsMono
    {
        get => _frontBranch.IsMono;
        set => _frontBranch.IsMono = value;
    }

    public bool CenterIsMono
    {
        get => _centerBranch?.IsMono ?? false;
        set
        {
            if (_centerBranch != null) _centerBranch.IsMono = value;
        }
    }

    public bool RearIsMono
    {
        get => _rearBranch.IsMono;
        set => _rearBranch.IsMono = value;
    }

    public float FrontBassDb { get => _frontEq.BassDb; set => _frontEq.BassDb = value; }
    public float FrontTrebleDb { get => _frontEq.TrebleDb; set => _frontEq.TrebleDb = value; }
    public float FrontWidth { get => _frontEq.Width; set => _frontEq.Width = value; }

    public float CenterBassDb { get => _centerEq?.BassDb ?? 0f; set { if (_centerEq != null) _centerEq.BassDb = value; } }
    public float CenterTrebleDb { get => _centerEq?.TrebleDb ?? 0f; set { if (_centerEq != null) _centerEq.TrebleDb = value; } }
    public float CenterWidth { get => _centerEq?.Width ?? 1f; set { if (_centerEq != null) _centerEq.Width = value; } }

    public float RearBassDb { get => _rearEq.BassDb; set => _rearEq.BassDb = value; }
    public float RearTrebleDb { get => _rearEq.TrebleDb; set => _rearEq.TrebleDb = value; }
    public float RearWidth { get => _rearEq.Width; set => _rearEq.Width = value; }

    public string FrontAutoReason => _frontBranch.AutoLayoutReason;
    public string CenterAutoReason => _centerBranch?.AutoLayoutReason ?? string.Empty;
    public string RearAutoReason => _rearBranch.AutoLayoutReason;
    public double FrontBufferMs => _frontBranch.BufferedMs;
    public double CenterBufferMs => _centerBranch?.BufferedMs ?? 0.0;
    public double RearBufferMs => _rearBranch.BufferedMs;
    public float FrontLevel => Volatile.Read(ref _frontLevel);
    public float CenterLevel => Volatile.Read(ref _centerLevel);
    public float RearLevel => Volatile.Read(ref _rearLevel);

    public AudioRouterEngine(
        MMDevice captureSource,
        MMDevice frontDevice,
        MMDevice rearDevice,
        int frontDelayMs,
        int rearDelayMs,
        float frontGain,
        float rearGain,
        float masterGain,
        bool masterMuted,
        RearChannelMode rearMode,
        bool rearLoudnessBoost = true,
        bool cinemaSurroundDsp = true,
        bool? frontMonoOverride = null,
        bool? rearMonoOverride = null,
        int wasapiLatencyMs = 90,
        int targetJitterMs = 65,
        MMDevice? centerDevice = null,
        int centerDelayMs = 0,
        float centerGain = 1.0f,
        bool? centerMonoOverride = null,
        CenterChannelRole centerRole = CenterChannelRole.DialogueCenter)
    {
        RearMode = rearMode;
        CenterRole = centerRole;
        RearLoudnessBoost = rearLoudnessBoost;
        CinemaSurroundDsp = cinemaSurroundDsp;
        _frontGain = Math.Clamp(frontGain, 0.0f, 3.0f);
        _centerGain = Math.Clamp(centerGain, 0.0f, 3.0f);
        _rearGain = Math.Clamp(rearGain, 0.0f, 3.0f);
        _masterGain = Math.Clamp(masterGain, 0.0f, 1.5f);
        _masterMuted = masterMuted;
        float effectiveMaster = _masterMuted ? 0.0f : _masterGain;

        _capture = captureSource.DataFlow == DataFlow.Render
            ? new WasapiLoopbackCapture(captureSource)
            : new WasapiCapture(captureSource);

        _captureFormat = _capture.WaveFormat;
        _splitter = new ChannelSplitter(_captureFormat.SampleRate);
        _frontEq = new ToneEqProcessor(_captureFormat.SampleRate);
        _rearEq = new ToneEqProcessor(_captureFormat.SampleRate);

        _frontBranch = new DelayedOutputBranch(
            frontDevice, _captureFormat.SampleRate, frontDelayMs, _frontGain * effectiveMaster, frontMonoOverride, wasapiLatencyMs, targetJitterMs);
        _rearBranch = new DelayedOutputBranch(
            rearDevice, _captureFormat.SampleRate, rearDelayMs, _rearGain * effectiveMaster, rearMonoOverride, wasapiLatencyMs, targetJitterMs);

        if (centerDevice != null)
        {
            _centerEq = new ToneEqProcessor(_captureFormat.SampleRate);
            _centerBranch = new DelayedOutputBranch(
                centerDevice, _captureFormat.SampleRate, centerDelayMs, _centerGain * effectiveMaster, centerMonoOverride, wasapiLatencyMs, targetJitterMs);
        }

        int maxFrames = _captureFormat.SampleRate;
        _decodeScratch = new float[maxFrames * _captureFormat.Channels];
        _frontScratch = new float[maxFrames * 2];
        _centerScratch = centerDevice != null ? new float[maxFrames * 2] : Array.Empty<float>();
        _rearScratch = new float[maxFrames * 2];
        _silenceScratch = new float[(_captureFormat.SampleRate / 50) * 2];

        _capture.DataAvailable += OnCaptureDataAvailable;
        _lastAudioTicks = Stopwatch.GetTimestamp();

        _idleDrainTimer = new Timer(OnIdleDrainTick, null, Timeout.Infinite, Timeout.Infinite);
    }

    public void Start()
    {
        try
        {
            Process.GetCurrentProcess().PriorityClass = ProcessPriorityClass.High;
        }
        catch
        {
            // Non-fatal if OS restricts process priority elevation
        }

        _frontBranch.Start();
        _centerBranch?.Start();
        _rearBranch.Start();
        _capture.StartRecording();
        _idleDrainTimer.Change(20, 20);
    }

    public void SetCalibrationMode(bool enabled)
    {
        lock (_pipelineLock)
        {
            _isCalibrating = enabled;
        }
    }

    /// <summary>
    /// Pushes a stereo calibration signal directly to a single branch with delay temporarily bypassed (0 ms).
    /// Returns the Stopwatch timestamp immediately after queuing to the branch.
    /// </summary>
    public long PushCalibrationSignal(CalibrationTarget target, float[] stereoSamples, int sampleCount)
    {
        lock (_pipelineLock)
        {
            DelayedOutputBranch? branch = target switch
            {
                CalibrationTarget.Front => _frontBranch,
                CalibrationTarget.Center => _centerBranch,
                CalibrationTarget.Rear => _rearBranch,
                _ => null
            };

            if (branch == null)
            {
                return Stopwatch.GetTimestamp();
            }

            int savedDelay = branch.DelayMs;
            branch.DelayMs = 0;
            long ts = Stopwatch.GetTimestamp();
            branch.PushStereoSamples(stereoSamples, sampleCount, isSilentInput: false);
            branch.DelayMs = savedDelay;
            return ts;
        }
    }

    public void TriggerSyncPulse()
    {
        lock (_pipelineLock)
        {
            _pulseTotalSamples = (_captureFormat.SampleRate * 20) / 1000;
            _pulseSamplesRemaining = _pulseTotalSamples;
        }
    }

    private void OnCaptureDataAvailable(object? sender, WaveInEventArgs e)
    {
        if (_disposed || _isCalibrating || e.BytesRecorded <= 0)
        {
            return;
        }

        lock (_pipelineLock)
        {
            if (_isCalibrating) return;
            _lastAudioTicks = Stopwatch.GetTimestamp();

            int sampleCount = ChannelSplitter.DecodeToFloat(e.Buffer, e.BytesRecorded, _captureFormat, _decodeScratch);
            int stereoCount = _splitter.Split(
                _decodeScratch,
                sampleCount,
                _captureFormat.Channels,
                _frontScratch,
                _rearScratch,
                RearMode,
                _frontBranch.Gain,
                _rearBranch.Gain,
                _frontBranch.IsMono,
                _rearBranch.IsMono,
                RearLoudnessBoost,
                _rearEq.Width,
                CinemaSurroundDsp,
                _centerBranch != null ? _centerScratch : null,
                _centerBranch?.Gain ?? 1.0f,
                _centerBranch?.IsMono ?? false,
                CenterRole);

            _frontEq.ProcessInPlace(_frontScratch, stereoCount, applyStereoWidth: !_frontBranch.IsMono);
            if (_centerBranch != null && _centerEq != null)
            {
                _centerEq.ProcessInPlace(_centerScratch, stereoCount, applyStereoWidth: !_centerBranch.IsMono);
            }
            _rearEq.ProcessInPlace(_rearScratch, stereoCount, applyStereoWidth: !_rearBranch.IsMono);

            OverlaySyncPulseIfActive(_frontScratch, _centerBranch != null ? _centerScratch : null, _rearScratch, stereoCount);

            Volatile.Write(ref _frontLevel, ComputePeak(_frontScratch, stereoCount));
            if (_centerBranch != null)
            {
                Volatile.Write(ref _centerLevel, ComputePeak(_centerScratch, stereoCount));
            }
            Volatile.Write(ref _rearLevel, ComputePeak(_rearScratch, stereoCount));

            _frontBranch.PushStereoSamples(_frontScratch, stereoCount, isSilentInput: false);
            _centerBranch?.PushStereoSamples(_centerScratch, stereoCount, isSilentInput: false);
            _rearBranch.PushStereoSamples(_rearScratch, stereoCount, isSilentInput: false);
        }
    }

    private void OnIdleDrainTick(object? state)
    {
        if (_disposed || _isCalibrating)
        {
            return;
        }

        lock (_pipelineLock)
        {
            if (_isCalibrating) return;

            // Wait 300ms before considering capture paused so normal WASAPI jitter never injects silence
            double msSinceCapture = Stopwatch.GetElapsedTime(_lastAudioTicks).TotalMilliseconds;
            if (msSinceCapture < 300.0)
            {
                return;
            }

            Volatile.Write(ref _frontLevel, Volatile.Read(ref _frontLevel) * 0.7f);
            if (_centerBranch != null)
            {
                Volatile.Write(ref _centerLevel, Volatile.Read(ref _centerLevel) * 0.7f);
            }
            Volatile.Write(ref _rearLevel, Volatile.Read(ref _rearLevel) * 0.7f);

            bool needPulse = _pulseSamplesRemaining > 0;
            bool needTail = _frontBranch.HasDelayTail || (_centerBranch?.HasDelayTail ?? false) || _rearBranch.HasDelayTail;

            if (!needPulse && !needTail)
            {
                return;
            }

            int stereoCount = _silenceScratch.Length;
            Array.Clear(_frontScratch, 0, stereoCount);
            if (_centerBranch != null) Array.Clear(_centerScratch, 0, stereoCount);
            Array.Clear(_rearScratch, 0, stereoCount);

            if (needPulse)
            {
                OverlaySyncPulseIfActive(_frontScratch, _centerBranch != null ? _centerScratch : null, _rearScratch, stereoCount);
            }

            _frontBranch.PushStereoSamples(_frontScratch, stereoCount, isSilentInput: !needPulse);
            _centerBranch?.PushStereoSamples(_centerScratch, stereoCount, isSilentInput: !needPulse);
            _rearBranch.PushStereoSamples(_rearScratch, stereoCount, isSilentInput: !needPulse);
        }
    }

    private void OverlaySyncPulseIfActive(float[] front, float[]? center, float[] rear, int stereoSampleCount)
    {
        if (_pulseSamplesRemaining <= 0)
        {
            return;
        }

        int frames = stereoSampleCount / 2;
        int sampleRate = _captureFormat.SampleRate;

        for (int f = 0; f < frames && _pulseSamplesRemaining > 0; f++)
        {
            int pos = _pulseTotalSamples - _pulseSamplesRemaining;
            float env = MathF.Sin(MathF.PI * pos / _pulseTotalSamples);
            float tone = MathF.Sin(2.0f * MathF.PI * 1000.0f * pos / sampleRate) * 0.45f * env;

            int idx = f * 2;
            front[idx] = Math.Clamp(front[idx] + tone, -1f, 1f);
            front[idx + 1] = Math.Clamp(front[idx + 1] + tone, -1f, 1f);
            if (center != null)
            {
                center[idx] = Math.Clamp(center[idx] + tone, -1f, 1f);
                center[idx + 1] = Math.Clamp(center[idx + 1] + tone, -1f, 1f);
            }
            rear[idx] = Math.Clamp(rear[idx] + tone, -1f, 1f);
            rear[idx + 1] = Math.Clamp(rear[idx + 1] + tone, -1f, 1f);

            _pulseSamplesRemaining--;
        }
    }

    private static float ComputePeak(float[] samples, int count)
    {
        float peak = 0f;
        for (int i = 0; i < count; i += 4)
        {
            float abs = MathF.Abs(samples[i]);
            if (abs > peak) peak = abs;
        }
        return Math.Clamp(peak, 0f, 1f);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _idleDrainTimer.Dispose();
        _capture.DataAvailable -= OnCaptureDataAvailable;
        _capture.StopRecording();
        _capture.Dispose();
        _frontBranch.Dispose();
        _centerBranch?.Dispose();
        _rearBranch.Dispose();
    }
}
