using DFHarmonicaBot.Cli;
using DFHarmonicaBot.Harmonica;
using DFHarmonicaBot.Midi;
using DFHarmonicaBot.Platform.Windows;
using DFHarmonicaBot.Services;
using Melanchall.DryWetMidi.Common;
using Melanchall.DryWetMidi.Core;
using Xunit;

namespace DFHarmonicaBot.Tests;

public sealed class PreviewMidiAndSettingsTests
{
    [Fact]
    public void PreviewStopsWithoutStuckNotesOrRestFlood_Bug16()
    {
        var notes = Enumerable.Range(0, 100)
            .Select(i => new TimedNote(i * 100, i * 100 + 30, 60 + (i % 12), 0))
            .ToList();
        notes.Add(new TimedNote(20000, 21000, 64, 0));

        var device = new RecordingOutputDevice();
        using var preview = new DryWetMidiPreviewBackend(device, "rec");

        // 从曲中（startMs=50）开始也必须先初始化音色与 CC7
        preview.Play(notes, 50);
        Thread.Sleep(150);
        var beforeStop = device.Snapshot();
        Assert.Contains(beforeStop, e => e is ProgramChangeEvent);
        Assert.Contains(beforeStop, e => e is ControlChangeEvent cc && (int)cc.ControlNumber == 7);

        device.Clear();
        preview.Stop();
        var afterStop = device.Snapshot();
        // 不应补发 100 条整曲 NoteOff
        Assert.True(afterStop.Count(e => e is NoteOffEvent) <= 4,
            $"Unexpected NoteOff flood: {afterStop.Count(e => e is NoteOffEvent)}");
        Assert.Contains(afterStop, e => e is ControlChangeEvent cc && (int)cc.ControlNumber == 123);
    }

    [Fact]
    public void HarmonicaReedSynthProducesCleanPcmAndRespectsSeek()
    {
        var synth = new HarmonicaReedSynthesizer();
        synth.Load(new List<TimedNote>
        {
            new(0, 100, 60, 0),
            new(500, 650, 72, 0)
        });

        var buf = new byte[44100 * 4 / 20]; // 50ms
        Assert.False(synth.RenderPcm16(buf, 0, buf.Length));
        Assert.Contains(buf, b => b != 0);

        // 休止段应完全静音
        synth.Seek(300);
        synth.RenderPcm16(buf, 0, buf.Length);
        Assert.All(buf, b => Assert.Equal(0, b));

        // 跳到第二音应发声
        synth.Seek(520);
        synth.RenderPcm16(buf, 0, buf.Length);
        Assert.Contains(buf, b => b != 0);
    }

    [Fact]
    public void SongLibraryFiltersMixedChannel9Percussion_Bug17()
    {
        var events = new MidiEvent[]
        {
            new NoteOnEvent((SevenBitNumber)60, (SevenBitNumber)100) { Channel = (FourBitNumber)0, DeltaTime = 0 },
            new NoteOffEvent((SevenBitNumber)60, (SevenBitNumber)0) { Channel = (FourBitNumber)0, DeltaTime = 240 },
            new NoteOnEvent((SevenBitNumber)36, (SevenBitNumber)100) { Channel = (FourBitNumber)9, DeltaTime = 0 },
            new NoteOffEvent((SevenBitNumber)36, (SevenBitNumber)0) { Channel = (FourBitNumber)9, DeltaTime = 240 }
        };
        var midi = new MidiFile(new TrackChunk(events));
        var song = SongLibrary.BuildLoadedSong(midi, "mixed.mid");

        Assert.Single(song.Tracks);
        Assert.True(song.Tracks[0].HasMixedPercussionChannel);
        Assert.False(song.Tracks[0].IsPercussion);

        var filtered = SongLibrary.ExtractNotes(song, new[] { 0 }, filterPercussionChannel: true);
        var unfiltered = SongLibrary.ExtractNotes(song, new[] { 0 }, filterPercussionChannel: false);
        Assert.Single(filtered);
        Assert.Equal(2, unfiltered.Count);
    }

    [Fact]
    public void SettingsStoreGuardsNaNAndPersistsAtomically_Bug18()
    {
        var dir = Path.Combine(Path.GetTempPath(), "dfhb-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new SettingsStore(dir);
            var settings = new PlayerSettings
            {
                Speed = double.NaN,
                ChordWindowMs = double.PositiveInfinity,
                MinHoldMs = 3,
                Chord = ChordMode.Middle,
                FilterPercussionChannel = false
            };
            store.Save(settings);

            var loaded = store.Load();
            Assert.Equal(1.0, loaded.Speed, 6);
            Assert.Equal(45.0, loaded.ChordWindowMs, 6);
            Assert.Equal(5, loaded.MinHoldMs);
            Assert.Equal(ChordMode.Middle, loaded.Chord);
            Assert.False(loaded.FilterPercussionChannel);
            Assert.False(File.Exists(store.SettingsPath + ".tmp"));
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void CliParserDoesNotSwallowPositionalAfterFlags_Bug23()
    {
        var args = new[] { "--mapnotes", "--fold", "--best", "song.csv", "--csv", "out.csv" };
        Assert.Equal("song.csv", SelfTestRunner.GetPositional(args, 0));
        Assert.True(SelfTestRunner.HasFlag(args, "--fold"));
        Assert.True(SelfTestRunner.HasFlag(args, "--best"));
        Assert.Equal("out.csv", SelfTestRunner.GetOption(args, "--csv"));
    }
}
