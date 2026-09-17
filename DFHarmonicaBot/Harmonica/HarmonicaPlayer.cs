using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using DFHarmonicaBot.Input;

namespace DFHarmonicaBot.Harmonica
{
    public enum ScheduledEventKind
    {
        MouseDown,
        MouseUp,
        KeyDown,
        KeyUp
    }

    /// <summary>一次按键动作。WallMs 是真实时间轴（物理毫秒），SongMs 是对应的歌曲时间。</summary>
    public struct ScheduledEvent
    {
        public double WallMs;
        public double SongMs;
        public ScheduledEventKind Kind;
        public HarmonicaKey Key;
        public MouseButton Button;
        public HarmonicaModifier Modifiers;
        public int NoteNumber;
        public int Offset;
    }

    public class ScheduleStats
    {
        public int NotesTotal;
        public int NotesPlayed;
        public int NotesDropped;
        public int NotesFolded;
        public int NotesDeferred;
        public int NotesShortened;

        /// <summary>指法代价（动态规划目标值）与修饰键切换次数，用来判断谱子好不好按。</summary>
        public double FingeringCost;
        public int ModifierChanges;
        public int ChordNotesDropped;
        public double SongDurationMs;
        public double ScheduleEndMs;

        public override string ToString()
        {
            return string.Format(CultureInfo.InvariantCulture,
                "总音符 {0}，排入 {1}，超音域丢弃 {2}，八度折叠 {3}，因抢占顺延 {4}，被后音掐断 {5}，和弦省略 {6}，修饰键切换 {7}，演奏时长 {8:0.0}s",
                NotesTotal, NotesPlayed, NotesDropped, NotesFolded, NotesDeferred, NotesShortened,
                ChordNotesDropped, ModifierChanges, ScheduleEndMs / 1000.0);
        }
    }

    /// <summary>
    /// 口琴演奏引擎：把 MIDI 音符展开成「鼠标修饰键 + 音位键」的定时事件序列，再按真实毫秒执行。
    ///
    /// 硬性时序（游戏按帧采样按键，来源：现有第三方实现的经验值）：
    ///  * 修饰键先到位（LeadMs），音位键后按；
    ///  * 每个按键至少按住 MinHoldMs；
    ///  * 相邻事件至少间隔 GapMs；
    ///  * 三个下限都是物理毫秒，不随播放速度压缩。
    /// </summary>
    public sealed class HarmonicaPlayer : IDisposable
    {
        /// <summary>
        /// 起始时间相差不超过该值的音符视为和弦（与参考实现同值：45ms）。
        /// 音频转谱会有抖动，MIDI 里同刻和弦也会有零点几毫秒的先后，45ms 足够容纳。
        /// </summary>
        public const double ChordWindowMs = 45.0;

        private struct LiveCommand
        {
            public bool NoteOn;
            public int NoteNumber;
        }

        private static readonly MouseButton[] AllButtons = { MouseButton.Left, MouseButton.Right, MouseButton.Middle };

        private readonly object _sync = new object();
        private PlayerSettings _settings = new PlayerSettings();

        private List<TimedNote> _notes = new List<TimedNote>();
        private double _songDurationMs;
        private List<ScheduledEvent> _schedule = new List<ScheduledEvent>();
        private ScheduleStats _stats = new ScheduleStats();

        private Thread _thread;
        private bool _running;
        private bool _paused;
        private bool _waitingForFocus;
        private bool _stoppedByUser;
        private int _cursor;
        private double _wallPos;
        private double _lastTickMs;
        private double _positionMs;
        private string _lastNoteText = "";
        private readonly Stopwatch _clock = new Stopwatch();
        private readonly AutoResetEvent _wake = new AutoResetEvent(false);

        private readonly Thread _liveThread;
        private readonly AutoResetEvent _liveWake = new AutoResetEvent(false);
        private readonly Queue<LiveCommand> _liveQueue = new Queue<LiveCommand>();
        private volatile bool _disposed;

        public HarmonicaPlayer()
        {
            _liveThread = new Thread(LiveLoop) { IsBackground = true, Name = "harmonica-live" };
            _liveThread.Start();
        }

        /// <summary>日志（可能来自引擎线程，界面需切回 UI 线程）。</summary>
        public event Action<string> Log;

        /// <summary>整曲结束（来自引擎线程）。</summary>
        public event Action Finished;

