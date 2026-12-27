namespace DFHarmonicaBot.Harmonica;

/// <summary>
/// 一个带时间的音符（毫秒为单位，未按速度换算前的歌曲时间轴）。
/// </summary>
public readonly record struct TimedNote(
    double StartMs,
    double EndMs,
    int NoteNumber,
    int TrackIndex,
    int Channel = 0)
{
    public double DurationMs => EndMs - StartMs;
}
