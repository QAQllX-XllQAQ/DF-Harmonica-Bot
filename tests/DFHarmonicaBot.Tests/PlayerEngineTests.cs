using DFHarmonicaBot.Harmonica;
using Xunit;

namespace DFHarmonicaBot.Tests;

public sealed class PlayerEngineTests
{
    [Fact]
    public void PauseResumeAndFocusRecoveryRepressModifiers_Bug03()
    {
        var input = new FakeInputBackend();
        using var player = new HarmonicaPlayer(input);
        var focused = true;
        player.FocusCheck = () => focused;

        player.UpdateSettings(new PlayerSettings { BaseNote = 60, LeadMs = 15, GapMs = 10, MinHoldMs = 30 });
        player.SetSong(new List<TimedNote>
        {
            new(0, 200, 74, 0),    // High re (Right)
            new(300, 500, 76, 0),  // High mi (Right)
            new(600, 800, 77, 0)   // High fa (Right)
        }, 900);

        Assert.True(player.Play());
        Thread.Sleep(80);

        // 模拟失焦：自动松开所有键
        focused = false;
        Thread.Sleep(60);
        Assert.True(player.IsWaitingForFocus);
        Assert.False(input.IsTrackedMouseDown(MouseButton.Right));

        // 模拟切回游戏：必须在后续 KeyDown 前自动重新按下 Right
        input.Events.Clear();
        focused = true;
        Thread.Sleep(1100);

        Assert.False(player.IsActive);
        Assert.Contains(input.Events, e => e.Action == "KeyDown" && (e.HeldMods & HarmonicaModifier.High) != 0);
        Assert.Equal(0, input.TimerBalance);
    }

    [Fact]
    public void UpdateSettingsRebuildsOnlyOnce_Bug07()
    {
        var input = new FakeInputBackend();
        using var player = new HarmonicaPlayer(input);
        player.SetSong(new List<TimedNote> { new(0, 200, 60, 0) }, 200);
        var before = player.RebuildCount;

        player.UpdateSettings(new PlayerSettings { Speed = 1.5, Transpose = 2 });
        Assert.Equal(before + 1, player.RebuildCount);
    }

    [Fact]
    public void PlayReturnsFalseWhenEmpty_Bug19()
    {
        var input = new FakeInputBackend();
        using var player = new HarmonicaPlayer(input);
        Assert.False(player.Play());
        Assert.False(player.IsActive);
    }

    [Fact]
    public void LiveMidiRespectsFocusGuardAndSupportsLegato_Bug13_Bug14()
    {
        var input = new FakeInputBackend();
        using var player = new HarmonicaPlayer(input);
        var focused = false;
        player.FocusCheck = () => focused;
        player.UpdateSettings(new PlayerSettings { BaseNote = 60, LeadMs = 5, GapMs = 5 });

        // 失焦时不发按键
        player.LiveNoteOn(60);
        Thread.Sleep(40);
        Assert.Equal(0, input.KeyDownCount);

        // 聚焦后连奏：按 C4 (Z) -> 按 D4 (X) -> 松 C4（D4 应保持按下！）-> 松 D4（全部松开）
        focused = true;
        player.LiveNoteOn(60);
        Thread.Sleep(40);
        Assert.True(input.IsTrackedKeyDown(HarmonicaKey.Z));

        player.LiveNoteOn(62);
        Thread.Sleep(40);
        Assert.True(input.IsTrackedKeyDown(HarmonicaKey.X));
        Assert.False(input.IsTrackedKeyDown(HarmonicaKey.Z));

        player.LiveNoteOff(60);
        Thread.Sleep(40);
        Assert.True(input.IsTrackedKeyDown(HarmonicaKey.X));

        player.LiveNoteOff(62);
        Thread.Sleep(40);
        Assert.Empty(input.HeldNoteKeys());
    }

    [Fact]
    public void TimerScopeAlwaysBalancedOnNormalFinishAndEmergencyStop_Bug04()
    {
        var input = new FakeInputBackend();
        using var player = new HarmonicaPlayer(input);
        player.FocusCheck = () => true;
        player.UpdateSettings(new PlayerSettings { LeadMs = 10, GapMs = 10, MinHoldMs = 20 });
        player.SetSong(new List<TimedNote> { new(0, 50, 60, 0), new(500, 600, 62, 0) }, 700);

        player.Play();
        Thread.Sleep(50);
        player.EmergencyStop();
        Thread.Sleep(50);

        Assert.Equal(0, input.TimerBalance);
        Assert.Empty(input.HeldNoteKeys());
        Assert.Empty(input.HeldMouseButtons());
    }

    [Fact]
    public void LiveMidiReleasesOldModifierBeforePressingNewModifier()
    {
        var input = new FakeInputBackend();
        using var player = new HarmonicaPlayer(input);
        player.FocusCheck = () => true;
        player.UpdateSettings(new PlayerSettings { BaseNote = 60, LeadMs = 5, GapMs = 5 });

        // High re (MIDI 74 -> Right)
        player.LiveNoteOn(74);
        Thread.Sleep(40);
        Assert.True(input.IsTrackedMouseDown(MouseButton.Right));

        input.Events.Clear();

        // Low re (MIDI 50 -> Left)
        player.LiveNoteOn(50);
        Thread.Sleep(60);

        var upIdx = input.Events.FindIndex(e => e.Action == "MouseUp" && e.Detail == "Right");
        var downIdx = input.Events.FindIndex(e => e.Action == "MouseDown" && e.Detail == "Left");
        Assert.True(upIdx >= 0, "Expected MouseUp(Right) event.");
        Assert.True(downIdx >= 0, "Expected MouseDown(Left) event.");
        Assert.True(upIdx < downIdx, $"Expected MouseUp(Right) (idx={upIdx}) before MouseDown(Left) (idx={downIdx}).");
        Assert.False(input.IsTrackedMouseDown(MouseButton.Right));
        Assert.True(input.IsTrackedMouseDown(MouseButton.Left));
    }
}
