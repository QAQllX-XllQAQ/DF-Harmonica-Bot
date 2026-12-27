using DFHarmonicaBot.Harmonica;
using Xunit;

namespace DFHarmonicaBot.Tests;

public sealed class SchedulerTests
{
    [Theory]
    [InlineData(0, 20, 40)]
    [InlineData(40, 40, 45)]
    [InlineData(20, 18, 22)]
    public void LowToHighModifierTransitionNeverCollides_Bug01(int leadMs, int gapMs, int minHoldMs)
    {
        var settings = new PlayerSettings { BaseNote = 60, LeadMs = leadMs, GapMs = gapMs, MinHoldMs = minHoldMs };
        var notes = new List<TimedNote>
        {
            new(0, 500, 48, 0),   // Low (Left)
            new(100, 500, 72, 0), // High (Right) — forces cutting note 0 + releasing Left + pressing Right
            new(200, 600, 49, 0)  // Low + Sharp
        };

        var schedule = HarmonicaScheduler.BuildSchedule(notes, 700, settings, out _);

        for (var i = 1; i < schedule.Count; i++)
        {
            var prev = schedule[i - 1];
            var curr = schedule[i];
            if (prev.Kind == ScheduledEventKind.KeyUp && curr.Kind == ScheduledEventKind.MouseUp)
                Assert.True(curr.WallMs - prev.WallMs >= gapMs - 1e-6, $"KeyUp->MouseUp gap too small: {prev} -> {curr}");
            if (prev.Kind == ScheduledEventKind.MouseUp && curr.Kind == ScheduledEventKind.MouseDown)
                Assert.True(curr.WallMs - prev.WallMs >= gapMs - 1e-6, $"MouseUp->MouseDown gap too small: {prev} -> {curr}");
            if (prev.Kind == ScheduledEventKind.MouseDown && curr.Kind == ScheduledEventKind.KeyDown)
                Assert.True(curr.WallMs - prev.WallMs >= leadMs - 1e-6, $"MouseDown->KeyDown lead too small: {prev} -> {curr}");
        }

        // 严格回放校验：绝无重叠按键、绝无卡键
        var heldKeys = new HashSet<HarmonicaKey>();
        var heldButtons = new HashSet<MouseButton>();
        foreach (var e in schedule)
        {
            switch (e.Kind)
            {
                case ScheduledEventKind.KeyDown:
                    Assert.True(heldKeys.Add(e.Key), $"Double KeyDown on {e.Key}");
                    break;
                case ScheduledEventKind.KeyUp:
                    Assert.True(heldKeys.Remove(e.Key), $"Unmatched KeyUp on {e.Key}");
                    break;
                case ScheduledEventKind.MouseDown:
                    Assert.True(heldButtons.Add(e.Button), $"Double MouseDown on {e.Button}");
                    break;
                case ScheduledEventKind.MouseUp:
                    Assert.True(heldButtons.Remove(e.Button), $"Unmatched MouseUp on {e.Button}");
                    break;
            }
        }
        Assert.Empty(heldKeys);
        Assert.Empty(heldButtons);
    }

    [Fact]
    public void FirstNoteWithModifierStartsAtZeroWithoutGapPenalty_Bug02()
    {
        var settings = new PlayerSettings { BaseNote = 60, LeadMs = 40, GapMs = 40, MinHoldMs = 45 };
        var notes = new List<TimedNote> { new(0, 200, 74, 0) }; // High re (Right + X; note 72 is Comma without modifier)
        var schedule = HarmonicaScheduler.BuildSchedule(notes, 300, settings, out var stats);

        Assert.Equal(ScheduledEventKind.MouseDown, schedule[0].Kind);
        Assert.Equal(0.0, schedule[0].WallMs, 6);
        Assert.Equal(ScheduledEventKind.KeyDown, schedule[1].Kind);
        Assert.Equal(40.0, schedule[1].WallMs, 6);
        Assert.Equal(1, stats.NotesDeferred); // 40ms > 0 + 1ms 仅因为物理 LeadMs，非虚假 80ms
    }

    [Fact]
    public void KeyUpTracksActualSongEndAndInterpolationIsSmooth_Bug08()
    {
        var settings = new PlayerSettings { BaseNote = 60, LeadMs = 20, GapMs = 20, MinHoldMs = 40, Speed = 2.0 };
        var notes = new List<TimedNote> { new(0, 1000, 60, 0), new(2000, 2400, 62, 0) };
        var schedule = HarmonicaScheduler.BuildSchedule(notes, 2500, settings, out _);

        var keyUp0 = schedule.First(e => e.Kind == ScheduledEventKind.KeyUp && e.NoteIndex == 0);
        Assert.Equal(1000.0, keyUp0.SongMs, 3);

        // 长音中段（wallMs=250, speed=2.0 -> songMs=500）应平滑插值而非卡在 0
        var midSong = HarmonicaScheduler.InterpolateSongMs(schedule, 250, 2.0, 2500);
        Assert.InRange(midSong, 490, 510);
    }

    [Fact]
    public void FormatTimeDoesNotWrapPast60Minutes_Bug15()
    {
        Assert.Equal("1:05:12", HarmonicaScheduler.FormatTime((65 * 60 + 12) * 1000.0));
        Assert.Equal("0:42", HarmonicaScheduler.FormatTime(42_500));
    }

    [Fact]
    public void InterpolateSongMsAdvancesDuringIntroSilence()
    {
        var settings = new PlayerSettings { Speed = 2.0 };
        var notes = new List<TimedNote> { new(2000, 2400, 60, 0) };
        var schedule = HarmonicaScheduler.BuildSchedule(notes, 2500, settings, out _);

        // First event is at wallMs = 1000 (songMs = 2000). At wallMs = 500, songMs should be 1000!
        var midIntro = HarmonicaScheduler.InterpolateSongMs(schedule, 500, 2.0, 2500);
        Assert.Equal(1000.0, midIntro, 3);
    }

    [Fact]
    public void AllChordModesWorkCorrectly()
    {
        var chord = new List<TimedNote>
        {
            new(0, 300, 60, 0),
            new(0, 300, 64, 0),
            new(0, 300, 67, 0)
        };

        var hi = HarmonicaScheduler.BuildSchedule(chord, 300, new PlayerSettings { Chord = ChordMode.Highest }, out _);
        Assert.Equal(7, hi.First(e => e.Kind == ScheduledEventKind.KeyDown).Offset);

        var lo = HarmonicaScheduler.BuildSchedule(chord, 300, new PlayerSettings { Chord = ChordMode.Lowest }, out _);
        Assert.Equal(0, lo.First(e => e.Kind == ScheduledEventKind.KeyDown).Offset);

        var mid = HarmonicaScheduler.BuildSchedule(chord, 300, new PlayerSettings { Chord = ChordMode.Middle }, out _);
        Assert.Equal(4, mid.First(e => e.Kind == ScheduledEventKind.KeyDown).Offset);

        var defer = HarmonicaScheduler.BuildSchedule(chord, 300, new PlayerSettings { Chord = ChordMode.Defer, MinHoldMs = 40, GapMs = 20 }, out _);
        Assert.Equal(3, defer.Count(e => e.Kind == ScheduledEventKind.KeyDown));
    }
}
