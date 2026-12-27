namespace DFHarmonicaBot.Harmonica;

/// <summary>
/// 指法优化：把一串半音偏移转成「音位键 + 鼠标修饰键」序列。
///
/// 代价模型、候选顺序、平局判定与 Dr-hydra/Delta-Force-Harmonica 的
/// `src/harmonica/optimizer.ts` 保持一致。
/// 采用紧凑平铺回溯数组 + 栈缓冲，消除中间 State[] / List 分配。
/// </summary>
public static class HarmonicaOptimizer
{
    private const double SharpLocalCost = 0.45;
    private const double OctaveLocalCost = 0.22;
    private const double KeyTravelCost = 0.16;
    private const double SharpSwitchCost = 1.9;
    private const double OctaveSwitchCost = 2.5;
    private const int MaxCandidatesPerOffset = 4; // 实际最多 3 个候选，留 1 个余量并便于位移

    /// <summary>自动移调的取舍策略。</summary>
    public enum TransposeStrategy
    {
        /// <summary>
        /// 字典序（界面默认）：先比折叠前超音域音数（最少折叠/丢弃），再比 |移调|，最后比指法代价。
        /// 修复旧版 FoldOctaves=true 时 UnplayableCount 恒为 0 导致自动移调永久返回 0 的 Bug。
        /// </summary>
        Conservative = 0,

        /// <summary>
        /// 参考实现的加权和（不可演奏 ×10000 + 指法代价 + |移调| ×0.08），用于黄金样本逐值对比。
        /// </summary>
        Reference = 1
    }

    public sealed class Result
    {
        public HarmonicaPosition[] Positions { get; init; } = Array.Empty<HarmonicaPosition>();
        public bool[] Playable { get; init; } = Array.Empty<bool>();
        public int UnplayableCount { get; init; }
        public int OutOfRangeCount { get; init; }
        public double Cost { get; init; }
        public int ModifierChanges { get; init; }
    }

    public static Result Optimize(IList<int> offsets)
    {
        var count = offsets.Count;
        var arr = offsets as int[];
        if (arr != null)
            return Optimize(arr.AsSpan());

        var buffer = new int[count];
        for (var i = 0; i < count; i++)
            buffer[i] = offsets[i];
        return Optimize(buffer.AsSpan());
    }

    public static Result Optimize(ReadOnlySpan<int> offsets, int outOfRangeCount = 0)
    {
        var count = offsets.Length;
        var positions = new HarmonicaPosition[count];
        var playable = new bool[count];

        if (count == 0)
        {
            return new Result
            {
                Positions = positions,
                Playable = playable,
                OutOfRangeCount = outOfRangeCount
            };
        }

        // 先收集可演奏索引，避免重复查询
        var playableIndices = new int[count];
        var playableOffsets = new int[count];
        var playableCount = 0;

        for (var i = 0; i < count; i++)
        {
            var offset = offsets[i];
            var candidates = HarmonicaKeyMap.GetCandidatesSpan(offset);
            if (candidates.Length == 0)
                continue;

            playable[i] = true;
            playableIndices[playableCount] = i;
            playableOffsets[playableCount] = offset;
            playableCount++;
        }

        var unplayableCount = count - playableCount;
        if (playableCount == 0)
        {
            return new Result
            {
                Positions = positions,
                Playable = playable,
                UnplayableCount = unplayableCount,
                OutOfRangeCount = outOfRangeCount
            };
        }

        var backPointers = new int[playableCount * MaxCandidatesPerOffset];
        Span<double> prevCosts = stackalloc double[MaxCandidatesPerOffset];
        Span<double> currCosts = stackalloc double[MaxCandidatesPerOffset];

        var firstCandidates = HarmonicaKeyMap.GetCandidatesSpan(playableOffsets[0]);
        for (var c = 0; c < firstCandidates.Length; c++)
        {
            prevCosts[c] = LocalCost(firstCandidates[c]);
            backPointers[c] = -1;
        }

        var prevCandidates = firstCandidates;

        for (var layer = 1; layer < playableCount; layer++)
        {
            var candidates = HarmonicaKeyMap.GetCandidatesSpan(playableOffsets[layer]);
            var rowOffset = layer * MaxCandidatesPerOffset;

            for (var c = 0; c < candidates.Length; c++)
            {
                var currentPos = candidates[c];
                var localCost = LocalCost(currentPos);
                var bestCost = double.PositiveInfinity;
                var bestPrev = 0;

                for (var p = 0; p < prevCandidates.Length; p++)
                {
                    var cost = prevCosts[p] + TransitionCost(prevCandidates[p], currentPos) + localCost;
                    if (cost < bestCost) // 严格小于：平局保留枚举顺序靠前的候选
                    {
                        bestCost = cost;
                        bestPrev = p;
                    }
                }

                currCosts[c] = bestCost;
                backPointers[rowOffset + c] = bestPrev;
            }

            for (var c = 0; c < candidates.Length; c++)
                prevCosts[c] = currCosts[c];
            prevCandidates = candidates;
        }

        var bestLastIndex = 0;
        var totalCost = prevCosts[0];
        for (var c = 1; c < prevCandidates.Length; c++)
        {
            if (prevCosts[c] < totalCost)
            {
                totalCost = prevCosts[c];
                bestLastIndex = c;
            }
        }

        var traceIndex = bestLastIndex;
        for (var layer = playableCount - 1; layer >= 0; layer--)
        {
            var candidates = HarmonicaKeyMap.GetCandidatesSpan(playableOffsets[layer]);
            positions[playableIndices[layer]] = candidates[traceIndex];
            traceIndex = backPointers[layer * MaxCandidatesPerOffset + traceIndex];
        }

        var modifierChanges = 0;
        if (playableCount > 1)
        {
            var prev = positions[playableIndices[0]];
            for (var i = 1; i < playableCount; i++)
            {
                var curr = positions[playableIndices[i]];
                if (HarmonicaKeyMap.IsSharp(prev.Modifiers) != HarmonicaKeyMap.IsSharp(curr.Modifiers))
                    modifierChanges++;
                if (HarmonicaKeyMap.OctaveModifierOf(prev.Modifiers) != HarmonicaKeyMap.OctaveModifierOf(curr.Modifiers))
                    modifierChanges++;
                prev = curr;
            }
        }

        return new Result
        {
            Positions = positions,
            Playable = playable,
            UnplayableCount = unplayableCount,
            OutOfRangeCount = outOfRangeCount,
            Cost = totalCost,
            ModifierChanges = modifierChanges
        };
    }

