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

public sealed class AudioPreset
{
    public int FrontDelayMs { get; set; } = 0;
    public int RearDelayMs { get; set; } = 150;
    public int FrontVolumePct { get; set; } = 100; // 0-100 = Windows vol, 101-200 = Windows 100% + digital boost
    public int RearVolumePct { get; set; } = 100;
    public int MasterVolumePct { get; set; } = 100;
    public float FrontBassDb { get; set; } = 0f;
    public float FrontTrebleDb { get; set; } = 0f;
    public int FrontWidthPct { get; set; } = 100;
    public float RearBassDb { get; set; } = 0f;
    public float RearTrebleDb { get; set; } = 0f;
    public int RearWidthPct { get; set; } = 100;
    public RearChannelMode RearMode { get; set; } = RearChannelMode.AmbientSurround;
    public bool RearLoudnessBoost { get; set; } = true;
    public bool CinemaSurroundDsp { get; set; } = true;
    public bool? FrontMonoOverride { get; set; }
    public bool? RearMonoOverride { get; set; }
    public BufferProfile BufferProfile { get; set; } = BufferProfile.Balanced;
}

public sealed class RouterConfig
{
    public string? CaptureDeviceId { get; set; }
    public string? FrontDeviceId { get; set; }
    public string? RearDeviceId { get; set; }
    public int FrontDelayMs { get; set; } = 0;
    public int RearDelayMs { get; set; } = 150;
    public int? FrontVolumePct { get; set; }
    public int? RearVolumePct { get; set; }
    public int MasterVolumePct { get; set; } = 100;
    public bool MasterMuted { get; set; }
    public float FrontBassDb { get; set; } = 0f;
    public float FrontTrebleDb { get; set; } = 0f;
    public int FrontWidthPct { get; set; } = 100;
    public float RearBassDb { get; set; } = 0f;
    public float RearTrebleDb { get; set; } = 0f;
    public int RearWidthPct { get; set; } = 100;
    public RearChannelMode RearMode { get; set; } = RearChannelMode.AmbientSurround;
    public bool RearLoudnessBoost { get; set; } = true;
    public bool CinemaSurroundDsp { get; set; } = true;
    public bool? FrontMonoOverride { get; set; }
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
