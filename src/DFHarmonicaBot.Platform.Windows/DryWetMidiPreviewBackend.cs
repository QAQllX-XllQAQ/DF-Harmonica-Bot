using DFHarmonicaBot.Cli;
using DFHarmonicaBot.Harmonica;
using DFHarmonicaBot.Midi;
using Melanchall.DryWetMidi.Common;
using Melanchall.DryWetMidi.Core;
using Melanchall.DryWetMidi.Interaction;
using Melanchall.DryWetMidi.Multimedia;

namespace DFHarmonicaBot.Platform.Windows;

/// <summary>
/// 线程安全的系统 MIDI 合成器试听后端（修复 BUG-16）：
///  - 完整锁同步；
///  - 不在 Playback.Finished 回调线程同步 Dispose；
///  - 实时通过 EventSent 追踪活跃音符，休止处停止零冗余 NoteOff；
///  - Play / Seek 均确保通道音色与 CC7/CC11 初始化；
///  - 不持有已释放设备的静态引用。
/// </summary>
public sealed class DryWetMidiPreviewBackend : IAudioPreviewBackend
{
    private const string PreferredDeviceName = "Microsoft GS Wavetable Synth";
    private const byte HarmonicaProgram = 22;

    private readonly object _sync = new();
    private readonly HashSet<int> _activeNotes = new();
    private IOutputDevice? _device;
    private Playback? _playback;
    private double _durationMs;
    private bool _disposed;

    public string Name => string.IsNullOrEmpty(DeviceName) ? "系统 MIDI 合成器" : DeviceName;
    public string DeviceName { get; private set; } = "";
    public bool IsAvailable { get { lock (_sync) return _device != null; } }
    public string UnavailableReason { get; private set; } = "";

    public bool IsPlaying
    {
        get { lock (_sync) return _playback != null && _playback.IsRunning; }
    }

    public double DurationMs
    {
        get { lock (_sync) return _durationMs; }
    }

    public double PositionMs
    {
        get
        {
            lock (_sync)
            {
                if (_playback == null)
                    return 0;
                try { return ((TimeSpan)_playback.GetCurrentTime<MetricTimeSpan>()).TotalMilliseconds; }
                catch { return 0; }
            }
        }
    }

    public event Action? Finished;

    public DryWetMidiPreviewBackend()
    {
        var resolved = ResolveDefaultDevice();
        _device = resolved.Device;
        DeviceName = resolved.Name;
        UnavailableReason = resolved.Reason;
        if (_device != null)
            _device.EventSent += OnEventSent;
    }

    /// <summary>测试注入假输出设备（录制设备）。</summary>
    public DryWetMidiPreviewBackend(IOutputDevice? device, string deviceName, string unavailableReason = "")
    {
        _device = device;
        DeviceName = deviceName;
        UnavailableReason = device == null
            ? (string.IsNullOrEmpty(unavailableReason) ? "无可用 MIDI 输出设备。" : unavailableReason)
            : "";

        if (_device != null)
            _device.EventSent += OnEventSent;
    }

    private void OnEventSent(object? sender, MidiEventSentEventArgs e)
    {
        lock (_sync)
        {
            switch (e.Event)
            {
                case NoteOnEvent noteOn when noteOn.Velocity > 0:
                    _activeNotes.Add((int)noteOn.NoteNumber);
                    break;
                case NoteOnEvent noteOn:
                    _activeNotes.Remove((int)noteOn.NoteNumber);
                    break;
                case NoteOffEvent noteOff:
                    _activeNotes.Remove((int)noteOff.NoteNumber);
                    break;
                case ControlChangeEvent cc when (int)cc.ControlNumber is 120 or 123:
                    _activeNotes.Clear();
                    break;
            }
        }
    }

