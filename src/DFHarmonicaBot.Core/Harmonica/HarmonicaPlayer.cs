using System.Diagnostics;
using System.Text;
using DFHarmonicaBot.Input;
using DFHarmonicaBot.Services;

namespace DFHarmonicaBot.Harmonica;

/// <summary>供 UI 以 30Hz 单锁读取的演奏状态快照。</summary>
public readonly record struct PlaybackSnapshot(
    bool IsActive,
    bool IsPlaying,
    bool IsPaused,
    bool IsWaitingForFocus,
    double PositionMs,
    double WallPositionMs,
    double SongDurationMs,
    double ScheduleEndMs,
    string LastNoteText,
    HarmonicaKey? ActiveKey,
    HarmonicaModifier ActiveModifiers,
    ScheduleStats Stats);

/// <summary>
/// 口琴演奏引擎（已修复 BUG-03..07, BUG-13, BUG-14）：
///  - 锚点单调时钟 + 自适应休眠 + SpinWait，零累积漂移；
///  - 暂停恢复、失焦恢复、Seek、运行中调参后自动对齐鼠标修饰键并等待 LeadMs；
///  - UpdateSettings 单锁原子一次重排；
///  - Play() 返回 bool，无音符时 UI 不会误显「演奏中」；
///  - Live MIDI 严格检查前台保护，支持 NoteOn(vel=0) 与 Last-Note-Priority 连奏栈；
///  - 配对 AcquireHighResolutionTimer() + try/finally 保证绝不泄露定时器或卡键。
/// </summary>
public sealed class HarmonicaPlayer : IDisposable
{
    private readonly record struct LiveCommand(bool IsAllOff, bool NoteOn, int NoteNumber);

    private static readonly MouseButton[] AllButtons = { MouseButton.Left, MouseButton.Middle, MouseButton.Right };

    private readonly IInputBackend _input;
    private readonly object _sync = new();
    private readonly Stopwatch _clock = new();
    private readonly AutoResetEvent _wake = new(false);
    private readonly AutoResetEvent _liveWake = new(false);
    private readonly Queue<LiveCommand> _liveQueue = new();
    private readonly List<int> _liveHeldNotes = new();
    private readonly Thread _liveThread;

    private PlayerSettings _settings = new();
    private List<TimedNote> _notes = new();
    private double _songDurationMs;
    private List<ScheduledEvent> _schedule = new();
    private ScheduleStats _stats = new();

    private Thread? _playbackThread;
    private long _playGeneration;
    private long _seekVersion;
    private bool _running;
    private bool _paused;
    private bool _waitingForFocus;
    private bool _stoppedByUser;
    private bool _needsModifierSync;
    private int _cursor;
    private double _segmentStartWallMs;
    private double _wallPos;
    private double _positionMs;
    private string _lastNoteText = "";
    private HarmonicaKey? _activeKey;
    private HarmonicaModifier _activeModifiers = HarmonicaModifier.None;
    private volatile bool _spinAbort;
    private volatile bool _disposed;

    public HarmonicaPlayer(IInputBackend input)
    {
        _input = input ?? throw new ArgumentNullException(nameof(input));
        _liveThread = new Thread(LiveLoop) { IsBackground = true, Name = "harmonica-live" };
        _liveThread.Start();
    }

    public event Action<string>? Log;
    public event Action? Finished;
    public Func<bool>? FocusCheck { get; set; }

    public IInputBackend Input => _input;

    public ScheduleStats Stats
    {
        get { lock (_sync) return _stats; }
    }

    public PlayerSettings Settings
    {
        get { lock (_sync) return _settings.Clone(); }
    }

    public bool IsPlaying
    {
        get { lock (_sync) return _running && !_paused; }
    }

    public bool IsPaused
    {
        get { lock (_sync) return _running && _paused; }
    }

    public bool IsActive
    {
        get { lock (_sync) return _running; }
    }

    public bool IsWaitingForFocus
    {
        get { lock (_sync) return _waitingForFocus; }
    }

    public double PositionMs
    {
        get { lock (_sync) return _positionMs; }
    }

    public double SongDurationMs
    {
        get { lock (_sync) return _songDurationMs; }
    }