    public static int FindBestTranspose(IList<int> noteNumbers, int baseNote, bool foldOctaves, out Result best)
        => FindBestTranspose(noteNumbers, baseNote, foldOctaves, TransposeStrategy.Conservative, out best);

    public static int FindBestTranspose(
        IList<int> noteNumbers,
        int baseNote,
        bool foldOctaves,
        TransposeStrategy strategy,
        out Result best)
    {
        var count = noteNumbers.Count;
        var offsets = new int[count];

        var bestTranspose = 0;
        var bestOutOfRange = int.MaxValue;
        var bestAbsTranspose = int.MaxValue;
        var bestCost = double.PositiveInfinity;
        var bestScore = double.PositiveInfinity;
        best = new Result();

        if (count == 0)
            return 0;

        for (var transpose = -12; transpose <= 12; transpose++)
        {
            var outOfRangeCount = 0;
            for (var i = 0; i < count; i++)
            {
                var offset = noteNumbers[i] + transpose - baseNote;
                if (offset < HarmonicaKeyMap.MinOffset || offset > HarmonicaKeyMap.MaxOffset)
                {
                    outOfRangeCount++;
                    if (!foldOctaves)
                    {
                        offsets[i] = HarmonicaKeyMap.MaxOffset + 1000;
                        continue;
                    }

                    while (offset < HarmonicaKeyMap.MinOffset) offset += 12;
                    while (offset > HarmonicaKeyMap.MaxOffset) offset -= 12;
                }

                offsets[i] = offset;
            }

            var result = Optimize(offsets, outOfRangeCount);
            var abs = Math.Abs(transpose);
            bool better;

            if (strategy == TransposeStrategy.Reference)
            {
                var score = result.UnplayableCount * 10000.0 + result.Cost + abs * 0.08;
                better = score < bestScore;
                if (better)
                    bestScore = score;
            }
            else
            {
                // BUG-09 修复：优先比较折叠前超音域数量，在 FoldOctaves=true 时也能真正找出最少折叠的最佳移调
                better = outOfRangeCount < bestOutOfRange
                         || (outOfRangeCount == bestOutOfRange && abs < bestAbsTranspose)
                         || (outOfRangeCount == bestOutOfRange && abs == bestAbsTranspose && result.Cost < bestCost);
                if (better)
                {
                    bestOutOfRange = outOfRangeCount;
                    bestAbsTranspose = abs;
                    bestCost = result.Cost;
                }
            }

            if (better)
            {
                bestTranspose = transpose;
                best = result;
            }
        }

        return bestTranspose;
    }

    public static double LocalCost(HarmonicaPosition position)
    {
        var cost = 0.0;
        if (HarmonicaKeyMap.IsSharp(position.Modifiers)) cost += SharpLocalCost;
        if (HarmonicaKeyMap.OctaveModifierOf(position.Modifiers) != 0) cost += OctaveLocalCost;
        return cost;
    }

    public static double TransitionCost(HarmonicaPosition from, HarmonicaPosition to)
    {
        var cost = Math.Abs(HarmonicaKeyMap.KeyIndexOf(from.Key) - HarmonicaKeyMap.KeyIndexOf(to.Key)) * KeyTravelCost;

        if (HarmonicaKeyMap.IsSharp(from.Modifiers) != HarmonicaKeyMap.IsSharp(to.Modifiers))
            cost += SharpSwitchCost;

        var fromOctave = HarmonicaKeyMap.OctaveModifierOf(from.Modifiers);
        var toOctave = HarmonicaKeyMap.OctaveModifierOf(to.Modifiers);
        if (fromOctave != toOctave)
            cost += OctaveSwitchCost * Math.Abs(fromOctave - toOctave);

        return cost;
    }
}
