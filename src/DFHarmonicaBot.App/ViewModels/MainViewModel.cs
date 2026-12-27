using System.Collections.ObjectModel;
using System.Globalization;
using System.Reflection;
using System.Text;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DFHarmonicaBot.Harmonica;
using DFHarmonicaBot.Input;
using DFHarmonicaBot.Midi;
using DFHarmonicaBot.Services;
using Melanchall.DryWetMidi.Core;
using Melanchall.DryWetMidi.Multimedia;

namespace DFHarmonicaBot.ViewModels;

public sealed partial class MidiTrackItem : ObservableObject
{
    public MidiTrackItem(TrackInfo info, bool isChecked, Action onChanged)
    {
        Info = info;
        _isChecked = isChecked;
        _onChanged = onChanged;
    }

    private readonly Action _onChanged;

    public TrackInfo Info { get; }

    public string DisplayName
    {
        get
        {
            var star = Info.IsRecommended ? "★ " : "";
            var name = string.IsNullOrWhiteSpace(Info.Name) ? "（未命名音轨）" : Info.Name;
            var drum = Info.IsPercussion ? " [打击乐]" : (Info.HasMixedPercussionChannel ? " [含Ch.9鼓组]" : "");
            return $"{star}{name}{drum}　[{Info.NoteCount} 个音]";
        }
    }

    public bool HasNotes => Info.NoteCount > 0;

    [ObservableProperty]
    private bool _isChecked;

    partial void OnIsCheckedChanged(bool value) => _onChanged();
}

/// <summary>
/// 主界面 ViewModel（CommunityToolkit.Mvvm 源码生成，零反射绑定）：
/// 修复全部 UI/状态机缺陷（BUG-07, 13, 14, 15, 19, 20, 21）。
/// </summary>
public sealed partial class MainViewModel : ObservableObject, IDisposable
{
    private const int MaxLogLines = 400;
    private const string NoMidiDeviceLabel = "（不使用）";

    private readonly IInputBackend _input;
    private readonly IFocusGuard _focusGuard;
    private readonly IHotkeyManager _hotkeyManager;
    private readonly Func<PreviewAudioEngine, IAudioPreviewBackend> _previewFactory;
    private readonly SettingsStore _settingsStore;
    private readonly RollingLogger _logger;
    private readonly HarmonicaPlayer _player;
    private readonly DispatcherTimer _uiTimer;
    private readonly DispatcherTimer _countdownTimer;
    private readonly DispatcherTimer _keyTestTimer;
    private readonly DispatcherTimer _speedDebounceTimer;
    private readonly List<string> _logLines = new();

    private IAudioPreviewBackend _preview;
    private InputDevice? _midiInputDevice;
    private LoadedSong? _loadedSong;
    private List<TimedNote> _currentNotes = new();
    private PlayerSettings _settings;
    private bool _suppressTrackReload;
    private bool _suppressSettingsSync;
    private bool _isUserDraggingSlider;
    private int _countdownRemaining;
    private bool _previewRestartPending;
    private bool _auditionActive;
    private double _previewRestartSongMs;
    private string _lastKeyTestText = "";
    private bool _disposed;

    public event Action<AppThemeMode>? ThemeChanged;

