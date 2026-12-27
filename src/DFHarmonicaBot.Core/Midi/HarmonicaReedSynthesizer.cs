using DFHarmonicaBot.Harmonica;

namespace DFHarmonicaBot.Midi;

/// <summary>
/// 纯 C# 轻量口琴簧片合成器（44.1kHz 16-bit 立体声 PCM）：
/// 温暖的自由簧谐波频谱 + 轻柔气息包络（12ms 起振 / 25ms 释音）+ 5.5Hz 细微颤音 + tanh 软限幅。
/// 彻底摆脱系统 GS 软波表无声/高延迟/残音问题，且完全可离线单元测试。
/// </summary>
public sealed class HarmonicaReedSynthesizer
{
    public const int SampleRate = 44100;
    public const int Channels = 2;
    private const double AttackSeconds = 0.012;
    private const double ReleaseSeconds = 0.025;
    private const double MasterGain = 0.36;

    private readonly object _sync = new();
    private TimedNote[] _notes = Array.Empty<TimedNote>();
    private double _durationMs;
    private long _sampleCursor;
    private double _phase;
    private int _noteCursor;
    private bool _finishedRaised;

    public double DurationMs
    {
        get { lock (_sync) return _durationMs; }
    }

    public double PositionMs
    {
        get { lock (_sync) return _sampleCursor * 1000.0 / SampleRate; }
    }

    public bool IsFinished
    {
        get { lock (_sync) return _finishedRaised; }
    }

    public void Load(IReadOnlyList<TimedNote>? notes, double startMs = 0)
    {
        lock (_sync)
        {
            if (notes == null || notes.Count == 0)
            {
                _notes = Array.Empty<TimedNote>();
                _durationMs = 0;
                _sampleCursor = 0;
                _noteCursor = 0;
                _phase = 0;
                _finishedRaised = true;
                return;
            }

            var copy = new TimedNote[notes.Count];
            var maxEnd = 0.0;
            for (var i = 0; i < notes.Count; i++)
            {
                copy[i] = notes[i];
                if (notes[i].EndMs > maxEnd)
                    maxEnd = notes[i].EndMs;
            }

            Array.Sort(copy, static (a, b) => a.StartMs.CompareTo(b.StartMs));
            _notes = copy;
            _durationMs = maxEnd;
            SeekLocked(startMs);
        }
    }

    public void Seek(double positionMs)
    {
        lock (_sync)
            SeekLocked(positionMs);
    }

    private void SeekLocked(double positionMs)
    {
        var clamped = Math.Clamp(double.IsFinite(positionMs) ? positionMs : 0, 0, Math.Max(0, _durationMs));
        _sampleCursor = (long)Math.Round(clamped * SampleRate / 1000.0);
        _phase = 0;
        _finishedRaised = _notes.Length == 0 || clamped >= _durationMs;

        var idx = 0;
        while (idx < _notes.Length && _notes[idx].EndMs + ReleaseSeconds * 1000.0 < clamped)
            idx++;
        _noteCursor = idx;
    }

    /// <summary>渲染立体声 16-bit PCM 字节块。返回是否已播完。</summary>
    public bool RenderPcm16(byte[] buffer, int offset, int byteCount)
    {
        var frames = byteCount / (Channels * 2);
        var invRate = 1.0 / SampleRate;
        var releaseMs = ReleaseSeconds * 1000.0;
        var attackMs = AttackSeconds * 1000.0;

        lock (_sync)
        {
            var writePos = offset;
            if (_notes.Length == 0 || _finishedRaised)
            {
                Array.Clear(buffer, offset, byteCount);
                return true;
            }

            for (var f = 0; f < frames; f++)
            {
                var timeMs = _sampleCursor * 1000.0 * invRate;
                while (_noteCursor < _notes.Length && _notes[_noteCursor].EndMs + releaseMs < timeMs)
                    _noteCursor++;

                double sample = 0.0;
                if (_noteCursor < _notes.Length)
                {
                    var note = _notes[_noteCursor];
                    if (timeMs >= note.StartMs && timeMs <= note.EndMs + releaseMs)
                    {
                        var freq = MidiToFrequency(note.NoteNumber);
                        var noteAgeMs = timeMs - note.StartMs;
                        var totalDurationMs = Math.Max(1.0, note.EndMs - note.StartMs);

                        // 柔和起振 + 自然释音（避免爆音）
                        double env;
                        if (noteAgeMs < attackMs)
                        {
                            env = noteAgeMs / attackMs;
                        }
                        else if (timeMs > note.EndMs)
                        {
                            env = Math.Max(0.0, 1.0 - (timeMs - note.EndMs) / releaseMs);
                        }
                        else
                        {
                            env = 1.0;
                        }

                        // 长音加入细微自然颤音（5.5Hz）
                        var vibrato = totalDurationMs > 180.0
                            ? 1.0 + 0.0035 * Math.Sin(2.0 * Math.PI * 5.5 * (noteAgeMs / 1000.0))
                            : 1.0;

                        _phase += 2.0 * Math.PI * freq * vibrato * invRate;
                        if (_phase > 2.0 * Math.PI * 1024.0)
                            _phase -= 2.0 * Math.PI * 1024.0;

                        // 口琴自由簧音色：基频为主，偶次与奇次泛音叠加产生金属温润感
                        var raw =
                            1.00 * Math.Sin(_phase) +
                            0.36 * Math.Sin(2.0 * _phase) +
                            0.24 * Math.Sin(3.0 * _phase) +
                            0.10 * Math.Sin(4.0 * _phase) +
                            0.06 * Math.Sin(5.0 * _phase);

                        // 轻微吹气噪声增加真实呼吸感
                        var breath = (noteAgeMs < 18.0 ? 0.05 * (1.0 - noteAgeMs / 18.0) : 0.0)
                                     * Math.Sin(_sampleCursor * 12.9898);

                        sample = Math.Tanh((raw * 0.58 + breath) * env * MasterGain * 1.6);
                    }
                    else
                    {
                        _phase = 0;
                    }
                }
                else
                {
                    _finishedRaised = true;
                }

                var pcm = (short)Math.Clamp(Math.Round(sample * short.MaxValue), short.MinValue, short.MaxValue);
                var lo = (byte)(pcm & 0xFF);
                var hi = (byte)((pcm >> 8) & 0xFF);
                buffer[writePos++] = lo;
                buffer[writePos++] = hi;
                buffer[writePos++] = lo;
                buffer[writePos++] = hi;

                _sampleCursor++;
            }

            return _finishedRaised;
        }
    }

    public static double MidiToFrequency(int midiNote)
        => 440.0 * Math.Pow(2.0, (Math.Clamp(midiNote, 0, 127) - 69) / 12.0);
}
