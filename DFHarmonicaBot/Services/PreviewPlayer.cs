using System;
using System.Collections.Generic;
using System.Linq;
using DFHarmonicaBot.Harmonica;
using Melanchall.DryWetMidi.Common;
using Melanchall.DryWetMidi.Core;
using Melanchall.DryWetMidi.Devices;
using Melanchall.DryWetMidi.Interaction;

namespace DFHarmonicaBot.Services
{
    /// <summary>
    /// 试听：把「实际会按出去的音」写成一段临时 MIDI，交给系统自带合成器播放。
    ///
    /// 要点：
    ///  * 试听的是排程结果（和弦归并 / 移调 / 八度折叠 / 掐断之后），不是原始文件，所以听到的
    ///    就是游戏里会响的那条旋律；
    ///  * 只出声，不发送任何键盘/鼠标事件（试听的 Playback 不挂 EventPlayed），
    ///    因此可以先在游戏外把音准、速度、段落过一遍；
    ///  * 时间轴用的是排程的真实毫秒（已含播放速度），播放时不再乘速度。
    /// </summary>
    public sealed class PreviewPlayer : IDisposable
    {
        /// <summary>Windows 自带的软波表，一般都有；没有就退到第一个可用输出设备。</summary>
        private const string PreferredDeviceName = "Microsoft GS Wavetable Synth";

        private const int TicksPerQuarterNote = 480;
        private const long MicrosecondsPerQuarterNote = 500000;   // 120 BPM：ms ↔ tick 固定比例
        private const byte HarmonicaProgram = 22;                  // GM #23 Harmonica（0 基编号）

        private IOutputDevice _device;
        private Playback _playback;
        private IList<TimedNote> _notes = new List<TimedNote>();
        private bool _disposed;

        public string DeviceName { get; private set; }
        public string UnavailableReason { get; private set; }

        public PreviewPlayer()
            : this(ResolveDefaultDevice())
        {
        }

        private PreviewPlayer(PreviewDevice resolved)
            : this(resolved.Device, resolved.Name, resolved.Reason)
        {
        }

        /// <summary>测试用：注入一个假的输出设备（例如录制型设备），不碰真实声卡。</summary>
        internal PreviewPlayer(IOutputDevice device, string deviceName, string unavailableReason)
        {
            _device = device;
            DeviceName = deviceName ?? "";

            if (_device == null)
                UnavailableReason = string.IsNullOrEmpty(unavailableReason)
                    ? "没有可用的 MIDI 输出设备（系统自带的 MIDI 合成器被禁用或未安装？）"
                    : unavailableReason;
        }

        private sealed class PreviewDevice
        {
            public IOutputDevice Device;
            public string Name = "";
            public string Reason = "";
        }

        private static PreviewDevice ResolveDefaultDevice()
        {
            var result = new PreviewDevice();

            try
            {
                var preferred = OutputDevice.GetByName(PreferredDeviceName);
                result.Device = preferred;
                result.Name = preferred.Name;
            }
            catch (Exception)
            {
                result.Device = null;
            }

            if (result.Device == null)
            {
                try
                {
                    var fallback = OutputDevice.GetAll().FirstOrDefault();
                    if (fallback != null)
                    {
                        result.Device = fallback;
                        result.Name = fallback.Name;
                    }
                }
                catch (Exception)
                {
                    result.Device = null;
                }
            }

            if (result.Device == null)
                result.Reason = "没有可用的 MIDI 输出设备（系统自带的 MIDI 合成器被禁用或未安装？）";

            LastResolvedDevice = result.Device;
            return result;
        }

        public bool IsAvailable
        {
            get { return _device != null; }
        }

        /// <summary>当前使用的输出设备（诊断用：接 EventSent 就能看到实际发出去的事件）。</summary>
        public static IOutputDevice CurrentDevice
        {
            get { return LastResolvedDevice; }
        }

        private static IOutputDevice LastResolvedDevice;

        public bool IsPlaying
        {
            get { return _playback != null && _playback.IsRunning; }
        }

        public bool IsActive
        {
            get { return _playback != null; }
        }

        public double PositionMs
        {
            get
            {
                if (_playback == null)
                    return 0;

                try
                {
                    return ((TimeSpan)_playback.GetCurrentTime<MetricTimeSpan>()).TotalMilliseconds;
                }
                catch (Exception)
                {
                    return 0;
                }
            }
        }