        /// <summary>前台窗口检查；返回 false 则自动暂停且不发送按键。null = 不检查。</summary>
        public Func<bool> FocusCheck;

        public ScheduleStats Stats
        {
            get { lock (_sync) return _stats; }
        }

        public PlayerSettings Settings
        {
            get { lock (_sync) return _settings.Clone(); }
            set
            {
                lock (_sync)
                {
                    _settings = value.Clone();
                    RebuildLocked();
                }
            }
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

        /// <summary>正在等待游戏窗口回到前台（时间轴冻结，切回来自动继续）。</summary>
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

        /// <summary>最近一个音的说明，形如 “N + 右键 = 高音 re（MIDI 62）”。</summary>
        public string LastNoteText
        {
            get { lock (_sync) return _lastNoteText; }
        }

        public void SetSong(IList<TimedNote> notes, double songDurationMs)
        {
            lock (_sync)
            {
                _notes = new List<TimedNote>(notes ?? new List<TimedNote>());
                _songDurationMs = songDurationMs;
                _positionMs = 0;
                RebuildLocked();
                _cursor = 0;
                _wallPos = _schedule.Count > 0 ? _schedule[0].WallMs : 0;
                _lastNoteText = "";
            }
        }

        /// <summary>按当前设置重排（改速度、移调、和弦模式等参数后调用）。</summary>
        public void RefreshSettings()
        {
            lock (_sync)
            {
                var songPosition = _positionMs;
                RebuildLocked();
                _cursor = FirstEventIndexLocked(songPosition);
                _wallPos = _cursor < _schedule.Count ? _schedule[_cursor].WallMs : 0;
                _lastTickMs = 0;
            }
        }

        public void Play()
        {
            lock (_sync)
            {
                if (_schedule.Count == 0)
                {
                    RaiseLog("没有可演奏的音符。");
                    return;
                }

                if (_running)
                    return;

                _running = true;
                _paused = false;
                _lastTickMs = 0;
                _clock.Restart();

                _thread = new Thread(PlaybackLoop) { IsBackground = true, Name = "harmonica-playback" };
                _thread.Start();
            }
        }

        public void Pause()
        {
            lock (_sync)
            {
                if (!_running || _paused)
                    return;

                _paused = true;
                _waitingForFocus = false;   // 手动暂停优先：状态显示「已暂停」而不是「等待游戏窗口」
            }

            NativeInput.ReleaseAll();
        }

        public void Resume()
        {
            lock (_sync)
            {
                if (!_running || !_paused)
                    return;
                _paused = false;
                _lastTickMs = 0;
                _clock.Restart();
            }
        }

        public void Stop()
        {
            Thread thread;
            lock (_sync)
            {
                thread = _thread;
                _thread = null;
                _stoppedByUser = _running;      // 手动停止时不报「播放结束」
                _running = false;
                _paused = false;
                _waitingForFocus = false;
                _cursor = 0;
                _wallPos = _schedule.Count > 0 ? _schedule[0].WallMs : 0;
                _positionMs = 0;
                _lastNoteText = "";
            }

            _wake.Set();
            if (thread != null && thread.IsAlive && thread != Thread.CurrentThread)
                thread.Join(500);

            NativeInput.ReleaseAll();
        }

        public void Seek(double songMs)
        {
            lock (_sync)
            {
                if (songMs < 0) songMs = 0;
                if (songMs > _songDurationMs) songMs = _songDurationMs;
                _cursor = FirstEventIndexLocked(songMs);
                _wallPos = _cursor < _schedule.Count ? _schedule[_cursor].WallMs : 0;
                _positionMs = songMs;
                _lastTickMs = 0;
                _clock.Restart();
            }

            NativeInput.ReleaseAll();
        }

        /// <summary>导出演奏事件表（CSV），便于人工核对每个音的按键与时刻。</summary>
        public void ExportCsv(string path)
        {
            List<ScheduledEvent> schedule;
            ScheduleStats stats;
            lock (_sync)
            {
                schedule = _schedule;
                stats = _stats;
            }

            var sb = new StringBuilder();
            sb.AppendLine("wall_ms,song_ms,action,key,mouse_button,midi_note,offset,solfege");

            foreach (var e in schedule)
            {
                string action;
                switch (e.Kind)
                {
                    case ScheduledEventKind.KeyDown: action = "key_down"; break;
                    case ScheduledEventKind.KeyUp: action = "key_up"; break;
                    case ScheduledEventKind.MouseDown: action = "mouse_down"; break;
                    default: action = "mouse_up"; break;
                }

                var isKey = e.Kind == ScheduledEventKind.KeyDown || e.Kind == ScheduledEventKind.KeyUp;
                var key = isKey ? HarmonicaKeyMap.KeyLabel(e.Key) : "";
                var button = isKey ? "" : e.Button.ToString();
                var isNoteStart = e.Kind == ScheduledEventKind.KeyDown;
                var note = isNoteStart ? e.NoteNumber.ToString(CultureInfo.InvariantCulture) : "";
                var offset = isNoteStart ? e.Offset.ToString(CultureInfo.InvariantCulture) : "";
                var solfege = isNoteStart ? HarmonicaKeyMap.SolfegeName(e.Offset) : "";

                sb.AppendLine(string.Join(",",
                    CsvField(e.WallMs.ToString("0.###", CultureInfo.InvariantCulture)),
                    CsvField(e.SongMs.ToString("0.###", CultureInfo.InvariantCulture)),
                    CsvField(action), CsvField(key), CsvField(button), CsvField(note), CsvField(offset), CsvField(solfege)));
            }

            sb.AppendLine("# " + stats);
            File.WriteAllText(path, sb.ToString(), new UTF8Encoding(true));
        }

        /// <summary>按 CSV 规则转义（音位键本身就是逗号，必须加引号）。</summary>
        public static string CsvField(string value)
        {
            if (string.IsNullOrEmpty(value))
                return "";

            if (value.IndexOfAny(new[] { ',', '"', '\r', '\n' }) < 0)
                return value;

            return "\"" + value.Replace("\"", "\"\"") + "\"";
        }

        /// <summary>离屏演练：不等待时间，按顺序回调全部事件（自测用）。</summary>
        public void RunVirtual(Action<ScheduledEvent> sink)
        {
            List<ScheduledEvent> schedule;
            lock (_sync) schedule = _schedule;

            foreach (var e in schedule)
                sink(e);
        }

        #region 实时播放

        private void PlaybackLoop()
        {
            NativeInput.BeginHighResolutionTimer();

            while (true)
            {
                var finished = false;

                // 手动暂停：时间轴冻结，等待「继续」
                lock (_sync)
                {
                    if (!_running)
                        break;

                    if (_paused)
                        _lastTickMs = 0;      // 冻结时间轴
                }

                if (_paused)
                {
                    _wake.WaitOne(50);
                    continue;
                }

                // 前台保护：游戏不在前台时不发送也不推进时间，切回来自动接着吹。
                // （不能用 Pause()：用户点「继续」时往往还没切回游戏，会被立刻再暂停一次。）
                if (!FocusAllowed())
                {
                    EnterFocusHold();
                    _wake.WaitOne(20);
                    continue;
                }

                if (_waitingForFocus)
                    LeaveFocusHold();

                lock (_sync)
                {
                    if (!_running)
                        break;

                    var now = _clock.Elapsed.TotalMilliseconds;
                    var delta = _lastTickMs <= 0 ? 0 : now - _lastTickMs;
                    _lastTickMs = now;
                    if (delta < 0) delta = 0;
                    _wallPos += delta;

                    while (_cursor < _schedule.Count && _schedule[_cursor].WallMs <= _wallPos)
                    {
                        var due = _schedule[_cursor];

                        if (!FocusAllowed())
                            break;      // 中途失焦：这一轮不执行，下一轮进入等待

                        Execute(due);
                        _cursor++;
                        _positionMs = due.SongMs;
                        if (due.Kind == ScheduledEventKind.KeyDown)
                            _lastNoteText = DescribeKeyEvent(due, _settings.BaseNote);
                    }

                    if (_cursor >= _schedule.Count)
                    {
                        _running = false;
                        _paused = false;
                        _waitingForFocus = false;
                        _stoppedByUser = false;
                        finished = true;
                    }
                    else
                    {
                        _lastTickMs = _clock.Elapsed.TotalMilliseconds;
                    }
                }

                if (finished)
                    break;

                _wake.WaitOne(1);
            }

            NativeInput.ReleaseAll();

            bool stoppedByUser;
            lock (_sync)
            {
                stoppedByUser = _stoppedByUser;
                _stoppedByUser = false;
            }

            if (!stoppedByUser)
            {
                RaiseLog("播放结束。" + Stats);
                var handler = Finished;
                if (handler != null)
                    handler();
            }
        }

        private bool FocusAllowed()
        {
            var check = FocusCheck;
            return check == null || check();
        }

        /// <summary>游戏不在前台：冻结时间轴、松开按键，切回来自动继续（不改变用户的暂停意图）。</summary>
        private void EnterFocusHold()
        {
            lock (_sync)
            {
                _lastTickMs = 0;
                if (_waitingForFocus)
                    return;

                _waitingForFocus = true;
            }

            NativeInput.ReleaseAll();
            RaiseLog("游戏窗口不在前台：已暂停发送按键（切回游戏会自动接着吹；想手动停住请点「暂停」）。");
        }

        private void LeaveFocusHold()
        {
            lock (_sync)
            {
                _lastTickMs = 0;
                if (!_waitingForFocus)
                    return;

                _waitingForFocus = false;
            }

            RaiseLog("已回到游戏，继续演奏。");
        }

        private static void Execute(ScheduledEvent e)
        {
            switch (e.Kind)
            {
                case ScheduledEventKind.KeyDown:
                    NativeInput.EnsureKeyDown(e.Key);
                    break;
                case ScheduledEventKind.KeyUp:
                    NativeInput.EnsureKeyUp(e.Key);
                    break;
                case ScheduledEventKind.MouseDown:
                    NativeInput.EnsureMouseDown(e.Button);
                    break;
                default:
                    NativeInput.EnsureMouseUp(e.Button);
                    break;
            }
        }

        /// <summary>状态行文字：按法 + 唱名 + 实际会响的音高（折叠/移调之后的 MIDI 音号）。</summary>
        private static string DescribeKeyEvent(ScheduledEvent e, int baseNote)
        {
            var effective = baseNote + e.Offset;
            var text = string.Format(CultureInfo.InvariantCulture, "{0} + {1} = {2}（MIDI {3}",
                HarmonicaKeyMap.KeyLabel(e.Key),
                HarmonicaKeyMap.ModifierLabel(e.Modifiers),
                HarmonicaKeyMap.SolfegeName(e.Offset),
                effective);

            if (effective != e.NoteNumber)
                text += string.Format(CultureInfo.InvariantCulture, "，原谱 {0}", e.NoteNumber);

            return text + "）";
        }

        #endregion

        #region MIDI 设备实时演奏

        public void LiveNoteOn(int noteNumber)
        {
            lock (_sync)
            {
                _liveQueue.Enqueue(new LiveCommand { NoteOn = true, NoteNumber = noteNumber });
            }

            _liveWake.Set();
        }

        public void LiveNoteOff()
        {
            lock (_sync)
            {
                _liveQueue.Enqueue(new LiveCommand { NoteOn = false });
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
                    lock (_sync)
                    {
                        if (_liveQueue.Count == 0)
                            break;
                        command = _liveQueue.Dequeue();
                        settings = _settings;
                    }

                    try
                    {
                        if (command.NoteOn)
                            ApplyLiveNoteOn(command.NoteNumber, settings);
                        else
                            NativeInput.ReleaseAll();
                    }
                    catch (Exception ex)
                    {
                        RaiseLog("实时演奏出错：" + ex.Message);
                    }
                }
            }
        }

