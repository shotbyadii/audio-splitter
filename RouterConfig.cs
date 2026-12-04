using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace AudioSplitter;

public enum BufferProfile
{
    LowLatency,
    Balanced,
    UltraStable
}

public enum HotkeyScheme
{
    CtrlAltPageUpDown,
    AltShiftUpDown,
    CtrlShiftUpDown,
    Disabled
}

public enum AppTheme
{
    Slate,
    ImaxAmber
}

public enum SetupMode
{
    ClassicDual,
    SurroundTriple
}

public enum CenterChannelRole
{
    DialogueCenter,
    FrontFill,
    NearDeskFill,
    RearSurround
}

public sealed class AudioPreset
{
    public SetupMode SetupMode { get; set; } = SetupMode.ClassicDual;
    public string? CaptureDeviceId { get; set; }
    public string? FrontDeviceId { get; set; }
    public string? CenterDeviceId { get; set; }
    public string? RearDeviceId { get; set; }
    public string? CalibrationMicDeviceId { get; set; }
    public int FrontDelayMs { get; set; } = 0;
    public int CenterDelayMs { get; set; } = 0;
    public int RearDelayMs { get; set; } = 150;
    public int FrontVolumePct { get; set; } = 100; // 0-100 = Windows vol, 101-200 = Windows 100% + digital boost
    public int CenterVolumePct { get; set; } = 100;
    public int RearVolumePct { get; set; } = 100;
    public int MasterVolumePct { get; set; } = 100;
    public float FrontBassDb { get; set; } = 0f;
    public float FrontTrebleDb { get; set; } = 0f;
    public int FrontWidthPct { get; set; } = 100;
    public float CenterBassDb { get; set; } = 0f;
    public float CenterTrebleDb { get; set; } = 0f;
    public int CenterWidthPct { get; set; } = 100;
    public float RearBassDb { get; set; } = 0f;
    public float RearTrebleDb { get; set; } = 0f;
    public int RearWidthPct { get; set; } = 100;
    public RearChannelMode RearMode { get; set; } = RearChannelMode.AmbientSurround;
    public CenterChannelRole CenterRole { get; set; } = CenterChannelRole.DialogueCenter;
    public bool RearLoudnessBoost { get; set; } = true;
    public bool CinemaSurroundDsp { get; set; } = true;
    public bool? FrontMonoOverride { get; set; }
    public bool? CenterMonoOverride { get; set; }
    public bool? RearMonoOverride { get; set; }
    public BufferProfile BufferProfile { get; set; } = BufferProfile.Balanced;
}

public sealed class RouterConfig
{
    public SetupMode SetupMode { get; set; } = SetupMode.ClassicDual;
    public string? CaptureDeviceId { get; set; }
    public string? CalibrationMicDeviceId { get; set; }
    public string? FrontDeviceId { get; set; }
    public string? CenterDeviceId { get; set; }
    public string? RearDeviceId { get; set; }
    public int FrontDelayMs { get; set; } = 0;
    public int CenterDelayMs { get; set; } = 0;
    public int RearDelayMs { get; set; } = 150;
    public int? FrontVolumePct { get; set; }
    public int? CenterVolumePct { get; set; }
    public int? RearVolumePct { get; set; }
    public int MasterVolumePct { get; set; } = 100;
    public bool MasterMuted { get; set; }
    public float FrontBassDb { get; set; } = 0f;
    public float FrontTrebleDb { get; set; } = 0f;
    public int FrontWidthPct { get; set; } = 100;
    public float CenterBassDb { get; set; } = 0f;
    public float CenterTrebleDb { get; set; } = 0f;
    public int CenterWidthPct { get; set; } = 100;
    public float RearBassDb { get; set; } = 0f;
    public float RearTrebleDb { get; set; } = 0f;
    public int RearWidthPct { get; set; } = 100;
    public RearChannelMode RearMode { get; set; } = RearChannelMode.AmbientSurround;
    public CenterChannelRole CenterRole { get; set; } = CenterChannelRole.DialogueCenter;
    public bool RearLoudnessBoost { get; set; } = true;
    public bool CinemaSurroundDsp { get; set; } = true;
    public bool? FrontMonoOverride { get; set; }
    public bool? CenterMonoOverride { get; set; }
    public bool? RearMonoOverride { get; set; }
    public BufferProfile BufferProfile { get; set; } = BufferProfile.Balanced;
    public HotkeyScheme HotkeyScheme { get; set; } = HotkeyScheme.CtrlAltPageUpDown;
    public AppTheme Theme { get; set; } = AppTheme.Slate;
    public string? ActivePresetName { get; set; }
    public Dictionary<string, AudioPreset> Presets { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    private static readonly string ConfigPath = Path.Combine(AppContext.BaseDirectory, "router-config.json");

    public static RouterConfig Load()
    {
        try
        {
            if (File.Exists(ConfigPath))
            {
                var cfg = JsonSerializer.Deserialize<RouterConfig>(File.ReadAllText(ConfigPath)) ?? new RouterConfig();
                cfg.Presets ??= new Dictionary<string, AudioPreset>(StringComparer.OrdinalIgnoreCase);
                return cfg;
            }
        }
        catch
        {
            // Fall back to defaults on invalid config
        }

        return new RouterConfig();
    }

    public void Save()
    {
        try
        {
            File.WriteAllText(ConfigPath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch
        {
            // Ignore write error if folder is read-only
        }
    }
}
