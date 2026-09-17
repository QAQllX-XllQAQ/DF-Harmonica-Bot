using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Windows;
using System.Windows.Threading;
using Caliburn.Micro;
using DFHarmonicaBot.Harmonica;
using DFHarmonicaBot.Models;
using DFHarmonicaBot.Services;
using Melanchall.DryWetMidi.Core;
using Microsoft.Win32;
using InputDevice = Melanchall.DryWetMidi.Devices.InputDevice;

namespace DFHarmonicaBot.ViewModels
{
    public class MainViewModel : Screen
    {
        private const int MaxLogLines = 400;

        private readonly HarmonicaPlayer _player = new HarmonicaPlayer();
        private readonly DispatcherTimer _uiTimer;
        private readonly DispatcherTimer _countdownTimer;
        private readonly KeyTestMonitor _keyTestMonitor;
        private readonly PreviewPlayer _preview = new PreviewPlayer();
        private readonly List<string> _logLines = new List<string>();

        private MidiFile _midiFile;
        private List<TimedNote> _currentNotes = new List<TimedNote>();
        private PlayerSettings _settings;
        private bool _ignoreSliderChange;
        private bool _suppressTrackReload;
        private int _countdownRemaining;
        private bool _testPanelVisible;

        private string _songName = "（未载入文件）";
        private string _currentTime = "0:00";
        private string _totalTime = "0:00";
        private double _songSlider;
        private double _maximumTime = 1;
        private string _playPauseIcon = "Play";
        private string _statusText = "就绪";
        private string _lastNoteText = "";
        private string _statsText = "";
        private string _logText = "";
        private string _testText = "（打开后按键即可实时显示映射结果）";
        private string _keyTableText = "";
        private bool _previewActive;
        private string _previewButtonText = "试听";

        private MidiInputModel _selectedMidiInput;
        private InputDevice _inputDevice;
        private string _speedText = "1.00x";

        public MainViewModel()
        {
            _settings = SettingsStore.Load();

            VersionString = "v" + Assembly.GetExecutingAssembly().GetName().Version.ToString(3);

            ChordModes = new BindableCollection<string> { "最高音（推荐）", "最低音", "中间音", "全部顺延" };
            TimingTiers = new BindableCollection<string>
            {
                "稳健（30fps / 卡顿机器）",
                "标准（60fps，推荐）",
                "极限（高帧率，跟快歌）",
                "自定义"
            };

            MidiTracks = new BindableCollection<MidiTrackModel>();
            MidiInputs = new BindableCollection<MidiInputModel>();

            _player.FocusCheck = () => !_settings.FocusGuard || FocusGuard.IsForeground(_settings.FocusKeyword);
            _player.Log += message => RunOnUi(() => AppendLog(message));
            _player.Finished += () => RunOnUi(OnSongFinished);

            _uiTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(100) };
            _uiTimer.Tick += (s, e) => UpdateFromPlayer();
            _uiTimer.Start();

            _countdownTimer = new DispatcherTimer(DispatcherPriority.Normal) { Interval = TimeSpan.FromSeconds(1) };
            _countdownTimer.Tick += (s, e) => CountdownTick();

            _keyTestMonitor = new KeyTestMonitor(() => _settings.InvertOctaveButtons);
            _keyTestMonitor.Updated += text => RunOnUi(() => TestText = text);

            KeyTableText = HarmonicaKeyMap.DescribeAllPositions();

            RefreshDevices();
            ApplySettings(false);
            SpeedText = _settings.Speed.ToString("0.00", CultureInfo.InvariantCulture) + "x";

            if (!string.IsNullOrEmpty(App.StartupFile) && File.Exists(App.StartupFile))
                LoadFile(App.StartupFile);
            AppendLog("程序已启动。按键需在游戏前台时才会发送" + (_settings.FocusGuard ? "（当前限定进程：" + _settings.FocusKeyword + "）" : "（未开启前台检查）") + "。");
        }

        #region 界面属性

