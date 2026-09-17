using System;
using System.Globalization;
using System.IO;
using DFHarmonicaBot.Harmonica;

namespace DFHarmonicaBot.Services
{
    /// <summary>
    /// 极简设置持久化：%LOCALAPPDATA%\DFHarmonicaBot\settings.ini（key=value 文本，好读好改）。
    /// </summary>
    public static class SettingsStore
    {
        private static string Folder
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DFHarmonicaBot"); }
        }

        public static string SettingsPath
        {
            get { return Path.Combine(Folder, "settings.ini"); }
        }

        public static string LogPath
        {
            get { return Path.Combine(Folder, "play.log"); }
        }

        public static string LastMidiFolder = "";

        public static PlayerSettings Load()
        {
            var settings = new PlayerSettings();
            try
            {
                if (!File.Exists(SettingsPath))
                    return settings;

                foreach (var raw in File.ReadAllLines(SettingsPath))
                {
                    var line = raw.Trim();
                    if (line.Length == 0 || line.StartsWith("#"))
                        continue;

                    var separator = line.IndexOf('=');
                    if (separator <= 0)
                        continue;

                    var key = line.Substring(0, separator).Trim();
                    var value = line.Substring(separator + 1).Trim();

                    switch (key)
                    {
                        case "Tier": settings.Tier = (TimingTier)ParseInt(value, (int)settings.Tier); break;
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
                        case "LastMidiFolder": LastMidiFolder = value; break;
                    }
                }
            }
            catch (Exception)
            {
                // 配置坏了就用默认值，不要因此打不开程序
            }

            Clamp(settings);
            return settings;
        }

        public static void Save(PlayerSettings settings)
        {
            try
            {
                Clamp(settings);
                Directory.CreateDirectory(Folder);

                var lines = new[]
                {
                    "# DF 口琴自动演奏器设置",
                    "Tier=" + ((int)settings.Tier).ToString(CultureInfo.InvariantCulture),
                    "BaseNote=" + settings.BaseNote.ToString(CultureInfo.InvariantCulture),
                    "Transpose=" + settings.Transpose.ToString(CultureInfo.InvariantCulture),
                    "FoldOctaves=" + settings.FoldOctaves,
                    "Chord=" + settings.Chord,
                    "ChordWindowMs=" + settings.ChordWindowMs.ToString("0.#", CultureInfo.InvariantCulture),
                    "InvertOctaveButtons=" + settings.InvertOctaveButtons,
                    "LeadMs=" + settings.LeadMs.ToString(CultureInfo.InvariantCulture),
                    "MinHoldMs=" + settings.MinHoldMs.ToString(CultureInfo.InvariantCulture),
                    "GapMs=" + settings.GapMs.ToString(CultureInfo.InvariantCulture),
                    "Speed=" + settings.Speed.ToString("0.###", CultureInfo.InvariantCulture),
                    "CountdownSeconds=" + settings.CountdownSeconds.ToString(CultureInfo.InvariantCulture),
                    "FocusGuard=" + settings.FocusGuard,
                    "FocusKeyword=" + settings.FocusKeyword,
                    "LastMidiFolder=" + LastMidiFolder
                };

                File.WriteAllLines(SettingsPath, lines);
            }
            catch (Exception)
            {
                // 写不进去就算了，不影响演奏
            }
        }

        public static void Clamp(PlayerSettings settings)
        {
            // 越界时取最接近的边界值，而不是弹回默认值：
            // 之前「填 5 结果被悄悄改回 45」看起来就像输入框坏了。
            settings.BaseNote = ClampInt(settings.BaseNote, 0, 127);
            settings.Transpose = ClampInt(settings.Transpose, -48, 48);
            settings.ChordWindowMs = ClampDouble(settings.ChordWindowMs, 1.0, 200.0);
            settings.LeadMs = ClampInt(settings.LeadMs, 0, 200);
            settings.MinHoldMs = ClampInt(settings.MinHoldMs, 5, 1000);
            settings.GapMs = ClampInt(settings.GapMs, 5, 200);
            settings.Speed = ClampDouble(settings.Speed, 0.25, 2.5);
            settings.CountdownSeconds = ClampInt(settings.CountdownSeconds, 0, 30);

            if (string.IsNullOrEmpty(settings.FocusKeyword))
                settings.FocusKeyword = "DeltaForceClient";
        }

        public static int ClampInt(int value, int min, int max)
        {
            return value < min ? min : (value > max ? max : value);
        }

        public static double ClampDouble(double value, double min, double max)
        {
            return value < min ? min : (value > max ? max : value);
        }

        public static void AppendLog(string message)
        {
            try
            {
                Directory.CreateDirectory(Folder);
                File.AppendAllText(LogPath, DateTime.Now.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture) + "  " + message + Environment.NewLine);
            }
            catch (Exception)
            {
                // 日志失败不影响演奏
            }
        }

        private static int ParseInt(string value, int fallback)
        {
            int parsed;
            return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed) ? parsed : fallback;
        }

        private static double ParseDouble(string value, double fallback)
        {
            double parsed;
            return double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out parsed) ? parsed : fallback;
        }

        private static bool ParseBool(string value, bool fallback)
        {
            bool parsed;
            return bool.TryParse(value, out parsed) ? parsed : fallback;
        }

        private static ChordMode ParseEnum(string value, ChordMode fallback)
        {
            try
            {
                return (ChordMode)Enum.Parse(typeof(ChordMode), value, true);
            }
            catch (Exception)
            {
                return fallback;
            }
        }
    }
}
