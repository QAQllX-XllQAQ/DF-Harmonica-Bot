namespace DFHarmonicaBot.Harmonica;

/// <summary>
/// 和弦（同一时刻多个音）的处理方式。口琴是单音乐器，一次只能出一个音。
/// </summary>
public enum ChordMode
{
    /// <summary>只吹最高音（默认，最接近“主旋律”听感）。</summary>
    Highest = 0,

    /// <summary>只吹最低音。</summary>
    Lowest = 1,

    /// <summary>全部保留，重叠的音依次顺延到前一个音之后。</summary>
    Defer = 2,

    /// <summary>只吹中间音（按音高排序取中位数；偶数个取靠上的那个）。</summary>
    Middle = 3
}

/// <summary>
/// 输入兼容档位：三个物理毫秒下限的预设组合，取值与 Dr-hydra/Delta-Force-Harmonica 的 TIMING_TIERS 一致。
/// </summary>
public enum TimingTier
{
    /// <summary>30fps / 卡顿机器。</summary>
    Safe = 0,

    /// <summary>60fps，推荐。</summary>
    Standard = 1,

    /// <summary>高帧率，跟快歌。</summary>
    Aggressive = 2
}

/// <summary>试听音频后端。</summary>
public enum PreviewAudioEngine
{
    /// <summary>内置口琴簧片 DSP 合成器（默认，无需系统 GS 软波表，低延迟无卡音）。</summary>
    BuiltInSynth = 0,

    /// <summary>系统 MIDI 合成器（Windows Microsoft GS Wavetable Synth）。</summary>
    SystemMidi = 1
}

/// <summary>界面主题。</summary>
public enum AppThemeMode
{
    Dark = 0,
    Light = 1
}

public static class TimingTiers
{
    public static readonly TimingTier[] All = { TimingTier.Safe, TimingTier.Standard, TimingTier.Aggressive };

    public static string Label(TimingTier tier) => tier switch
    {
        TimingTier.Safe => "稳健",
        TimingTier.Aggressive => "极限",
        _ => "标准"
    };

    public static string Hint(TimingTier tier) => tier switch
    {
        TimingTier.Safe => "30fps / 卡顿机器",
        TimingTier.Aggressive => "高帧率，跟快歌",
        _ => "60fps，推荐"
    };

    /// <summary>按档位写回三个毫秒下限（提前量 / 间隔 / 最短按住）。</summary>
    public static void Apply(TimingTier tier, PlayerSettings settings)
    {
        switch (tier)
        {
            case TimingTier.Safe:
                settings.LeadMs = 70;
                settings.GapMs = 70;
                settings.MinHoldMs = 80;
                break;
            case TimingTier.Aggressive:
                settings.LeadMs = 20;
                settings.GapMs = 18;
                settings.MinHoldMs = 22;
                break;
            default:
                settings.LeadMs = 40;
                settings.GapMs = 40;
                settings.MinHoldMs = 45;
                break;
        }
    }

    /// <summary>零分配检测当前三个数值对应的预设档位；不匹配则返回 null（自定义）。</summary>
    public static TimingTier? Detect(int leadMs, int gapMs, int minHoldMs)
    {
        if (leadMs == 70 && gapMs == 70 && minHoldMs == 80) return TimingTier.Safe;
        if (leadMs == 40 && gapMs == 40 && minHoldMs == 45) return TimingTier.Standard;
        if (leadMs == 20 && gapMs == 18 && minHoldMs == 22) return TimingTier.Aggressive;
        return null;
    }
}

/// <summary>
/// 演奏与界面持久化参数。
/// </summary>
public sealed class PlayerSettings
{
    public const int MaxRecentFiles = 10;

    /// <summary>中音 do 对应的 MIDI 音高，60 = C4。</summary>
    public int BaseNote { get; set; } = 60;

    /// <summary>整体移调（半音）。</summary>
    public int Transpose { get; set; } = 0;

    /// <summary>超出音域时是否按八度折回可演奏范围（关闭则直接丢弃）。</summary>
    public bool FoldOctaves { get; set; } = true;

    public ChordMode Chord { get; set; } = ChordMode.Highest;

    /// <summary>和弦判定窗口（毫秒）：起音相差不超过该值的音符视为和弦。</summary>
    public double ChordWindowMs { get; set; } = 45.0;

    /// <summary>反转八度修饰键：勾选后左键 = 升八度、右键 = 降八度。</summary>
    public bool InvertOctaveButtons { get; set; } = false;

    /// <summary>输入兼容档位。</summary>
    public TimingTier Tier { get; set; } = TimingTier.Standard;

    /// <summary>修饰键需提前多少毫秒按下（游戏按帧采样，太小会漏音）。</summary>
    public int LeadMs { get; set; } = 40;

    /// <summary>每次按键最短按住时长（毫秒），保证游戏能读到。</summary>
    public int MinHoldMs { get; set; } = 45;

    /// <summary>相邻按键事件之间的最小间隔（毫秒）。</summary>
    public int GapMs { get; set; } = 40;

    /// <summary>播放速度倍率。</summary>
    public double Speed { get; set; } = 1.0;

    /// <summary>开始播放前的倒计时秒数，留时间切回游戏。</summary>
    public int CountdownSeconds { get; set; } = 3;

    /// <summary>是否只在游戏窗口处于前台时发送按键。</summary>
    public bool FocusGuard { get; set; } = true;

    /// <summary>前台窗口进程名关键字（不区分大小写）。</summary>
    public string FocusKeyword { get; set; } = "DeltaForceClient";

    /// <summary>是否自动过滤混合音轨（Format 0 MIDI）中的 Channel 9 打击乐鼓点。</summary>
    public bool FilterPercussionChannel { get; set; } = true;

    /// <summary>试听音频后端。</summary>
    public PreviewAudioEngine PreviewEngine { get; set; } = PreviewAudioEngine.BuiltInSynth;

    /// <summary>界面主题。</summary>
    public AppThemeMode ThemeMode { get; set; } = AppThemeMode.Dark;

    /// <summary>全局热键：开始/暂停/继续。</summary>
    public string HotkeyPlayPause { get; set; } = "F6";

    /// <summary>全局热键：紧急停止并松开全部按键。</summary>
    public string HotkeyStop { get; set; } = "F7";

    /// <summary>全局热键：回到开头。</summary>
    public string HotkeyRewind { get; set; } = "F8";

    /// <summary>最近打开的 MIDI 文件列表。</summary>
    public List<string> RecentFiles { get; set; } = new();

    public PlayerSettings Clone()
    {
        var clone = (PlayerSettings)MemberwiseClone();
        clone.RecentFiles = new List<string>(RecentFiles ?? Enumerable.Empty<string>());
        return clone;
    }

    public void AddRecentFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;

        RecentFiles.RemoveAll(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
        RecentFiles.Insert(0, path);
        if (RecentFiles.Count > MaxRecentFiles)
            RecentFiles.RemoveRange(MaxRecentFiles, RecentFiles.Count - MaxRecentFiles);
    }
}