        public string VersionString { get; private set; }

        public string SongName
        {
            get { return _songName; }
            set { _songName = value; NotifyOfPropertyChange(() => SongName); }
        }

        public string CurrentTime
        {
            get { return _currentTime; }
            set { _currentTime = value; NotifyOfPropertyChange(() => CurrentTime); }
        }

        public string TotalTime
        {
            get { return _totalTime; }
            set { _totalTime = value; NotifyOfPropertyChange(() => TotalTime); }
        }

        public double SongSlider
        {
            get { return _songSlider; }
            set
            {
                _songSlider = value;
                NotifyOfPropertyChange(() => SongSlider);

                if (_ignoreSliderChange)
                {
                    _ignoreSliderChange = false;
                    return;
                }

                if (_previewActive)
                {
                    _preview.Seek(value * 1000.0);
                    return;
                }

                if (_midiFile != null)
                    _player.Seek(value * 1000.0);
            }
        }

        public double MaximumTime
        {
            get { return _maximumTime; }
            set { _maximumTime = value; NotifyOfPropertyChange(() => MaximumTime); }
        }

        public string PlayPauseIcon
        {
            get { return _playPauseIcon; }
            set { _playPauseIcon = value; NotifyOfPropertyChange(() => PlayPauseIcon); }
        }

        public string StatusText
        {
            get { return _statusText; }
            set { _statusText = value; NotifyOfPropertyChange(() => StatusText); }
        }

        public string LastNoteText
        {
            get { return _lastNoteText; }
            set { _lastNoteText = value; NotifyOfPropertyChange(() => LastNoteText); }
        }

        public string StatsText
        {
            get { return _statsText; }
            set { _statsText = value; NotifyOfPropertyChange(() => StatsText); }
        }

        public string LogText
        {
            get { return _logText; }
            set { _logText = value; NotifyOfPropertyChange(() => LogText); }
        }

        public string TestText
        {
            get { return _testText; }
            set { _testText = value; NotifyOfPropertyChange(() => TestText); }
        }

        /// <summary>试听中（只出声、不发送按键）。</summary>
        public bool PreviewActive
        {
            get { return _previewActive; }
            private set
            {
                _previewActive = value;
                NotifyOfPropertyChange(() => PreviewActive);
            }
        }

        public string PreviewButtonText
        {
            get { return _previewButtonText; }
            private set { _previewButtonText = value; NotifyOfPropertyChange(() => PreviewButtonText); }
        }

        public string KeyTableText
        {
            get { return _keyTableText; }
            private set { _keyTableText = value; NotifyOfPropertyChange(() => KeyTableText); }
        }

        public bool TestPanelVisible
        {
            get { return _testPanelVisible; }
            set
            {
                _testPanelVisible = value;
                NotifyOfPropertyChange(() => TestPanelVisible);

                if (value)
                {
                    _keyTestMonitor.Start();
                    AppendLog("键位自测已开启：直接按键/鼠标，面板会显示游戏里会发出的音。");
                }
                else
                {
                    _keyTestMonitor.Stop();
                }
            }
        }

        public BindableCollection<MidiTrackModel> MidiTracks { get; private set; }

        public BindableCollection<MidiInputModel> MidiInputs { get; private set; }

        public BindableCollection<string> ChordModes { get; private set; }

        public BindableCollection<string> TimingTiers { get; private set; }

        /// <summary>播放速度倍率（滑条绑定）。</summary>
        public double Speed
        {
            get { return _settings.Speed; }
            set
            {
                // 试听中改速度：必须在重排之前记下歌曲位置，否则会拿新时间轴去解释旧位置（会跳）
                var previewSongMs = _previewActive ? CurrentPreviewSongMs() : 0.0;
                var wasPreviewing = _previewActive;

                _settings.Speed = value;
                ApplySettings(true, false);
                FinishNumeric("播放速度", value, _settings.Speed, "0.25~2.50", () => NotifyOfPropertyChange(() => Speed));
                SpeedText = _settings.Speed.ToString("0.00", CultureInfo.InvariantCulture) + "x";

                if (wasPreviewing && _previewActive)
                    RestartPreviewAt(previewSongMs);
            }
        }

