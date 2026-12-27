using System.Numerics;
using System.Text;

namespace DFHarmonicaBot.Harmonica;

/// <summary>
/// 口琴键位表：音位键 = 大调音阶，鼠标三键 = 修饰态。
///
/// 可演奏范围：低音 do（-12）到 高高音 #do（+25），共 38 个半音，全部半音齐备。
/// 所有候选表与修饰键按钮数组均在静态构造时一次性预计算，查询为 O(1) 零分配。
/// </summary>
public static class HarmonicaKeyMap
{
    public const int MinOffset = -12;
    public const int MaxOffset = 25;
    public const int SemitoneCount = MaxOffset - MinOffset + 1;

    /// <summary>音位键，按游戏内底排从左到右的顺序。</summary>
    public static readonly HarmonicaKey[] Keys =
    {
        HarmonicaKey.Z, HarmonicaKey.X, HarmonicaKey.C, HarmonicaKey.V,
        HarmonicaKey.B, HarmonicaKey.N, HarmonicaKey.M, HarmonicaKey.Comma
    };

    /// <summary>每个音位键相对中音 do 的半音偏移（大调音阶；逗号 = 高音 do）。</summary>
    public static readonly int[] KeyOffsets = { 0, 2, 4, 5, 7, 9, 11, 12 };

    /// <summary>八度修饰的三种取值（与参考实现一致）。</summary>
    public static readonly int[] OctaveModifiers = { -1, 0, 1 };

    private static readonly string[] KeyLabels = { "Z", "X", "C", "V", "B", "N", "M", "," };
    private static readonly string[] DegreeNames =
    {
        "do", "#do", "re", "#re", "mi", "fa", "#fa", "sol", "#sol", "la", "#la", "si"
    };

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
    private static readonly HarmonicaPosition[][] CandidatesByOffset = BuildCandidatesTable();
    private static readonly HarmonicaPosition[][] PriorityPositionsByOffset = BuildPriorityPositionsTable();
    private static readonly MouseButton[][][] MouseButtonsTable = BuildMouseButtonsTable();
    private static readonly string[] ModifierLabels = BuildModifierLabels();

    public static IReadOnlyList<HarmonicaPosition> AllPositions => Positions;

    /// <summary>
    /// 列出某个半音偏移的全部候选按法（同音异键），O(1) 零分配返回只读视图。
    /// 枚举顺序与 Dr-hydra/Delta-Force-Harmonica 的 candidatesForPitch 严格一致：
    /// 音位键从左到右 → 八度修饰 -1/0/+1 → 半音 false/true。
    /// 动态规划的平局判定依赖这个顺序，不要改动。
    /// </summary>
    public static ReadOnlySpan<HarmonicaPosition> GetCandidatesSpan(int offset)
    {
        var idx = offset - MinOffset;
        if ((uint)idx >= (uint)SemitoneCount)
            return ReadOnlySpan<HarmonicaPosition>.Empty;
        return CandidatesByOffset[idx];
    }

    public static IReadOnlyList<HarmonicaPosition> CandidatesForOffset(int offset)
    {
        var idx = offset - MinOffset;
        if ((uint)idx >= (uint)SemitoneCount)
            return Array.Empty<HarmonicaPosition>();
        return CandidatesByOffset[idx];
    }

    /// <summary>按键下标（Z=0 … ,=7），指法代价用。</summary>
    public static int KeyIndexOf(HarmonicaKey key) => (int)key;

    /// <summary>修饰态里的八度分量：-1 / 0 / +1。</summary>
    public static int OctaveModifierOf(HarmonicaModifier modifiers)
    {
        if ((modifiers & HarmonicaModifier.Low) != 0) return -1;
        if ((modifiers & HarmonicaModifier.High) != 0) return 1;
        return 0;
    }

    public static bool IsSharp(HarmonicaModifier modifiers)
        => (modifiers & HarmonicaModifier.Sharp) != 0;

    /// <summary>根据音位键与修饰态反算半音偏移。</summary>
    public static int GetOffset(HarmonicaKey key, HarmonicaModifier modifiers)
    {
        var index = (int)key;
        if ((uint)index >= (uint)KeyOffsets.Length)
            return 0;

        var offset = KeyOffsets[index];
        if ((modifiers & HarmonicaModifier.Low) != 0) offset -= 12;
        if ((modifiers & HarmonicaModifier.High) != 0) offset += 12;
        if ((modifiers & HarmonicaModifier.Sharp) != 0) offset += 1;
        return offset;
    }

    /// <summary>
    /// 把一个半音偏移解析成具体的「音位键 + 修饰键」。
    /// 优先选与当前修饰态差异最小的位置，其次选修饰键更少的位置，减少按键状态切换。
    /// </summary>
    public static bool TryResolve(int offset, HarmonicaModifier current, out HarmonicaPosition position)
    {
        var idx = offset - MinOffset;
        if ((uint)idx >= (uint)SemitoneCount)
        {
            position = default;
            return false;
        }

        var candidates = PriorityPositionsByOffset[idx];
        var bestScore = int.MaxValue;
        position = default;

        for (var i = 0; i < candidates.Length; i++)
        {
            var candidate = candidates[i];
            var diffBits = BitOperations.PopCount((uint)(candidate.Modifiers ^ current));
            var modBits = BitOperations.PopCount((uint)candidate.Modifiers);
            var score = (diffBits << 3) | modBits;
            if (score < bestScore)
            {
                bestScore = score;
                position = candidate;
            }
        }

        return bestScore != int.MaxValue;
    }

    /// <summary>取该位置需要的鼠标按键集合（O(1) 零分配，按设置决定左/右键方向）。</summary>
    public static MouseButton[] GetMouseButtons(HarmonicaModifier modifiers, bool invertOctaveButtons)
        => MouseButtonsTable[invertOctaveButtons ? 1 : 0][(int)modifiers & 0x7];