    public MainViewModel(
        IInputBackend input,
        IFocusGuard focusGuard,
        IHotkeyManager hotkeyManager,
        Func<PreviewAudioEngine, IAudioPreviewBackend> previewFactory,
        SettingsStore settingsStore,
        string? startupFile = null)
    {
        _input = input;
        _focusGuard = focusGuard;
        _hotkeyManager = hotkeyManager;
        _previewFactory = previewFactory;
        _settingsStore = settingsStore;
        _logger = new RollingLogger(_settingsStore.LogPath);
        _settings = _settingsStore.Load();

        _player = new HarmonicaPlayer(_input)
        {
            FocusCheck = () => !_settings.FocusGuard || _focusGuard.IsForeground(_settings.FocusKeyword)
        };
        _player.Log += msg => RunOnUi(() => AppendLog(msg));
        _player.Finished += () => RunOnUi(OnSongFinished);

        _preview = _previewFactory(_settings.PreviewEngine);
        _preview.Finished += () => RunOnUi(OnPreviewFinished);

        VersionString = "v" + (Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "2.0.0");
        IsElevated = _input.IsProcessElevated();
        ElevationText = IsElevated ? "管理员权限" : (OperatingSystem.IsWindows() ? "未提权（正式版请管理员运行）" : "非 Windows（离线/测试模式）");

        ChordModeOptions = new ObservableCollection<string> { "最高音（推荐）", "最低音", "中间音", "全部顺延" };
        TimingTierOptions = new ObservableCollection<string>
        {
            "稳健（30fps / 卡顿机器）",
            "标准（60fps，推荐）",
            "极限（高帧率，跟快歌）",
            "自定义"
        };
        PreviewEngineOptions = new ObservableCollection<string> { "内置口琴音源（推荐）", "系统 MIDI 合成器" };
        MidiTracks = new ObservableCollection<MidiTrackItem>();
        MidiInputNames = new ObservableCollection<string>();
        RecentFiles = new ObservableCollection<string>(_settings.RecentFiles);
        HotkeyStatusItems = new ObservableCollection<string>();

        _uiTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(33), DispatcherPriority.Background, (_, _) => UpdateUiTick());
        _countdownTimer = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Normal, (_, _) => CountdownTick());
        _keyTestTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(50), DispatcherPriority.Background, (_, _) => PollKeyTest());
        _speedDebounceTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(80), DispatcherPriority.Normal, (_, _) => OnSpeedDebounceElapsed());

        KeyTableText = HarmonicaKeyMap.DescribeAllPositions();
        SyncFieldsFromSettings();
        RefreshIdleForegroundBadge();
        RefreshDevices();
        RegisterHotkeys();

        if (!string.IsNullOrEmpty(startupFile) && File.Exists(startupFile))
            _ = LoadFileAsync(startupFile);

        AppendLog("程序已启动。" + (_settings.FocusGuard
            ? $"前台保护已开启（目标进程：{_settings.FocusKeyword}）。"
            : "前台保护已关闭。"));
    }

    #region 属性

    public string VersionString { get; }
    public bool IsElevated { get; }
    public string ElevationText { get; }

    public ObservableCollection<string> ChordModeOptions { get; }
    public ObservableCollection<string> TimingTierOptions { get; }
    public ObservableCollection<string> PreviewEngineOptions { get; }
    public ObservableCollection<MidiTrackItem> MidiTracks { get; }
    public ObservableCollection<string> MidiInputNames { get; }
    public ObservableCollection<string> RecentFiles { get; }
    public ObservableCollection<string> HotkeyStatusItems { get; }

    public HarmonicaPlayer Player => _player;
    public IAudioPreviewBackend PreviewBackend => _preview;
    public AppThemeMode ThemeMode => _settings.ThemeMode;

    [ObservableProperty] private string _songName = "（未载入文件，可点击打开或直接拖入 .mid）";
    [ObservableProperty] private string _currentTime = "0:00";
    [ObservableProperty] private string _totalTime = "0:00";
    [ObservableProperty] private double _songSlider;
    [ObservableProperty] private double _maximumTime = 1.0;
    [ObservableProperty] private string _playPauseText = "播放";
    [ObservableProperty] private string _playPauseIcon = "▶";
    [ObservableProperty] private string _statusText = "就绪";
    [ObservableProperty] private string _lastNoteText = "";
    [ObservableProperty] private string _statsText = "";
    [ObservableProperty] private string _logText = "";
    [ObservableProperty] private string _testText = "（开启后直接按键盘/鼠标，实时显示口琴音高）";
    [ObservableProperty] private string _keyTableText = "";
    [ObservableProperty] private bool _previewActive;
    [ObservableProperty] private string _previewButtonText = "试听";
    [ObservableProperty] private bool _testPanelVisible;
    [ObservableProperty] private string _speedText = "1.00x";
    [ObservableProperty] private string _foregroundBadge = "等待检测";
    [ObservableProperty] private bool _isGameForeground;
    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private string _themeButtonText = "浅色";

    [ObservableProperty] private HarmonicaKey? _activeKey;
    [ObservableProperty] private HarmonicaModifier _activeModifiers = HarmonicaModifier.None;
    [ObservableProperty] private IReadOnlyList<TimedNote> _timelineNotes = Array.Empty<TimedNote>();
    [ObservableProperty] private double _timelineDurationMs = 1000.0;
    [ObservableProperty] private double _timelinePlayheadMs;

    [ObservableProperty] private int _baseNote = 60;
    [ObservableProperty] private int _transpose;
    [ObservableProperty] private double _chordWindowMs = 45.0;
    [ObservableProperty] private bool _foldOctaves = true;
    [ObservableProperty] private bool _invertOctaveButtons;
    [ObservableProperty] private bool _focusGuardEnabled = true;
    [ObservableProperty] private string _focusKeyword = "DeltaForceClient";
    [ObservableProperty] private bool _filterPercussionChannel = true;
    [ObservableProperty] private int _leadMs = 40;
    [ObservableProperty] private int _minHoldMs = 45;
    [ObservableProperty] private int _gapMs = 40;
    [ObservableProperty] private double _speed = 1.0;
    [ObservableProperty] private int _countdownSeconds = 3;
    [ObservableProperty] private int _selectedChordModeIndex;
    [ObservableProperty] private int _selectedTimingTierIndex = 1;
    [ObservableProperty] private int _selectedPreviewEngineIndex;
    [ObservableProperty] private string _selectedMidiInput = NoMidiDeviceLabel;
    [ObservableProperty] private string _hotkeyPlayPause = "F6";
    [ObservableProperty] private string _hotkeyStop = "F7";
    [ObservableProperty] private string _hotkeyRewind = "F8";

    partial void OnBaseNoteChanged(int value)
    {
        if (_suppressSettingsSync) return;
        var clamped = SettingsStore.ClampInt(value, 0, 127);
        _settings.BaseNote = clamped;
        if (clamped != value)
        {
            AppendLog($"中音 do 音高允许范围 0~127，已按 {clamped} 生效。");
            SetSilently(() => BaseNote = clamped);
        }
        ApplySettings(true);
    }

    partial void OnTransposeChanged(int value)
    {
        if (_suppressSettingsSync) return;
        var clamped = SettingsStore.ClampInt(value, -48, 48);
        _settings.Transpose = clamped;
        if (clamped != value)
        {
            AppendLog($"整体移调允许范围 -48~+48，已按 {clamped} 生效。");
            SetSilently(() => Transpose = clamped);
        }
        ApplySettings(true);
    }

    partial void OnChordWindowMsChanged(double value)
    {
        if (_suppressSettingsSync) return;
        var clamped = SettingsStore.ClampDouble(value, 1.0, 200.0, 45.0);
        _settings.ChordWindowMs = clamped;
        if (Math.Abs(clamped - value) > 1e-6 || !double.IsFinite(value))
        {
            AppendLog($"和弦窗口允许范围 1~200 ms，已按 {clamped:0.#} 生效。");
            SetSilently(() => ChordWindowMs = clamped);
        }
        ApplySettings(true);
    }

    partial void OnFoldOctavesChanged(bool value)
    {
        if (_suppressSettingsSync) return;
        _settings.FoldOctaves = value;
        ApplySettings(true);
    }

    partial void OnInvertOctaveButtonsChanged(bool value)
    {
        if (_suppressSettingsSync) return;
        _settings.InvertOctaveButtons = value;
        ApplySettings(true);
    }

    partial void OnFocusGuardEnabledChanged(bool value)
    {
        if (_suppressSettingsSync) return;
        _settings.FocusGuard = value;
        ApplySettings(true);
        if (!_uiTimer.IsEnabled)
            RefreshIdleForegroundBadge();
    }

    partial void OnFocusKeywordChanged(string value)
    {
        if (_suppressSettingsSync) return;
        _settings.FocusKeyword = string.IsNullOrWhiteSpace(value) ? "DeltaForceClient" : value;
        ApplySettings(true);
        if (!_uiTimer.IsEnabled)
            RefreshIdleForegroundBadge();
    }

    partial void OnFilterPercussionChannelChanged(bool value)
    {
        if (_suppressSettingsSync) return;
        _settings.FilterPercussionChannel = value;
        _settingsStore.Save(_settings);
        ReloadNotes();
    }

    partial void OnLeadMsChanged(int value)
    {
        if (_suppressSettingsSync) return;
        var clamped = SettingsStore.ClampInt(value, 0, 200);
        _settings.LeadMs = clamped;
        if (clamped != value)
        {
            AppendLog($"修饰键提前允许范围 0~200 ms，已按 {clamped} 生效。");
            SetSilently(() => LeadMs = clamped);
        }
        SyncTimingTierBadge();
        ApplySettings(true);
    }

    partial void OnMinHoldMsChanged(int value)
    {
        if (_suppressSettingsSync) return;
        var clamped = SettingsStore.ClampInt(value, 5, 1000);
        _settings.MinHoldMs = clamped;
        if (clamped != value)
        {
            AppendLog($"最短按住允许范围 5~1000 ms，已按 {clamped} 生效。");
            SetSilently(() => MinHoldMs = clamped);
        }
        SyncTimingTierBadge();
        ApplySettings(true);
    }

    partial void OnGapMsChanged(int value)
    {
        if (_suppressSettingsSync) return;
        var clamped = SettingsStore.ClampInt(value, 5, 200);
        _settings.GapMs = clamped;
        if (clamped != value)
        {
            AppendLog($"事件间隔允许范围 5~200 ms，已按 {clamped} 生效。");
            SetSilently(() => GapMs = clamped);
        }
        SyncTimingTierBadge();
        ApplySettings(true);
    }

    partial void OnCountdownSecondsChanged(int value)
    {
        if (_suppressSettingsSync) return;
        var clamped = SettingsStore.ClampInt(value, 0, 30);
        _settings.CountdownSeconds = clamped;
        if (clamped != value)
        {
            AppendLog($"开头倒计时允许范围 0~30 秒，已按 {clamped} 生效。");
            SetSilently(() => CountdownSeconds = clamped);
        }
        ApplySettings(true);
    }

    partial void OnSpeedChanged(double value)
    {
        if (_suppressSettingsSync) return;
        var clamped = SettingsStore.ClampDouble(value, 0.25, 2.5, 1.0);
        var wasPreview = PreviewActive;
        var previewSongMs = wasPreview ? CurrentPreviewSongMs() : 0.0;

        _settings.Speed = clamped;
        SpeedText = clamped.ToString("0.00", CultureInfo.InvariantCulture) + "x";
        if (Math.Abs(clamped - value) > 1e-6 || !double.IsFinite(value))
            SetSilently(() => Speed = clamped);

        ApplySettings(true, stopPreview: false);

        if (wasPreview && PreviewActive)
        {
            // 防抖重启试听，拖动滑条不卡顿
            _previewRestartSongMs = previewSongMs;
            _previewRestartPending = true;
            _speedDebounceTimer.Stop();
            _speedDebounceTimer.Start();
        }
    }

    partial void OnSelectedChordModeIndexChanged(int value)
    {
        if (_suppressSettingsSync) return;
        _settings.Chord = value switch
        {
            1 => ChordMode.Lowest,
            2 => ChordMode.Middle,
            3 => ChordMode.Defer,
            _ => ChordMode.Highest
        };
        ApplySettings(true);
    }

    partial void OnSelectedTimingTierIndexChanged(int value)
    {
        if (_suppressSettingsSync || value < 0 || value > 2) return;
        var tier = (TimingTier)value;
        _settings.Tier = tier;
        TimingTiers.Apply(tier, _settings);

        SetSilently(() =>
        {
            LeadMs = _settings.LeadMs;
            MinHoldMs = _settings.MinHoldMs;
            GapMs = _settings.GapMs;
        });

        ApplySettings(true);
        AppendLog($"输入兼容档位：{TimingTiers.Label(tier)} → 提前 {_settings.LeadMs}ms / 间隔 {_settings.GapMs}ms / 最短按住 {_settings.MinHoldMs}ms");
    }

    partial void OnSelectedPreviewEngineIndexChanged(int value)
    {
        if (_suppressSettingsSync) return;
        var engine = value == 1 ? PreviewAudioEngine.SystemMidi : PreviewAudioEngine.BuiltInSynth;
        if (engine == _settings.PreviewEngine)
            return;

        if (PreviewActive)
            StopPreview("切换试听音源，已停止试听。");

        _settings.PreviewEngine = engine;
        _settingsStore.Save(_settings);

        try { _preview.Dispose(); } catch { }
        _preview = _previewFactory(engine);
        _preview.Finished += () => RunOnUi(OnPreviewFinished);
        AppendLog($"已切换试听音源：{_preview.Name}");
    }

    partial void OnSelectedMidiInputChanged(string value)
    {
        if (_midiInputDevice != null)
        {
            try
            {
                _midiInputDevice.EventReceived -= OnDeviceMidiEvent;
                _midiInputDevice.Dispose();
            }
            catch { }
            _midiInputDevice = null;
            _player.LiveAllNotesOff();
        }

        if (string.IsNullOrEmpty(value) || value == NoMidiDeviceLabel || !OperatingSystem.IsWindows())
            return;

        try
        {
            _midiInputDevice = InputDevice.GetByName(value);
            _midiInputDevice.EventReceived += OnDeviceMidiEvent;
            _midiInputDevice.StartEventsListening();
            AppendLog($"MIDI 设备已连接：{value}（实时演奏受前台保护约束）");
        }
        catch (Exception ex)
        {
            AppendLog("打开 MIDI 设备失败：" + ex.Message);
        }
    }

    partial void OnTestPanelVisibleChanged(bool value)
    {
        if (value)
        {
            _lastKeyTestText = "";
            _keyTestTimer.Start();
            AppendLog("键位自测已开启：直接按键/鼠标即可查看对应口琴音。");
        }
        else
        {
            _keyTestTimer.Stop();
            ActiveKey = null;
            ActiveModifiers = HarmonicaModifier.None;
        }
    }

    #endregion

    #region 滑条拖拽交互（BUG-15, BUG-21 修复）

    public void BeginSliderDrag() => _isUserDraggingSlider = true;

    public void EndSliderDrag(double valueSeconds)
    {
        if (!_isUserDraggingSlider)
            return;
        _isUserDraggingSlider = false;
        SeekToSeconds(valueSeconds);
    }

    public void SeekToWallMs(double wallMs)
    {
        if (_loadedSong == null)
            return;

        if (PreviewActive)
        {
            SeekToSeconds(wallMs / 1000.0);
            return;
        }

        var songMs = HarmonicaScheduler.InterpolateSongMs(
            _player.GetScheduleSnapshot(), wallMs, _settings.Speed, _loadedSong.DurationMs);
        SeekToSeconds(songMs / 1000.0);
    }

    public void SeekToSeconds(double seconds)
    {
        if (_loadedSong == null)
            return;

        var ms = Math.Max(0, seconds * 1000.0);
        if (PreviewActive)
        {
            // BUG-15 修复：试听模式下进度条单位统一为排程物理毫秒
            var clamped = Math.Clamp(ms, 0, Math.Max(0, _player.Stats.ScheduleEndMs));
            _preview.Seek(clamped);
            SongSlider = clamped / 1000.0;
            CurrentTime = HarmonicaScheduler.FormatTime(clamped);
            TimelinePlayheadMs = clamped;
            return;
        }

        var songClamped = Math.Clamp(ms, 0, _loadedSong.DurationMs);
        _player.Seek(songClamped);
        SongSlider = songClamped / 1000.0;
        CurrentTime = HarmonicaScheduler.FormatTime(songClamped);
        TimelinePlayheadMs = _player.TryWallAt(songClamped, out var w) ? w : 0;
    }

    #endregion

    #region 命令

    public async Task LoadFileAsync(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return;

        try
        {
            Stop();
            IsLoading = true;
            StatusText = "正在解析 MIDI…";

            var song = await Task.Run(() => SongLibrary.LoadSong(path)).ConfigureAwait(true);
            ApplyLoadedSong(song);
        }
        catch (Exception ex)
        {
            AppendLog("载入失败：" + ex.Message);
            StatusText = "载入失败：" + ex.Message;
        }
        finally
        {
            IsLoading = false;
        }
    }

    public void LoadFileSync(string path)
    {
        Stop();
        var song = SongLibrary.LoadSong(path);
        ApplyLoadedSong(song);
    }

    private void ApplyLoadedSong(LoadedSong song)
    {
        _loadedSong = song;
        SongName = song.Title;
        _settingsStore.LastMidiFolder = Path.GetDirectoryName(song.FilePath) ?? "";
        _settings.AddRecentFile(song.FilePath);
        _settingsStore.Save(_settings);

        RecentFiles.Clear();
        foreach (var f in _settings.RecentFiles)
            RecentFiles.Add(f);

        _suppressTrackReload = true;
        MidiTracks.Clear();
        foreach (var track in song.Tracks)
        {
            var isChecked = track.Index == song.RecommendedTrackIndex;
            MidiTracks.Add(new MidiTrackItem(track, isChecked, OnTrackCheckedChanged));
        }
        _suppressTrackReload = false;

        AppendLog($"已载入 {Path.GetFileName(song.FilePath)}：{song.Tracks.Count} 个音轨，时长 {HarmonicaScheduler.FormatTime(song.DurationMs)}，BPM≈{song.InitialBpm:0.#}，推荐音轨 {song.RecommendedTrackIndex}。");
        ReloadNotes();
    }

    private void OnTrackCheckedChanged()
    {
        if (_suppressTrackReload)
            return;

        Stop();
        ReloadNotes();
    }

    public void ReloadNotes()
    {
        if (_loadedSong == null)
            return;

        var selected = MidiTracks.Where(t => t.IsChecked).Select(t => t.Info.Index).ToList();
        if (selected.Count == 0)
        {
            _currentNotes = new List<TimedNote>();
            _player.SetSong(_currentNotes, 0);
            RefreshTimelineAndStats();
            AppendLog("没有勾选任何音轨，已清空排程。");
            return;
        }

        if (PreviewActive)
            StopPreview("曲目已改变，试听已停止。");

        _currentNotes = SongLibrary.ExtractNotes(_loadedSong, selected, _settings.FilterPercussionChannel);
        _player.SetSong(_currentNotes, _loadedSong.DurationMs);
        RefreshTimelineAndStats();
        AppendLog($"已选择 {selected.Count} 个音轨，{_currentNotes.Count} 个音符。{_player.Stats}");
    }

    [RelayCommand]
    public void PlayPause()
    {
        if (_loadedSong == null)
        {
            AppendLog("请先打开一个 MIDI 文件。");
            return;
        }

        if (PreviewActive)
            StopPreview("试听已停止（开始正式演奏）。");
        else if (_auditionActive)
        {
            _preview.Stop();
            _auditionActive = false;
        }

        if (_player.IsActive)
        {
            if (_player.IsPlaying)
            {
                _player.Pause();
                StatusText = "已暂停";
                UpdateTransportButtons();
            }
            else
            {
                _player.Resume();
                StatusText = "演奏中";
                UpdateTransportButtons();
                EnsureUiTimerRunning();
            }
            return;
        }

        if (_countdownTimer.IsEnabled)
        {
            _countdownTimer.Stop();
            StatusText = "已取消倒计时";
            UpdateTransportButtons();
            UpdateUiTimerState();
            return;
        }

        // BUG-19(5) 修复：只要设置了倒计时且当前未在前台，无论是否开启前台保护均执行倒计时
        var needCountdown = _settings.CountdownSeconds > 0 &&
                            (!_settings.FocusGuard || !_focusGuard.IsForeground(_settings.FocusKeyword));
        if (needCountdown)
        {
            _countdownRemaining = _settings.CountdownSeconds;
            StatusText = $"倒计时 {_countdownRemaining} 秒（请切到游戏并打开口琴）";
            AppendLog(StatusText);
            _countdownTimer.Start();
            UpdateTransportButtons();
            return;
        }

        StartPlayback();
    }

    [RelayCommand]
    public void Stop()
    {
        _countdownTimer.Stop();
        _speedDebounceTimer.Stop();
        _previewRestartPending = false;

        if (PreviewActive)
            StopPreview("已停止试听。");
        else if (_auditionActive)
        {
            _preview.Stop();
            _auditionActive = false;
        }

        _player.Stop();
        StatusText = "已停止（按键已全部松开）";
        SongSlider = 0;
        CurrentTime = "0:00";
        TimelinePlayheadMs = 0;
        ActiveKey = null;
        ActiveModifiers = HarmonicaModifier.None;
        UpdateTotalTime();
        UpdateTransportButtons();
        UpdateUiTimerState();
        RefreshIdleForegroundBadge();
    }

    [RelayCommand]
    public void Rewind()
    {
        if (_loadedSong == null)
            return;
        SeekToSeconds(0);
    }

    [RelayCommand]
    public void StepBack()
    {
        if (_loadedSong == null)
            return;
        var currentMs = PreviewActive ? _preview.PositionMs : _player.PositionMs;
        SeekToSeconds(Math.Max(0, currentMs - 5000.0) / 1000.0);
    }

    [RelayCommand]
    public void StepForward()
    {
        if (_loadedSong == null)
            return;
        var currentMs = PreviewActive ? _preview.PositionMs : _player.PositionMs;
        SeekToSeconds((currentMs + 5000.0) / 1000.0);
    }

    [RelayCommand]
    public void PreviewToggle()
    {
        if (_loadedSong == null)
        {
            AppendLog("请先打开一个 MIDI 文件。");
            return;
        }

        if (!_preview.IsAvailable)
        {
            AppendLog("无法试听：" + _preview.UnavailableReason);
            return;
        }

        if (PreviewActive)
        {
            StopPreview("已停止试听。");
            return;
        }

        if (_auditionActive)
        {
            _preview.Stop();
            _auditionActive = false;
        }

        if (_player.IsActive)
        {
            _player.Stop();
            UpdateTransportButtons();
        }

        var notes = _player.BuildPreviewNotes();
        if (notes.Count == 0)
        {
            AppendLog("没有可演奏的音符，无法试听。");
            return;
        }

        var durationMs = _player.Stats.ScheduleEndMs;
        MaximumTime = Math.Max(0.1, durationMs / 1000.0);
        TotalTime = HarmonicaScheduler.FormatTime(durationMs);
        SongSlider = 0;
        CurrentTime = "0:00";

        _preview.Play(notes, 0);
        PreviewActive = true;
        PreviewButtonText = "停止试听";
        StatusText = $"试听中（{_preview.Name}，只出声不发送按键）";
        EnsureUiTimerRunning();
        AppendLog($"试听开始：{notes.Count} 个音，时长 {HarmonicaScheduler.FormatTime(durationMs)}。");
    }

    [RelayCommand]
    public void AutoTranspose()
    {
        if (_loadedSong == null || _currentNotes.Count == 0)
        {
            AppendLog("请先打开一个 MIDI 文件。");
            return;
        }

        var best = HarmonicaScheduler.SuggestTranspose(_currentNotes, _settings,
            HarmonicaOptimizer.TransposeStrategy.Conservative, out var beforeOor);
        _settings.Transpose = best;
        SetSilently(() => Transpose = best);
        ApplySettings(true);

        AppendLog($"自动移调：{(best > 0 ? "+" : "")}{best} 半音（原超音域/需折叠音：{beforeOor}）。{_player.Stats}");
    }

    [RelayCommand]
    public void SetQuickSpeed(string speedStr)
    {
        if (double.TryParse(speedStr, NumberStyles.Float, CultureInfo.InvariantCulture, out var s))
            Speed = s;
    }

    [RelayCommand]
    public void RefreshDevices()
    {
        var previous = SelectedMidiInput;
        MidiInputNames.Clear();
        MidiInputNames.Add(NoMidiDeviceLabel);

        if (OperatingSystem.IsWindows())
        {
            try
            {
                foreach (var dev in InputDevice.GetAll())
                    MidiInputNames.Add(dev.Name);
            }
            catch (Exception ex)
            {
                AppendLog("枚举 MIDI 设备失败：" + ex.Message);
            }
        }

        SelectedMidiInput = MidiInputNames.Contains(previous) ? previous : NoMidiDeviceLabel;
    }

    [RelayCommand]
    public void ApplyHotkeys()
    {
        _settings.HotkeyPlayPause = HotkeyPlayPause.Trim();
        _settings.HotkeyStop = HotkeyStop.Trim();
        _settings.HotkeyRewind = HotkeyRewind.Trim();
        _settingsStore.Save(_settings);
        RegisterHotkeys();
    }

    [RelayCommand]
    public void ToggleTheme()
    {
        _settings.ThemeMode = _settings.ThemeMode == AppThemeMode.Dark ? AppThemeMode.Light : AppThemeMode.Dark;
        ThemeButtonText = _settings.ThemeMode == AppThemeMode.Dark ? "浅色" : "深色";
        _settingsStore.Save(_settings);
        ThemeChanged?.Invoke(_settings.ThemeMode);
    }

    [RelayCommand]
    public void ClearLog()
    {
        _logLines.Clear();
        LogText = "";
    }

    public void ExportCsvTo(string filePath)
    {
        _player.ExportCsv(filePath);
        AppendLog("按键表已导出：" + filePath);
    }

    public void ExportPreviewMidiTo(string filePath)
    {
        var previewNotes = _player.BuildPreviewNotes();
        var midi = Cli.SelfTestRunner.BuildStandardPreviewMidi(previewNotes);
        if (File.Exists(filePath))
            File.Delete(filePath);
        midi.Write(filePath);
        AppendLog("试听 MIDI 已导出：" + filePath);
    }

    public void AuditionKey(HarmonicaKey key, HarmonicaModifier modifiers)
    {
        if (!_preview.IsAvailable || PreviewActive || _player.IsActive)
            return;

        var offset = HarmonicaKeyMap.GetOffset(key, modifiers);
        var midiNote = Math.Clamp(_settings.BaseNote + offset, 0, 127);
        _auditionActive = true;
        _preview.Play(new[] { new TimedNote(0, 260, midiNote, 0) }, 0);
        ActiveKey = key;
        ActiveModifiers = modifiers;
        LastNoteText = $"试吹：{HarmonicaKeyMap.KeyLabel(key)} + {HarmonicaKeyMap.ModifierLabel(modifiers)} = {HarmonicaKeyMap.SolfegeName(offset)}（MIDI {midiNote}）";
    }

    private void OnPreviewFinished()
    {
        if (PreviewActive)
        {
            StopPreview("试听结束。");
            return;
        }

        if (_auditionActive)
        {
            _auditionActive = false;
            if (!_player.IsActive && !TestPanelVisible)
            {
                ActiveKey = null;
                ActiveModifiers = HarmonicaModifier.None;
            }
        }
    }

    #endregion

    #region 内部逻辑

    private void StartPlayback()
    {
        if (PreviewActive)
            StopPreview("试听已停止（开始正式演奏）。");

        // BUG-19(6) 修复：仅当 Play() 真正成功时才切换为「演奏中」
        if (!_player.Play())
        {
            StatusText = "没有可演奏的音符";
            UpdateTransportButtons();
            return;
        }

        StatusText = "演奏中";
        UpdateTransportButtons();
        EnsureUiTimerRunning();
    }

    private void CountdownTick()
    {
        _countdownRemaining--;
        if (_countdownRemaining > 0)
        {
            StatusText = $"倒计时 {_countdownRemaining} 秒（请切到游戏并打开口琴）";
            return;
        }

        _countdownTimer.Stop();
        StartPlayback();
    }

    private void StopPreview(string message)
    {
        _speedDebounceTimer.Stop();
        _previewRestartPending = false;
        _preview.Stop();
        PreviewActive = false;
        PreviewButtonText = "试听";
        SongSlider = 0;
        CurrentTime = "0:00";
        LastNoteText = "";
        ActiveKey = null;
        ActiveModifiers = HarmonicaModifier.None;
        TimelinePlayheadMs = 0;
        UpdateTotalTime();
        UpdateUiTimerState();

        if (!string.IsNullOrEmpty(message))
        {
            StatusText = message;
            AppendLog(message);
        }
    }

    private double CurrentPreviewSongMs()
        => _player.TryDescribeAt(_preview.PositionMs, out var songMs, out _) ? songMs : 0.0;

    private void OnSpeedDebounceElapsed()
    {
        _speedDebounceTimer.Stop();
        if (!_previewRestartPending || !PreviewActive)
            return;

        _previewRestartPending = false;
        var wallMs = _player.TryWallAt(_previewRestartSongMs, out var w) ? w : 0;
        var notes = _player.BuildPreviewNotes();
        var durationMs = _player.Stats.ScheduleEndMs;

        MaximumTime = Math.Max(0.1, durationMs / 1000.0);
        TotalTime = HarmonicaScheduler.FormatTime(durationMs);
        TimelineNotes = notes;
        TimelineDurationMs = Math.Max(1.0, durationMs);
        _preview.Play(notes, wallMs);
    }

    private void OnSongFinished()
    {
        StatusText = "播放结束";
        SongSlider = 0;
        CurrentTime = "0:00";
        TimelinePlayheadMs = 0;
        ActiveKey = null;
        ActiveModifiers = HarmonicaModifier.None;
        StatsText = _player.Stats.ToString();
        UpdateTransportButtons();
        UpdateUiTimerState();
        RefreshIdleForegroundBadge();
    }

    private void RefreshIdleForegroundBadge()
    {
        IsGameForeground = false;
        ForegroundBadge = _settings.FocusGuard
            ? $"前台保护：{_settings.FocusKeyword}"
            : "前台保护：已关闭";
    }

    private void UpdateUiTick()
    {
        var fg = _focusGuard.ForegroundProcessName();
        IsGameForeground = _settings.FocusGuard && !string.IsNullOrEmpty(_settings.FocusKeyword)
            && fg.Contains(_settings.FocusKeyword, StringComparison.OrdinalIgnoreCase);
        ForegroundBadge = string.IsNullOrEmpty(fg) ? "无前台信息" : (IsGameForeground ? $"游戏在前台：{fg}" : $"当前前台：{fg}");

        if (PreviewActive)
        {
            var posMs = _preview.PositionMs;
            if (!_isUserDraggingSlider)
            {
                SongSlider = posMs / 1000.0;
                CurrentTime = HarmonicaScheduler.FormatTime(posMs);
            }
            TimelinePlayheadMs = posMs;

            if (_player.TryDescribeAt(posMs, out _, out var pNote, out var pKey, out var pMod))
            {
                LastNoteText = pNote;
                ActiveKey = pKey;
                ActiveModifiers = pMod;
            }
            return;
        }

        var snap = _player.GetSnapshot();
        if (!_isUserDraggingSlider)
        {
            SongSlider = snap.PositionMs / 1000.0;
            CurrentTime = HarmonicaScheduler.FormatTime(snap.PositionMs);
        }
        TimelinePlayheadMs = snap.WallPositionMs;
        LastNoteText = snap.LastNoteText;
        ActiveKey = snap.ActiveKey;
        ActiveModifiers = snap.ActiveModifiers;

        if (!_countdownTimer.IsEnabled && snap.IsActive)
        {
            StatusText = snap.IsWaitingForFocus
                ? "等待游戏窗口…（切回游戏后自动继续）"
                : (snap.IsPlaying ? "演奏中" : "已暂停");
            UpdateTransportButtons();
        }
        else if (!snap.IsActive && !PreviewActive && !_countdownTimer.IsEnabled && !TestPanelVisible)
        {
            _uiTimer.Stop();
        }
    }

    private void PollKeyTest()
    {
        var mods = _input.ObservePhysicalModifiers(_settings.InvertOctaveButtons);
        var held = new List<HarmonicaKey>(2);
        foreach (var key in HarmonicaKeyMap.Keys)
        {
            if (_input.IsPhysicalKeyDown(key))
                held.Add(key);
        }

        ActiveModifiers = mods;
        ActiveKey = held.Count > 0 ? held[^1] : null;

        var text = FormatKeyTest(mods, held);
        if (text != _lastKeyTestText)
        {
            _lastKeyTestText = text;
            TestText = text;
        }
    }

    private static string FormatKeyTest(HarmonicaModifier mods, List<HarmonicaKey> held)
    {
        if (mods == HarmonicaModifier.None && held.Count == 0)
            return "按住：（无）";

        var modText = HarmonicaKeyMap.ModifierLabel(mods);
        if (held.Count == 0)
            return $"按住：{modText} | 未按音位键";

        var keyLabels = string.Join(" ", held.Select(HarmonicaKeyMap.KeyLabel));
        if (held.Count == 1)
        {
            var offset = HarmonicaKeyMap.GetOffset(held[0], mods);
            return $"按住：{modText} | 音位键 {keyLabels} → {HarmonicaKeyMap.SolfegeName(offset)}（偏移 {offset}）";
        }

        return $"按住：{modText} | 音位键 {keyLabels} → 多个音位键同时按下（通常只认后按的）";
    }

    private void OnDeviceMidiEvent(object? sender, MidiEventReceivedEventArgs e)
    {
        if (e.Event is NoteOnEvent noteOn)
        {
            // BUG-14 修复：NoteOn 且 Velocity == 0 视为 NoteOff
            if (noteOn.Velocity > 0)
                _player.LiveNoteOn((int)noteOn.NoteNumber);
            else
                _player.LiveNoteOff((int)noteOn.NoteNumber);
            return;
        }

        if (e.Event is NoteOffEvent noteOff)
            _player.LiveNoteOff((int)noteOff.NoteNumber);
    }

    private void ApplySettings(bool save, bool stopPreview = true)
    {
        SettingsStore.Clamp(_settings);
        _player.UpdateSettings(_settings); // BUG-07 修复：单锁原子一次重排

        if (PreviewActive && stopPreview)
            StopPreview("设置已改变，试听已停止。");

        if (save)
            _settingsStore.Save(_settings);

        RefreshTimelineAndStats();
    }

    private void RefreshTimelineAndStats()
    {
        var stats = _player.Stats;
        StatsText = stats.ToString();
        TimelineNotes = _player.BuildPreviewNotes();
        TimelineDurationMs = Math.Max(1.0, stats.ScheduleEndMs);
        UpdateTotalTime();
    }

    private void UpdateTotalTime()
    {
        if (_loadedSong == null)
        {
            MaximumTime = 1.0;
            TotalTime = "0:00";
            return;
        }

        if (PreviewActive)
        {
            var wallMs = _player.Stats.ScheduleEndMs;
            MaximumTime = Math.Max(0.1, wallMs / 1000.0);
            TotalTime = HarmonicaScheduler.FormatTime(wallMs);
        }
        else
        {
            var songMs = _loadedSong.DurationMs;
            MaximumTime = Math.Max(0.1, songMs / 1000.0);
            TotalTime = HarmonicaScheduler.FormatTime(songMs);
        }
    }

    private void UpdateTransportButtons()
    {
        if (_countdownTimer.IsEnabled)
        {
            PlayPauseText = "取消";
            PlayPauseIcon = "✕";
        }
        else if (_player.IsPlaying)
        {
            PlayPauseText = "暂停";
            PlayPauseIcon = "⏸";
        }
        else if (_player.IsPaused)
        {
            PlayPauseText = "继续";
            PlayPauseIcon = "▶";
        }
        else
        {
            PlayPauseText = "播放";
            PlayPauseIcon = "▶";
        }
    }

    private void SyncTimingTierBadge()
    {
        var detected = TimingTiers.Detect(_settings.LeadMs, _settings.GapMs, _settings.MinHoldMs);
        SetSilently(() => SelectedTimingTierIndex = detected.HasValue ? (int)detected.Value : 3);
    }

    private void SyncFieldsFromSettings()
    {
        SetSilently(() =>
        {
            BaseNote = _settings.BaseNote;
            Transpose = _settings.Transpose;
            ChordWindowMs = _settings.ChordWindowMs;
            FoldOctaves = _settings.FoldOctaves;
            InvertOctaveButtons = _settings.InvertOctaveButtons;
            FocusGuardEnabled = _settings.FocusGuard;
            FocusKeyword = _settings.FocusKeyword;
            FilterPercussionChannel = _settings.FilterPercussionChannel;
            LeadMs = _settings.LeadMs;
            MinHoldMs = _settings.MinHoldMs;
            GapMs = _settings.GapMs;
            Speed = _settings.Speed;
            SpeedText = _settings.Speed.ToString("0.00", CultureInfo.InvariantCulture) + "x";
            CountdownSeconds = _settings.CountdownSeconds;
            SelectedChordModeIndex = _settings.Chord switch
            {
                ChordMode.Lowest => 1,
                ChordMode.Middle => 2,
                ChordMode.Defer => 3,
                _ => 0
            };
            var detected = TimingTiers.Detect(_settings.LeadMs, _settings.GapMs, _settings.MinHoldMs);
            SelectedTimingTierIndex = detected.HasValue ? (int)detected.Value : 3;
            SelectedPreviewEngineIndex = _settings.PreviewEngine == PreviewAudioEngine.SystemMidi ? 1 : 0;
            ThemeButtonText = _settings.ThemeMode == AppThemeMode.Dark ? "浅色" : "深色";
            HotkeyPlayPause = _settings.HotkeyPlayPause;
            HotkeyStop = _settings.HotkeyStop;
            HotkeyRewind = _settings.HotkeyRewind;
        });
    }

    private void RegisterHotkeys()
    {
        var results = _hotkeyManager.RegisterAll(
            _settings.HotkeyPlayPause, () => RunOnUi(PlayPause),
            _settings.HotkeyStop, () =>
            {
                // F7 紧急停止：立即同步释放所有按键，再刷新 UI
                _player.EmergencyStop();
                RunOnUi(Stop);
            },
            _settings.HotkeyRewind, () => RunOnUi(Rewind));

        HotkeyStatusItems.Clear();
        foreach (var r in results)
        {
            HotkeyStatusItems.Add(r.Success ? $"✓ {r.Id}: {r.Message}" : $"✗ {r.Id}: {r.Message}");
            if (!r.Success)
                AppendLog(r.Message);
        }
    }

    private void SetSilently(Action action)
    {
        _suppressSettingsSync = true;
        try { action(); }
        finally { _suppressSettingsSync = false; }
    }

    private void EnsureUiTimerRunning()
    {
        if (!_uiTimer.IsEnabled)
            _uiTimer.Start();
    }

    private void UpdateUiTimerState()
    {
        if (!_player.IsActive && !PreviewActive && !_countdownTimer.IsEnabled && !TestPanelVisible)
            _uiTimer.Stop();
    }

    public void AppendLog(string message)
    {
        var line = $"{DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture)}  {message}";
        _logLines.Add(line);
        if (_logLines.Count > MaxLogLines)
            _logLines.RemoveRange(0, _logLines.Count - MaxLogLines);

        var sb = new StringBuilder(_logLines.Count * 40);
        foreach (var item in _logLines)
            sb.AppendLine(item);
        LogText = sb.ToString();

        _logger.Log(message);
    }

    private static void RunOnUi(Action action)
    {
        if (Dispatcher.UIThread.CheckAccess())
            action();
        else
            Dispatcher.UIThread.Post(action);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        _uiTimer.Stop();
        _countdownTimer.Stop();
        _keyTestTimer.Stop();
        _speedDebounceTimer.Stop();

        _hotkeyManager.Dispose();
        try { _preview.Dispose(); } catch { }
        _player.Dispose();

        if (_midiInputDevice != null)
        {
            try
            {
                _midiInputDevice.EventReceived -= OnDeviceMidiEvent;
                _midiInputDevice.Dispose();
            }
            catch { }
            _midiInputDevice = null;
        }

        _input.ReleaseAll();
        _settingsStore.Save(_settings);
        _logger.Dispose();
    }

    #endregion
}