        /// <summary>速度文字（滑条右侧读数）。</summary>
        public string SpeedText
        {
            get { return _speedText; }
            private set { _speedText = value; NotifyOfPropertyChange(() => SpeedText); }
        }

        public MidiInputModel SelectedMidiInput
        {
            get { return _selectedMidiInput; }
            set
            {
                _selectedMidiInput = value;
                NotifyOfPropertyChange(() => SelectedMidiInput);

                if (_inputDevice != null)
                {
                    _inputDevice.EventReceived -= OnDeviceNoteOn;
                    _inputDevice.Dispose();
                    _inputDevice = null;
                    _player.LiveNoteOff();
                }

                if (value == null || value.DeviceName == "（不使用）")
                    return;

                try
                {
                    _inputDevice = InputDevice.GetByName(value.DeviceName);
                    _inputDevice.EventReceived += OnDeviceNoteOn;
                    _inputDevice.StartEventsListening();
                    AppendLog("MIDI 设备已连接：" + value.DeviceName + "（实时演奏用，仍需游戏在前台）");
                }
                catch (Exception ex)
                {
                    AppendLog("打开 MIDI 设备失败：" + ex.Message);
                }
            }
        }

        #endregion

        #region 设置

        public int BaseNote
        {
            get { return _settings.BaseNote; }
            set
            {
                _settings.BaseNote = value;
                ApplySettings(true);
                FinishNumeric("中音 do 音高", value, _settings.BaseNote, "0~127", () => NotifyOfPropertyChange(() => BaseNote));
            }
        }

        public int Transpose
        {
            get { return _settings.Transpose; }
            set
            {
                _settings.Transpose = value;
                ApplySettings(true);
                FinishNumeric("整体移调", value, _settings.Transpose, "-48~+48 半音", () => NotifyOfPropertyChange(() => Transpose));
            }
        }

        public double ChordWindowMs
        {
            get { return _settings.ChordWindowMs; }
            set
            {
                _settings.ChordWindowMs = value;
                ApplySettings(true);
                FinishNumeric("和弦窗口", value, _settings.ChordWindowMs, "1~200 ms", () => NotifyOfPropertyChange(() => ChordWindowMs));
            }
        }

        public bool FoldOctaves
        {
            get { return _settings.FoldOctaves; }
            set { _settings.FoldOctaves = value; NotifyOfPropertyChange(() => FoldOctaves); ApplySettings(true); }
        }

        public bool InvertOctaveButtons
        {
            get { return _settings.InvertOctaveButtons; }
            set
            {
                _settings.InvertOctaveButtons = value;
                NotifyOfPropertyChange(() => InvertOctaveButtons);
                ApplySettings(true);
            }
        }

        public bool FocusGuardEnabled
        {
            get { return _settings.FocusGuard; }
            set { _settings.FocusGuard = value; NotifyOfPropertyChange(() => FocusGuardEnabled); ApplySettings(true); }
        }

        public string FocusKeyword
        {
            get { return _settings.FocusKeyword; }
            set { _settings.FocusKeyword = value; NotifyOfPropertyChange(() => FocusKeyword); ApplySettings(true); }
        }

