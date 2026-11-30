using System.IO;
using System.Media;
using System.Text;
using System.Windows;
using System.Windows.Media;
using Win11Notch.Core.Settings;

namespace Win11Notch.Services;

public enum NotificationSoundType
{
    CalendarReminder,
    CalendarEvent,
    FocusBreak,
    FocusRestart,
    CountdownComplete,
    StopwatchTarget,
    HydrationMilestone,
    PowerConnected,
    PowerBattery,
    BatteryLow,
    Greeting,
    QuickAction,
    MediaTrackChange
}

public sealed record SoundPresetOption(string Id, string DisplayName, string Description);

public sealed record NotificationTypeDescriptor(
    NotificationSoundType Type,
    string Key,
    string DisplayName,
    string Description,
    string IconGlyph,
    string AccentHex,
    string DefaultPresetId);

/// <summary>
/// Synthesizes studio-grade low-latency PCM WAV notification effects in memory
/// and plays per-type sounds (Built-in chimes, Windows system sounds, or custom audio files)
/// honoring master mute, per-category toggles, and volume level.
/// </summary>
public sealed class NotificationSoundService : IDisposable
{
    private const int SampleRate = 44100;

    public const string PresetNone              = "None";
    public const string PresetReminderBell      = "ReminderBell";
    public const string PresetEventMarimba      = "EventMarimba";
    public const string PresetBreakExhale       = "BreakExhale";
    public const string PresetFocusRise         = "FocusRise";
    public const string PresetTimerBeacon       = "TimerBeacon";
    public const string PresetStopwatchFinish   = "StopwatchFinish";
    public const string PresetWaterDroplet      = "WaterDroplet";
    public const string PresetPowerPlug         = "PowerPlug";
    public const string PresetPowerUnplug       = "PowerUnplug";
    public const string PresetLowBatteryAlert   = "LowBatteryAlert";
    public const string PresetGreetingShimmer   = "GreetingShimmer";
    public const string PresetSoftTick          = "SoftTick";
    public const string PresetSystemAsterisk    = "SystemAsterisk";
    public const string PresetSystemExclamation = "SystemExclamation";
    public const string PresetSystemBeep        = "SystemBeep";

    public static IReadOnlyList<SoundPresetOption> BuiltInPresets { get; } =
    [
        new(PresetNone,              "Silent (Off)",          "Disable audio for this notification"),
        new(PresetReminderBell,      "Crystal Bell",          "Bright harmonic bell fifths"),
        new(PresetEventMarimba,      "Warm Marimba",          "Acoustic marimba triad chime"),
        new(PresetBreakExhale,       "Zen Exhale",            "Soothing descending break transition"),
        new(PresetFocusRise,         "Focus Rise",            "Crisp uplifting focus restart interval"),
        new(PresetTimerBeacon,       "Timer Pulse",           "Rhythmic triple countdown completion pulse"),
        new(PresetStopwatchFinish,   "Sprint Finish",         "Crisp dual-tone stopwatch time-up alert"),
        new(PresetWaterDroplet,      "Water Droplet",         "Resonant pitch-swept hydration bloop"),
        new(PresetPowerPlug,         "Power Chime",           "Warm rising AC connection lock"),
        new(PresetPowerUnplug,       "Soft Downbeat",         "Subtle descending unplug cue"),
        new(PresetLowBatteryAlert,   "Amber Caution",         "Distinct double low-battery alert"),
        new(PresetGreetingShimmer,   "Aurora Shimmer",        "Airy dreamy greeting chord"),
        new(PresetSoftTick,          "Glass Pop",             "Minimal 50ms tactile click"),
        new(PresetSystemAsterisk,    "Windows Asterisk",      "System default Asterisk chime"),
        new(PresetSystemExclamation, "Windows Exclamation",   "System default Exclamation alert"),
        new(PresetSystemBeep,        "Windows Default Beep",  "System default standard chime")
    ];

