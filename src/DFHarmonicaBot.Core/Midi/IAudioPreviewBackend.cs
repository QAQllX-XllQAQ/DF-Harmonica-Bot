using DFHarmonicaBot.Harmonica;

namespace DFHarmonicaBot.Midi;

/// <summary>统一音频试听后端接口（内置口琴 DSP 合成器 / 系统 MIDI 合成器）。</summary>
public interface IAudioPreviewBackend : IDisposable
{
    string Name { get; }
    bool IsAvailable { get; }
    string UnavailableReason { get; }
    bool IsPlaying { get; }
    double PositionMs { get; }
    double DurationMs { get; }

    event Action? Finished;

    void Play(IReadOnlyList<TimedNote> notes, double startMs);
    void Pause();
    void Resume();
    void Seek(double positionMs);
    void Stop();
}

/// <summary>无声空实现（Linux / 无音频硬件测试环境回退）。</summary>
public sealed class NullPreviewBackend : IAudioPreviewBackend
{
    public NullPreviewBackend(string reason = "当前平台无可用音频输出后端。")
    {
        UnavailableReason = reason;
    }

    public string Name => "不可用";
    public bool IsAvailable => false;
    public string UnavailableReason { get; }
    public bool IsPlaying => false;
    public double PositionMs => 0;
    public double DurationMs => 0;

    public event Action? Finished
    {
        add { }
        remove { }
    }

    public void Play(IReadOnlyList<TimedNote> notes, double startMs) { }
    public void Pause() { }
    public void Resume() { }
    public void Seek(double positionMs) { }
    public void Stop() { }
    public void Dispose() { }
}