        /// <summary>输入兼容档位：一键设定「提前量 / 间隔 / 最短按住」三个物理毫秒下限。</summary>
        public string SelectedTimingTier
        {
            get
            {
                foreach (var tier in DFHarmonicaBot.Harmonica.TimingTiers.All)
                {
                    var probe = _settings.Clone();
                    DFHarmonicaBot.Harmonica.TimingTiers.Apply(tier, probe);
                    if (probe.LeadMs == _settings.LeadMs && probe.GapMs == _settings.GapMs &&
                        probe.MinHoldMs == _settings.MinHoldMs)
                        return TimingTiers[(int)tier];
                }

                return TimingTiers[3];   // 自定义
            }
            set
            {
                var index = TimingTiers.IndexOf(value);
                if (index < 0 || index > 2)
                {
                    NotifyOfPropertyChange(() => SelectedTimingTier);
                    return;
                }

                _settings.Tier = (DFHarmonicaBot.Harmonica.TimingTier)index;
                DFHarmonicaBot.Harmonica.TimingTiers.Apply(_settings.Tier, _settings);

                NotifyOfPropertyChange(() => SelectedTimingTier);
                NotifyOfPropertyChange(() => LeadMs);
                NotifyOfPropertyChange(() => GapMs);
                NotifyOfPropertyChange(() => MinHoldMs);
                ApplySettings(true);

                AppendLog(string.Format("输入兼容档位：{0} → 修饰键提前 {1}ms，事件间隔 {2}ms，最短按住 {3}ms",
                    DFHarmonicaBot.Harmonica.TimingTiers.Label(_settings.Tier),
                    _settings.LeadMs, _settings.GapMs, _settings.MinHoldMs));
            }
        }

        public int LeadMs
        {
            get { return _settings.LeadMs; }
            set
            {
                _settings.LeadMs = value;
                ApplySettings(true);
                FinishNumeric("修饰键提前", value, _settings.LeadMs, "0~200 ms", () => NotifyOfPropertyChange(() => LeadMs));
            }
        }

        public int MinHoldMs
        {
            get { return _settings.MinHoldMs; }
            set
            {
                _settings.MinHoldMs = value;
                ApplySettings(true);
                FinishNumeric("最短按住", value, _settings.MinHoldMs, "5~1000 ms", () => NotifyOfPropertyChange(() => MinHoldMs));
            }
        }

        public int GapMs
        {
            get { return _settings.GapMs; }
            set
            {
                _settings.GapMs = value;
                ApplySettings(true);
                FinishNumeric("事件间隔", value, _settings.GapMs, "5~200 ms", () => NotifyOfPropertyChange(() => GapMs));
            }
        }

        public int CountdownSeconds
        {
            get { return _settings.CountdownSeconds; }
            set
            {
                _settings.CountdownSeconds = value;
                ApplySettings(true);
                FinishNumeric("开头倒计时", value, _settings.CountdownSeconds, "0~30 秒", () => NotifyOfPropertyChange(() => CountdownSeconds));
            }
        }

        public string SelectedChordMode
        {
            get
            {
                switch (_settings.Chord)
                {
                    case ChordMode.Lowest: return ChordModes[1];
                    case ChordMode.Middle: return ChordModes[2];
                    case ChordMode.Defer: return ChordModes[3];
                    default: return ChordModes[0];
                }
            }
            set
            {
                // 下拉框初始化时可能回写 null 或未知值；此时保持原设置，不要顺手改成默认值
                if (value == ChordModes[1]) _settings.Chord = ChordMode.Lowest;
                else if (value == ChordModes[2]) _settings.Chord = ChordMode.Middle;
                else if (value == ChordModes[3]) _settings.Chord = ChordMode.Defer;
                else if (value == ChordModes[0]) _settings.Chord = ChordMode.Highest;
                else return;

                NotifyOfPropertyChange(() => SelectedChordMode);
                ApplySettings(true);
            }
        }

        /// <summary>
        /// 数值设置统一收尾：把「实际生效的值」写回输入框，并在被夹紧时说明原因——
        /// 以前是静默改回默认值，用户看起来就是「这个框填不进去」。
        /// </summary>
        private void FinishNumeric(string label, int requested, int applied, string range, System.Action notify)
        {
            notify();

            if (requested != applied)
            {
                AppendLog(string.Format("{0} 允许范围 {1}，填的 {2} 已按 {3} 生效。", label, range, requested, applied));
            }
        }