        /// <summary>播放一组音符（毫秒时间轴）。startMs 用于从当前位置继续。</summary>
        public void Play(IList<TimedNote> notes, double startMs)
        {
            Stop();

            if (_device == null || notes == null || notes.Count == 0)
                return;

            var file = BuildFile(notes);
            _notes = notes;
            _playback = file.GetPlayback(_device);

            // DryWetMidi 这个属性默认是 false：停止时不会给正在响的音补 NoteOff，
            // 于是「按停止后一直延音」。必须显式打开。
            _playback.InterruptNotesOnStop = true;
            _playback.Finished += (sender, args) => Stop();

            if (startMs > 0)
                _playback.MoveToTime(new MetricTimeSpan((long)(startMs * 1000)));

            _playback.Start();
        }

        public void Pause()
        {
            var playback = _playback;
            if (playback == null || !playback.IsRunning)
                return;

            var sounding = SnapshotSoundingNotes(playback);
            playback.InterruptNotesOnStop = true;

            try
            {
                playback.Stop();
            }
            catch (Exception)
            {
                // 设备可能已经掉了
            }

            SilenceLeftovers(sounding);
        }

        public void Resume()
        {
            if (_playback != null && !_playback.IsRunning)
                _playback.Start();
        }

        public void Seek(double positionMs)
        {
            if (_playback == null)
                return;

            _playback.MoveToTime(new MetricTimeSpan((long)(Math.Max(0, positionMs) * 1000)));
        }

        public void Stop()
        {
            var playback = _playback;
            _playback = null;

            if (playback == null)
                return;

            var sounding = SnapshotSoundingNotes(playback);
            playback.InterruptNotesOnStop = true;

            try
            {
                playback.Stop();
            }
            catch (Exception)
            {
                // 设备可能已经掉了
            }

            try
            {
                playback.Dispose();
            }
            catch (Exception)
            {
                // 同上
            }

            SilenceLeftovers(sounding);
        }

        /// <summary>停止前记下「正在响」的音（用播放位置与音符区间求交）。</summary>
        private List<int> SnapshotSoundingNotes(Playback playback)
        {
            var sounding = new List<int>();

            try
            {
                var position = ((TimeSpan)playback.GetCurrentTime<MetricTimeSpan>()).TotalMilliseconds;
                foreach (var note in _notes)
                {
                    if (note.StartMs <= position && position < note.EndMs)
                        sounding.Add(note.NoteNumber);
                }
            }
            catch (Exception)
            {
                // 拿不到位置就退化为「全部补一遍 NoteOff」（见下）
            }

            if (sounding.Count == 0)
            {
                foreach (var note in _notes)
                    sounding.Add(note.NoteNumber);
            }

            return sounding;
        }

        /// <summary>兜底：给残留的音补 NoteOff，再发 All Sound Off / All Notes Off。</summary>
        private void SilenceLeftovers(IList<int> sounding)
        {
            if (_device == null)
                return;

            try
            {
                foreach (var noteNumber in sounding)
                {
                    _device.SendEvent(new NoteOffEvent((SevenBitNumber)Clamp(noteNumber), (SevenBitNumber)0)
                    {
                        Channel = (FourBitNumber)0
                    });
                }

                _device.SendEvent(new ControlChangeEvent((SevenBitNumber)120, (SevenBitNumber)0)   // All Sound Off
                {
                    Channel = (FourBitNumber)0
                });
                _device.SendEvent(new ControlChangeEvent((SevenBitNumber)123, (SevenBitNumber)0)   // All Notes Off
                {
                    Channel = (FourBitNumber)0
                });
            }
            catch (Exception)
            {
                // 设备掉了就算了
            }
        }

        /// <summary>把音符序列写成单轨 MIDI（音色 = GM 口琴 + 音量/表情复位，见 BuildFile）。</summary>
        internal static MidiFile BuildPreviewFile(IList<TimedNote> notes)
        {
            return BuildFile(notes);
        }

