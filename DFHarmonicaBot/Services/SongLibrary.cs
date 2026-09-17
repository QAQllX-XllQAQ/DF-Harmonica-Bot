using System;
using System.Collections.Generic;
using System.Linq;
using Melanchall.DryWetMidi.Core;
using Melanchall.DryWetMidi.Interaction;
using DFHarmonicaBot.Harmonica;

namespace DFHarmonicaBot.Services
{
    /// <summary>音轨概况（供界面列表使用）。</summary>
    public class TrackInfo
    {
        public int Index;
        public string Name;
        public int NoteCount;
        public bool IsPercussion;

        public override string ToString()
        {
            return Index + ": " + Name + " (" + NoteCount + ")";
        }
    }

    /// <summary>MIDI 文件读取：音轨概况、时长、音符（毫秒）。</summary>
    public static class SongLibrary
    {
        public static MidiFile Load(string path)
        {
            return MidiFile.Read(path);
        }

        public static List<TrackChunk> GetChunks(MidiFile file)
        {
            return file.GetTrackChunks().ToList();
        }

        public static List<TrackInfo> DescribeTracks(MidiFile file)
        {
            var chunks = GetChunks(file);
            var result = new List<TrackInfo>(chunks.Count);

            for (var i = 0; i < chunks.Count; i++)
            {
                var notes = chunks[i].GetNotes().ToList();
                result.Add(new TrackInfo
                {
                    Index = i,
                    Name = GetTrackName(chunks[i]),
                    NoteCount = notes.Count,
                    IsPercussion = notes.Count > 0 && notes.All(n => (int)n.Channel == 9)
                });
            }

            return result;
        }

        public static double GetDurationMs(MidiFile file)
        {
            return ((TimeSpan)file.GetDuration<MetricTimeSpan>()).TotalMilliseconds;
        }

        /// <summary>取指定音轨的音符，时间换算成毫秒（跟着文件的变速走）。</summary>
        public static List<TimedNote> ExtractNotes(MidiFile file, ICollection<int> trackIndexes)
        {
            var tempoMap = file.GetTempoMap();
            var chunks = GetChunks(file);
            var notes = new List<TimedNote>();

            for (var i = 0; i < chunks.Count; i++)
            {
                if (trackIndexes != null && !trackIndexes.Contains(i))
                    continue;

                foreach (var note in chunks[i].GetNotes())
                {
                    var start = ((TimeSpan)note.TimeAs<MetricTimeSpan>(tempoMap)).TotalMilliseconds;
                    var end = ((TimeSpan)note.EndTimeAs<MetricTimeSpan>(tempoMap)).TotalMilliseconds;
                    if (end <= start)
                        end = start + 1.0;

                    notes.Add(new TimedNote(start, end, (int)note.NoteNumber, i));
                }
            }

            notes.Sort(delegate(TimedNote a, TimedNote b)
            {
                var byStart = a.StartMs.CompareTo(b.StartMs);
                return byStart != 0 ? byStart : a.NoteNumber.CompareTo(b.NoteNumber);
            });

            return notes;
        }

        /// <summary>推荐音轨：非打击乐中音符最多的那一轨。</summary>
        public static int RecommendTrack(IList<TrackInfo> tracks)
        {
            var best = -1;
            var bestCount = 0;
            foreach (var track in tracks)
            {
                if (track.IsPercussion || track.NoteCount <= bestCount)
                    continue;
                best = track.Index;
                bestCount = track.NoteCount;
            }

            if (best >= 0)
                return best;

            foreach (var track in tracks)
            {
                if (track.NoteCount > 0)
                    return track.Index;
            }

            return -1;
        }

        private static string GetTrackName(TrackChunk chunk)
        {
            var nameEvent = chunk.Events.OfType<SequenceTrackNameEvent>().FirstOrDefault();
            return nameEvent == null ? "" : nameEvent.Text;
        }
    }
}
