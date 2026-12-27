using System.Globalization;
using DFHarmonicaBot.Harmonica;

namespace DFHarmonicaBot.Services;

/// <summary>
/// 极简设置持久化：%LOCALAPPDATA%\DFHarmonicaBot\settings.ini。
/// 原子写临时文件再替换，并对 NaN/Infinity 做安全防御。
/// </summary>
public sealed class SettingsStore
{
    private readonly string _folder;

    public SettingsStore(string? customFolder = null)
    {
        _folder = string.IsNullOrWhiteSpace(customFolder)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DFHarmonicaBot")
            : customFolder;
    }

    public static SettingsStore Default { get; } = new();

    public string Folder => _folder;
    public string SettingsPath => Path.Combine(_folder, "settings.ini");
    public string LogPath => Path.Combine(_folder, "play.log");
    public string LastMidiFolder { get; set; } = "";

    public PlayerSettings Load()
    {
        var settings = new PlayerSettings();
        try
        {
            if (!File.Exists(SettingsPath))
                return settings;

            var recentFiles = new List<string>();
            foreach (var raw in File.ReadAllLines(SettingsPath))
            {
                var line = raw.Trim();
                if (line.Length == 0 || line.StartsWith('#'))
                    continue;

                var separator = line.IndexOf('=');
                if (separator <= 0)
                    continue;

                var key = line[..separator].Trim();
                var value = line[(separator + 1)..].Trim();

                switch (key)
                {
                    case "Tier":
                        var tierVal = ParseInt(value, (int)settings.Tier);
                        settings.Tier = Enum.IsDefined(typeof(TimingTier), tierVal) ? (TimingTier)tierVal : TimingTier.Standard;
                        break;
                    case "BaseNote": settings.BaseNote = ParseInt(value, settings.BaseNote); break;
                    case "Transpose": settings.Transpose = ParseInt(value, settings.Transpose); break;
                    case "FoldOctaves": settings.FoldOctaves = ParseBool(value, settings.FoldOctaves); break;
                    case "Chord": settings.Chord = ParseEnum(value, settings.Chord); break;
                    case "ChordWindowMs": settings.ChordWindowMs = ParseDouble(value, settings.ChordWindowMs); break;
                    case "InvertOctaveButtons": settings.InvertOctaveButtons = ParseBool(value, settings.InvertOctaveButtons); break;
                    case "LeadMs": settings.LeadMs = ParseInt(value, settings.LeadMs); break;
                    case "MinHoldMs": settings.MinHoldMs = ParseInt(value, settings.MinHoldMs); break;
                    case "GapMs": settings.GapMs = ParseInt(value, settings.GapMs); break;
                    case "Speed": settings.Speed = ParseDouble(value, settings.Speed); break;
                    case "CountdownSeconds": settings.CountdownSeconds = ParseInt(value, settings.CountdownSeconds); break;
                    case "FocusGuard": settings.FocusGuard = ParseBool(value, settings.FocusGuard); break;
                    case "FocusKeyword": settings.FocusKeyword = value; break;
                    case "FilterPercussionChannel": settings.FilterPercussionChannel = ParseBool(value, settings.FilterPercussionChannel); break;
                    case "PreviewEngine": settings.PreviewEngine = ParseEnum(value, settings.PreviewEngine); break;
                    case "ThemeMode": settings.ThemeMode = ParseEnum(value, settings.ThemeMode); break;
                    case "HotkeyPlayPause": if (!string.IsNullOrWhiteSpace(value)) settings.HotkeyPlayPause = value; break;
                    case "HotkeyStop": if (!string.IsNullOrWhiteSpace(value)) settings.HotkeyStop = value; break;
                    case "HotkeyRewind": if (!string.IsNullOrWhiteSpace(value)) settings.HotkeyRewind = value; break;
                    case "LastMidiFolder": LastMidiFolder = value; break;
                    case "RecentFile":
                        if (!string.IsNullOrWhiteSpace(value) && recentFiles.Count < PlayerSettings.MaxRecentFiles)
                            recentFiles.Add(value);
                        break;
                }
            }

            settings.RecentFiles = recentFiles;
        }
        catch
        {
            // 配置损坏时回退默认值
        }

        Clamp(settings);
        return settings;
    }

