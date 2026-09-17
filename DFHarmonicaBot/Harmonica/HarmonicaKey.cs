using System;

namespace DFHarmonicaBot.Harmonica
{
    /// <summary>
    /// 口琴底排音位键（游戏内从左到右：Z X C V B N M ,）。
    /// </summary>
    public enum HarmonicaKey
    {
        Z = 0,
        X = 1,
        C = 2,
        V = 3,
        B = 4,
        N = 5,
        M = 6,
        Comma = 7
    }

    /// <summary>
    /// 鼠标修饰键（按住生效，影响按下的那一刻所敲的音位）。
    /// </summary>
    [Flags]
    public enum HarmonicaModifier
    {
        None = 0,

        /// <summary>按住鼠标左键：整排降一个八度。</summary>
        Low = 1,

        /// <summary>按住鼠标中键：升半音（#）。</summary>
        Sharp = 2,

        /// <summary>按住鼠标右键：整排升一个八度。</summary>
        High = 4
    }

    public enum MouseButton
    {
        Left = 0,
        Middle = 1,
        Right = 2
    }

    /// <summary>
    /// 一个可演奏位置：音位键 + 修饰键组合，对应相对基准音的半音偏移。
    /// </summary>
    public struct HarmonicaPosition
    {
        public HarmonicaKey Key;
        public HarmonicaModifier Modifiers;

        /// <summary>相对基准音（中音 do）的半音数。</summary>
        public int Offset;

        public override string ToString()
        {
            return HarmonicaKeyMap.KeyLabel(Key) + " + " + HarmonicaKeyMap.ModifierLabel(Modifiers);
        }
    }
}