        private void FinishNumeric(string label, double requested, double applied, string range, System.Action notify)
        {
            notify();

            if (Math.Abs(requested - applied) > 0.001)
            {
                AppendLog(string.Format("{0} 允许范围 {1}，填的 {2:0.###} 已按 {3:0.###} 生效。", label, range, requested, applied));
            }
        }

        private void ApplySettings(bool save)
        {
            ApplySettings(save, true);
        }

        private void ApplySettings(bool save, bool stopPreview)
        {
            SettingsStore.Clamp(_settings);
            _player.Settings = _settings;
            _player.RefreshSettings();

            if (_previewActive && stopPreview)
                StopPreview("设置已改变，试听已停止。");

            if (save)
                SettingsStore.Save(_settings);

            StatsText = _player.Stats.ToString();
            UpdateTotalTime();
        }

        #endregion

        #region 操作

        public void OpenFile()
        {
            var dialog = new OpenFileDialog
            {
                Filter = "MIDI 文件|*.mid;*.midi;*.kar;*.rmi|所有文件|*.*",
                InitialDirectory = Directory.Exists(SettingsStore.LastMidiFolder) ? SettingsStore.LastMidiFolder : ""
            };

            if (dialog.ShowDialog() != true)
                return;

            LoadFile(dialog.FileName);
        }