        private void ApplyLiveNoteOn(int noteNumber, PlayerSettings settings)
        {
            var offset = noteNumber + settings.Transpose - settings.BaseNote;
            if (offset < HarmonicaKeyMap.MinOffset || offset > HarmonicaKeyMap.MaxOffset)
            {
                if (!settings.FoldOctaves)
                {
                    RaiseLog(string.Format(CultureInfo.InvariantCulture, "超出音域，忽略 MIDI {0}。", noteNumber));
                    return;
                }

                while (offset < HarmonicaKeyMap.MinOffset) offset += 12;
                while (offset > HarmonicaKeyMap.MaxOffset) offset -= 12;
            }

            HarmonicaPosition position;
            if (!HarmonicaKeyMap.TryResolve(offset, HarmonicaModifier.None, out position))
                return;

            // 单音乐器：先松开所有已按下的音位键
            foreach (var held in NativeInput.HeldNoteKeys())
                NativeInput.EnsureKeyUp(held);

            var changed = ReconcileModifiers(position.Modifiers, settings);
            if (changed)
                Thread.Sleep(Math.Max(settings.LeadMs, 1));

            NativeInput.EnsureKeyDown(position.Key);

            lock (_sync)
            {
                _lastNoteText = string.Format(CultureInfo.InvariantCulture, "实时演奏 {0} + {1} = {2}",
                    HarmonicaKeyMap.KeyLabel(position.Key),
                    HarmonicaKeyMap.ModifierLabel(position.Modifiers),
                    HarmonicaKeyMap.SolfegeName(offset));
            }
        }

