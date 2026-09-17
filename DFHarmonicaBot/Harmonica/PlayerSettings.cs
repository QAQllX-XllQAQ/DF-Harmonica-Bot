using System;

namespace DFHarmonicaBot.Harmonica
{
    /// <summary>
    /// 和弦（同一时刻多个音）的处理方式。口琴是单音乐器，一次只能出一个音。
    /// </summary>
    public enum ChordMode
    {
        /// <summary>只吹最高音（默认，最接近“主旋律”听感）。</summary>
        Highest = 0,

        /// <summary>只吹最低音。</summary>
        Lowest = 1,

        /// <summary>只吹中间音（按音高排序取中位数；偶数个取靠上的那个）。</summary>
        Middle = 3,

        /// <summary>全部保留，重叠的音依次顺延到前一个音之后。</summary>
        Defer = 2
    }

    /// <summary>
    /// 输入兼容档位：三个物理毫秒下限的预设组合，取值与 Dr-hydra/Delta-Force-Harmonica 的
    /// TIMING_TIERS 一致（该项目的默认档是「标准」）。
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

    public static class TimingTiers
    {
        public static readonly TimingTier[] All = { TimingTier.Safe, TimingTier.Standard, TimingTier.Aggressive };

        public static string Label(TimingTier tier)
        {
            switch (tier)
            {
                case TimingTier.Safe: return "稳健";
                case TimingTier.Aggressive: return "极限";
                default: return "标准";
            }
        }

        public static string Hint(TimingTier tier)
        {
            switch (tier)
            {
                case TimingTier.Safe: return "30fps / 卡顿机器";
                case TimingTier.Aggressive: return "高帧率，跟快歌";
                default: return "60fps，推荐";
            }
        }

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
    }

    /// <summary>
    /// 演奏参数。播放前可随时改，下次 Play 生效（速度/移调可实时生效）。
    /// </summary>
    public class PlayerSettings
    {
        /// <summary>中音 do 对应的 MIDI 音高，60 = C4。</summary>
        public int BaseNote = 60;

        /// <summary>整体移调（半音）。</summary>
        public int Transpose = 0;

        /// <summary>超出音域时是否按八度折回可演奏范围（关闭则直接丢弃）。</summary>
        public bool FoldOctaves = true;

        public ChordMode Chord = ChordMode.Highest;

        /// <summary>
        /// 和弦判定窗口（毫秒）：起音相差不超过该值的音符视为和弦，只保留一个。
        /// 默认 45，与参考实现一致（它们的数值来自音频转谱的抖动；MIDI 输入可以调小到 15~25，
        /// 这样极快的旋律跑动不会被误判成和弦）。
        /// </summary>
        public double ChordWindowMs = 45.0;

        /// <summary>反转八度修饰键：勾选后左键 = 升八度、右键 = 降八度。</summary>
        public bool InvertOctaveButtons = false;

        /// <summary>输入兼容档位（三个毫秒下限的预设）。默认「标准」，与参考实现一致。</summary>
        public TimingTier Tier = TimingTier.Standard;

        /// <summary>修饰键需提前多少毫秒按下（游戏按帧采样，太小会漏音）。</summary>
        public int LeadMs = 40;

        /// <summary>每次按键最短按住时长（毫秒），保证游戏能读到。</summary>
        public int MinHoldMs = 45;

        /// <summary>相邻按键事件之间的最小间隔（毫秒）。</summary>
        public int GapMs = 40;

        /// <summary>播放速度倍率。</summary>
        public double Speed = 1.0;

        /// <summary>开始播放前的倒计时秒数，留时间切回游戏。</summary>
        public int CountdownSeconds = 3;

        /// <summary>是否只在游戏窗口处于前台时发送按键。</summary>
        public bool FocusGuard = true;

        /// <summary>前台窗口进程名关键字（不区分大小写）。</summary>
        public string FocusKeyword = "DeltaForceClient";

        public PlayerSettings Clone()
        {
            return (PlayerSettings)MemberwiseClone();
        }
    }
}
