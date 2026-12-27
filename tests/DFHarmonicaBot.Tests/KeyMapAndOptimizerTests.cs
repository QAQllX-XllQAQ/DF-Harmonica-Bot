using DFHarmonicaBot.Harmonica;
using Xunit;

namespace DFHarmonicaBot.Tests;

public sealed class KeyMapAndOptimizerTests
{
    [Fact]
    public void CoversAll38Semitones()
    {
        for (var offset = HarmonicaKeyMap.MinOffset; offset <= HarmonicaKeyMap.MaxOffset; offset++)
        {
            Assert.True(HarmonicaKeyMap.TryResolve(offset, HarmonicaModifier.None, out var pos), $"Missing offset {offset}");
            Assert.Equal(offset, HarmonicaKeyMap.GetOffset(pos.Key, pos.Modifiers));
            Assert.NotEmpty(HarmonicaKeyMap.CandidatesForOffset(offset));
        }
    }

    [Fact]
    public void ResolvePreservesModifierContinuityAndInversion()
    {
        Assert.True(HarmonicaKeyMap.TryResolve(5, HarmonicaModifier.None, out var p5));
        Assert.Equal(HarmonicaKey.V, p5.Key);
        Assert.Equal(HarmonicaModifier.None, p5.Modifiers);

        Assert.True(HarmonicaKeyMap.TryResolve(17, HarmonicaModifier.High | HarmonicaModifier.Sharp, out var p17));
        Assert.Equal(HarmonicaModifier.High | HarmonicaModifier.Sharp, p17.Modifiers);

        Assert.Equal(new[] { MouseButton.Left }, HarmonicaKeyMap.GetMouseButtons(HarmonicaModifier.Low, false));
        Assert.Equal(new[] { MouseButton.Right }, HarmonicaKeyMap.GetMouseButtons(HarmonicaModifier.High, false));
        Assert.Equal(new[] { MouseButton.Left }, HarmonicaKeyMap.GetMouseButtons(HarmonicaModifier.High, true));
        Assert.Equal(new[] { MouseButton.Right }, HarmonicaKeyMap.GetMouseButtons(HarmonicaModifier.Low, true));
    }

    [Fact]
    public void OptimizerMatchesBruteForce()
    {
        var sequences = new[]
        {
            new[] { 0, 2, 4, 5, 7, 9, 11, 12 },
            new[] { 5, 6, 5, 6, 7, 8, 7 },
            new[] { 12, 11, 12, 13, 12, 11, 10 },
            new[] { -12, -10, -7, -3, -1, 0, 1, 2 },
            new[] { 5, 4, 5, 4, 5, 4 }
        };

        foreach (var seq in sequences)
        {
            var result = HarmonicaOptimizer.Optimize(seq);
            var brute = BruteForceCost(seq);
            Assert.Equal(0, result.UnplayableCount);
            Assert.Equal(brute, result.Cost, 9);
        }
    }

    [Fact]
    public void AutoTransposeWorksEvenWhenFoldOctavesEnabled_Bug09()
    {
        var highNotes = new[] { 88, 89, 90, 91, 92 }
            .Select((p, i) => new TimedNote(i * 300, i * 300 + 200, p, 0))
            .ToList();

        var foldedTranspose = HarmonicaScheduler.SuggestTranspose(
            highNotes,
            new PlayerSettings { BaseNote = 60, FoldOctaves = true });
        Assert.True(foldedTranspose <= -7, $"Expected negative transpose to eliminate out-of-range notes, got {foldedTranspose}");

        var lowNotes = new[] { 42, 43, 44, 45 }
            .Select((p, i) => new TimedNote(i * 300, i * 300 + 200, p, 0))
            .ToList();

        var lowFolded = HarmonicaScheduler.SuggestTranspose(
            lowNotes,
            new PlayerSettings { BaseNote = 60, FoldOctaves = true });
        Assert.True(lowFolded >= 6, $"Expected positive transpose for low notes, got {lowFolded}");

        var inRange = new[] { 60, 62, 64, 65, 67, 69, 71, 72 }
            .Select((p, i) => new TimedNote(i * 300, i * 300 + 200, p, 0))
            .ToList();
        Assert.Equal(0, HarmonicaScheduler.SuggestTranspose(inRange, new PlayerSettings { BaseNote = 60, FoldOctaves = true }));
    }

    private static double BruteForceCost(int[] offsets)
    {
        var sets = offsets.Select(o => HarmonicaKeyMap.CandidatesForOffset(o)).ToArray();
        var best = double.PositiveInfinity;
        var indices = new int[sets.Length];

        while (true)
        {
            var cost = HarmonicaOptimizer.LocalCost(sets[0][indices[0]]);
            for (var i = 1; i < sets.Length; i++)
            {
                cost += HarmonicaOptimizer.TransitionCost(sets[i - 1][indices[i - 1]], sets[i][indices[i]]);
                cost += HarmonicaOptimizer.LocalCost(sets[i][indices[i]]);
            }
            if (cost < best) best = cost;

            var pos = sets.Length - 1;
            while (pos >= 0)
            {
                indices[pos]++;
                if (indices[pos] < sets[pos].Count) break;
                indices[pos] = 0;
                pos--;
            }
            if (pos < 0) break;
        }
        return best;
    }
}