    public static void GetMouseButtons(HarmonicaModifier modifiers, bool invertOctaveButtons, out MouseButton[] buttons)
        => buttons = GetMouseButtons(modifiers, invertOctaveButtons);

    public static string KeyLabel(HarmonicaKey key) => KeyLabels[(int)key];

    public static string ModifierLabel(HarmonicaModifier modifiers)
        => ModifierLabels[(int)modifiers & 0x7];

    /// <summary>相对基准音的半音偏移 → 简谱唱名，例如 -5 → 低音sol，17 → fa'。</summary>
    public static string SolfegeName(int offset)
    {
        var octave = (int)Math.Floor(offset / 12.0);
        var degree = offset - octave * 12;
        var name = DegreeNames[degree];

        return octave switch
        {
            -1 => "低音" + name,
            0 => name,
            1 => name + "'",
            2 => name + "''",
            _ => (octave > 0 ? $"高{octave}·" : $"低{-octave}·") + name
        };
    }

    /// <summary>打印完整键位表（自测与界面速查用）。</summary>
    public static string DescribeAllPositions()
    {
        var sb = new StringBuilder(1024);
        for (var offset = MinOffset; offset <= MaxOffset; offset++)
        {
            if (!TryResolve(offset, HarmonicaModifier.None, out var position))
            {
                sb.AppendLine($"{offset,4}  {SolfegeName(offset),-8}  <不可演奏>");
                continue;
            }

            sb.AppendLine($"{offset,4}  {SolfegeName(offset),-8}  {position}");
        }

        return sb.ToString();
    }

    private static HarmonicaPosition[] BuildPositions()
    {
        var list = new List<HarmonicaPosition>(ModifierCombinations.Length * Keys.Length);
        foreach (var modifiers in ModifierCombinations)
        {
            var modifierOffset = 0;
            if ((modifiers & HarmonicaModifier.Low) != 0) modifierOffset -= 12;
            if ((modifiers & HarmonicaModifier.High) != 0) modifierOffset += 12;
            if ((modifiers & HarmonicaModifier.Sharp) != 0) modifierOffset += 1;

            for (var i = 0; i < Keys.Length; i++)
                list.Add(new HarmonicaPosition(Keys[i], modifiers, KeyOffsets[i] + modifierOffset));
        }

        return list.ToArray();
    }

    private static HarmonicaPosition[][] BuildCandidatesTable()
    {
        var table = new HarmonicaPosition[SemitoneCount][];
        for (var offset = MinOffset; offset <= MaxOffset; offset++)
        {
            var candidates = new List<HarmonicaPosition>(4);
            for (var keyIndex = 0; keyIndex < Keys.Length; keyIndex++)
            {
                foreach (var octaveModifier in OctaveModifiers)
                {
                    for (var sharpInt = 0; sharpInt <= 1; sharpInt++)
                    {
                        var sharp = sharpInt == 1;
                        if (KeyOffsets[keyIndex] + octaveModifier * 12 + (sharp ? 1 : 0) != offset)
                            continue;

                        var modifiers = HarmonicaModifier.None;
                        if (octaveModifier < 0) modifiers |= HarmonicaModifier.Low;
                        if (octaveModifier > 0) modifiers |= HarmonicaModifier.High;
                        if (sharp) modifiers |= HarmonicaModifier.Sharp;

                        candidates.Add(new HarmonicaPosition(Keys[keyIndex], modifiers, offset));
                    }
                }
            }

            table[offset - MinOffset] = candidates.ToArray();
        }

        return table;
    }

    private static HarmonicaPosition[][] BuildPriorityPositionsTable()
    {
        var table = new HarmonicaPosition[SemitoneCount][];
        for (var offset = MinOffset; offset <= MaxOffset; offset++)
        {
            var list = new List<HarmonicaPosition>(4);
            for (var i = 0; i < Positions.Length; i++)
            {
                if (Positions[i].Offset == offset)
                    list.Add(Positions[i]);
            }

            table[offset - MinOffset] = list.ToArray();
        }

        return table;
    }

    private static MouseButton[][][] BuildMouseButtonsTable()
    {
        var table = new MouseButton[2][][];
        for (var invert = 0; invert <= 1; invert++)
        {
            table[invert] = new MouseButton[8][];
            for (var mask = 0; mask < 8; mask++)
            {
                var modifiers = (HarmonicaModifier)mask;
                var down = (modifiers & HarmonicaModifier.Low) != 0;
                var up = (modifiers & HarmonicaModifier.High) != 0;
                var sharp = (modifiers & HarmonicaModifier.Sharp) != 0;

                if (invert == 1)
                    (down, up) = (up, down);

                var list = new List<MouseButton>(3);
                if (down) list.Add(MouseButton.Left);
                if (up) list.Add(MouseButton.Right);
                if (sharp) list.Add(MouseButton.Middle);
                table[invert][mask] = list.ToArray();
            }
        }

        return table;
    }

    private static string[] BuildModifierLabels()
    {
        var labels = new string[8];
        for (var mask = 0; mask < 8; mask++)
        {
            var modifiers = (HarmonicaModifier)mask;
            if (modifiers == HarmonicaModifier.None)
            {
                labels[mask] = "无修饰";
                continue;
            }

            var parts = new List<string>(3);
            if ((modifiers & HarmonicaModifier.Low) != 0) parts.Add("左键");
            if ((modifiers & HarmonicaModifier.High) != 0) parts.Add("右键");
            if ((modifiers & HarmonicaModifier.Sharp) != 0) parts.Add("中键");
            labels[mask] = string.Join("+", parts);
        }

        return labels;
    }
}