    public void Save(PlayerSettings settings)
    {
        try
        {
            Clamp(settings);
            Directory.CreateDirectory(_folder);

            var lines = new List<string>(24 + settings.RecentFiles.Count)
            {
                "# DF 口琴自动演奏器设置",
                $"Tier={(int)settings.Tier}",
                $"BaseNote={settings.BaseNote}",
                $"Transpose={settings.Transpose}",
                $"FoldOctaves={settings.FoldOctaves}",
                $"Chord={settings.Chord}",
                $"ChordWindowMs={settings.ChordWindowMs.ToString("0.###", CultureInfo.InvariantCulture)}",
                $"InvertOctaveButtons={settings.InvertOctaveButtons}",
                $"LeadMs={settings.LeadMs}",
                $"MinHoldMs={settings.MinHoldMs}",
                $"GapMs={settings.GapMs}",
                $"Speed={settings.Speed.ToString("0.###", CultureInfo.InvariantCulture)}",
                $"CountdownSeconds={settings.CountdownSeconds}",
                $"FocusGuard={settings.FocusGuard}",
                $"FocusKeyword={settings.FocusKeyword}",
                $"FilterPercussionChannel={settings.FilterPercussionChannel}",
                $"PreviewEngine={settings.PreviewEngine}",
                $"ThemeMode={settings.ThemeMode}",
                $"HotkeyPlayPause={settings.HotkeyPlayPause}",
                $"HotkeyStop={settings.HotkeyStop}",
                $"HotkeyRewind={settings.HotkeyRewind}",
                $"LastMidiFolder={LastMidiFolder}"
            };

            foreach (var recent in settings.RecentFiles.Take(PlayerSettings.MaxRecentFiles))
            {
                if (!string.IsNullOrWhiteSpace(recent))
                    lines.Add($"RecentFile={recent}");
            }

            var tmpPath = SettingsPath + ".tmp";
            File.WriteAllLines(tmpPath, lines);
            File.Move(tmpPath, SettingsPath, overwrite: true);
        }
        catch
        {
            // 写盘失败不影响演奏
        }
    }

    public static void Clamp(PlayerSettings settings)
    {
        settings.BaseNote = ClampInt(settings.BaseNote, 0, 127);
        settings.Transpose = ClampInt(settings.Transpose, -48, 48);
        settings.ChordWindowMs = ClampDouble(settings.ChordWindowMs, 1.0, 200.0, 45.0);
        settings.LeadMs = ClampInt(settings.LeadMs, 0, 200);
        settings.MinHoldMs = ClampInt(settings.MinHoldMs, 5, 1000);
        settings.GapMs = ClampInt(settings.GapMs, 5, 200);
        settings.Speed = ClampDouble(settings.Speed, 0.25, 2.5, 1.0);
        settings.CountdownSeconds = ClampInt(settings.CountdownSeconds, 0, 30);

        if (string.IsNullOrWhiteSpace(settings.FocusKeyword))
            settings.FocusKeyword = "DeltaForceClient";
        if (string.IsNullOrWhiteSpace(settings.HotkeyPlayPause))
            settings.HotkeyPlayPause = "F6";
        if (string.IsNullOrWhiteSpace(settings.HotkeyStop))
            settings.HotkeyStop = "F7";
        if (string.IsNullOrWhiteSpace(settings.HotkeyRewind))
            settings.HotkeyRewind = "F8";
    }

    public static int ClampInt(int value, int min, int max)
        => value < min ? min : (value > max ? max : value);

    public static double ClampDouble(double value, double min, double max, double fallback = 0.0)
    {
        if (!double.IsFinite(value))
            return fallback < min ? min : (fallback > max ? max : fallback);
        return value < min ? min : (value > max ? max : value);
    }

    private static int ParseInt(string value, int fallback)
        => int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : fallback;

    private static double ParseDouble(string value, double fallback)
        => double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) && double.IsFinite(parsed)
            ? parsed
            : fallback;

    private static bool ParseBool(string value, bool fallback)
        => bool.TryParse(value, out var parsed) ? parsed : fallback;

    private static TEnum ParseEnum<TEnum>(string value, TEnum fallback) where TEnum : struct, Enum
        => Enum.TryParse<TEnum>(value, ignoreCase: true, out var parsed) && Enum.IsDefined(parsed) ? parsed : fallback;
}