    public void Play(IReadOnlyList<TimedNote> notes, double startMs)
    {
        Stop();
        if (notes == null || notes.Count == 0)
            return;

        IOutputDevice? device;
        Playback playback;
        lock (_sync)
        {
            if (_disposed || _device == null)
                return;

            device = _device;
            _durationMs = notes.Max(n => n.EndMs);
            var file = SelfTestRunner.BuildStandardPreviewMidi(notes);
            playback = OperatingSystem.IsWindows()
                ? file.GetPlayback(device)
                : new Playback(file.GetTimedEvents(), file.GetTempoMap(), device, new PlaybackSettings
                {
                    ClockSettings = new MidiClockSettings
                    {
                        CreateTickGeneratorCallback = static () => new RegularPrecisionTickGenerator()
                    }
                });
            playback.InterruptNotesOnStop = true;
            playback.Finished += (_, _) => HandlePlaybackFinished(playback);
            _playback = playback;
            _activeNotes.Clear();
        }

        // BUG-16 修复：从曲中开始（startMs > 0）时主动补发音色与音量初始化
        InitializeChannel(device);

        if (startMs > 0)
            playback.MoveToTime(new MetricTimeSpan((long)(startMs * 1000)));

        playback.Start();
    }

    public void Pause()
    {
        Playback? playback;
        IOutputDevice? device;
        int[] active;
        lock (_sync)
        {
            playback = _playback;
            device = _device;
            if (playback == null || !playback.IsRunning)
                return;
            active = _activeNotes.ToArray();
            _activeNotes.Clear();
        }

        try { playback.Stop(); } catch { }
        SilenceActiveNotes(device, active);
    }

    public void Resume()
    {
        Playback? playback;
        IOutputDevice? device;
        lock (_sync)
        {
            playback = _playback;
            device = _device;
        }

        if (playback != null && !playback.IsRunning && device != null)
        {
            InitializeChannel(device);
            playback.Start();
        }
    }

    public void Seek(double positionMs)
    {
        Playback? playback;
        IOutputDevice? device;
        int[] active;
        lock (_sync)
        {
            playback = _playback;
            device = _device;
            if (playback == null)
                return;
            active = _activeNotes.ToArray();
            _activeNotes.Clear();
        }

        SilenceActiveNotes(device, active);
        playback.MoveToTime(new MetricTimeSpan((long)(Math.Max(0, positionMs) * 1000)));
    }

    public void Stop()
    {
        Playback? playback;
        IOutputDevice? device;
        int[] active;
        lock (_sync)
        {
            playback = _playback;
            _playback = null;
            device = _device;
            active = _activeNotes.ToArray();
            _activeNotes.Clear();
        }

        if (playback != null)
        {
            try { playback.InterruptNotesOnStop = true; playback.Stop(); } catch { }
            try { playback.Dispose(); } catch { }
        }

        SilenceActiveNotes(device, active);
    }

    private void HandlePlaybackFinished(Playback finishedPlayback)
    {
        // 不在 DryWetMidi 回调线程同步 Dispose，转到 ThreadPool 异步收尾
        ThreadPool.QueueUserWorkItem(_ =>
        {
            var shouldNotify = false;
            lock (_sync)
            {
                if (ReferenceEquals(_playback, finishedPlayback))
                {
                    _playback = null;
                    shouldNotify = true;
                }
            }

            try { finishedPlayback.Dispose(); } catch { }
            if (shouldNotify)
            {
                int[] remaining;
                IOutputDevice? device;
                lock (_sync)
                {
                    remaining = _activeNotes.ToArray();
                    _activeNotes.Clear();
                    device = _device;
                }
                SilenceActiveNotes(device, remaining);
                Finished?.Invoke();
            }
        });
    }

