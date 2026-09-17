using System;
using System.Collections.Generic;

namespace DFHarmonicaBot.Harmonica
{
    /// <summary>
    /// 指法优化：把一串半音偏移转成「音位键 + 鼠标修饰键」序列。
    ///
    /// 十二平均律下同一个音往往有多种按法（例如 1=C 时 `4 = fa` 与 `#3` 同音），
    /// 单值映射会做出局部最优但整段很难按的选择。这里用动态规划在候选按法之间选全局代价最小的一条路。
    ///
    /// 代价模型、候选顺序、平局判定与 Dr-hydra/Delta-Force-Harmonica 的
    /// `src/harmonica/optimizer.ts`（C# 版 `desktop/DFH.Core/Harmonica/Optimizer.cs`）保持一致，
    /// 便于直接用它的黄金样本做交叉验证。
    /// </summary>
    public static class HarmonicaOptimizer
    {
        /// <summary>按住中键（升半音）本身的代价。</summary>
        private const double SharpLocalCost = 0.45;

        /// <summary>按住左/右键（升降八度）本身的代价。</summary>
        private const double OctaveLocalCost = 0.22;

        /// <summary>音位键挪动的代价（按音位距离计）。</summary>
        private const double KeyTravelCost = 0.16;

        /// <summary>切换半音修饰的代价。</summary>
        private const double SharpSwitchCost = 1.9;

        /// <summary>切换八度修饰的代价（按跨了几档计）。</summary>
        private const double OctaveSwitchCost = 2.5;

        /// <summary>自动移调的取舍策略。</summary>
        public enum TransposeStrategy
        {
            /// <summary>
            /// 字典序（界面默认）：先比不可演奏音数，再比 |移调|，最后比指法代价。
            /// 「能不动就不动」，不会为了好按而把整首歌挪一个八度。
            /// </summary>
            Conservative = 0,

            /// <summary>
            /// 参考实现的加权和（不可演奏 ×10000 + 指法代价 + |移调| ×0.08）。
            /// 会让已经能弹的曲子为了指法更好按而整体移位；保留它用于与黄金样本逐值对比。
            /// </summary>
            Reference = 1
        }

        public class Result
        {
            /// <summary>每个输入音的选定按法；不可演奏项为 default。</summary>
            public List<HarmonicaPosition> Positions = new List<HarmonicaPosition>();

            /// <summary>每个输入音是否可演奏（候选按法非空）。</summary>
            public bool[] Playable = new bool[0];

            public int UnplayableCount;
            public double Cost;
            public int ModifierChanges;
        }

        /// <summary>
        /// 对一串半音偏移做指法优化。offsets 里超出可演奏范围的值会被判为不可演奏。
        /// </summary>
        public static Result Optimize(IList<int> offsets)
        {
            var result = new Result();
            var playableIndex = new List<int>(offsets.Count);
            var candidateSets = new List<List<HarmonicaPosition>>(offsets.Count);

            for (var i = 0; i < offsets.Count; i++)
            {
                var candidates = HarmonicaKeyMap.CandidatesForOffset(offsets[i]);
                if (candidates.Count == 0)
                    continue;   // 不可演奏

                playableIndex.Add(i);
                candidateSets.Add(candidates);
            }

            result.Playable = new bool[offsets.Count];
            for (var i = 0; i < offsets.Count; i++)
                result.Positions.Add(default(HarmonicaPosition));

            foreach (var inputIndex in playableIndex)
                result.Playable[inputIndex] = true;

            result.UnplayableCount = offsets.Count - playableIndex.Count;
            if (candidateSets.Count == 0)
                return result;

            var layers = new List<State[]>(candidateSets.Count);

            // 第一层：只有自身代价
            var first = new State[candidateSets[0].Count];
            for (var c = 0; c < first.Length; c++)
                first[c] = new State(candidateSets[0][c], LocalCost(candidateSets[0][c]), -1);
            layers.Add(first);

            for (var layerIndex = 1; layerIndex < candidateSets.Count; layerIndex++)
            {
                var previousLayer = layers[layerIndex - 1];
                var candidates = candidateSets[layerIndex];
                var layer = new State[candidates.Count];

                for (var c = 0; c < candidates.Count; c++)
                {
                    var bestCost = double.PositiveInfinity;
                    var bestIndex = 0;

                    for (var previousIndex = 0; previousIndex < previousLayer.Length; previousIndex++)
                    {
                        var previous = previousLayer[previousIndex];
                        var cost = previous.Cost + TransitionCost(previous.Position, candidates[c]) + LocalCost(candidates[c]);
                        if (cost < bestCost)      // 严格小于：平局保留枚举顺序靠前的候选
                        {
                            bestCost = cost;
                            bestIndex = previousIndex;
                        }
                    }

                    layer[c] = new State(candidates[c], bestCost, bestIndex);
                }

                layers.Add(layer);
            }

            var last = layers[layers.Count - 1];
            var index = 0;
            for (var i = 0; i < last.Length; i++)
            {
                if (last[i].Cost < last[index].Cost)
                    index = i;
            }

            var chosen = new HarmonicaPosition[layers.Count];
            for (var layer = layers.Count - 1; layer >= 0; layer--)
            {
                var state = layers[layer][index];
                chosen[layer] = state.Position;
                index = state.PreviousIndex;
            }

            for (var i = 0; i < playableIndex.Count; i++)
                result.Positions[playableIndex[i]] = chosen[i];

            result.Cost = last[0].Cost;
            for (var i = 1; i < last.Length; i++)
                result.Cost = Math.Min(result.Cost, last[i].Cost);

            result.ModifierChanges = 0;
            for (var i = 1; i < playableIndex.Count; i++)
            {
                if (HarmonicaKeyMap.IsSharp(chosen[i - 1].Modifiers) != HarmonicaKeyMap.IsSharp(chosen[i].Modifiers))
                    result.ModifierChanges++;
                if (HarmonicaKeyMap.OctaveModifierOf(chosen[i - 1].Modifiers) != HarmonicaKeyMap.OctaveModifierOf(chosen[i].Modifiers))
                    result.ModifierChanges++;
            }

            return result;
        }