    public string LastNoteText
    {
        get { lock (_sync) return _lastNoteText; }
    }

    /// <summary>单锁获取当前完整状态快照，减少 UI 轮询锁开销。</summary>
    public PlaybackSnapshot GetSnapshot()
    {
        lock (_sync)
        {
            return new PlaybackSnapshot(
                _running,
                _running && !_paused,
                _running && _paused,
                _waitingForFocus,
                _positionMs,
                _wallPos,
                _songDurationMs,
                _stats.ScheduleEndMs,
                _lastNoteText,
                _activeKey,
                _activeModifiers,
                _stats);
        }
    }

    public IReadOnlyList<ScheduledEvent> GetScheduleSnapshot()
    {
        lock (_sync)
            return _schedule.ToArray();
    }

    /// <summary>测试/诊断用：记录排程重排次数，验证 UpdateSettings 只重排一次（BUG-07）。</summary>
    public int RebuildCount { get; private set; }

    public void SetSong(IList<TimedNote>? notes, double songDurationMs)
    {
        var shouldRelease = false;
        lock (_sync)
        {
            _notes = notes != null ? new List<TimedNote>(notes) : new List<TimedNote>();
            _songDurationMs = Math.Max(0, songDurationMs);
            _positionMs = 0;
            _seekVersion++;
            RebuildLocked();
            _cursor = 0;
            _wallPos = 0;
            _segmentStartWallMs = 0;
            _lastNoteText = "";
            _activeKey = null;
            _activeModifiers = HarmonicaModifier.None;
            _needsModifierSync = false;
            shouldRelease = _running;
        }

        if (shouldRelease)
            _input.ReleaseAll();
        _wake.Set();
    }

    /// <summary>BUG-07 修复：单锁原子更新设置并仅重排一次，运行中自动定位并标记修饰键同步。</summary>
    public void UpdateSettings(PlayerSettings settings)
    {
        var cloned = settings.Clone();
        SettingsStore.Clamp(cloned);
        var wasRunning = false;

        lock (_sync)
        {
            var currentSongMs = _positionMs;
            _settings = cloned;
            _seekVersion++;
            RebuildLocked();
            wasRunning = _running;

            if (wasRunning)
            {
                _cursor = FindCursorForSongLocked(currentSongMs);
                _wallPos = _cursor < _schedule.Count ? _schedule[_cursor].WallMs : 0;
                _segmentStartWallMs = _wallPos;
                _clock.Restart();
                _needsModifierSync = true;
                _activeKey = null;
                _activeModifiers = HarmonicaModifier.None;
            }
            else
            {
                _cursor = 0;
                _wallPos = 0;
                _segmentStartWallMs = 0;
            }
        }

        if (wasRunning)
            _input.ReleaseAll();
        _spinAbort = true;
        _wake.Set();
    }

    /// <summary>开始播放；无可演奏音符或已在播放时返回 false。</summary>
    public bool Play()
    {
        Thread? oldThread = null;
        lock (_sync)
        {
            if (_disposed)
                return false;

            if (_schedule.Count == 0)
            {
                RaiseLog("没有可演奏的音符。");
                return false;
            }

            if (_running)
                return false;

            if (_playbackThread != null && _playbackThread.IsAlive)
                oldThread = _playbackThread;
        }

        if (oldThread != null && oldThread != Thread.CurrentThread)
            oldThread.Join(500);

        lock (_sync)
        {
            if (_disposed || _running || _schedule.Count == 0)
                return false;

            var generation = ++_playGeneration;
            _running = true;
            _paused = false;
            _waitingForFocus = false;
            _stoppedByUser = false;
            _spinAbort = false;

            // 若从曲中开始（例如先 Seek 再 Play），标记修饰键需要重同步
            _needsModifierSync = _cursor > 0;
            _segmentStartWallMs = _wallPos;
            _clock.Restart();

            _playbackThread = new Thread(() => PlaybackLoop(generation))
            {
                IsBackground = true,
                Name = $"harmonica-playback-{generation}"
            };
            _playbackThread.Start();
            return true;
        }
    }