        /// <summary>把鼠标修饰键对齐到目标状态（以本程序实际按下的键为准，不动用户自己按的键）。</summary>
        private static bool ReconcileModifiers(HarmonicaModifier wanted, PlayerSettings settings)
        {
            MouseButton[] target;
            HarmonicaKeyMap.GetMouseButtons(wanted, settings.InvertOctaveButtons, out target);

            var changed = false;
            foreach (var button in AllButtons)
            {
                var shouldHold = Array.IndexOf(target, button) >= 0;
                var isHeld = NativeInput.IsTrackedMouseDown(button);

                if (shouldHold && !isHeld)
                {
                    NativeInput.EnsureMouseDown(button);
                    changed = true;
                }
                else if (!shouldHold && isHeld)
                {
                    NativeInput.EnsureMouseUp(button);
                    changed = true;
                }
            }

            return changed;
        }

        #endregion

        #region 排程

        private void RebuildLocked()
        {
            ScheduleStats stats;
            _schedule = BuildSchedule(_notes, _songDurationMs, _settings, out stats);
            _stats = stats;
        }

        private int FirstEventIndexLocked(double songMs)
        {
            for (var i = 0; i < _schedule.Count; i++)
            {
                if (_schedule[i].SongMs >= songMs)
                    return i;
            }

            return _schedule.Count;
        }