    public static IReadOnlyList<NotificationTypeDescriptor> NotificationTypes { get; } =
    [
        new(NotificationSoundType.CalendarReminder,   "CalendarReminder",   "Calendar Reminder",     "Pinned pill alert & overdue chimes",          "\uEA8F", "#FF5E36", PresetReminderBell),
        new(NotificationSoundType.CalendarEvent,      "CalendarEvent",      "Calendar Event Start",  "Scheduled calendar event start banner",       "\uE787", "#00E5FF", PresetEventMarimba),
        new(NotificationSoundType.FocusBreak,         "FocusBreak",         "Focus → Break",         "When a focus session ends for break",         "\uEC32", "#69F0AE", PresetBreakExhale),
        new(NotificationSoundType.FocusRestart,       "FocusRestart",       "Focus Restarted",       "When break ends and focus resumes",           "\uE768", "#FF5E36", PresetFocusRise),
        new(NotificationSoundType.CountdownComplete,  "CountdownComplete",  "Countdown Complete",    "When countdown timer reaches 00:00",          "\uE823", "#00E5FF", PresetTimerBeacon),
        new(NotificationSoundType.StopwatchTarget,    "StopwatchTarget",    "Stopwatch Time-Up",     "When stopwatch reaches its time limit",       "\uE917", "#FFD600", PresetStopwatchFinish),
        new(NotificationSoundType.HydrationMilestone, "HydrationMilestone", "Hydration Log / Goal",  "Water intake cup added or goal reached",      "\uEB42", "#29B6F6", PresetWaterDroplet),
        new(NotificationSoundType.PowerConnected,     "PowerConnected",     "Charger Connected",     "AC power adapter plugged in toast",           "\uE945", "#69F0AE", PresetPowerPlug),
        new(NotificationSoundType.PowerBattery,       "PowerBattery",       "On Battery Power",      "Charger disconnected / battery mode",         "\uEBA0", "#FFD54F", PresetPowerUnplug),
        new(NotificationSoundType.BatteryLow,         "BatteryLow",         "Battery Low Warning",   "Battery drops to 20% or below",               "\uEBB5", "#FF5E36", PresetLowBatteryAlert),
        new(NotificationSoundType.Greeting,           "Greeting",           "Startup & Greeting",    "Time-aware Dynamic Island greeting banner",   "\uE706", "#FFD54F", PresetGreetingShimmer),
        new(NotificationSoundType.QuickAction,        "QuickAction",        "Quick Actions & Snips", "Screen Snip, Color Pick & Quick Share",       "\uEF3C", "#B388FF", PresetSoftTick),
        new(NotificationSoundType.MediaTrackChange,   "MediaTrackChange",   "Now Playing Toast",     "Dynamic Island song-change banner",           "\uEC4F", "#EC407A", PresetNone)
    ];

    private readonly SettingsService _settings;
    private readonly object _lock = new();
    private readonly Dictionary<(string PresetId, int Volume), byte[]> _wavCache = new();
    private readonly Dictionary<NotificationSoundType, DateTime> _lastPlayedUtc = new();
    private readonly List<MediaPlayer> _activeMediaPlayers = new();
    private bool _disposed;

    public NotificationSoundService(SettingsService settings)
    {
        _settings = settings;
        EnsureDefaultMapEntries();
    }

    public void EnsureDefaultMapEntries()
    {
        var map = _settings.Current.NotificationSoundMap ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        bool added = false;
        foreach (var desc in NotificationTypes)
        {
            if (!map.ContainsKey(desc.Key))
            {
                map[desc.Key] = desc.DefaultPresetId;
                added = true;
            }
        }
        if (added)
        {
            _ = _settings.SaveAsync();
        }
    }

    public static string GetDefaultPresetFor(NotificationSoundType type) =>
        NotificationTypes.FirstOrDefault(d => d.Type == type)?.DefaultPresetId ?? PresetReminderBell;

    public string GetAssignedSound(NotificationSoundType type)
    {
        string key = type.ToString();
        if (_settings.Current.NotificationSoundMap != null &&
            _settings.Current.NotificationSoundMap.TryGetValue(key, out var val) &&
            !string.IsNullOrWhiteSpace(val))
        {
            return val;
        }
        return GetDefaultPresetFor(type);
    }

    public void SetAssignedSound(NotificationSoundType type, string presetOrFilePath, bool save = true)
    {
        _settings.Current.NotificationSoundMap ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        _settings.Current.NotificationSoundMap[type.ToString()] = string.IsNullOrWhiteSpace(presetOrFilePath)
            ? PresetNone
            : presetOrFilePath.Trim();

        if (save)
        {
            _ = _settings.SaveAsync();
        }
    }

