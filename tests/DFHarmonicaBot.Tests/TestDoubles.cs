using DFHarmonicaBot.Harmonica;
using DFHarmonicaBot.Input;
using DFHarmonicaBot.Midi;
using Melanchall.DryWetMidi.Core;
using Melanchall.DryWetMidi.Multimedia;

namespace DFHarmonicaBot.Tests;

internal sealed class FakeInputBackend : IInputBackend
{
    private readonly object _sync = new();
    private readonly HashSet<HarmonicaKey> _keys = new();
    private readonly HashSet<MouseButton> _buttons = new();

    public List<(string Action, string Detail, HarmonicaModifier HeldMods)> Events { get; } = new();
    public int TimerAcquireCount;
    public int TimerReleaseCount;
    public int TimerBalance => TimerAcquireCount - TimerReleaseCount;

    public int LastError => 0;
    public bool LastSendBlocked => false;
    public long KeyDownCount { get; private set; }
    public long KeyUpCount { get; private set; }
    public long MouseDownCount { get; private set; }
    public long MouseUpCount { get; private set; }
    public bool Elevated { get; set; }

    public HarmonicaModifier CurrentTrackedModifier()
    {
        lock (_sync)
        {
            var m = HarmonicaModifier.None;
            if (_buttons.Contains(MouseButton.Left)) m |= HarmonicaModifier.Low;
            if (_buttons.Contains(MouseButton.Middle)) m |= HarmonicaModifier.Sharp;
            if (_buttons.Contains(MouseButton.Right)) m |= HarmonicaModifier.High;
            return m;
        }
    }

    public void EnsureKeyDown(HarmonicaKey key)
    {
        lock (_sync)
        {
            if (_keys.Add(key))
            {
                KeyDownCount++;
                Events.Add(("KeyDown", key.ToString(), CurrentTrackedModifier()));
            }
        }
    }

    public void EnsureKeyUp(HarmonicaKey key)
    {
        lock (_sync)
        {
            if (_keys.Remove(key))
            {
                KeyUpCount++;
                Events.Add(("KeyUp", key.ToString(), CurrentTrackedModifier()));
            }
        }
    }

    public void EnsureMouseDown(MouseButton button)
    {
        lock (_sync)
        {
            if (_buttons.Add(button))
            {
                MouseDownCount++;
                Events.Add(("MouseDown", button.ToString(), CurrentTrackedModifier()));
            }
        }
    }

    public void EnsureMouseUp(MouseButton button)
    {
        lock (_sync)
        {
            if (_buttons.Remove(button))
            {
                MouseUpCount++;
                Events.Add(("MouseUp", button.ToString(), CurrentTrackedModifier()));
            }
        }
    }

    public void ReleaseAll()
    {
        lock (_sync)
        {
            foreach (var k in _keys.ToArray())
            {
                KeyUpCount++;
                Events.Add(("KeyUp", k.ToString(), CurrentTrackedModifier()));
            }
            foreach (var b in _buttons.ToArray())
            {
                MouseUpCount++;
                Events.Add(("MouseUp", b.ToString(), CurrentTrackedModifier()));
            }
            _keys.Clear();
            _buttons.Clear();
            Events.Add(("ReleaseAll", "", HarmonicaModifier.None));
        }
    }

    public bool IsTrackedKeyDown(HarmonicaKey key) { lock (_sync) return _keys.Contains(key); }
    public bool IsTrackedMouseDown(MouseButton button) { lock (_sync) return _buttons.Contains(button); }
    public HarmonicaKey[] HeldNoteKeys() { lock (_sync) return _keys.ToArray(); }
    public MouseButton[] HeldMouseButtons() { lock (_sync) return _buttons.ToArray(); }
    public bool IsPhysicalKeyDown(HarmonicaKey key) => IsTrackedKeyDown(key);
    public bool IsPhysicalMouseDown(MouseButton button) => IsTrackedMouseDown(button);
    public HarmonicaModifier ObservePhysicalModifiers(bool invertOctaveButtons) => CurrentTrackedModifier();
    public bool IsProcessElevated() => Elevated;

    public IDisposable AcquireHighResolutionTimer()
    {
        Interlocked.Increment(ref TimerAcquireCount);
        return new TimerScope(this);
    }

    private sealed class TimerScope : IDisposable
    {
        private FakeInputBackend? _owner;
        public TimerScope(FakeInputBackend owner) => _owner = owner;
        public void Dispose()
        {
            var o = Interlocked.Exchange(ref _owner, null);
            if (o != null)
                Interlocked.Increment(ref o.TimerReleaseCount);
        }
    }
}

internal sealed class FakePreviewBackend : IAudioPreviewBackend
{
    public string Name => "FakePreview";
    public bool IsAvailable => true;
    public string UnavailableReason => "";
    public bool IsPlaying { get; private set; }
    public double PositionMs { get; set; }
    public double DurationMs { get; private set; }
    public IReadOnlyList<TimedNote> LastNotes { get; private set; } = Array.Empty<TimedNote>();
    public double LastStartMs { get; private set; }
    public int SeekCount { get; private set; }

    public event Action? Finished;

    public void Play(IReadOnlyList<TimedNote> notes, double startMs)
    {
        LastNotes = notes.ToArray();
        LastStartMs = startMs;
        PositionMs = startMs;
        DurationMs = notes.Count > 0 ? notes.Max(n => n.EndMs) : 0;
        IsPlaying = true;
    }

    public void Pause() => IsPlaying = false;
    public void Resume() => IsPlaying = true;
    public void Seek(double positionMs) { PositionMs = positionMs; SeekCount++; }
    public void Stop() { IsPlaying = false; PositionMs = 0; }
    public void TriggerFinished() { IsPlaying = false; Finished?.Invoke(); }
    public void Dispose() => Stop();
}

internal sealed class RecordingOutputDevice : IOutputDevice
{
    private readonly List<MidiEvent> _events = new();
    public event EventHandler<MidiEventSentEventArgs>? EventSent;

    public void PrepareForEventsSending() { }

    public void SendEvent(MidiEvent midiEvent)
    {
        lock (_events) _events.Add(midiEvent);
        EventSent?.Invoke(this, new MidiEventSentEventArgs(midiEvent));
    }

    public List<MidiEvent> Snapshot() { lock (_events) return new List<MidiEvent>(_events); }
    public void Clear() { lock (_events) _events.Clear(); }
    public void Dispose() { }
}