    private static void InitializeChannel(IOutputDevice device)
    {
        try
        {
            var ch = (FourBitNumber)0;
            device.SendEvent(new ControlChangeEvent((SevenBitNumber)0, (SevenBitNumber)0) { Channel = ch });
            device.SendEvent(new ControlChangeEvent((SevenBitNumber)32, (SevenBitNumber)0) { Channel = ch });
            device.SendEvent(new ProgramChangeEvent((SevenBitNumber)HarmonicaProgram) { Channel = ch });
            device.SendEvent(new ControlChangeEvent((SevenBitNumber)7, (SevenBitNumber)100) { Channel = ch });
            device.SendEvent(new ControlChangeEvent((SevenBitNumber)11, (SevenBitNumber)127) { Channel = ch });
            device.SendEvent(new ControlChangeEvent((SevenBitNumber)64, (SevenBitNumber)0) { Channel = ch });
        }
        catch
        {
            // 设备离线忽略
        }
    }

    private static void SilenceActiveNotes(IOutputDevice? device, int[] active)
    {
        if (device == null)
            return;

        try
        {
            var ch = (FourBitNumber)0;
            foreach (var note in active)
            {
                device.SendEvent(new NoteOffEvent((SevenBitNumber)Math.Clamp(note, 0, 127), (SevenBitNumber)0) { Channel = ch });
            }
            device.SendEvent(new ControlChangeEvent((SevenBitNumber)120, (SevenBitNumber)0) { Channel = ch });
            device.SendEvent(new ControlChangeEvent((SevenBitNumber)123, (SevenBitNumber)0) { Channel = ch });
        }
        catch
        {
            // 设备离线忽略
        }
    }

    public static int RunDeviceSelfTest(Action<string> writeLine)
    {
        writeLine("=== 试听设备自测（会真的出声，约 2 秒）===");
        var notes = new List<TimedNote>
        {
            new(0, 400, 60, 0),
            new(500, 900, 64, 0),
            new(1000, 1400, 67, 0),
            new(1500, 1900, 72, 0)
        };

        using var player = new DryWetMidiPreviewBackend();
        writeLine("输出设备：" + (player.IsAvailable ? player.DeviceName : "(不可用) " + player.UnavailableReason));
        if (!player.IsAvailable)
            return 2;

        var sent = new List<string>();
        if (player._device != null)
        {
            player._device.EventSent += (_, args) =>
            {
                var line = args.Event switch
                {
                    NoteOnEvent n => $"NoteOn  {(int)n.NoteNumber} vel={(int)n.Velocity}",
                    NoteOffEvent n => $"NoteOff {(int)n.NoteNumber}",
                    ControlChangeEvent cc => $"CC{(int)cc.ControlNumber}={(int)cc.ControlValue}",
                    _ => args.Event.EventType.ToString()
                };
                lock (sent) sent.Add(line);
            };
        }

        player.Play(notes, 0);
        Thread.Sleep(2400);
        player.Stop();

        writeLine($"实际发给设备的 {sent.Count} 条事件：");
        foreach (var line in sent)
            writeLine("  " + line);

        var noteOns = sent.Count(s => s.StartsWith("NoteOn", StringComparison.Ordinal));
        return noteOns == notes.Count ? 0 : 1;
    }

    private static (IOutputDevice? Device, string Name, string Reason) ResolveDefaultDevice()
    {
        if (!OperatingSystem.IsWindows())
            return (null, "", "非 Windows 平台无系统 GS 合成器。");

        try
        {
            var preferred = OutputDevice.GetByName(PreferredDeviceName);
            return (preferred, preferred.Name, "");
        }
        catch
        {
            // 回退到首个设备
        }

        try
        {
            var fallback = OutputDevice.GetAll().FirstOrDefault();
            if (fallback != null)
                return (fallback, fallback.Name, "");
        }
        catch
        {
            // 无可用设备
        }

        return (null, "", "没有可用的 MIDI 输出设备（系统自带的 MIDI 合成器被禁用或未安装？）");
    }

    public void Dispose()
    {
        IOutputDevice? device;
        lock (_sync)
        {
            if (_disposed)
                return;
            _disposed = true;
            device = _device;
            _device = null;
        }

        Stop();
        if (device != null)
        {
            device.EventSent -= OnEventSent;
            try { (device as IDisposable)?.Dispose(); } catch { }
        }
    }
}
