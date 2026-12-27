using DFHarmonicaBot.Harmonica;
using Melanchall.DryWetMidi.Core;
using Melanchall.DryWetMidi.Interaction;

namespace DFHarmonicaBot.Midi;

/// <summary>音轨概况（供界面与 CLI 使用）。</summary>
public sealed class TrackInfo
{
    public int Index { get; init; }
    public string Name { get; init; } = "";
    public int NoteCount { get; init; }
    public int NonPercussionNoteCount { get; init; }
    public bool IsPercussion { get; init; }
    public bool HasMixedPercussionChannel { get; init; }
    public bool IsRecommended { get; set; }

    public override string ToString()
        => $"{Index}: {Name} ({NoteCount})";
}

/// <summary>已缓存解析的 MIDI 文件，切换音轨/过滤鼓组时无需重复解析文件。</summary>
public sealed class LoadedSong
{
    public string FilePath { get; init; } = "";
    public string Title { get; init; } = "";
    public double DurationMs { get; init; }
    public double InitialBpm { get; init; } = 120.0;
    public IReadOnlyList<TrackInfo> Tracks { get; init; } = Array.Empty<TrackInfo>();
    public IReadOnlyList<TimedNote[]> TrackNotes { get; init; } = Array.Empty<TimedNote[]>();
    public int RecommendedTrackIndex { get; init; } = -1;
}

/// <summary>
/// MIDI 文件读取与缓存（修复 BUG-17）：
///  - 宽容 ReadingSettings 兼容网络常见非标 MIDI；
///  - 一次解析缓存音轨与毫秒音符，切换选项零重复 IO/解析；
///  - 标记 Format 0 混合音轨中的 Channel 9 打击乐并支持过滤。
/// </summary>
public static class SongLibrary
{
    private static readonly ReadingSettings PermissiveSettings = new()
    {
        InvalidChunkSizePolicy = InvalidChunkSizePolicy.Ignore,
        InvalidMetaEventParameterValuePolicy = InvalidMetaEventParameterValuePolicy.SnapToLimits,
        InvalidSystemCommonEventParameterValuePolicy = InvalidSystemCommonEventParameterValuePolicy.SnapToLimits,
        MissedEndOfTrackPolicy = MissedEndOfTrackPolicy.Ignore,
        NoHeaderChunkPolicy = NoHeaderChunkPolicy.Ignore,
        NotEnoughBytesPolicy = NotEnoughBytesPolicy.Ignore,
        SilentNoteOnPolicy = SilentNoteOnPolicy.NoteOff,
        TextEncoding = System.Text.Encoding.UTF8,
        UnknownChannelEventPolicy = UnknownChannelEventPolicy.SkipStatusByteAndOneDataByte,
        UnknownChunkIdPolicy = UnknownChunkIdPolicy.ReadAsUnknownChunk,
        UnknownFileFormatPolicy = UnknownFileFormatPolicy.Ignore,
        ZeroLengthDataPolicy = ZeroLengthDataPolicy.ReadAsEmptyObject,
        ExtraTrackChunkPolicy = ExtraTrackChunkPolicy.Read
    };

    public static MidiFile Load(string path)
        => MidiFile.Read(path, PermissiveSettings);

    public static LoadedSong LoadSong(string path)
    {
        var file = Load(path);
        return BuildLoadedSong(file, path);
    }