    public void Play(NotificationSoundType type, bool bypassCategoryGate = false)
    {
        if (_disposed) return;

        var s = _settings.Current;
        if (!s.NotificationSoundsEnabled) return;
        int vol = Math.Clamp(s.NotificationVolumePercent, 0, 100);
        if (vol <= 0) return;

        if (!bypassCategoryGate)
        {
            if (type is NotificationSoundType.CalendarReminder or NotificationSoundType.CalendarEvent &&
                !s.ReminderSoundChimesEnabled)
            {
                return;
            }
            if (type is NotificationSoundType.FocusBreak or NotificationSoundType.FocusRestart
                    or NotificationSoundType.CountdownComplete or NotificationSoundType.StopwatchTarget &&
                !s.TimerSoundChimesEnabled)
            {
                return;
            }
        }

        string assigned = GetAssignedSound(type);
        if (string.Equals(assigned, PresetNone, StringComparison.OrdinalIgnoreCase)) return;

        lock (_lock)
        {
            DateTime now = DateTime.UtcNow;
            if (_lastPlayedUtc.TryGetValue(type, out var prev) && (now - prev).TotalMilliseconds < 350)
            {
                return;
            }
            _lastPlayedUtc[type] = now;
        }

        PlayInternal(assigned, vol, GetDefaultPresetFor(type));
    }