        /// <summary>
        /// 自动移调。参考实现用加权和（不可演奏 ×10000 + 指法代价 + |移调| ×0.08），
        /// 代价项偶尔会把已经能弹的曲子整体挪一个八度；这里改成字典序比较，行为更可预期：
        /// 1) 先比不可演奏音数（少者优先）；
        /// 2) 再比 |移调|（小者优先，"能不动就不动"）；
        /// 3) 最后比指法代价（好按者优先）。
        /// 在同一批黄金样本上与参考实现给出相同的移调值。
        /// </summary>
        public static int FindBestTranspose(IList<int> noteNumbers, int baseNote, bool foldOctaves, out Result best)
        {
            return FindBestTranspose(noteNumbers, baseNote, foldOctaves, TransposeStrategy.Conservative, out best);
        }

        public static int FindBestTranspose(IList<int> noteNumbers, int baseNote, bool foldOctaves,
                                            TransposeStrategy strategy, out Result best)
        {
            var bestTranspose = 0;
            var bestUnplayable = int.MaxValue;
            var bestAbsTranspose = int.MaxValue;
            var bestCost = double.PositiveInfinity;
            var bestScore = double.PositiveInfinity;
            best = null;

            for (var transpose = -12; transpose <= 12; transpose++)
            {
                var offsets = new List<int>(noteNumbers.Count);

                foreach (var noteNumber in noteNumbers)
                {
                    var offset = noteNumber + transpose - baseNote;
                    if (offset < HarmonicaKeyMap.MinOffset || offset > HarmonicaKeyMap.MaxOffset)
                    {
                        if (!foldOctaves)
                        {
                            offsets.Add(HarmonicaKeyMap.MaxOffset + 1000);   // 不可演奏占位
                            continue;
                        }

                        while (offset < HarmonicaKeyMap.MinOffset) offset += 12;
                        while (offset > HarmonicaKeyMap.MaxOffset) offset -= 12;
                    }

                    offsets.Add(offset);
                }

                var result = Optimize(offsets);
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
                    better = result.UnplayableCount < bestUnplayable
                             || (result.UnplayableCount == bestUnplayable && abs < bestAbsTranspose)
                             || (result.UnplayableCount == bestUnplayable && abs == bestAbsTranspose && result.Cost < bestCost);
                    if (better)
                    {
                        bestUnplayable = result.UnplayableCount;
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

        private struct State
        {
            public readonly HarmonicaPosition Position;
            public readonly double Cost;
            public readonly int PreviousIndex;

            public State(HarmonicaPosition position, double cost, int previousIndex)
            {
                Position = position;
                Cost = cost;
                PreviousIndex = previousIndex;
            }
        }
    }
}