        public void LoadFile(string path)
        {
            try
            {
                Stop();

                _midiFile = SongLibrary.Load(path);
                SongName = Path.GetFileNameWithoutExtension(path);
                SettingsStore.LastMidiFolder = Path.GetDirectoryName(path) ?? "";
                SettingsStore.Save(_settings);

                var durationMs = SongLibrary.GetDurationMs(_midiFile);
                MaximumTime = durationMs / 1000.0;
                SongSlider = 0;
                CurrentTime = "0:00";

                var tracks = SongLibrary.DescribeTracks(_midiFile);
                var recommended = SongLibrary.RecommendTrack(tracks);

                _suppressTrackReload = true;
                MidiTracks.Clear();
                foreach (var track in tracks)
                {
                    var model = new MidiTrackModel(track, track.Index == recommended && !track.IsPercussion);
                    model.CheckedChanged += OnTrackCheckedChanged;
                    MidiTracks.Add(model);
                }

                _suppressTrackReload = false;

                AppendLog(string.Format("已载入 {0}：{1} 个音轨，时长 {2:0.0}s，推荐音轨 {3}。",
                    Path.GetFileName(path), tracks.Count, durationMs / 1000.0, recommended));

                ReloadNotes();
            }
            catch (Exception ex)
            {
                AppendLog("载入失败：" + ex.Message);
                MessageBox.Show("载入 MIDI 失败：\n" + ex.Message, "DF 口琴自动演奏器", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private void OnTrackCheckedChanged()
        {
            if (_suppressTrackReload)
                return;

            // 音轨选择变了：先停播（避免按键状态错乱），再重排曲目
            Stop();
            ReloadNotes();
        }

        public void ReloadNotes()
        {
            if (_midiFile == null)
                return;

            var selected = new List<int>();
            foreach (var track in MidiTracks)
            {
                if (track.IsChecked)
                    selected.Add(track.Info.Index);
            }

            if (selected.Count == 0)
            {
                AppendLog("没有勾选任何音轨，已停止演奏。");
                _player.SetSong(new List<TimedNote>(), 0);
                StatsText = _player.Stats.ToString();
                return;
            }

            if (_previewActive)
                StopPreview("曲目已改变，试听已停止。");

            var notes = SongLibrary.ExtractNotes(_midiFile, selected);
            _currentNotes = notes;
            _player.SetSong(notes, SongLibrary.GetDurationMs(_midiFile));
            StatsText = _player.Stats.ToString();
            AppendLog(string.Format("已选择 {0} 个音轨，{1} 个音符。{2}", selected.Count, notes.Count, _player.Stats));

            UpdateTotalTime();
        }

        public void PlayPause()
        {
            if (_midiFile == null)
            {
                AppendLog("请先打开一个 MIDI 文件。");
                return;
            }

            // 试听与正式演奏互斥：碰「播放」就先停试听
            if (_previewActive)
                StopPreview("试听已停止（开始正式演奏）。");

            if (_player.IsActive)
            {
                if (_player.IsPlaying)
                {
                    _player.Pause();
                    PlayPauseIcon = "Play";
                    StatusText = "已暂停";
                }
                else
                {
                    _player.Resume();
                    PlayPauseIcon = "Pause";
                    StatusText = "演奏中";
                }

                return;
            }

            if (_countdownTimer.IsEnabled)
            {
                _countdownTimer.Stop();
                StatusText = "已取消倒计时";
                return;
            }

            if (_settings.CountdownSeconds > 0 && (_settings.FocusGuard && !FocusGuard.IsForeground(_settings.FocusKeyword)))
            {
                _countdownRemaining = _settings.CountdownSeconds;
                StatusText = string.Format("倒计时 {0} 秒（请切到游戏并打开口琴）", _countdownRemaining);
                AppendLog(StatusText);
                _countdownTimer.Start();
                return;
            }

            StartPlayback();
        }

        private void CountdownTick()
        {
            _countdownRemaining--;
            if (_countdownRemaining > 0)
            {
                StatusText = string.Format("倒计时 {0} 秒（请切到游戏并打开口琴）", _countdownRemaining);
                return;
            }

            _countdownTimer.Stop();
            StartPlayback();
        }

        private void StartPlayback()
        {
            if (_previewActive)
                StopPreview("试听已停止（开始正式演奏）。");

            _player.Play();
            PlayPauseIcon = "Pause";
            StatusText = "演奏中";
        }

        public void Stop()
        {
            _countdownTimer.Stop();

            if (_previewActive)
                StopPreview("已停止试听。");

            _player.Stop();
            PlayPauseIcon = "Play";
            StatusText = "已停止（按键已全部松开）";
            SongSlider = 0;
            CurrentTime = "0:00";
        }

        public void Rewind()
        {
            _player.Seek(0);
            SongSlider = 0;
            CurrentTime = "0:00";
        }

        public void StepBack()
        {
            var target = Math.Max(0, _player.PositionMs - 5000);
            _player.Seek(target);
        }

        public void StepForward()
        {
            var target = Math.Min(_player.SongDurationMs, _player.PositionMs + 5000);
            _player.Seek(target);
        }

        public void RefreshDevices()
        {
            var current = _selectedMidiInput == null ? "" : _selectedMidiInput.DeviceName;

            MidiInputs.Clear();
            MidiInputs.Add(new MidiInputModel("（不使用）"));

            try
            {
                foreach (var device in InputDevice.GetAll())
                    MidiInputs.Add(new MidiInputModel(device.Name));
            }
            catch (Exception ex)
            {
                AppendLog("枚举 MIDI 设备失败：" + ex.Message);
            }

            _selectedMidiInput = MidiInputs.FirstOrDefault(d => d.DeviceName == current) ?? MidiInputs[0];
            NotifyOfPropertyChange(() => SelectedMidiInput);
        }

        /// <summary>
        /// 试听：用系统自带合成器放出「真正会按出去的那条旋律」（只出声，不发送任何按键）。
        /// 再点一次停止。
        /// </summary>
        public void PreviewToggle()
        {
            if (_midiFile == null)
            {
                AppendLog("请先打开一个 MIDI 文件。");
                return;
            }

            if (!_preview.IsAvailable)
            {
                AppendLog("无法试听：" + _preview.UnavailableReason);
                return;
            }

            if (_previewActive)
            {
                StopPreview("已停止试听。");
                return;
            }

            if (_player.IsActive)
            {
                _player.Stop();
                PlayPauseIcon = "Play";
            }

            var notes = _player.BuildPreviewNotes();
            if (notes.Count == 0)
            {
                AppendLog("没有可演奏的音符，无法试听。");
                return;
            }

            _preview.Play(notes, 0);
            PreviewActive = true;
            PreviewButtonText = "停止试听";
            StatusText = "试听中（只出声，不发送按键）";

            var duration = _player.Stats.ScheduleEndMs / 1000.0;
            TotalTime = TimeSpan.FromSeconds(duration).ToString("m\\:ss");
            MaximumTime = duration;
            AppendLog(string.Format("试听开始：{0} 个音，时长 {1:0.0}s，设备 {2}。听到的是实际会按出去的旋律。",
                notes.Count, duration, _preview.DeviceName));
        }

        private void StopPreview(string message)
        {
            _preview.Stop();
            PreviewActive = false;
            PreviewButtonText = "试听";

            if (_midiFile != null)
                UpdateTotalTime();

            SongSlider = 0;
            CurrentTime = "0:00";
            LastNoteText = "";

            if (!string.IsNullOrEmpty(message))
            {
                StatusText = message;
                AppendLog(message);
            }
        }

        /// <summary>当前试听进度对应的歌曲位置（毫秒）。</summary>
        private double CurrentPreviewSongMs()
        {
            double songMs;
            string note;
            return _player.TryDescribeAt(_preview.PositionMs, out songMs, out note) ? songMs : 0.0;
        }

        /// <summary>按歌曲位置在新排程里接着试听。</summary>
        private void RestartPreviewAt(double songMs)
        {
            double wallMs;
            if (!_player.TryWallAt(songMs, out wallMs))
                wallMs = 0;

            _preview.Play(_player.BuildPreviewNotes(), wallMs);

            // 排程时长随速度变了，进度条上限也跟着更新
            var duration = _player.Stats.ScheduleEndMs / 1000.0;
            TotalTime = TimeSpan.FromSeconds(duration).ToString("m\\:ss");
            MaximumTime = duration;
        }

        public void ExportCsv()
        {
            if (_midiFile == null)
            {
                AppendLog("请先打开一个 MIDI 文件。");
                return;
            }

            var dialog = new SaveFileDialog
            {
                Filter = "CSV 文件|*.csv",
                FileName = SongName + "-按键表.csv"
            };

            if (dialog.ShowDialog() != true)
                return;

            _player.ExportCsv(dialog.FileName);
            AppendLog("按键表已导出：" + dialog.FileName);
        }

        public void ClearLog()
        {
            _logLines.Clear();
            LogText = "";
        }

        public void OpenDataFolder()
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(SettingsStore.SettingsPath));
                Process.Start("explorer.exe", Path.GetDirectoryName(SettingsStore.SettingsPath));
            }
            catch (Exception ex)
            {
                AppendLog("打开目录失败：" + ex.Message);
            }
        }