        /// <summary>
        /// 和弦归并成单声部。规则与参考实现一致：45ms 以内视为和弦，取最高音（同音高取更长者）；
        /// 「最低音」只改取音方向，「全部顺延」保留每个音。输入须已按 (起音升序, 音高降序) 排好。
        /// </summary>
        public static List<TimedNote> CollapseToMonophonic(IList<TimedNote> sorted, ChordMode mode, double chordWindowMs, out int dropped)
        {
            dropped = 0;
            var result = new List<TimedNote>(sorted.Count);
            var index = 0;

            while (index < sorted.Count)
            {
                var end = index + 1;
                while (end < sorted.Count && sorted[end].StartMs - sorted[index].StartMs <= chordWindowMs)
                    end++;

                if (mode == ChordMode.Defer)
                {
                    for (var k = index; k < end; k++)
                    {
                        var duplicate = false;
                        for (var p = index; p < k; p++)
                        {
                            if (sorted[p].NoteNumber == sorted[k].NoteNumber &&
                                Math.Abs(sorted[p].StartMs - sorted[k].StartMs) < 1.0)
                            {
                                duplicate = true;
                                break;
                            }
                        }

                        if (duplicate)
                            dropped++;
                        else
                            result.Add(sorted[k]);
                    }
                }
                else if (mode == ChordMode.Middle)
                {
                    // 中间音：把这一组按音高排好取中位数（3 个音→中间那个；4 个音→靠上的那个；2 个音→高的那个）
                    var group = new List<int>(end - index);
                    for (var k = index; k < end; k++)
                        group.Add(k);

                    group.Sort(delegate(int a, int b)
                    {
                        var byPitch = sorted[a].NoteNumber.CompareTo(sorted[b].NoteNumber);
                        if (byPitch != 0)
                            return byPitch;
                        return sorted[b].DurationMs.CompareTo(sorted[a].DurationMs);   // 同音高取更长者
                    });

                    result.Add(sorted[group[group.Count / 2]]);
                    dropped += end - index - 1;
                }
                else
                {
                    var pick = index;
                    for (var k = index + 1; k < end; k++)
                    {
                        var better = mode == ChordMode.Highest
                            ? sorted[k].NoteNumber > sorted[pick].NoteNumber
                            : sorted[k].NoteNumber < sorted[pick].NoteNumber;

                        var sameButLonger = sorted[k].NoteNumber == sorted[pick].NoteNumber &&
                                            sorted[k].DurationMs > sorted[pick].DurationMs;

                        if (better || sameButLonger)
                            pick = k;
                    }

                    result.Add(sorted[pick]);
                    dropped += end - index - 1;
                }

                index = end;
            }

            return result;
        }