        /// <summary>把音符序列写成单轨 MIDI（音色 = GM 口琴）。</summary>
        private static MidiFile BuildFile(IList<TimedNote> notes)
        {
            var timed = new List<KeyValuePair<long, MidiEvent>>();

            // 开头先把通道「弄出声」：选音色 + 音量/表情复位。
            // 系统合成器是全系统共用的，别人（或上一次会话）把它那条通道的音量拉到 0 时，
            // 不补这几个控制器就会「明明在放、却完全没声音」。
            var channel = (FourBitNumber)0;
            timed.Add(new KeyValuePair<long, MidiEvent>(0, new ControlChangeEvent((SevenBitNumber)0, (SevenBitNumber)0) { Channel = channel }));    // Bank Select MSB
            timed.Add(new KeyValuePair<long, MidiEvent>(0, new ControlChangeEvent((SevenBitNumber)32, (SevenBitNumber)0) { Channel = channel }));   // Bank Select LSB
            timed.Add(new KeyValuePair<long, MidiEvent>(0, new ProgramChangeEvent((SevenBitNumber)HarmonicaProgram) { Channel = channel }));
            timed.Add(new KeyValuePair<long, MidiEvent>(0, new ControlChangeEvent((SevenBitNumber)7, (SevenBitNumber)100) { Channel = channel }));  // Channel Volume
            timed.Add(new KeyValuePair<long, MidiEvent>(0, new ControlChangeEvent((SevenBitNumber)11, (SevenBitNumber)127) { Channel = channel }));  // Expression
            timed.Add(new KeyValuePair<long, MidiEvent>(0, new ControlChangeEvent((SevenBitNumber)64, (SevenBitNumber)0) { Channel = channel }));   // Sustain off
            timed.Add(new KeyValuePair<long, MidiEvent>(0, new ControlChangeEvent((SevenBitNumber)65, (SevenBitNumber)0) { Channel = channel }));   // Portamento off
            timed.Add(new KeyValuePair<long, MidiEvent>(0, new ControlChangeEvent((SevenBitNumber)123, (SevenBitNumber)0) { Channel = channel }));  // All Notes Off（清掉上次残留）

            foreach (var note in notes)
            {
                var startTick = MsToTicks(note.StartMs);
                var endTick = MsToTicks(note.EndMs);
                if (endTick <= startTick)
                    endTick = startTick + 1;

                timed.Add(new KeyValuePair<long, MidiEvent>(startTick,
                    new NoteOnEvent((SevenBitNumber)Clamp(note.NoteNumber), (SevenBitNumber)100) { Channel = (FourBitNumber)0 }));
                timed.Add(new KeyValuePair<long, MidiEvent>(endTick,
                    new NoteOffEvent((SevenBitNumber)Clamp(note.NoteNumber), (SevenBitNumber)0) { Channel = (FourBitNumber)0 }));
            }

            // 按时间排序；同一时刻先关后开，避免出现零长度音符
            timed.Sort(delegate(KeyValuePair<long, MidiEvent> a, KeyValuePair<long, MidiEvent> b)
            {
                var byTick = a.Key.CompareTo(b.Key);
                if (byTick != 0)
                    return byTick;
                return ReleaseOrder(a.Value).CompareTo(ReleaseOrder(b.Value));
            });

            var events = new List<MidiEvent>(timed.Count + 1);
            var lastTick = 0L;
            foreach (var pair in timed)
            {
                var midiEvent = pair.Value;
                midiEvent.DeltaTime = pair.Key - lastTick;
                lastTick = pair.Key;
                events.Add(midiEvent);
            }

            // 关键：DryWetMidi 默认每四分音符只有 96 tick，而 MsToTicks 是按 480 算的，
            // 对不上就会整段慢 5 倍（听起来像「一直在延音」）。显式把分辨率设成 480。
            return new MidiFile(new TrackChunk(events))
            {
                TimeDivision = new TicksPerQuarterNoteTimeDivision((short)TicksPerQuarterNote)
            };
        }

        private static int ReleaseOrder(MidiEvent midiEvent)
        {
            return midiEvent is NoteOffEvent ? 0 : 1;
        }

        private static long MsToTicks(double ms)
        {
            return (long)Math.Round(ms * TicksPerQuarterNote / (MicrosecondsPerQuarterNote / 1000.0));
        }

        private static int Clamp(int noteNumber)
        {
            if (noteNumber < 0) return 0;
            if (noteNumber > 127) return 127;
            return noteNumber;
        }

        public void Dispose()
        {
            if (_disposed)
                return;

            _disposed = true;
            Stop();

            var disposable = _device as IDisposable;
            if (disposable != null)
            {
                try
                {
                    disposable.Dispose();
                }
                catch (Exception)
                {
                    // 忽略
                }
            }

            _device = null;
        }
    }
}