        public void HotkeyToggle()
        {
            RunOnUi(PlayPause);
        }

        public void HotkeyStop()
        {
            RunOnUi(Stop);
        }

        /// <summary>按指法代价自动挑一个移调值（音域外的音最少、整段最好按）。</summary>
        public void AutoTranspose()
        {
            if (_midiFile == null || _currentNotes.Count == 0)
            {
                AppendLog("请先打开一个 MIDI 文件。");
                return;
            }

            var best = HarmonicaPlayer.SuggestTranspose(_currentNotes, _settings);
            _settings.Transpose = best;
            NotifyOfPropertyChange(() => Transpose);
            ApplySettings(true);

            AppendLog(string.Format("自动移调：{0}{1} 半音。{2}", best > 0 ? "+" : "", best, _player.Stats));

            if (best == 0)
                AppendLog("当前音域已经合适，无需移调。");
            else
                AppendLog("若默认音高不对，请以游戏里听到的音准为准再手动微调。");
        }

        public void HotkeyRewind()
        {
            RunOnUi(Rewind);
        }

        /// <summary>热键注册失败时由窗口回报（例如被其它程序占用）。</summary>
        public void ReportHotkey(string message)
        {
            RunOnUi(() => AppendLog(message));
        }

        /// <summary>窗口关闭前调用：停播、松开按键、保存设置。</summary>
        public void Cleanup()
        {
            try
            {
                _countdownTimer.Stop();
                _uiTimer.Stop();
                _keyTestMonitor.Dispose();
                _preview.Dispose();
                _player.Stop();
                _player.Dispose();

                if (_inputDevice != null)
                {
                    try
                    {
                        _inputDevice.EventReceived -= OnDeviceNoteOn;
                        _inputDevice.Dispose();
                    }
                    catch (Exception)
                    {
                        // 设备可能已经断开
                    }

                    _inputDevice = null;
                }
            }
            catch (Exception)
            {
                // 关闭流程不抛异常
            }

            DFHarmonicaBot.Input.NativeInput.ReleaseAll();
            SettingsStore.Save(_settings);
            AppendLog("程序退出。");
        }