    public void Pause()
    {
        var changed = false;
        lock (_sync)
        {
            if (!_running || _paused)
                return;

            FreezeClockLocked();
            _paused = true;
            _waitingForFocus = false;
            _needsModifierSync = true;
            _activeKey = null;
            _activeModifiers = HarmonicaModifier.None;
            changed = true;
        }

        if (changed)
        {
            _spinAbort = true;
            _wake.Set();
            _input.ReleaseAll();
        }
    }

    public void Resume()
    {
        var changed = false;
        lock (_sync)
        {
            if (!_running || !_paused)
                return;

            _paused = false;
            _spinAbort = false;
            _segmentStartWallMs = _wallPos;
            _clock.Restart();
            _needsModifierSync = true;
            changed = true;
        }

        if (changed)
            _wake.Set();
    }

    public void Stop()
    {
        Thread? thread;
        lock (_sync)
        {
            thread = _playbackThread;
            _playbackThread = null;
            _playGeneration++;
            _seekVersion++;
            _stoppedByUser = _running;
            _running = false;
            _paused = false;
            _waitingForFocus = false;
            _needsModifierSync = false;
            _cursor = 0;
            _wallPos = 0;
            _segmentStartWallMs = 0;
            _positionMs = 0;
            _lastNoteText = "";
            _activeKey = null;
            _activeModifiers = HarmonicaModifier.None;
            _clock.Reset();
        }

        _spinAbort = true;
        _wake.Set();
        if (thread != null && thread.IsAlive && thread != Thread.CurrentThread)
            thread.Join(500);

        _input.ReleaseAll();
    }

    /// <summary>F7 零延迟紧急停止：立即先松开所有按键，再终止播放线程。</summary>
    public void EmergencyStop()
    {
        _spinAbort = true;
        _input.ReleaseAll();
        lock (_sync)
        {
            _playGeneration++;
            _seekVersion++;
            _stoppedByUser = _running;
            _running = false;
            _paused = false;
            _waitingForFocus = false;
            _needsModifierSync = false;
            _cursor = 0;
            _wallPos = 0;
            _segmentStartWallMs = 0;
            _positionMs = 0;
            _lastNoteText = "";
            _activeKey = null;
            _activeModifiers = HarmonicaModifier.None;
            _liveHeldNotes.Clear();
            _liveQueue.Clear();
            _clock.Reset();
        }

        _wake.Set();
        _liveWake.Set();
        _input.ReleaseAll();
    }

    public void Seek(double songMs)
    {
        lock (_sync)
        {
            var clamped = Math.Clamp(double.IsFinite(songMs) ? songMs : 0, 0, Math.Max(0, _songDurationMs));
            _seekVersion++;
            _cursor = FindCursorForSongLocked(clamped);
            _wallPos = _cursor < _schedule.Count ? _schedule[_cursor].WallMs : _stats.ScheduleEndMs;
            _segmentStartWallMs = _wallPos;
            _positionMs = clamped;
            _needsModifierSync = _cursor > 0;
            _activeKey = null;
            _activeModifiers = HarmonicaModifier.None;

            if (_running && !_paused && !_waitingForFocus)
                _clock.Restart();
            else
                _clock.Reset();
        }

        _spinAbort = true;
        _input.ReleaseAll();
        _wake.Set();
    }

    /// <summary>离屏演练：不等待时间，按顺序回调全部事件（自测用）。</summary>
    public void RunVirtual(Action<ScheduledEvent> sink)
    {
        List<ScheduledEvent> schedule;
        lock (_sync)
            schedule = new List<ScheduledEvent>(_schedule);

        foreach (var e in schedule)
            sink(e);
    }

    public List<TimedNote> BuildPreviewNotes()
    {
        lock (_sync)
            return HarmonicaScheduler.BuildPreviewNotes(_schedule, _settings.BaseNote);
    }

    public bool TryWallAt(double songMs, out double wallMs)
    {
        lock (_sync)
            return HarmonicaScheduler.TryWallAt(_schedule, songMs, out wallMs);
    }

    public bool TryDescribeAt(double wallMs, out double songMs, out string noteText)
    {
        lock (_sync)
            return HarmonicaScheduler.TryDescribeAt(_schedule, wallMs, _settings.BaseNote, out songMs, out noteText, out _, out _);
    }