    public static LoadedSong BuildLoadedSong(MidiFile file, string filePath = "")
    {
        var tempoMap = file.GetTempoMap();
        var durationMs = GetDurationMs(file);
        var chunks = file.GetTrackChunks().ToList();
        var tracks = new List<TrackInfo>(chunks.Count);
        var trackNotes = new List<TimedNote[]>(chunks.Count);

        double bpm = 120.0;
        try
        {
            bpm = tempoMap.GetTempoAtTime(new MidiTimeSpan(0)).BeatsPerMinute;
        }
        catch
        {
            bpm = 120.0;
        }

        for (var i = 0; i < chunks.Count; i++)
        {
            var chunk = chunks[i];
            var rawNotes = chunk.GetNotes().ToList();
            var converted = new TimedNote[rawNotes.Count];
            var nonPercussion = 0;
            var hasPercussion = false;

            for (var n = 0; n < rawNotes.Count; n++)
            {
                var note = rawNotes[n];
                var start = ((TimeSpan)note.TimeAs<MetricTimeSpan>(tempoMap)).TotalMilliseconds;
                var end = ((TimeSpan)note.EndTimeAs<MetricTimeSpan>(tempoMap)).TotalMilliseconds;
                if (end <= start)
                    end = start + 1.0;

                var channel = (int)note.Channel;
                if (channel == 9)
                    hasPercussion = true;
                else
                    nonPercussion++;

                converted[n] = new TimedNote(start, end, (int)note.NoteNumber, i, channel);
            }

            var isPercussionOnly = rawNotes.Count > 0 && nonPercussion == 0;
            tracks.Add(new TrackInfo
            {
                Index = i,
                Name = GetTrackName(chunk),
                NoteCount = rawNotes.Count,
                NonPercussionNoteCount = nonPercussion,
                IsPercussion = isPercussionOnly,
                HasMixedPercussionChannel = hasPercussion && nonPercussion > 0
            });
            trackNotes.Add(converted);
        }

        var recommended = RecommendTrack(tracks);
        if (recommended >= 0 && recommended < tracks.Count)
            tracks[recommended].IsRecommended = true;

        return new LoadedSong
        {
            FilePath = filePath,
            Title = string.IsNullOrEmpty(filePath) ? "未命名曲目" : Path.GetFileNameWithoutExtension(filePath),
            DurationMs = durationMs,
            InitialBpm = bpm,
            Tracks = tracks,
            TrackNotes = trackNotes,
            RecommendedTrackIndex = recommended
        };
    }

    public static List<TimedNote> ExtractNotes(
        LoadedSong song,
        ICollection<int> trackIndexes,
        bool filterPercussionChannel = true)
    {
        var notes = new List<TimedNote>();
        foreach (var trackIndex in trackIndexes)
        {
            if ((uint)trackIndex >= (uint)song.TrackNotes.Count)
                continue;

            var info = song.Tracks[trackIndex];
            var chunkNotes = song.TrackNotes[trackIndex];
            var shouldSkipChannel9 = filterPercussionChannel && !info.IsPercussion;

            for (var i = 0; i < chunkNotes.Length; i++)
            {
                var n = chunkNotes[i];
                if (shouldSkipChannel9 && n.Channel == 9)
                    continue;
                notes.Add(n);
            }
        }

        notes.Sort(static (a, b) =>
        {
            var byStart = a.StartMs.CompareTo(b.StartMs);
            return byStart != 0 ? byStart : a.NoteNumber.CompareTo(b.NoteNumber);
        });
        return notes;
    }

    public static List<TrackInfo> DescribeTracks(MidiFile file)
        => BuildLoadedSong(file).Tracks.ToList();

    public static double GetDurationMs(MidiFile file)
        => ((TimeSpan)file.GetDuration<MetricTimeSpan>()).TotalMilliseconds;

    public static List<TimedNote> ExtractNotes(MidiFile file, ICollection<int>? trackIndexes)
    {
        var song = BuildLoadedSong(file);
        var indexes = trackIndexes ?? Enumerable.Range(0, song.Tracks.Count).ToList();
        return ExtractNotes(song, indexes, filterPercussionChannel: false);
    }

    /// <summary>推荐音轨：非打击乐音符最多的那一轨。</summary>
    public static int RecommendTrack(IList<TrackInfo> tracks)
    {
        var best = -1;
        var bestCount = 0;
        for (var i = 0; i < tracks.Count; i++)
        {
            var track = tracks[i];
            if (track.IsPercussion || track.NonPercussionNoteCount <= bestCount)
                continue;
            best = track.Index;
            bestCount = track.NonPercussionNoteCount;
        }

        if (best >= 0)
            return best;

        for (var i = 0; i < tracks.Count; i++)
        {
            if (tracks[i].NoteCount > 0)
                return tracks[i].Index;
        }

        return -1;
    }

    private static string GetTrackName(TrackChunk chunk)
    {
        var nameEvent = chunk.Events.OfType<SequenceTrackNameEvent>().FirstOrDefault();
        return nameEvent?.Text ?? "";
    }
}
