using System;
using System.Collections.Generic;
using System.Linq;
using NAudio.CoreAudioApi;

namespace AudioSplitter;

public enum SpeakerDeviceType
{
    Unknown,
    LaptopInternal,
    BluetoothStereo,
    BluetoothMono,
    ProjectorHdmi,
    WiredStereo
}

public enum SpeakerPowerClass
{
    FullRangeMain,   // Bookshelf / Monitor / Soundbar (Edifier, studio monitors, etc.)
    CompactPortable, // Small mono/portable BT (JBL Go 3, Clip, etc.)
    ProjectorBuiltIn,// Projector / TV / Display audio
    LaptopBuiltIn    // Laptop internal speakers
}

public sealed record DeviceProfile(
    SpeakerDeviceType Type,
    SpeakerPowerClass PowerClass,
    bool IsMono,
    string Reason,
    string ShortTag,
    string BestUseCase,
    int SuggestedVolumePct,
    float SuggestedBassDb,
    float SuggestedTrebleDb,
    int SuggestedWidthPct);

public sealed record AutoAssignmentPlan(
    MMDevice? Front,
    MMDevice? Center,
    MMDevice? Rear,
    string Summary);

/// <summary>
/// Inspects WASAPI MMDevice properties, channel count, and model name heuristics
/// to classify speaker hardware type, recommend best surround role, and suggest EQ/volume balancing.
/// </summary>
public static class DeviceClassifier
{
    // PKEY_Device_EnumeratorName = {A45C254E-DF1C-4EFD-8020-67D146A850E0}, 24
    private static readonly PropertyKey EnumeratorNameKey =
        new(new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"), 24);

    // PKEY_AudioEndpoint_FormFactor = {1DA5D803-D492-4EDD-8C23-E0C0FFEE7F0E}, 0
    private static readonly PropertyKey FormFactorKey =
        new(new Guid("1DA5D803-D492-4EDD-8C23-E0C0FFEE7F0E"), 0);

    private static readonly string[] KnownMonoSpeakerKeywords =
    {
        "Lumio",
        "Arc 5",
        "Projector",
        "JBL Go",
        "JBL Clip",
        "SoundLink Micro",
        "StormBox Micro",
        "Wonderboom",
        "Echo Dot",
        "Echo Pop",
        "HomePod mini",
        "Mono"
    };

    private static readonly string[] KnownFullRangeKeywords =
    {
        "Edifier",
        "R1700",
        "R1280",
        "Studio",
        "Monitor",
        "Soundbar",
        "Klipsch",
        "Audioengine",
        "Kanto",
        "Presonus",
        "Yamaha",
        "Sony HT",
        "JBL Charge",
        "JBL Xtreme",
        "JBL Boombox",
        "Marshall"
    };

    private static readonly string[] KnownLaptopSpeakerKeywords =
    {
        "Realtek",
        "Intel Smart Sound",
        "SST",
        "High Definition Audio",
        "Internal",
        "Laptop",
        "Nahimic",
        "Conexant",
        "Synaptics"
    };

    public static DeviceProfile Classify(MMDevice device)
    {
        int hwChannels = device.AudioClient.MixFormat.Channels;
        string name = device.FriendlyName ?? string.Empty;
        string enumerator = GetStringProperty(device, EnumeratorNameKey);
        int? formFactor = GetIntProperty(device, FormFactorKey);

        bool isBluetooth = enumerator.Contains("BTH", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Bluetooth", StringComparison.OrdinalIgnoreCase)
            || name.Contains("EDIFIER", StringComparison.OrdinalIgnoreCase)
            || name.Contains("JBL", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Sony", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Bose", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Marshall", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Soundcore", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Tribit", StringComparison.OrdinalIgnoreCase);

        bool isHandsFree = enumerator.Contains("BTHHFENUM", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Hands-Free", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Headset", StringComparison.OrdinalIgnoreCase);

        // FormFactor: 8 = DigitalAudioDisplayDevice (HDMI / DisplayPort / Projector)
        bool isHdmiProjector = formFactor == 8
            || name.Contains("HDMI", StringComparison.OrdinalIgnoreCase)
            || name.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase)
            || name.Contains("AMD High Definition", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Lumio", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Arc 5", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Projector", StringComparison.OrdinalIgnoreCase);

        bool isLaptopInternal = !isBluetooth && !isHdmiProjector &&
            (enumerator.Contains("HDAUDIO", StringComparison.OrdinalIgnoreCase)
             || enumerator.Contains("INTELAUDIO", StringComparison.OrdinalIgnoreCase)
             || Array.Exists(KnownLaptopSpeakerKeywords, k => name.Contains(k, StringComparison.OrdinalIgnoreCase)));

        bool isFullRange = Array.Exists(KnownFullRangeKeywords, k => name.Contains(k, StringComparison.OrdinalIgnoreCase));

        if (hwChannels <= 1 || isHandsFree)
        {
            var type = isBluetooth ? SpeakerDeviceType.BluetoothMono : SpeakerDeviceType.Unknown;
            string reason = isHandsFree ? "Auto: BT Hands-Free mono" : $"Auto: {hwChannels}ch endpoint";
            return new DeviceProfile(
                type,
                SpeakerPowerClass.CompactPortable,
                true,
                reason,
                isBluetooth ? "BT-MONO" : "MONO",
                "Best: Rear Effects / Spot Fill (-3dB Bass)",
                90,
                -3f,
                1f,
                110);
        }

        if (Array.Exists(KnownMonoSpeakerKeywords, k => name.Contains(k, StringComparison.OrdinalIgnoreCase)))
        {
            if (isHdmiProjector)
            {
                return new DeviceProfile(
                    SpeakerDeviceType.ProjectorHdmi,
                    SpeakerPowerClass.ProjectorBuiltIn,
                    true,
                    $"Auto: single-speaker ({hwChannels}ch link)",
                    "HDMI-MONO",
                    "Best: Rear Ambient / Overhead",
                    100,
                    -2f,
                    1f,
                    115);
            }

            return new DeviceProfile(
                isBluetooth ? SpeakerDeviceType.BluetoothMono : SpeakerDeviceType.Unknown,
                SpeakerPowerClass.CompactPortable,
                true,
                $"Auto: compact mono ({hwChannels}ch link)",
                isBluetooth ? "BT-MONO" : "MONO",
                "Best: Rear Effects / Surround Fill (-3dB Bass)",
                92,
                -3f,
                1f,
                115);
        }

        if (isHdmiProjector)
        {
            return new DeviceProfile(
                SpeakerDeviceType.ProjectorHdmi,
                SpeakerPowerClass.ProjectorBuiltIn,
                false,
                $"Auto: HDMI/Display ({hwChannels}ch)",
                "HDMI",
                "Best: Rear Ambient / Screen Audio",
                100,
                -1f,
                1f,
                115);
        }

        if (isBluetooth)
        {
            return new DeviceProfile(
                SpeakerDeviceType.BluetoothStereo,
                isFullRange ? SpeakerPowerClass.FullRangeMain : SpeakerPowerClass.CompactPortable,
                false,
                isFullRange ? $"Auto: Full-range BT stereo ({hwChannels}ch)" : $"Auto: BT stereo ({hwChannels}ch)",
                "BT",
                isFullRange ? "Best: Front Main / Atmosphere & Bass" : "Best: Front or Rear Surround Stereo",
                100,
                isFullRange ? 1f : 0f,
                0f,
                isFullRange ? 110 : 105);
        }

        if (isLaptopInternal)
        {
            return new DeviceProfile(
                SpeakerDeviceType.LaptopInternal,
                SpeakerPowerClass.LaptopBuiltIn,
                false,
                $"Auto: Laptop speakers ({hwChannels}ch)",
                "LAPTOP",
                "Best: Center Dialogue Anchor (-2dB Bass, +2dB Treble)",
                85,
                -2f,
                2f,
                90);
        }

        return new DeviceProfile(
            SpeakerDeviceType.WiredStereo,
            isFullRange ? SpeakerPowerClass.FullRangeMain : SpeakerPowerClass.FullRangeMain,
            false,
            $"Auto: {hwChannels}ch stereo",
            "STEREO",
            "Best: Front Main / Atmosphere",
            100,
            0f,
            0f,
            105);
    }

    /// <summary>
    /// Scores and assigns connected render devices to Front (Main/Atmosphere),
    /// Center (Dialogue/Laptop), and Rear (Effects/Ambient) based on hardware capability,
    /// avoiding dual-Bluetooth assignments if the adapter cannot open two BT streams at once.
    /// </summary>
    public static AutoAssignmentPlan RecommendAssignments(
        IReadOnlyList<MMDevice> renderDevices,
        bool includeCenter,
        bool canProbeDualBt = true)
    {
        if (renderDevices.Count == 0)
        {
            return new AutoAssignmentPlan(null, null, null, "No output devices found.");
        }

        var classified = renderDevices
            .Where(d => !d.FriendlyName.Contains("VB-Audio", StringComparison.OrdinalIgnoreCase)
                     && !d.FriendlyName.Contains("CABLE Input", StringComparison.OrdinalIgnoreCase))
            .Select(d => (Device: d, Profile: Classify(d)))
            .ToList();

        if (classified.Count == 0)
        {
            classified = renderDevices.Select(d => (Device: d, Profile: Classify(d))).ToList();
        }

        // 1. Pick Front: prefer FullRangeMain (e.g. Edifier), then WiredStereo, then BluetoothStereo
        var front = classified
            .OrderByDescending(x => x.Profile.PowerClass == SpeakerPowerClass.FullRangeMain ? 4 :
                                    x.Profile.Type == SpeakerDeviceType.WiredStereo ? 3 :
                                    x.Profile.Type == SpeakerDeviceType.BluetoothStereo ? 2 : 1)
            .ThenByDescending(x => !x.Profile.IsMono)
            .First();

        var remaining = classified.Where(x => x.Device.ID != front.Device.ID).ToList();
        if (remaining.Count == 0)
        {
            return new AutoAssignmentPlan(front.Device, null, null, $"Front={ShortName(front.Device)}");
        }

        bool frontIsBt = IsBluetoothType(front.Profile.Type);

        // 2. Pick Rear: prefer CompactPortable / ProjectorHdmi, but check Dual-BT capability if Front is also BT
        var rearCandidates = remaining
            .OrderByDescending(x => x.Profile.PowerClass == SpeakerPowerClass.CompactPortable ? 4 :
                                    x.Profile.PowerClass == SpeakerPowerClass.ProjectorBuiltIn ? 3 :
                                    x.Profile.Type == SpeakerDeviceType.BluetoothStereo ? 2 : 1)
            .ToList();

        var rear = rearCandidates.First();
        bool skippedSecondBt = false;

        if (frontIsBt && IsBluetoothType(rear.Profile.Type))
        {
            bool dualBtSupported = canProbeDualBt && CanOpenSimultaneously(front.Device, rear.Device);
            if (!dualBtSupported)
            {
                var nonBtFallback = rearCandidates.FirstOrDefault(x => !IsBluetoothType(x.Profile.Type));
                if (nonBtFallback.Device != null)
                {
                    rear = nonBtFallback;
                    skippedSecondBt = true;
                }
            }
        }

        remaining = remaining.Where(x => x.Device.ID != rear.Device.ID).ToList();

        MMDevice? centerDevice = null;
        if (includeCenter && remaining.Count > 0)
        {
            bool anyBtUsed = frontIsBt || IsBluetoothType(rear.Profile.Type);
            var centerCandidates = remaining
                .OrderByDescending(x => x.Profile.PowerClass == SpeakerPowerClass.LaptopBuiltIn ? 4 :
                                        !x.Profile.IsMono ? 2 : 1)
                .ToList();

            var center = centerCandidates.First();
            if (anyBtUsed && IsBluetoothType(center.Profile.Type))
            {
                var btFirst = frontIsBt ? front.Device : rear.Device;
                if (!canProbeDualBt || !CanOpenSimultaneously(btFirst, center.Device))
                {
                    var nonBtCenter = centerCandidates.FirstOrDefault(x => !IsBluetoothType(x.Profile.Type));
                    if (nonBtCenter.Device != null)
                    {
                        center = nonBtCenter;
                        skippedSecondBt = true;
                    }
                }
            }
            centerDevice = center.Device;
        }

        string note = skippedSecondBt ? " (1x BT limit detected)" : string.Empty;
        string summary = centerDevice != null
            ? $"Assigned{note}: Front={ShortName(front.Device)} (Atmosphere) | Center={ShortName(centerDevice)} (Dialogue) | Rear={ShortName(rear.Device)} (Effects)"
            : $"Assigned{note}: Front={ShortName(front.Device)} (Atmosphere) | Rear={ShortName(rear.Device)} (Effects)";

        return new AutoAssignmentPlan(front.Device, centerDevice, rear.Device, summary);
    }

    private static bool IsBluetoothType(SpeakerDeviceType type) =>
        type == SpeakerDeviceType.BluetoothStereo || type == SpeakerDeviceType.BluetoothMono;

    private static bool CanOpenSimultaneously(MMDevice first, MMDevice second)
    {
        try
        {
            using var out1 = new NAudio.Wave.WasapiOut(first, AudioClientShareMode.Shared, true, 90);
            out1.Init(new NAudio.Wave.SilenceProvider(first.AudioClient.MixFormat));
            using var out2 = new NAudio.Wave.WasapiOut(second, AudioClientShareMode.Shared, true, 90);
            out2.Init(new NAudio.Wave.SilenceProvider(second.AudioClient.MixFormat));
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string ShortName(MMDevice d)
    {
        string n = d.FriendlyName ?? "Speaker";
        int open = n.IndexOf('(');
        int close = n.LastIndexOf(')');
        if (open >= 0 && close > open + 1)
        {
            string prefix = n[..open].Trim();
            if (prefix.Equals("Speakers", StringComparison.OrdinalIgnoreCase)
                || prefix.Equals("Headphones", StringComparison.OrdinalIgnoreCase)
                || prefix.Equals("Headset", StringComparison.OrdinalIgnoreCase))
            {
                return n[(open + 1)..close].Trim();
            }
            return prefix;
        }
        return n;
    }

    private static string GetStringProperty(MMDevice device, PropertyKey key)
    {
        try
        {
            if (device.Properties.Contains(key))
            {
                return device.Properties[key].Value?.ToString() ?? string.Empty;
            }
        }
        catch
        {
            // Some virtual endpoints restrict property store queries
        }
        return string.Empty;
    }

    private static int? GetIntProperty(MMDevice device, PropertyKey key)
    {
        try
        {
            if (device.Properties.Contains(key) && device.Properties[key].Value is int val)
            {
                return val;
            }
        }
        catch
        {
            // Ignore property access errors
        }
        return null;
    }
}