        /// <summary>
        /// 试听用的音符表：把排程里真正按出去的键翻译成音高（已含和弦归并、移调、八度折叠、
        /// 以及「被后音掐断 / 撑到最短按住」之后的时值）。听到的就是游戏里会响的那条旋律。
        /// </summary>
        public static List<TimedNote> BuildPreviewNotes(IList<ScheduledEvent> schedule, int baseNote)
        {
            var notes = new List<TimedNote>();
            var pending = new Dictionary<HarmonicaKey, int>();
            if (schedule == null)
                return notes;

            for (var i = 0; i < schedule.Count; i++)
            {
                var item = schedule[i];

                if (item.Kind == ScheduledEventKind.KeyDown)
                {
                    notes.Add(new TimedNote(item.WallMs, item.WallMs + 1, baseNote + item.Offset, 0));
                    pending[item.Key] = notes.Count - 1;
                }
                else if (item.Kind == ScheduledEventKind.KeyUp)
                {
                    int index;
                    if (!pending.TryGetValue(item.Key, out index))
                        continue;

                    var note = notes[index];
                    note.EndMs = Math.Max(item.WallMs, note.StartMs + 1);
                    notes[index] = note;
                    pending.Remove(item.Key);
                }
            }

            return notes;
        }

        /// <summary>按当前曲目/设置生成试听音符表。</summary>
        public List<TimedNote> BuildPreviewNotes()
        {
            List<ScheduledEvent> schedule;
            int baseNote;
            lock (_sync)
            {
                schedule = _schedule;
                baseNote = _settings.BaseNote;
            }

            return BuildPreviewNotes(schedule, baseNote);
        }

        /// <summary>歌曲时间 → 排程时间（改速度后重启试听时用来定位）。</summary>
        public bool TryWallAt(double songMs, out double wallMs)
        {
            List<ScheduledEvent> schedule;
            lock (_sync) schedule = _schedule;

            wallMs = 0;
            for (var i = 0; i < schedule.Count; i++)
            {
                if (schedule[i].SongMs < songMs)
                    continue;

                wallMs = schedule[i].WallMs;
                return true;
            }

            return false;
        }

        /// <summary>
        /// 试听进度换算：排程时间 → 歌曲时间 + 当前音说明（状态行与进度条用）。
        /// </summary>
        public bool TryDescribeAt(double wallMs, out double songMs, out string noteText)
        {
            List<ScheduledEvent> schedule;
            lock (_sync) schedule = _schedule;

            songMs = 0;
            noteText = "";
            if (schedule.Count == 0)
                return false;

            var low = 0;
            var high = schedule.Count - 1;
            var found = -1;
            while (low <= high)
            {
                var mid = (low + high) / 2;
                if (schedule[mid].WallMs <= wallMs)
                {
                    found = mid;
                    low = mid + 1;
                }
                else
                {
                    high = mid - 1;
                }
            }

            if (found < 0)
                return false;

            for (var i = found; i >= 0; i--)
            {
                if (schedule[i].Kind != ScheduledEventKind.KeyDown)
                    continue;

                songMs = schedule[i].SongMs;
                int baseNote;
                lock (_sync) baseNote = _settings.BaseNote;
                noteText = DescribeKeyEvent(schedule[i], baseNote);
                return true;
            }

            songMs = schedule[found].SongMs;
            return true;
        }

        /// <summary>自动移调：在 -12..+12 里挑一个「不可演奏音最少、指法代价最低、移调本身最小」的半音数。</summary>
        public static int SuggestTranspose(IList<TimedNote> notes, PlayerSettings settings)
        {
            return SuggestTranspose(notes, settings, HarmonicaOptimizer.TransposeStrategy.Conservative);
        }

