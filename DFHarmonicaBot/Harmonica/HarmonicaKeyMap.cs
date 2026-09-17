using System;
using System.Collections.Generic;
using System.Text;

namespace DFHarmonicaBot.Harmonica
{
    /// <summary>
    /// 口琴键位表：音位键 = 大调音阶，鼠标三键 = 修饰态。
    ///
    /// 可演奏范围：低音 do（-12）到 高高音 #do（+25），共 38 个半音，全部半音齐备。
    /// </summary>
    public static class HarmonicaKeyMap
    {
        public const int MinOffset = -12;
        public const int MaxOffset = 25;

        /// <summary>音位键，按游戏内底排从左到右的顺序。</summary>
        public static readonly HarmonicaKey[] Keys =
        {
            HarmonicaKey.Z, HarmonicaKey.X, HarmonicaKey.C, HarmonicaKey.V,
            HarmonicaKey.B, HarmonicaKey.N, HarmonicaKey.M, HarmonicaKey.Comma
        };

        /// <summary>每个音位键相对中音 do 的半音偏移（大调音阶；逗号 = 高音 do）。</summary>
        public static readonly int[] KeyOffsets = { 0, 2, 4, 5, 7, 9, 11, 12 };

        private static readonly string[] KeyLabels = { "Z", "X", "C", "V", "B", "N", "M", "," };

        /// <summary>修饰态枚举顺序即平局时的优先级：无修饰 &gt; 半音 &gt; 降八度 &gt; 降八度半音 &gt; 升八度 &gt; 升八度半音。</summary>
        private static readonly HarmonicaModifier[] ModifierCombinations =
        {
            HarmonicaModifier.None,
            HarmonicaModifier.Sharp,
            HarmonicaModifier.Low,
            HarmonicaModifier.Low | HarmonicaModifier.Sharp,
            HarmonicaModifier.High,
            HarmonicaModifier.High | HarmonicaModifier.Sharp
        };

        private static readonly HarmonicaPosition[] Positions = BuildPositions();

        private static readonly string[] DegreeNames =
        {
            "do", "#do", "re", "#re", "mi", "fa", "#fa", "sol", "#sol", "la", "#la", "si"
        };

        public static IList<HarmonicaPosition> AllPositions
        {
            get { return Positions; }
        }

        /// <summary>八度修饰的三种取值（与参考实现一致）。</summary>
        public static readonly int[] OctaveModifiers = { -1, 0, 1 };

        /// <summary>
        /// 列出某个半音偏移的**所有**候选按法（同音异键）。
        /// 枚举顺序与 Dr-hydra/Delta-Force-Harmonica 的 candidatesForPitch 一致：
        /// 音位键从左到右 → 八度修饰 -1/0/+1 → 半音 false/true。
        /// 动态规划的平局判定依赖这个顺序，不要改动。
        /// </summary>
        public static List<HarmonicaPosition> CandidatesForOffset(int offset)
        {
            var candidates = new List<HarmonicaPosition>();

            for (var keyIndex = 0; keyIndex < Keys.Length; keyIndex++)
            {
                foreach (var octaveModifier in OctaveModifiers)
                {
                    foreach (var sharp in new[] { false, true })
                    {
                        if (KeyOffsets[keyIndex] + octaveModifier * 12 + (sharp ? 1 : 0) != offset)
                            continue;

                        var modifiers = HarmonicaModifier.None;
                        if (octaveModifier < 0) modifiers |= HarmonicaModifier.Low;
                        if (octaveModifier > 0) modifiers |= HarmonicaModifier.High;
                        if (sharp) modifiers |= HarmonicaModifier.Sharp;

                        candidates.Add(new HarmonicaPosition
                        {
                            Key = Keys[keyIndex],
                            Modifiers = modifiers,
                            Offset = offset
                        });
                    }
                }
            }

            return candidates;
        }

        /// <summary>按键下标（Z=0 … ,=7），指法代价用。</summary>
        public static int KeyIndexOf(HarmonicaKey key)
        {
            return (int)key;
        }

        /// <summary>修饰态里的八度分量：-1 / 0 / +1。</summary>
        public static int OctaveModifierOf(HarmonicaModifier modifiers)
        {
            if ((modifiers & HarmonicaModifier.Low) != 0) return -1;
            if ((modifiers & HarmonicaModifier.High) != 0) return 1;
            return 0;
        }

        public static bool IsSharp(HarmonicaModifier modifiers)
        {
            return (modifiers & HarmonicaModifier.Sharp) != 0;
        }