    public bool TryDescribeAt(
        double wallMs,
        out double songMs,
        out string noteText,
        out HarmonicaKey? activeKey,
        out HarmonicaModifier activeModifiers)
    {
        lock (_sync)
            return HarmonicaScheduler.TryDescribeAt(_schedule, wallMs, _settings.BaseNote, out songMs, out noteText, out activeKey, out activeModifiers);
    }

    public void ExportCsv(string path)
    {
        List<ScheduledEvent> schedule;
        ScheduleStats stats;
        lock (_sync)
        {
            schedule = new List<ScheduledEvent>(_schedule);
            stats = _stats;
        }

        var sb = new StringBuilder(schedule.Count * 48 + 128);
        sb.AppendLine("wall_ms,song_ms,action,key,mouse_button,midi_note,offset,solfege");

        foreach (var e in schedule)
        {
            var action = e.Kind switch
            {
                ScheduledEventKind.KeyDown => "key_down",
                ScheduledEventKind.KeyUp => "key_up",
                ScheduledEventKind.MouseDown => "mouse_down",
                _ => "mouse_up"
            };

            var isKey = e.Kind is ScheduledEventKind.KeyDown or ScheduledEventKind.KeyUp;
            var key = isKey ? HarmonicaKeyMap.KeyLabel(e.Key) : "";
            var button = isKey ? "" : e.Button.ToString();
            var isNoteStart = e.Kind == ScheduledEventKind.KeyDown;
            var note = isNoteStart ? e.NoteNumber.ToString(System.Globalization.CultureInfo.InvariantCulture) : "";
            var offset = isNoteStart ? e.Offset.ToString(System.Globalization.CultureInfo.InvariantCulture) : "";
            var solfege = isNoteStart ? HarmonicaKeyMap.SolfegeName(e.Offset) : "";

            sb.AppendLine(string.Join(",",
                HarmonicaScheduler.CsvField(e.WallMs.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)),
                HarmonicaScheduler.CsvField(e.SongMs.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)),
                HarmonicaScheduler.CsvField(action),
                HarmonicaScheduler.CsvField(key),
                HarmonicaScheduler.CsvField(button),
                HarmonicaScheduler.CsvField(note),
                HarmonicaScheduler.CsvField(offset),
                HarmonicaScheduler.CsvField(solfege)));
        }

        sb.AppendLine("# " + stats);
        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(true));
    }

    #region 实时播放循环

    private void PlaybackLoop(long generation)
    {
        var finishedNormally = false;
        var stoppedByUser = false;

        try
        {
            using var _ = _input.AcquireHighResolutionTimer();

            while (true)
            {
                bool paused;
                bool waitingFocus;
                ScheduledEvent nextEvent = default;
                bool hasNext = false;
                double waitMs = 10.0;
                PlayerSettings settingsSnapshot;

                lock (_sync)
                {
                    if (!_running || generation != _playGeneration)
                    {
                        stoppedByUser = _stoppedByUser;
                        break;
                    }

                    paused = _paused;
                    waitingFocus = _waitingForFocus;
                    settingsSnapshot = _settings;

                    if (!paused && !waitingFocus)
                    {
                        _wallPos = _segmentStartWallMs + _clock.Elapsed.TotalMilliseconds;
                        _positionMs = HarmonicaScheduler.InterpolateSongMs(_schedule, _wallPos, settingsSnapshot.Speed, _songDurationMs);
                    }
                }

                if (paused)
                {
                    _wake.WaitOne(50);
                    continue;
                }

                if (!FocusAllowed())
                {
                    EnterFocusHold(generation);
                    _wake.WaitOne(20);
                    continue;
                }

                if (waitingFocus)
                    LeaveFocusHold(generation);

                // 获取下一个到期或即将到期的事件
                var needSyncModifier = false;
                var syncTargetMod = HarmonicaModifier.None;
                var syncLeadMs = 0;
                long expectedSeekVersion = 0;

                lock (_sync)
                {
                    if (!_running || generation != _playGeneration)
                    {
                        stoppedByUser = _stoppedByUser;
                        break;
                    }

                    if (_paused || _waitingForFocus)
                        continue;

                    _wallPos = _segmentStartWallMs + _clock.Elapsed.TotalMilliseconds;
                    _positionMs = HarmonicaScheduler.InterpolateSongMs(_schedule, _wallPos, _settings.Speed, _songDurationMs);

                    if (_cursor >= _schedule.Count)
                    {
                        _running = false;
                        _paused = false;
                        _waitingForFocus = false;
                        _stoppedByUser = false;
                        _activeKey = null;
                        _activeModifiers = HarmonicaModifier.None;
                        finishedNormally = true;
                        break;
                    }

                    nextEvent = _schedule[_cursor];
                    hasNext = true;

                    if (nextEvent.WallMs <= _wallPos)
                    {
                        if (nextEvent.Kind == ScheduledEventKind.KeyDown &&
                            (_needsModifierSync || !ModifiersMatchTracked(nextEvent.Modifiers, _settings.InvertOctaveButtons)))
                        {
                            needSyncModifier = true;
                            syncTargetMod = nextEvent.Modifiers;
                            syncLeadMs = Math.Max(0, _settings.LeadMs);
                            expectedSeekVersion = _seekVersion;
                        }
                        else
                        {
                            if (!FocusAllowed())
                                continue;

                            ExecuteEvent(nextEvent);
                            _cursor++;
                            _positionMs = Math.Max(_positionMs, nextEvent.SongMs);
                            if (nextEvent.Kind == ScheduledEventKind.KeyDown)
                            {
                                _lastNoteText = HarmonicaScheduler.DescribeKeyEvent(nextEvent, _settings.BaseNote);
                                _activeKey = nextEvent.Key;
                                _activeModifiers = nextEvent.Modifiers;
                                _needsModifierSync = false;
                            }
                            else if (nextEvent.Kind == ScheduledEventKind.KeyUp && _activeKey == nextEvent.Key)
                            {
                                _activeKey = null;
                            }
                            else if (nextEvent.Kind is ScheduledEventKind.MouseDown or ScheduledEventKind.MouseUp)
                            {
                                UpdateTrackedModifiersLocked();
                            }
                            continue;
                        }
                    }
                    else
                    {
                        waitMs = nextEvent.WallMs - _wallPos;
                    }
                }

                // BUG-03 修复：恢复播放/Seek/改设置后在 KeyDown 前补齐鼠标修饰键并等待 LeadMs
                if (needSyncModifier)
                {
                    if (!FocusAllowed())
                        continue;

                    var changed = ReconcileModifiers(syncTargetMod, settingsSnapshot);
                    if (changed && syncLeadMs > 0)
                    {
                        if (!WaitInterruptible(syncLeadMs, generation, expectedSeekVersion))
                            continue;
                    }

                    lock (_sync)
                    {
                        if (!_running || generation != _playGeneration || _seekVersion != expectedSeekVersion || _paused || _waitingForFocus)
                            continue;

                        _needsModifierSync = false;
                        _segmentStartWallMs = nextEvent.WallMs;
                        _wallPos = nextEvent.WallMs;
                        _clock.Restart();

                        if (_cursor < _schedule.Count && FocusAllowed())
                        {
                            var due = _schedule[_cursor];
                            if (due.Kind == ScheduledEventKind.KeyDown)
                            {
                                ExecuteEvent(due);
                                _cursor++;
                                _positionMs = due.SongMs;
                                _lastNoteText = HarmonicaScheduler.DescribeKeyEvent(due, _settings.BaseNote);
                                _activeKey = due.Key;
                                _activeModifiers = due.Modifiers;
                            }
                        }
                    }

                    continue;
                }

                if (hasNext)
                {
                    if (waitMs > 2.5)
                    {
                        _wake.WaitOne((int)Math.Min(waitMs - 1.5, 15.0));
                    }
                    else if (waitMs > 0.0)
                    {
                        // 亚毫秒精度无锁自旋等待（仅持续最后 1~2ms）
                        SpinUntilWall(nextEvent.WallMs, generation);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            RaiseLog("演奏循环异常：" + ex.Message);
            lock (_sync)
            {
                if (generation == _playGeneration)
                {
                    _running = false;
                    _paused = false;
                    _waitingForFocus = false;
                    _activeKey = null;
                    _activeModifiers = HarmonicaModifier.None;
                    stoppedByUser = true;
                }
            }
        }
        finally
        {
            // 只有当前活跃代数才能释放按键，避免旧线程误松开新会话按键（BUG-06）
            var isOwner = false;
            lock (_sync)
            {
                if (generation == _playGeneration)
                {
                    isOwner = true;
                    _running = false;
                    _paused = false;
                    _waitingForFocus = false;
                    _activeKey = null;
                    _activeModifiers = HarmonicaModifier.None;
                    stoppedByUser = _stoppedByUser;
                    _stoppedByUser = false;
                }
            }

            if (isOwner)
                _input.ReleaseAll();
        }

        if (finishedNormally && !stoppedByUser)
        {
            RaiseLog("播放结束。" + Stats);
            Finished?.Invoke();
        }
    }

    private bool WaitInterruptible(int milliseconds, long generation, long expectedSeekVersion)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed.TotalMilliseconds < milliseconds)
        {
            lock (_sync)
            {
                if (!_running || generation != _playGeneration || _seekVersion != expectedSeekVersion || _paused || _waitingForFocus)
                    return false;
            }

            if (!FocusAllowed())
                return false;

            var remaining = milliseconds - sw.Elapsed.TotalMilliseconds;
            if (remaining > 2.0)
                _wake.WaitOne((int)Math.Min(remaining - 1.0, 10.0));
            else
                Thread.SpinWait(64);
        }

        return true;
    }

    private void SpinUntilWall(double targetWallMs, long generation)
    {
        double segStart;
        lock (_sync)
        {
            if (!_running || generation != _playGeneration || _paused || _waitingForFocus)
                return;
            segStart = _segmentStartWallMs;
            _spinAbort = false;
        }

        while (!_spinAbort && !_disposed)
        {
            var wall = segStart + _clock.Elapsed.TotalMilliseconds;
            if (wall >= targetWallMs)
                return;
            Thread.SpinWait(64);
        }
    }

    private void UpdateTrackedModifiersLocked()
    {
        var low = _input.IsTrackedMouseDown(MouseButton.Left);
        var high = _input.IsTrackedMouseDown(MouseButton.Right);
        var sharp = _input.IsTrackedMouseDown(MouseButton.Middle);
        if (_settings.InvertOctaveButtons)
            (low, high) = (high, low);

        var mod = HarmonicaModifier.None;
        if (low) mod |= HarmonicaModifier.Low;
        if (high) mod |= HarmonicaModifier.High;
        if (sharp) mod |= HarmonicaModifier.Sharp;
        _activeModifiers = mod;
    }

    private bool FocusAllowed()
    {
        var check = FocusCheck;
        return check == null || check();
    }

    private void EnterFocusHold(long generation)
    {
        var entered = false;
        lock (_sync)
        {
            if (generation != _playGeneration)
                return;

            FreezeClockLocked();
            _needsModifierSync = true;
            _activeKey = null;
            _activeModifiers = HarmonicaModifier.None;
            if (_waitingForFocus)
                return;

            _waitingForFocus = true;
            entered = true;
        }

        if (entered)
        {
            _spinAbort = true;
            _input.ReleaseAll();
            RaiseLog("游戏窗口不在前台：已暂停发送按键（切回游戏自动继续；想手动停住请点「暂停」）。");
        }
    }

    private void LeaveFocusHold(long generation)
    {
        var left = false;
        lock (_sync)
        {
            if (generation != _playGeneration || !_waitingForFocus)
                return;

            _waitingForFocus = false;
            _spinAbort = false;
            _segmentStartWallMs = _wallPos;
            _clock.Restart();
            _needsModifierSync = true;
            left = true;
        }

        if (left)
            RaiseLog("已回到游戏，继续演奏。");
    }

    private void FreezeClockLocked()
    {
        if (_clock.IsRunning)
        {
            _wallPos = _segmentStartWallMs + _clock.Elapsed.TotalMilliseconds;
            _segmentStartWallMs = _wallPos;
            _clock.Reset();
        }
    }

    private void ExecuteEvent(ScheduledEvent e)
    {
        switch (e.Kind)
        {
            case ScheduledEventKind.KeyDown:
                _input.EnsureKeyDown(e.Key);
                break;
            case ScheduledEventKind.KeyUp:
                _input.EnsureKeyUp(e.Key);
                break;
            case ScheduledEventKind.MouseDown:
                _input.EnsureMouseDown(e.Button);
                break;
            case ScheduledEventKind.MouseUp:
                _input.EnsureMouseUp(e.Button);
                break;
        }
    }

    #endregion

    #region MIDI 键盘实时演奏（BUG-13, BUG-14 修复）

    public void LiveNoteOn(int noteNumber)
    {
        lock (_sync)
        {
            if (_disposed)
                return;
            // 防止积压过长造成高延迟
            while (_liveQueue.Count > 16)
                _liveQueue.Dequeue();
            _liveQueue.Enqueue(new LiveCommand(false, true, noteNumber));
        }

        _liveWake.Set();
    }

    public void LiveNoteOff(int noteNumber)
    {
        lock (_sync)
        {
            if (_disposed)
                return;
            _liveQueue.Enqueue(new LiveCommand(false, false, noteNumber));
        }

        _liveWake.Set();
    }

    public void LiveAllNotesOff()
    {
        lock (_sync)
        {
            if (_disposed)
                return;
            _liveQueue.Clear();
            _liveQueue.Enqueue(new LiveCommand(true, false, 0));
        }

        _liveWake.Set();
    }

    private void LiveLoop()
    {
        while (!_disposed)
        {
            _liveWake.WaitOne();
            if (_disposed)
                break;

            while (true)
            {
                LiveCommand command;
                PlayerSettings settings;
                bool songActive;

                lock (_sync)
                {
                    if (_liveQueue.Count == 0)
                        break;
                    command = _liveQueue.Dequeue();
                    settings = _settings;
                    songActive = _running;
                }

                try
                {
                    if (command.IsAllOff)
                    {
                        lock (_sync)
                        {
                            _liveHeldNotes.Clear();
                            _activeKey = null;
                            _activeModifiers = HarmonicaModifier.None;
                        }
                        if (!songActive)
                            _input.ReleaseAll();
                        continue;
                    }

                    // 曲目播放中避免抢占按键
                    if (songActive)
                        continue;

                    // BUG-13 修复：实时演奏同样严格遵守前台保护
                    if (!FocusAllowed())
                    {
                        lock (_sync)
                        {
                            _liveHeldNotes.Clear();
                            _activeKey = null;
                            _activeModifiers = HarmonicaModifier.None;
                        }
                        _input.ReleaseAll();
                        continue;
                    }

                    if (command.NoteOn)
                    {
                        lock (_sync)
                        {
                            _liveHeldNotes.Remove(command.NoteNumber);
                            _liveHeldNotes.Add(command.NoteNumber);
                        }
                        ApplyLivePitch(command.NoteNumber, settings);
                    }
                    else
                    {
                        int? fallbackNote = null;
                        var wasTop = false;
                        lock (_sync)
                        {
                            var wasLast = _liveHeldNotes.Count > 0 && _liveHeldNotes[^1] == command.NoteNumber;
                            _liveHeldNotes.Remove(command.NoteNumber);
                            if (wasLast)
                            {
                                wasTop = true;
                                if (_liveHeldNotes.Count > 0)
                                    fallbackNote = _liveHeldNotes[^1];
                            }
                        }

                        if (!wasTop)
                            continue; // BUG-14 修复：连奏松开非当前音不打断发声

                        if (fallbackNote.HasValue)
                        {
                            ApplyLivePitch(fallbackNote.Value, settings);
                        }
                        else
                        {
                            _input.ReleaseAll();
                            lock (_sync)
                            {
                                _activeKey = null;
                                _activeModifiers = HarmonicaModifier.None;
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    RaiseLog("实时演奏出错：" + ex.Message);
                }
            }
        }
    }

    private void ApplyLivePitch(int noteNumber, PlayerSettings settings)
    {
        var offset = noteNumber + settings.Transpose - settings.BaseNote;
        if (offset < HarmonicaKeyMap.MinOffset || offset > HarmonicaKeyMap.MaxOffset)
        {
            if (!settings.FoldOctaves)
            {
                RaiseLog($"超出音域，忽略 MIDI {noteNumber}。");
                return;
            }

            while (offset < HarmonicaKeyMap.MinOffset) offset += 12;
            while (offset > HarmonicaKeyMap.MaxOffset) offset -= 12;
        }

        HarmonicaModifier currentMods;
        lock (_sync)
            currentMods = _activeModifiers;

        if (!HarmonicaKeyMap.TryResolve(offset, currentMods, out var position))
            return;

        // 单音乐器：先松开所有已按下的音位键
        var held = _input.HeldNoteKeys();
        var sameKeyRetrigger = false;
        foreach (var k in held)
        {
            if (k == position.Key)
                sameKeyRetrigger = true;
            _input.EnsureKeyUp(k);
        }

        var modsChanging = position.Modifiers != currentMods;
        if (held.Length > 0 && modsChanging)
        {
            Thread.Sleep(Math.Clamp(settings.GapMs, 1, 20));
            if (_disposed || !FocusAllowed())
            {
                _input.ReleaseAll();
                return;
            }
        }

        var changed = ReconcileModifiers(position.Modifiers, settings);
        if (changed)
            Thread.Sleep(Math.Max(settings.LeadMs, 1));
        else if (sameKeyRetrigger)
            Thread.Sleep(Math.Clamp(settings.GapMs, 1, 20));

        if (!FocusAllowed())
        {
            _input.ReleaseAll();
            return;
        }

        _input.EnsureKeyDown(position.Key);

        lock (_sync)
        {
            _activeKey = position.Key;
            _activeModifiers = position.Modifiers;
            _lastNoteText = $"实时演奏 {HarmonicaKeyMap.KeyLabel(position.Key)} + {HarmonicaKeyMap.ModifierLabel(position.Modifiers)} = {HarmonicaKeyMap.SolfegeName(offset)}";
        }
    }

    private bool ModifiersMatchTracked(HarmonicaModifier wanted, bool invertOctaveButtons)
    {
        var target = HarmonicaKeyMap.GetMouseButtons(wanted, invertOctaveButtons);
        for (var i = 0; i < AllButtons.Length; i++)
        {
            var button = AllButtons[i];
            var shouldHold = Array.IndexOf(target, button) >= 0;
            var isHeld = _input.IsTrackedMouseDown(button);
            if (shouldHold != isHeld)
                return false;
        }

        return true;
    }

    private bool ReconcileModifiers(HarmonicaModifier wanted, PlayerSettings settings)
    {
        var target = HarmonicaKeyMap.GetMouseButtons(wanted, settings.InvertOctaveButtons);
        var changed = false;

        foreach (var button in AllButtons)
        {
            var shouldHold = Array.IndexOf(target, button) >= 0;
            var isHeld = _input.IsTrackedMouseDown(button);
            if (!shouldHold && isHeld)
            {
                _input.EnsureMouseUp(button);
                changed = true;
            }
        }

        foreach (var button in AllButtons)
        {
            var shouldHold = Array.IndexOf(target, button) >= 0;
            var isHeld = _input.IsTrackedMouseDown(button);
            if (shouldHold && !isHeld)
            {
                _input.EnsureMouseDown(button);
                changed = true;
            }
        }

        return changed;
    }

    #endregion

    private void RebuildLocked()
    {
        _schedule = HarmonicaScheduler.BuildSchedule(_notes, _songDurationMs, _settings, out var stats);
        _stats = stats;
        RebuildCount++;
    }

    private int FindCursorForSongLocked(double songMs)
    {
        // Seek/重排时直接定位到第一个 KeyDown.SongMs >= songMs，配合 _needsModifierSync 自动恢复修饰键
        for (var i = 0; i < _schedule.Count; i++)
        {
            var ev = _schedule[i];
            if (ev.Kind == ScheduledEventKind.KeyDown && ev.SongMs >= songMs)
                return i;
        }

        for (var i = 0; i < _schedule.Count; i++)
        {
            if (_schedule[i].SongMs >= songMs)
                return i;
        }

        return _schedule.Count;
    }

    private void RaiseLog(string message) => Log?.Invoke(message);

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        Stop();
        _liveWake.Set();

        if (_liveThread.IsAlive && _liveThread != Thread.CurrentThread)
            _liveThread.Join(500);

        _input.ReleaseAll();
        _wake.Dispose();
        _liveWake.Dispose();
    }
}