        public static int SuggestTranspose(IList<TimedNote> notes, PlayerSettings settings,
                                           HarmonicaOptimizer.TransposeStrategy strategy)
        {
            if (notes == null || notes.Count == 0)
                return 0;

            var sorted = new List<TimedNote>(notes);
            sorted.Sort(delegate(TimedNote a, TimedNote b)
            {
                var byStart = a.StartMs.CompareTo(b.StartMs);
                return byStart != 0 ? byStart : b.NoteNumber.CompareTo(a.NoteNumber);
            });

            int dropped;
            var collapsed = CollapseToMonophonic(sorted, settings.Chord, settings.ChordWindowMs, out dropped);

            var pitches = new List<int>(collapsed.Count);
            foreach (var note in collapsed)
                pitches.Add(note.NoteNumber);

            HarmonicaOptimizer.Result best;
            return HarmonicaOptimizer.FindBestTranspose(pitches, settings.BaseNote, settings.FoldOctaves, strategy, out best);
        }

        /// <summary>把音符序列展开成按键事件序列（纯函数，可离线测试）。</summary>
        public static List<ScheduledEvent> BuildSchedule(IList<TimedNote> notes, double songDurationMs,
                                                         PlayerSettings settings, out ScheduleStats stats)
        {
            stats = new ScheduleStats
            {
                NotesTotal = notes == null ? 0 : notes.Count,
                SongDurationMs = songDurationMs
            };

            var result = new List<ScheduledEvent>();
            if (notes == null || notes.Count == 0)
                return result;

            var speed = settings.Speed <= 0.01 ? 1.0 : settings.Speed;

            // 1) 排序：先按起音时间，同刻高音在前
            var sorted = new List<TimedNote>(notes);
            sorted.Sort(delegate(TimedNote a, TimedNote b)
            {
                var byStart = a.StartMs.CompareTo(b.StartMs);
                return byStart != 0 ? byStart : b.NoteNumber.CompareTo(a.NoteNumber);
            });

            // 2) 和弦归并成单声部（口琴一次只响一个音）
            int chordDropped;
            var collapsed = CollapseToMonophonic(sorted, settings.Chord, settings.ChordWindowMs, out chordDropped);
            stats.ChordNotesDropped = chordDropped;

            // 3) 移调 + 音域处理
            var kept = new List<TimedNote>(collapsed.Count);
            var offsets = new List<int>(collapsed.Count);

            foreach (var note in collapsed)
            {
                var offset = note.NoteNumber + settings.Transpose - settings.BaseNote;
                if (offset < HarmonicaKeyMap.MinOffset || offset > HarmonicaKeyMap.MaxOffset)
                {
                    if (!settings.FoldOctaves)
                    {
                        stats.NotesDropped++;      // 与参考实现一致：音域外的音直接丢弃
                        continue;
                    }

                    while (offset < HarmonicaKeyMap.MinOffset) offset += 12;
                    while (offset > HarmonicaKeyMap.MaxOffset) offset -= 12;
                    stats.NotesFolded++;
                }

                kept.Add(note);
                offsets.Add(offset);
            }

            // 4) 指法优化：同音异键时在候选按法里挑整段代价最小的一条路
            var fingering = HarmonicaOptimizer.Optimize(offsets);
            stats.FingeringCost = fingering.Cost;
            stats.ModifierChanges = fingering.ModifierChanges;

            // 5) 展开事件
            var wallCursor = -(double)settings.GapMs;   // 首个音没有“前一个事件”，不应被间隔推迟

            var modifiers = HarmonicaModifier.None;
            var lastNoteDownWall = double.NegativeInfinity;
            var lastKeyUpIndex = -1;

            for (var selectedIndex = 0; selectedIndex < kept.Count; selectedIndex++)
            {
                var note = kept[selectedIndex];
                var idealWall = note.StartMs / speed;
                var position = fingering.Positions[selectedIndex];

                // 单音乐器：新音会打断旧音，所以约束是“上一个音至少按满最短时长 + 间隔”，
                // 而不是“等上一个音自然结束”——否则长音会把后面所有音越推越远，整首曲子被拉长。
                var spacing = lastNoteDownWall + settings.MinHoldMs + settings.GapMs;
                var startWall = Math.Max(idealWall, spacing);
                var changesModifiers = position.Modifiers != modifiers;
                var toRelease = modifiers & ~position.Modifiers;
                var toPress = position.Modifiers & ~modifiers;

                if (changesModifiers)
                {
                    // 换修饰键需要额外的提前量：先掐断旧音，再松开/按下鼠标键
                    if (startWall < spacing + settings.LeadMs)
                        startWall = spacing + settings.LeadMs;
                    if (startWall < wallCursor + settings.LeadMs + 2.0 * settings.GapMs)
                        startWall = wallCursor + settings.LeadMs + 2.0 * settings.GapMs;
                }
                else if (startWall < wallCursor + settings.GapMs)
                {
                    startWall = wallCursor + settings.GapMs;
                }

                // 旧音被新音打断：把它的松开事件提前（绝不早于它自己的最短按住时长）
                if (lastKeyUpIndex >= 0)
                {
                    var cut = startWall - (changesModifiers ? settings.LeadMs + settings.GapMs : settings.GapMs);
                    if (result[lastKeyUpIndex].WallMs > cut + 0.001)
                    {
                        var previous = result[lastKeyUpIndex];
                        previous.WallMs = cut;
                        result[lastKeyUpIndex] = previous;
                        stats.NotesShortened++;
                    }
                }

                if (changesModifiers)
                {
                    var settle = startWall - settings.LeadMs;   // 修饰键必须在此刻前按好
                    if (toRelease != HarmonicaModifier.None)
                        AppendModifierEvents(result, settle - settings.GapMs, note.StartMs, note.NoteNumber, toRelease, false, settings);

                    if (toPress != HarmonicaModifier.None)
                        AppendModifierEvents(result, settle, note.StartMs, note.NoteNumber, toPress, true, settings);

                    if (settle > wallCursor)
                        wallCursor = settle;
                }

                if (startWall > idealWall + 1.0)
                    stats.NotesDeferred++;

                result.Add(new ScheduledEvent
                {
                    WallMs = startWall,
                    SongMs = note.StartMs,
                    Kind = ScheduledEventKind.KeyDown,
                    Key = position.Key,
                    Modifiers = position.Modifiers,
                    NoteNumber = note.NoteNumber,
                    Offset = position.Offset
                });

                var hold = Math.Max(note.DurationMs / speed, settings.MinHoldMs);
                var releaseWall = startWall + hold;

                result.Add(new ScheduledEvent
                {
                    WallMs = releaseWall,
                    SongMs = note.StartMs,
                    Kind = ScheduledEventKind.KeyUp,
                    Key = position.Key,
                    Modifiers = position.Modifiers,
                    NoteNumber = note.NoteNumber,
                    Offset = position.Offset
                });

                lastNoteDownWall = startWall;
                lastKeyUpIndex = result.Count - 1;
                modifiers = position.Modifiers;
                stats.NotesPlayed++;
            }

            var endWall = wallCursor;
            if (lastKeyUpIndex >= 0 && result[lastKeyUpIndex].WallMs > endWall)
                endWall = result[lastKeyUpIndex].WallMs;

            if (modifiers != HarmonicaModifier.None)
            {
                var releaseAt = endWall + settings.GapMs;
                AppendModifierEvents(result, releaseAt, songDurationMs, -1, modifiers, false, settings);
                endWall = releaseAt;
            }

            stats.ScheduleEndMs = endWall;

            // 同一时刻先松开再按下：保证不会出现“上一个还按着就按下同一个键”
            return result
                .OrderBy(e => e.WallMs)
                .ThenBy(e => e.Kind == ScheduledEventKind.KeyUp || e.Kind == ScheduledEventKind.MouseUp ? 0 : 1)
                .ToList();
        }

        private static void AppendModifierEvents(List<ScheduledEvent> target, double wallMs, double songMs,
                                                 int noteNumber, HarmonicaModifier modifiers, bool down,
                                                 PlayerSettings settings)
        {
            MouseButton[] buttons;
            HarmonicaKeyMap.GetMouseButtons(modifiers, settings.InvertOctaveButtons, out buttons);

            foreach (var button in buttons)
            {
                target.Add(new ScheduledEvent
                {
                    WallMs = wallMs,
                    SongMs = songMs,
                    Kind = down ? ScheduledEventKind.MouseDown : ScheduledEventKind.MouseUp,
                    Button = button,
                    NoteNumber = noteNumber
                });
            }
        }

        #endregion

        private void RaiseLog(string message)
        {
            var handler = Log;
            if (handler != null)
                handler(message);
        }

        public void Dispose()
        {
            if (_disposed)
                return;

            _disposed = true;
            Stop();
            _liveWake.Set();

            var live = _liveThread;
            if (live != null && live.IsAlive && live != Thread.CurrentThread)
                live.Join(500);

            NativeInput.ReleaseAll();
            _wake.Dispose();
            _liveWake.Dispose();
        }
    }
}
