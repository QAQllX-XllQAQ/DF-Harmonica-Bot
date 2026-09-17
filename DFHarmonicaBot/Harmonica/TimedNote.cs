namespace DFHarmonicaBot.Harmonica
{
    /// <summary>
    /// 一个带时间的音符（毫秒为单位，已按速度换算前的时间轴）。
    /// </summary>
    public struct TimedNote
    {
        public double StartMs;
        public double EndMs;
        public int NoteNumber;
        public int TrackIndex;

        public double DurationMs
        {
            get { return EndMs - StartMs; }
        }

        public TimedNote(double startMs, double endMs, int noteNumber, int trackIndex)
        {
            StartMs = startMs;
            EndMs = endMs;
            NoteNumber = noteNumber;
            TrackIndex = trackIndex;
        }
    }
}