        #endregion

        #region 内部

        private void OnDeviceNoteOn(object sender, Melanchall.DryWetMidi.Devices.MidiEventReceivedEventArgs e)
        {
            if (e.Event.EventType == MidiEventType.NoteOn)
            {
                var note = e.Event as NoteOnEvent;
                if (note != null && note.Velocity > 0)
                {
                    _player.LiveNoteOn((int)note.NoteNumber);
                    return;
                }
            }

            if (e.Event.EventType == MidiEventType.NoteOff)
                _player.LiveNoteOff();
        }

        private void OnSongFinished()
        {
            PlayPauseIcon = "Play";
            StatusText = "播放结束";
            SongSlider = 0;
            CurrentTime = "0:00";
            StatsText = _player.Stats.ToString();
        }

        private void UpdateFromPlayer()
        {
            if (_midiFile == null)
                return;

            if (_previewActive)
            {
                if (!_preview.IsPlaying)
                {
                    StopPreview("试听结束。");
                    return;
                }

                double previewSongMs;
                string previewNote;
                if (_player.TryDescribeAt(_preview.PositionMs, out previewSongMs, out previewNote))
                {
                    _ignoreSliderChange = true;
                    SongSlider = previewSongMs / 1000.0;
                    CurrentTime = TimeSpan.FromMilliseconds(previewSongMs).ToString("m\\:ss");
                    if (previewNote != _lastNoteText)
                        LastNoteText = previewNote;
                }

                StatusText = "试听中（只出声，不发送按键）";
                return;
            }

            var position = _player.PositionMs;
            _ignoreSliderChange = true;
            SongSlider = position / 1000.0;
            CurrentTime = TimeSpan.FromMilliseconds(position).ToString("m\\:ss");

            var note = _player.LastNoteText;
            if (note != _lastNoteText)
                LastNoteText = note;

            if (_countdownTimer.IsEnabled)
                return;

            if (_player.IsWaitingForFocus)
                StatusText = "等待游戏窗口…（切回游戏后自动继续）";
            else if (_player.IsPlaying)
                StatusText = "演奏中";
            else if (_player.IsPaused)
                StatusText = "已暂停";
        }

        private void UpdateTotalTime()
        {
            var duration = _midiFile == null ? 0 : SongLibrary.GetDurationMs(_midiFile);
            TotalTime = TimeSpan.FromMilliseconds(duration).ToString("m\\:ss");
        }

        private void AppendLog(string message)
        {
            var line = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture) + "  " + message;
            _logLines.Add(line);
            if (_logLines.Count > MaxLogLines)
                _logLines.RemoveRange(0, _logLines.Count - MaxLogLines);

            var sb = new StringBuilder();
            foreach (var item in _logLines)
                sb.AppendLine(item);
            LogText = sb.ToString();

            SettingsStore.AppendLog(message);
        }

        private static void RunOnUi(System.Action action)
        {
            var app = Application.Current;
            if (app == null)
            {
                action();
                return;
            }

            if (app.Dispatcher.CheckAccess())
                action();
            else
                app.Dispatcher.BeginInvoke(action);
        }

        #endregion
    }
}