        private static HarmonicaPosition[] BuildPositions()
        {
            var list = new List<HarmonicaPosition>();
            foreach (var modifiers in ModifierCombinations)
            {
                var modifierOffset = 0;
                if ((modifiers & HarmonicaModifier.Low) != 0) modifierOffset -= 12;
                if ((modifiers & HarmonicaModifier.High) != 0) modifierOffset += 12;
                if ((modifiers & HarmonicaModifier.Sharp) != 0) modifierOffset += 1;

                for (var i = 0; i < Keys.Length; i++)
                {
                    list.Add(new HarmonicaPosition
                    {
                        Key = Keys[i],
                        Modifiers = modifiers,
                        Offset = KeyOffsets[i] + modifierOffset
                    });
                }
            }

            return list.ToArray();
        }

        /// <summary>
        /// 把一个半音偏移解析成具体的「音位键 + 修饰键」。
        /// 优先选与当前修饰态差异最小的位置，其次选修饰键更少的位置，减少按键状态切换。
        /// </summary>
        public static bool TryResolve(int offset, HarmonicaModifier current, out HarmonicaPosition position)
        {
            var bestScore = int.MaxValue;
            position = default(HarmonicaPosition);

            for (var i = 0; i < Positions.Length; i++)
            {
                var candidate = Positions[i];
                if (candidate.Offset != offset)
                    continue;

                var score = (CountBits(candidate.Modifiers ^ current) << 3) | CountBits(candidate.Modifiers);
                if (score < bestScore)
                {
                    bestScore = score;
                    position = candidate;
                }
            }

            return bestScore != int.MaxValue;
        }

        /// <summary>取该位置需要的鼠标按键集合（按当前设置决定左/右键是升还是降）。</summary>
        public static void GetMouseButtons(HarmonicaModifier modifiers, bool invertOctaveButtons, out MouseButton[] buttons)
        {
            var down = (modifiers & HarmonicaModifier.Low) != 0;
            var up = (modifiers & HarmonicaModifier.High) != 0;
            var sharp = (modifiers & HarmonicaModifier.Sharp) != 0;

            if (invertOctaveButtons)
            {
                var swap = down;
                down = up;
                up = swap;
            }

            var list = new List<MouseButton>(3);
            if (down) list.Add(MouseButton.Left);
            if (up) list.Add(MouseButton.Right);
            if (sharp) list.Add(MouseButton.Middle);
            buttons = list.ToArray();
        }

        public static string KeyLabel(HarmonicaKey key)
        {
            return KeyLabels[(int)key];
        }

        public static string ModifierLabel(HarmonicaModifier modifiers)
        {
            if (modifiers == HarmonicaModifier.None)
                return "无修饰";

            var parts = new List<string>(3);
            if ((modifiers & HarmonicaModifier.Low) != 0) parts.Add("左键");
            if ((modifiers & HarmonicaModifier.High) != 0) parts.Add("右键");
            if ((modifiers & HarmonicaModifier.Sharp) != 0) parts.Add("中键");
            return string.Join("+", parts);
        }

        /// <summary>相对基准音的半音偏移 → 简谱唱名，例如 -5 → 低音 sol，17 → 高音 #fa。</summary>
        public static string SolfegeName(int offset)
        {
            var octave = (int)Math.Floor(offset / 12.0);
            var degree = offset - octave * 12;
            var name = DegreeNames[degree];

            switch (octave)
            {
                case -1:
                    return "低音" + name;
                case 0:
                    return name;
                case 1:
                    return name + "'";
                case 2:
                    return name + "''";
                default:
                    return (octave > 0 ? "高" + octave + "·" : "低" + (-octave) + "·") + name;
            }
        }

        /// <summary>打印完整键位表（自测与文档用）。</summary>
        public static string DescribeAllPositions()
        {
            var sb = new StringBuilder();
            for (var offset = MinOffset; offset <= MaxOffset; offset++)
            {
                HarmonicaPosition position;
                if (!TryResolve(offset, HarmonicaModifier.None, out position))
                {
                    sb.AppendLine(string.Format("{0,4}  {1,-8}  <不可演奏>", offset, SolfegeName(offset)));
                    continue;
                }

                sb.AppendLine(string.Format("{0,4}  {1,-8}  {2}", offset, SolfegeName(offset), position));
            }

            return sb.ToString();
        }

        private static int CountBits(HarmonicaModifier value)
        {
            var raw = (int)value;
            var count = 0;
            while (raw != 0)
            {
                count += raw & 1;
                raw >>= 1;
            }

            return count;
        }
    }
}