    public void Preview(string presetOrFilePath, NotificationSoundType fallbackType = NotificationSoundType.CalendarReminder)
    {
        if (_disposed) return;
        if (string.IsNullOrWhiteSpace(presetOrFilePath) ||
            string.Equals(presetOrFilePath, PresetNone, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        int vol = Math.Clamp(_settings.Current.NotificationVolumePercent, 0, 100);
        if (vol <= 0) vol = 75;
        PlayInternal(presetOrFilePath.Trim(), vol, GetDefaultPresetFor(fallbackType));
    }

    public void PlayTypePreview(NotificationSoundType type) =>
        Preview(GetAssignedSound(type), type);

    public static bool IsCustomFile(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        return value.Contains('\\') || value.Contains('/') ||
               (!BuiltInPresets.Any(p => string.Equals(p.Id, value, StringComparison.OrdinalIgnoreCase)) &&
                Path.HasExtension(value));
    }

    private void PlayInternal(string presetOrPath, int volumePercent, string fallbackPreset)
    {
        if (IsCustomFile(presetOrPath))
        {
            if (File.Exists(presetOrPath))
            {
                PlayCustomFile(presetOrPath, volumePercent);
                return;
            }
            presetOrPath = fallbackPreset;
        }

        switch (presetOrPath)
        {
            case PresetNone:
                return;
            case PresetSystemAsterisk:
                _ = Task.Run(() => { try { SystemSounds.Asterisk.Play(); } catch { } });
                return;
            case PresetSystemExclamation:
                _ = Task.Run(() => { try { SystemSounds.Exclamation.Play(); } catch { } });
                return;
            case PresetSystemBeep:
                _ = Task.Run(() => { try { SystemSounds.Beep.Play(); } catch { } });
                return;
        }

        byte[] wavBytes = GetOrBuildWav(presetOrPath, volumePercent, fallbackPreset);
        _ = Task.Run(() =>
        {
            if (_disposed) return;
            try
            {
                using var ms = new MemoryStream(wavBytes, writable: false);
                using var sp = new SoundPlayer(ms);
                sp.PlaySync();
            }
            catch { /* audio endpoint unavailable */ }
        });
    }

    private void PlayCustomFile(string filePath, int volumePercent)
    {
        string ext = Path.GetExtension(filePath).ToLowerInvariant();
        if (ext == ".wav")
        {
            _ = Task.Run(() =>
            {
                if (_disposed) return;
                try
                {
                    using var sp = new SoundPlayer(filePath);
                    sp.PlaySync();
                }
                catch { }
            });
            return;
        }

        void StartOnUi()
        {
            if (_disposed) return;
            try
            {
                var player = new MediaPlayer();
                player.Volume = Math.Clamp(volumePercent / 100.0, 0.0, 1.0);
                player.MediaEnded += (_, _) => CleanupMediaPlayer(player);
                player.MediaFailed += (_, _) => CleanupMediaPlayer(player);
                lock (_lock)
                {
                    _activeMediaPlayers.Add(player);
                }
                player.Open(new Uri(filePath, UriKind.Absolute));
                player.Play();
            }
            catch { }
        }

        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher != null && !dispatcher.CheckAccess())
        {
            dispatcher.BeginInvoke(StartOnUi);
        }
        else
        {
            StartOnUi();
        }
    }

    private void CleanupMediaPlayer(MediaPlayer player)
    {
        try
        {
            player.Stop();
            player.Close();
        }
        catch { }

        lock (_lock)
        {
            _activeMediaPlayers.Remove(player);
        }
    }

    private byte[] GetOrBuildWav(string presetId, int volumePercent, string fallbackPreset)
    {
        var key = (presetId, volumePercent);
        lock (_lock)
        {
            if (_wavCache.TryGetValue(key, out var cached))
            {
                return cached;
            }
        }

        double amp = Math.Clamp(volumePercent / 100.0, 0.0, 1.0);
        byte[] generated = presetId switch
        {
            PresetReminderBell    => BuildReminderBellWav(amp),
            PresetEventMarimba    => BuildEventMarimbaWav(amp),
            PresetBreakExhale     => BuildBreakExhaleWav(amp),
            PresetFocusRise       => BuildFocusRiseWav(amp),
            PresetTimerBeacon     => BuildTimerBeaconWav(amp),
            PresetStopwatchFinish => BuildStopwatchFinishWav(amp),
            PresetWaterDroplet    => BuildWaterDropletWav(amp),
            PresetPowerPlug       => BuildPowerPlugWav(amp),
            PresetPowerUnplug     => BuildPowerUnplugWav(amp),
            PresetLowBatteryAlert => BuildLowBatteryWav(amp),
            PresetGreetingShimmer => BuildGreetingShimmerWav(amp),
            PresetSoftTick        => BuildSoftTickWav(amp),
            _                     => presetId != fallbackPreset
                                        ? GetOrBuildWav(fallbackPreset, volumePercent, PresetReminderBell)
                                        : BuildReminderBellWav(amp)
        };

        lock (_lock)
        {
            if (_wavCache.Count > 40)
            {
                _wavCache.Clear();
            }
            _wavCache[key] = generated;
        }
        return generated;
    }

    // ── Studio PCM DSP Synthesizers ───────────────────────────────────────────

    private static byte[] BuildReminderBellWav(double amp)
    {
        return RenderPcm(0.62, amp, t =>
        {
            double s1 = BellNote(t, 0.00, 0.42, 880.0) * 0.65;
            double s2 = BellNote(t, 0.095, 0.48, 1318.51) * 0.85;
            return s1 + s2;
        });
    }

    private static byte[] BuildEventMarimbaWav(double amp)
    {
        return RenderPcm(0.58, amp, t =>
        {
            double n1 = MarimbaNote(t, 0.00, 0.24, 523.25) * 0.65;
            double n2 = MarimbaNote(t, 0.075, 0.26, 659.25) * 0.72;
            double n3 = MarimbaNote(t, 0.15, 0.36, 783.99) * 0.85;
            return n1 + n2 + n3;
        });
    }

    private static byte[] BuildBreakExhaleWav(double amp)
    {
        return RenderPcm(0.75, amp, t =>
        {
            double n1 = WarmPadNote(t, 0.00, 0.34, 783.99) * 0.62;
            double n2 = WarmPadNote(t, 0.13, 0.36, 659.25) * 0.68;
            double n3 = WarmPadNote(t, 0.27, 0.44, 523.25) * 0.78;
            return n1 + n2 + n3;
        });
    }

    private static byte[] BuildFocusRiseWav(double amp)
    {
        return RenderPcm(0.60, amp, t =>
        {
            double n1 = CrispTone(t, 0.00, 0.18, 523.25) * 0.62;
            double n2 = CrispTone(t, 0.065, 0.22, 783.99) * 0.72;
            double n3 = CrispTone(t, 0.13, 0.40, 1046.50) * 0.86;
            return n1 + n2 + n3;
        });
    }

    private static byte[] BuildTimerBeaconWav(double amp)
    {
        return RenderPcm(0.68, amp, t =>
        {
            double n1 = MarimbaNote(t, 0.00, 0.14, 880.0) * 0.70;
            double n2 = MarimbaNote(t, 0.14, 0.14, 880.0) * 0.72;
            double n3 = BellNote(t, 0.28, 0.36, 1108.73) * 0.90;
            return n1 + n2 + n3;
        });
    }

    private static byte[] BuildStopwatchFinishWav(double amp)
    {
        return RenderPcm(0.50, amp, t =>
        {
            double n1 = CrispTone(t, 0.00, 0.13, 1318.51) * 0.70;
            double n2 = CrispTone(t, 0.125, 0.32, 1567.98) * 0.88;
            return n1 + n2;
        });
    }

    private static byte[] BuildWaterDropletWav(double amp)
    {
        double dur = 0.28;
        int totalSamples = (int)(SampleRate * dur);
        short[] samples = new short[totalSamples];
        double phase1 = 0.0;
        double phase2 = 0.0;

        for (int i = 0; i < totalSamples; i++)
        {
            double t = (double)i / SampleRate;
            double sample = 0.0;

            if (t < 0.115)
            {
                double u = t / 0.115;
                double freq = 560.0 + 960.0 * Math.Pow(u, 1.35);
                phase1 += 2.0 * Math.PI * freq / SampleRate;
                double env = Math.Sin(Math.PI * u) * Math.Exp(-t * 14.0);
                sample += Math.Sin(phase1) * env * 0.85;
            }

            if (t >= 0.075 && t < 0.26)
            {
                double lt = t - 0.075;
                double u = lt / 0.185;
                double freq = 1120.0 + 680.0 * u;
                phase2 += 2.0 * Math.PI * freq / SampleRate;
                double env = Math.Sin(Math.PI * u) * Math.Exp(-lt * 16.0);
                sample += Math.Sin(phase2) * env * 0.50;
            }

            samples[i] = Quantize(sample, amp);
        }
        return EncodeWav16Mono(samples);
    }

    private static byte[] BuildPowerPlugWav(double amp)
    {
        return RenderPcm(0.46, amp, t =>
        {
            double n1 = WarmPadNote(t, 0.00, 0.22, 392.00) * 0.60;
            double n2 = CrispTone(t, 0.08, 0.32, 587.33) * 0.78;
            return n1 + n2;
        });
    }

    private static byte[] BuildPowerUnplugWav(double amp)
    {
        return RenderPcm(0.40, amp, t =>
        {
            double n1 = WarmPadNote(t, 0.00, 0.18, 523.25) * 0.60;
            double n2 = WarmPadNote(t, 0.09, 0.26, 392.00) * 0.55;
            return n1 + n2;
        });
    }

    private static byte[] BuildLowBatteryWav(double amp)
    {
        return RenderPcm(0.64, amp, t =>
        {
            double n1 = CrispTone(t, 0.00, 0.16, 587.33) * 0.72;
            double n2 = CrispTone(t, 0.12, 0.18, 440.00) * 0.68;
            double n3 = CrispTone(t, 0.30, 0.16, 587.33) * 0.74;
            double n4 = CrispTone(t, 0.42, 0.20, 440.00) * 0.70;
            return n1 + n2 + n3 + n4;
        });
    }

    private static byte[] BuildGreetingShimmerWav(double amp)
    {
        return RenderPcm(0.78, amp, t =>
        {
            double n1 = WarmPadNote(t, 0.00, 0.42, 523.25) * 0.45;
            double n2 = WarmPadNote(t, 0.08, 0.44, 659.25) * 0.45;
            double n3 = WarmPadNote(t, 0.16, 0.48, 783.99) * 0.45;
            double n4 = WarmPadNote(t, 0.24, 0.50, 987.77) * 0.48;
            return n1 + n2 + n3 + n4;
        });
    }

    private static byte[] BuildSoftTickWav(double amp)
    {
        double dur = 0.065;
        int totalSamples = (int)(SampleRate * dur);
        short[] samples = new short[totalSamples];
        double phase = 0.0;

        for (int i = 0; i < totalSamples; i++)
        {
            double t = (double)i / SampleRate;
            double u = t / dur;
            double freq = 960.0 - 440.0 * u;
            phase += 2.0 * Math.PI * freq / SampleRate;
            double env = Math.Min(1.0, t / 0.004) * Math.Exp(-t * 52.0);
            double sample = (Math.Sin(phase) * 0.8 + Math.Sin(phase * 2.0) * 0.2) * env * 0.72;
            samples[i] = Quantize(sample, amp);
        }
        return EncodeWav16Mono(samples);
    }

    private static double BellNote(double t, double start, double duration, double freq)
    {
        double lt = t - start;
        if (lt < 0 || lt > duration) return 0.0;
        double env = Math.Min(1.0, lt / 0.005) * Math.Exp(-lt * 7.5);
        double fadeOut = lt > duration - 0.03 ? Math.Max(0.0, (duration - lt) / 0.03) : 1.0;
        double w = 2.0 * Math.PI * freq * lt;
        return (Math.Sin(w) + 0.30 * Math.Sin(w * 2.0) * Math.Exp(-lt * 12.0) + 0.12 * Math.Sin(w * 3.0) * Math.Exp(-lt * 18.0))
               * env * fadeOut * 0.68;
    }

    private static double MarimbaNote(double t, double start, double duration, double freq)
    {
        double lt = t - start;
        if (lt < 0 || lt > duration) return 0.0;
        double env = Math.Min(1.0, lt / 0.004) * Math.Exp(-lt * 11.5);
        double fadeOut = lt > duration - 0.025 ? Math.Max(0.0, (duration - lt) / 0.025) : 1.0;
        double w = 2.0 * Math.PI * freq * lt;
        return (Math.Sin(w) + 0.24 * Math.Sin(w * 2.0) + 0.08 * Math.Sin(w * 4.0) * Math.Exp(-lt * 25.0))
               * env * fadeOut * 0.72;
    }

    private static double CrispTone(double t, double start, double duration, double freq)
    {
        double lt = t - start;
        if (lt < 0 || lt > duration) return 0.0;
        double env = Math.Min(1.0, lt / 0.006) * Math.Exp(-lt * 8.5);
        double fadeOut = lt > duration - 0.025 ? Math.Max(0.0, (duration - lt) / 0.025) : 1.0;
        double w = 2.0 * Math.PI * freq * lt;
        return (Math.Sin(w) + 0.20 * Math.Sin(w * 2.0)) * env * fadeOut * 0.72;
    }

    private static double WarmPadNote(double t, double start, double duration, double freq)
    {
        double lt = t - start;
        if (lt < 0 || lt > duration) return 0.0;
        double env = Math.Min(1.0, lt / 0.028) * Math.Exp(-lt * 5.2);
        double fadeOut = lt > duration - 0.04 ? Math.Max(0.0, (duration - lt) / 0.04) : 1.0;
        double w = 2.0 * Math.PI * freq * lt;
        return (Math.Sin(w) + 0.16 * Math.Sin(w * 2.0)) * env * fadeOut * 0.65;
    }

    private static byte[] RenderPcm(double durationSeconds, double amp, Func<double, double> generator)
    {
        int totalSamples = Math.Max(1, (int)(SampleRate * durationSeconds));
        short[] samples = new short[totalSamples];
        for (int i = 0; i < totalSamples; i++)
        {
            double t = (double)i / SampleRate;
            samples[i] = Quantize(generator(t), amp);
        }
        return EncodeWav16Mono(samples);
    }

    private static short Quantize(double sample, double amp)
    {
        double shaped = Math.Tanh(sample * 0.92) * Math.Clamp(amp, 0.0, 1.0) * 0.78;
        return (short)Math.Clamp(shaped * short.MaxValue, short.MinValue, short.MaxValue);
    }

    private static byte[] EncodeWav16Mono(short[] samples)
    {
        int dataBytes = samples.Length * 2;
        using var ms = new MemoryStream(44 + dataBytes);
        using var bw = new BinaryWriter(ms, Encoding.ASCII);

        bw.Write(Encoding.ASCII.GetBytes("RIFF"));
        bw.Write(36 + dataBytes);
        bw.Write(Encoding.ASCII.GetBytes("WAVE"));
        bw.Write(Encoding.ASCII.GetBytes("fmt "));
        bw.Write(16);               // PCM chunk size
        bw.Write((short)1);         // PCM format
        bw.Write((short)1);         // Mono
        bw.Write(SampleRate);
        bw.Write(SampleRate * 2);   // Byte rate
        bw.Write((short)2);         // Block align
        bw.Write((short)16);        // Bits per sample
        bw.Write(Encoding.ASCII.GetBytes("data"));
        bw.Write(dataBytes);
        foreach (short s in samples)
        {
            bw.Write(s);
        }
        bw.Flush();
        return ms.ToArray();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        List<MediaPlayer> players;
        lock (_lock)
        {
            _wavCache.Clear();
            players = _activeMediaPlayers.ToList();
            _activeMediaPlayers.Clear();
        }

        if (players.Count > 0)
        {
            Application.Current?.Dispatcher.BeginInvoke(() =>
            {
                foreach (var p in players)
                {
                    try { p.Stop(); p.Close(); } catch { }
                }
            });
        }
    }
}
