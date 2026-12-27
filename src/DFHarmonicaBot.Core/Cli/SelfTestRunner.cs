using System.Globalization;
using System.Text;
using DFHarmonicaBot.Harmonica;
using DFHarmonicaBot.Input;
using DFHarmonicaBot.Midi;
using DFHarmonicaBot.Services;
using Melanchall.DryWetMidi.Core;

namespace DFHarmonicaBot.Cli;

/// <summary>
/// 命令行自测与交叉验证入口：--keys / --selftest / --dryrun / --loopback / --mapnotes / --previewtest / --previewfile。
/// 修复 BUG-23：准确区分布尔标志与带值选项、修正 pitch_effective、修复 Left 鼠标哨兵误判。
/// </summary>
public sealed class SelfTestRunner
{
    private static readonly HashSet<string> ValueOptions = new(StringComparer.OrdinalIgnoreCase)
    {
        "--out", "--csv", "--midi", "--speed", "--transpose", "--base", "--chord"
    };

    private readonly StringBuilder _output = new();
    private int _failures;

    public static bool IsCommandLineCommand(string command) => command switch
    {
        "keys" or "selftest" or "dryrun" or "loopback" or "mapnotes" or "previewfile" or "previewtest" => true,
        _ => false
    };

    public static int Run(
        string command,
        string[] args,
        IInputBackend inputBackend,
        IFocusGuard focusGuard,
        Func<MidiFile, string, int>? previewFileWriter = null,
        Func<Action<string>, int>? previewTester = null)
    {
        var runner = new SelfTestRunner();
        return runner.Execute(command, args, inputBackend, focusGuard, previewFileWriter, previewTester);
    }

    private int Execute(
        string command,
        string[] args,
        IInputBackend inputBackend,
        IFocusGuard focusGuard,
        Func<MidiFile, string, int>? previewFileWriter,
        Func<Action<string>, int>? previewTester)
    {
        var exitCode = 0;

        try
        {
            switch (command)
            {
                case "keys":
                    DumpKeyTable();
                    break;
                case "selftest":
                    exitCode = RunSelfTest();
                    break;
                case "dryrun":
                    exitCode = RunDryRun(args, inputBackend);
                    break;
                case "loopback":
                    exitCode = RunLoopback(inputBackend, focusGuard);
                    break;
                case "mapnotes":
                    exitCode = RunMapNotes(args);
                    break;
                case "previewfile":
                    exitCode = RunPreviewFile(args, inputBackend, previewFileWriter);
                    break;
                case "previewtest":
                    exitCode = previewTester != null
                        ? previewTester(WriteLine)
                        : FailWith("当前环境不支持系统 MIDI 试听设备自测。", 2);
                    break;
                default:
                    WriteLine("未知命令：" + command);
                    exitCode = 2;
                    break;
            }
        }
        catch (Exception ex)
        {
            WriteLine("异常：" + ex);
            exitCode = 3;
        }

        var path = GetOption(args, "--out");
        if (string.IsNullOrEmpty(path))
            path = Path.Combine(Path.GetTempPath(), $"dfhb-{command}.txt");

        try
        {
            File.WriteAllText(path, _output.ToString(), new UTF8Encoding(true));
        }
        catch
        {
            // 写报告失败只输出控制台
        }

        Console.Out.Write(_output.ToString());
        Console.Out.WriteLine("报告已写入：" + path);
        Console.Out.Flush();
        return exitCode;
    }

    private int FailWith(string msg, int code)
    {
        WriteLine(msg);
        return code;
    }

    private void DumpKeyTable()
    {
        WriteLine("《三角洲行动》口琴键位表（基准音 = 中音 do，可演奏 38 个半音）");
        WriteLine("音位键：Z X C V B N M ,  修饰键：左键=降八度，右键=升八度，中键=升半音");
        WriteLine("");
        WriteLine("偏移  唱名      按键");
        WriteLine(HarmonicaKeyMap.DescribeAllPositions());
    }

    private int RunSelfTest()
    {
        WriteLine("=== 键位映射自测 ===");
        var missing = new List<int>();
        for (var offset = HarmonicaKeyMap.MinOffset; offset <= HarmonicaKeyMap.MaxOffset; offset++)
        {
            if (!HarmonicaKeyMap.TryResolve(offset, HarmonicaModifier.None, out _))
                missing.Add(offset);
        }
        Check(missing.Count == 0, $"低音 do 到 高高音 #do 全部 {HarmonicaKeyMap.SemitoneCount} 个半音可演奏", string.Join(",", missing));

        Check(HarmonicaKeyMap.TryResolve(5, HarmonicaModifier.None, out var p5) && p5.Key == HarmonicaKey.V && p5.Modifiers == HarmonicaModifier.None,
            "偏移 5 优先用 V（无修饰）", p5.ToString());
        Check(HarmonicaKeyMap.TryResolve(25, HarmonicaModifier.None, out var p25) && p25.Key == HarmonicaKey.Comma && p25.Modifiers == (HarmonicaModifier.High | HarmonicaModifier.Sharp),
            "偏移 25 需要右键+中键+逗号", p25.ToString());
        Check(HarmonicaKeyMap.SolfegeName(-12) == "低音do" && HarmonicaKeyMap.SolfegeName(25) == "#do''",
            "唱名格式正确", $"{HarmonicaKeyMap.SolfegeName(-12)} / {HarmonicaKeyMap.SolfegeName(25)}");

        var leftButtons = HarmonicaKeyMap.GetMouseButtons(HarmonicaModifier.Low, false);
        Check(leftButtons.Length == 1 && leftButtons[0] == MouseButton.Left, "默认：左键 = 降八度", string.Join(",", leftButtons));
        var invButtons = HarmonicaKeyMap.GetMouseButtons(HarmonicaModifier.High, true);
        Check(invButtons.Length == 1 && invButtons[0] == MouseButton.Left, "反转后：左键 = 升八度", string.Join(",", invButtons));

        WriteLine("");
        WriteLine("=== 排程与无冲突自测 ===");
        var settings = new PlayerSettings { BaseNote = 60, LeadMs = 25, MinHoldMs = 40, GapMs = 20, Speed = 1.0 };
        var notes = new List<TimedNote>
        {
            new(0, 200, 48, 0),    // Low
            new(250, 400, 72, 0),  // High（Low -> High 修饰切换，BUG-01 回归）
            new(450, 600, 62, 0),
            new(1000, 1200, 73, 0) // High + Sharp
        };
        var schedule = HarmonicaScheduler.BuildSchedule(notes, 1300, settings, out var stats);
        Check(stats.NotesPlayed == notes.Count, "全部音符排入", stats.ToString());
        Check(schedule[0].Kind == ScheduledEventKind.MouseDown && Math.Abs(schedule[0].WallMs) < 1e-6,
            "首音修饰键在 0ms 按下（BUG-02 修复）", schedule.Count > 0 ? schedule[0].ToString() : "空");

        // 检查所有 MouseUp/KeyDown/KeyUp 严格满足无同刻修饰冲突
        var collisions = 0;
        for (var i = 1; i < schedule.Count; i++)
        {
            var prev = schedule[i - 1];
            var curr = schedule[i];
            if (prev.Kind == ScheduledEventKind.KeyUp && curr.Kind == ScheduledEventKind.MouseUp && curr.WallMs - prev.WallMs < settings.GapMs - 1e-6)
                collisions++;
            if (prev.Kind == ScheduledEventKind.MouseUp && curr.Kind == ScheduledEventKind.MouseDown && curr.WallMs - prev.WallMs < settings.GapMs - 1e-6)
                collisions++;
        }
        Check(collisions == 0, "修饰键切换严格满足 GapMs 间距（BUG-01 修复）", $"collisions={collisions}");

        // 检查每个修饰键 KeyDown 前均有 MouseDown（nullable 哨兵修复 BUG-23）
        foreach (var down in schedule.Where(e => e.Kind == ScheduledEventKind.KeyDown))
        {
            if (down.Modifiers == HarmonicaModifier.None) continue;
            var needed = HarmonicaKeyMap.GetMouseButtons(down.Modifiers, false);
            foreach (var button in needed)
            {
                ScheduledEvent? found = null;
                foreach (var ev in schedule)
                {
                    if (ev.Kind == ScheduledEventKind.MouseDown && ev.Button == button && ev.WallMs <= down.WallMs)
                        found = ev;
                }
                Check(found.HasValue, $"{button} 已在音位键之前按下", $"offset={down.Offset}");
            }
        }

        // BUG-09 默认 FoldOctaves=true 自动移调回归
        var highNotes = new List<TimedNote>
        {
            new(0, 200, 88, 0), new(300, 500, 89, 0), new(600, 800, 90, 0), new(900, 1100, 91, 0)
        };
        var suggestedFolded = HarmonicaScheduler.SuggestTranspose(highNotes, new PlayerSettings { BaseNote = 60, FoldOctaves = true });
        Check(suggestedFolded < 0, "FoldOctaves=true 时自动移调仍能将高音移回音域（BUG-09 修复）", $"best={suggestedFolded}");

        // BUG-03 暂停恢复修饰键同步回归（MIDI 74/76 需要按住右键 High 修饰键）
        var mock = new MemoryMockInput();
        using (var player = new HarmonicaPlayer(mock))
        {
            player.FocusCheck = () => true;
            player.SetSong(new List<TimedNote> { new(0, 250, 74, 0), new(350, 600, 76, 0) }, 700);
            player.UpdateSettings(new PlayerSettings { BaseNote = 60, LeadMs = 15, GapMs = 10, MinHoldMs = 30 });
            player.Play();
            Thread.Sleep(80);
            player.Pause();
            Check(!mock.IsTrackedMouseDown(MouseButton.Right), "暂停时松开鼠标右键", "");
            player.Seek(350);
            player.Resume();
            Thread.Sleep(250);
            Check(mock.ObservedHighBeforeKeyDown, "Seek+Resume 后重新按下了右键修饰键（BUG-03 修复）", "");
        }
        Check(mock.TimerBalance == 0, "高精度定时器 timeBeginPeriod/timeEndPeriod 严格配对（BUG-04 修复）", $"balance={mock.TimerBalance}");

        // BUG-18 NaN/Infinity 安全夹紧回归
        var bad = new PlayerSettings { Speed = double.NaN, ChordWindowMs = double.PositiveInfinity, MinHoldMs = 3 };
        SettingsStore.Clamp(bad);
        Check(double.IsFinite(bad.Speed) && Math.Abs(bad.Speed - 1.0) < 1e-6 &&
              double.IsFinite(bad.ChordWindowMs) && Math.Abs(bad.ChordWindowMs - 45.0) < 1e-6 &&
              bad.MinHoldMs == 5,
            "NaN/Infinity 安全夹紧与越界就近取值（BUG-18 修复）",
            $"speed={bad.Speed}, chordWin={bad.ChordWindowMs}, minHold={bad.MinHoldMs}");

        // DSP 合成器回归
        var synth = new HarmonicaReedSynthesizer();
        synth.Load(new List<TimedNote> { new(0, 200, 60, 0) });
        var pcm = new byte[4096];
        synth.RenderPcm16(pcm, 0, pcm.Length);
        var hasSignal = pcm.Any(b => b != 0);
        Check(hasSignal, "内置口琴簧片 DSP 合成器输出有效 PCM 波形", "");

        WriteLine("");
        WriteLine(_failures == 0 ? "全部通过。" : $"失败 {_failures} 项。");
        return _failures == 0 ? 0 : 1;
    }

    private int RunDryRun(string[] args, IInputBackend inputBackend)
    {
        var path = GetPositional(args, 0);
        if (string.IsNullOrEmpty(path) || !File.Exists(path))
        {
            WriteLine("用法：--dryrun <midi 文件> [--out <报告>] [--csv <导出>] [--speed 1.0] [--transpose 0] [--base 60] [--chord highest|lowest|middle|defer]");
            return 2;
        }

        var settings = new PlayerSettings
        {
            Speed = ParseDouble(GetOption(args, "--speed"), 1.0),
            Transpose = ParseInt(GetOption(args, "--transpose"), 0),
            BaseNote = ParseInt(GetOption(args, "--base"), 60)
        };

        var chord = GetOption(args, "--chord");
        if (!string.IsNullOrEmpty(chord))
        {
            if (!Enum.TryParse<ChordMode>(chord, ignoreCase: true, out var parsedChord))
                return FailWith($"无效的 --chord 值：{chord}（可选 highest|lowest|middle|defer）", 2);
            settings.Chord = parsedChord;
        }

        var song = SongLibrary.LoadSong(path);
        WriteLine("文件：" + path);
        foreach (var track in song.Tracks)
        {
            var marker = track.IsRecommended ? "★ " : "  ";
            var drum = track.IsPercussion ? "（打击乐）" : (track.HasMixedPercussionChannel ? "（含 Ch.9 鼓组）" : "");
            WriteLine($"  {marker}音轨 {track.Index}：{(string.IsNullOrEmpty(track.Name) ? "（未命名）" : track.Name)}，{track.NoteCount} 个音{drum}");
        }
        WriteLine("推荐音轨：" + song.RecommendedTrackIndex);

        var selected = song.RecommendedTrackIndex >= 0 ? new List<int> { song.RecommendedTrackIndex } : new List<int>();
        var notes = SongLibrary.ExtractNotes(song, selected, settings.FilterPercussionChannel);
        var schedule = HarmonicaScheduler.BuildSchedule(notes, song.DurationMs, settings, out var stats);

        WriteLine("");
        WriteLine($"设置：速度 {settings.Speed}，移调 {settings.Transpose}，基准音 {settings.BaseNote}，和弦 {settings.Chord}");
        WriteLine(stats.ToString());
        WriteLine("");
        WriteLine("前 24 个事件：");
        WriteLine("  wall_ms  song_ms  动作        按键");
        for (var i = 0; i < Math.Min(24, schedule.Count); i++)
        {
            var e = schedule[i];
            var desc = e.Kind is ScheduledEventKind.KeyDown or ScheduledEventKind.KeyUp
                ? $"{HarmonicaKeyMap.KeyLabel(e.Key)} {HarmonicaKeyMap.ModifierLabel(e.Modifiers)} → {HarmonicaKeyMap.SolfegeName(e.Offset)}"
                : e.Button.ToString();
            WriteLine(string.Format(CultureInfo.InvariantCulture, "  {0,7:0.0}  {1,7:0.0}  {2,-10}  {3}", e.WallMs, e.SongMs, e.Kind, desc));
        }

        var csv = GetOption(args, "--csv");
        if (!string.IsNullOrEmpty(csv))
        {
            using var player = new HarmonicaPlayer(inputBackend);
            player.UpdateSettings(settings);
            player.SetSong(notes, song.DurationMs);
            player.ExportCsv(csv);
            WriteLine("");
            WriteLine("事件表已导出：" + csv);
        }

        WriteLine("");
        WriteLine(stats.NotesPlayed > 0 ? "演练通过（未发送任何按键）。" : "没有可演奏的音符。");
        return stats.NotesPlayed > 0 ? 0 : 1;
    }

    private int RunMapNotes(string[] args)
    {
        var path = GetPositional(args, 0);
        if (string.IsNullOrEmpty(path) || !File.Exists(path))
        {
            WriteLine("用法：--mapnotes <音符表.csv> [--csv 结果.csv] [--transpose N] [--base N] [--fold] [--best] [--best-reference]");
            return 2;
        }

        var notes = new List<TimedNote>();
        foreach (var raw in File.ReadAllLines(path))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#') || line.StartsWith("pitch", StringComparison.OrdinalIgnoreCase))
                continue;

            var parts = line.Split(new[] { ',', ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0)
                continue;

            if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var pitch))
                continue;

            var start = parts.Length > 1 ? ParseDouble(parts[1], 0) : notes.Count * 100.0;
            var duration = parts.Length > 2 ? ParseDouble(parts[2], 100) : 100.0;
            notes.Add(new TimedNote(start, start + Math.Max(duration, 1), pitch, 0));
        }

        var settings = new PlayerSettings
        {
            BaseNote = ParseInt(GetOption(args, "--base"), 60),
            Transpose = ParseInt(GetOption(args, "--transpose"), 0),
            FoldOctaves = HasFlag(args, "--fold"),
            Chord = ChordMode.Highest
        };

        var sorted = new List<TimedNote>(notes);
        sorted.Sort(static (a, b) =>
        {
            var byStart = a.StartMs.CompareTo(b.StartMs);
            return byStart != 0 ? byStart : b.NoteNumber.CompareTo(a.NoteNumber);
        });

        var collapsed = HarmonicaScheduler.CollapseToMonophonic(sorted, settings.Chord, settings.ChordWindowMs, out var chordDropped);
        var kept = new List<TimedNote>(collapsed.Count);
        var offsets = new List<int>(collapsed.Count);
        var dropped = 0;

        foreach (var note in collapsed)
        {
            var offset = note.NoteNumber + settings.Transpose - settings.BaseNote;
            if (offset < HarmonicaKeyMap.MinOffset || offset > HarmonicaKeyMap.MaxOffset)
            {
                if (!settings.FoldOctaves)
                {
                    dropped++;
                    continue;
                }

                while (offset < HarmonicaKeyMap.MinOffset) offset += 12;
                while (offset > HarmonicaKeyMap.MaxOffset) offset -= 12;
            }

            kept.Add(note);
            offsets.Add(offset);
        }

        var fingering = HarmonicaOptimizer.Optimize(offsets);

        var outputPath = GetOption(args, "--csv");
        if (string.IsNullOrEmpty(outputPath))
            outputPath = Path.Combine(Path.GetTempPath(), "dfhb-mapnotes.csv");

        var sb = new StringBuilder(kept.Count * 64 + 128);
        sb.AppendLine("index,pitch,pitch_effective,start,duration,key,octave,sharp,cost_total,modifier_changes,playable");
        for (var i = 0; i < kept.Count; i++)
        {
            var position = fingering.Positions[i];
            var effectivePitch = fingering.Playable[i]
                ? settings.BaseNote + position.Offset
                : kept[i].NoteNumber + settings.Transpose;

            sb.AppendLine(string.Join(",",
                HarmonicaScheduler.CsvField(i.ToString(CultureInfo.InvariantCulture)),
                HarmonicaScheduler.CsvField(kept[i].NoteNumber.ToString(CultureInfo.InvariantCulture)),
                HarmonicaScheduler.CsvField(effectivePitch.ToString(CultureInfo.InvariantCulture)),
                HarmonicaScheduler.CsvField(kept[i].StartMs.ToString("0.###", CultureInfo.InvariantCulture)),
                HarmonicaScheduler.CsvField(kept[i].DurationMs.ToString("0.###", CultureInfo.InvariantCulture)),
                HarmonicaScheduler.CsvField(HarmonicaKeyMap.KeyLabel(position.Key)),
                HarmonicaScheduler.CsvField(HarmonicaKeyMap.OctaveModifierOf(position.Modifiers).ToString(CultureInfo.InvariantCulture)),
                HarmonicaScheduler.CsvField(HarmonicaKeyMap.IsSharp(position.Modifiers) ? "1" : "0"),
                HarmonicaScheduler.CsvField(fingering.Cost.ToString("0.######", CultureInfo.InvariantCulture)),
                HarmonicaScheduler.CsvField(fingering.ModifierChanges.ToString(CultureInfo.InvariantCulture)),
                HarmonicaScheduler.CsvField(fingering.Playable[i] ? "1" : "0")));
        }

        File.WriteAllText(outputPath, sb.ToString(), new UTF8Encoding(true));

        WriteLine($"输入音符 {notes.Count}，和弦归并后 {collapsed.Count}，音域外丢弃 {dropped}，和弦省略 {chordDropped}");
        WriteLine($"指法代价 {fingering.Cost.ToString("0.######", CultureInfo.InvariantCulture)}，修饰键切换 {fingering.ModifierChanges}");
        WriteLine("结果已写入：" + outputPath);

        if (HasFlag(args, "--best"))
            WriteLine("bestTranspose=" + HarmonicaScheduler.SuggestTranspose(notes, settings).ToString(CultureInfo.InvariantCulture));

        if (HasFlag(args, "--best-reference"))
        {
            WriteLine("bestTransposeReference=" + HarmonicaScheduler
                .SuggestTranspose(notes, settings, HarmonicaOptimizer.TransposeStrategy.Reference)
                .ToString(CultureInfo.InvariantCulture));
        }

        return 0;
    }

    private int RunPreviewFile(string[] args, IInputBackend inputBackend, Func<MidiFile, string, int>? writer)
    {
        var path = GetPositional(args, 0);
        if (string.IsNullOrEmpty(path) || !File.Exists(path))
        {
            WriteLine("用法：--previewfile <曲目.mid> [--midi 输出.mid] [--speed 1.0] [--transpose 0] [--base 60]");
            return 2;
        }

        var settings = new PlayerSettings
        {
            Speed = ParseDouble(GetOption(args, "--speed"), 1.0),
            Transpose = ParseInt(GetOption(args, "--transpose"), 0),
            BaseNote = ParseInt(GetOption(args, "--base"), 60)
        };

        var song = SongLibrary.LoadSong(path);
        var selected = song.RecommendedTrackIndex >= 0 ? new List<int> { song.RecommendedTrackIndex } : new List<int>();
        var notes = SongLibrary.ExtractNotes(song, selected, settings.FilterPercussionChannel);

        using var player = new HarmonicaPlayer(inputBackend);
        player.UpdateSettings(settings);
        player.SetSong(notes, song.DurationMs);

        var preview = player.BuildPreviewNotes();
        var outPath = GetOption(args, "--midi");
        if (string.IsNullOrEmpty(outPath))
            outPath = Path.Combine(Path.GetTempPath(), "dfhb-preview.mid");

        if (File.Exists(outPath))
            File.Delete(outPath);

        var midiFile = BuildStandardPreviewMidi(preview);
        if (writer != null)
            writer(midiFile, outPath);
        else
            midiFile.Write(outPath);

        WriteLine($"曲目音符 {notes.Count}，试听音符 {preview.Count}");
        WriteLine($"速度 {settings.Speed}，移调 {settings.Transpose}，音域基准 {settings.BaseNote}");
        WriteLine("试听 MIDI 已写入：" + outPath);
        return preview.Count > 0 ? 0 : 1;
    }

    private int RunLoopback(IInputBackend input, IFocusGuard focusGuard)
    {
        if (!OperatingSystem.IsWindows())
            return FailWith("--loopback 仅支持 Windows。", 2);

        WriteLine("=== 输入回环自测（会真实发送按键，请勿在游戏前台运行）===");
        var fg = focusGuard.ForegroundProcessName();
        WriteLine("当前前台进程：" + (string.IsNullOrEmpty(fg) ? "(未知)" : fg));

        input.EnsureKeyDown(HarmonicaKey.Z);
        Thread.Sleep(20);
        var probeOk = input.IsPhysicalKeyDown(HarmonicaKey.Z);
        input.EnsureKeyUp(HarmonicaKey.Z);

        if (!probeOk)
        {
            WriteLine("环境不满足：按下 Z 后读回不到按下状态（可能是前台窗口权限更高）。");
            WriteLine("本程序是否以管理员运行：" + (input.IsProcessElevated() ? "是" : "否"));
            return 2;
        }

        var failures = 0;
        foreach (var key in HarmonicaKeyMap.Keys)
        {
            input.EnsureKeyDown(key);
            Thread.Sleep(20);
            var down = input.IsPhysicalKeyDown(key);
            input.EnsureKeyUp(key);
            Thread.Sleep(20);
            var up = !input.IsPhysicalKeyDown(key);
            var ok = down && up && input.LastError == 0;
            WriteLine($"  键 {HarmonicaKeyMap.KeyLabel(key)}: 按下={down} 松开={up} 错误={input.LastError} {(ok ? "OK" : "失败")}");
            if (!ok) failures++;
        }

        foreach (var btn in new[] { MouseButton.Left, MouseButton.Middle, MouseButton.Right })
        {
            input.EnsureMouseDown(btn);
            Thread.Sleep(20);
            var down = input.IsPhysicalMouseDown(btn);
            input.EnsureMouseUp(btn);
            Thread.Sleep(20);
            var up = !input.IsPhysicalMouseDown(btn);
            var ok = down && up && input.LastError == 0;
            WriteLine($"  鼠标 {btn}: 按下={down} 松开={up} 错误={input.LastError} {(ok ? "OK" : "失败")}");
            if (!ok) failures++;
        }

        input.ReleaseAll();
        WriteLine(failures == 0 ? "回环自测通过。" : $"回环自测失败 {failures} 项。");
        return failures == 0 ? 0 : 1;
    }

    public static MidiFile BuildStandardPreviewMidi(IReadOnlyList<TimedNote> notes)
    {
        const int tpqn = 480;
        const byte harmonicaProgram = 22;
        var timed = new List<(long Tick, MidiEvent Event)>(notes.Count * 2 + 8);
        var ch = (Melanchall.DryWetMidi.Common.FourBitNumber)0;

        timed.Add((0, new ControlChangeEvent((Melanchall.DryWetMidi.Common.SevenBitNumber)0, (Melanchall.DryWetMidi.Common.SevenBitNumber)0) { Channel = ch }));
        timed.Add((0, new ControlChangeEvent((Melanchall.DryWetMidi.Common.SevenBitNumber)32, (Melanchall.DryWetMidi.Common.SevenBitNumber)0) { Channel = ch }));
        timed.Add((0, new ProgramChangeEvent((Melanchall.DryWetMidi.Common.SevenBitNumber)harmonicaProgram) { Channel = ch }));
        timed.Add((0, new ControlChangeEvent((Melanchall.DryWetMidi.Common.SevenBitNumber)7, (Melanchall.DryWetMidi.Common.SevenBitNumber)100) { Channel = ch }));
        timed.Add((0, new ControlChangeEvent((Melanchall.DryWetMidi.Common.SevenBitNumber)11, (Melanchall.DryWetMidi.Common.SevenBitNumber)127) { Channel = ch }));
        timed.Add((0, new ControlChangeEvent((Melanchall.DryWetMidi.Common.SevenBitNumber)64, (Melanchall.DryWetMidi.Common.SevenBitNumber)0) { Channel = ch }));
        timed.Add((0, new ControlChangeEvent((Melanchall.DryWetMidi.Common.SevenBitNumber)65, (Melanchall.DryWetMidi.Common.SevenBitNumber)0) { Channel = ch }));
        timed.Add((0, new ControlChangeEvent((Melanchall.DryWetMidi.Common.SevenBitNumber)123, (Melanchall.DryWetMidi.Common.SevenBitNumber)0) { Channel = ch }));

        foreach (var note in notes)
        {
            var startTick = (long)Math.Round(note.StartMs * tpqn / 500.0);
            var endTick = (long)Math.Round(note.EndMs * tpqn / 500.0);
            if (endTick <= startTick) endTick = startTick + 1;
            var pitch = (Melanchall.DryWetMidi.Common.SevenBitNumber)Math.Clamp(note.NoteNumber, 0, 127);

            timed.Add((startTick, new NoteOnEvent(pitch, (Melanchall.DryWetMidi.Common.SevenBitNumber)100) { Channel = ch }));
            timed.Add((endTick, new NoteOffEvent(pitch, (Melanchall.DryWetMidi.Common.SevenBitNumber)0) { Channel = ch }));
        }

        timed.Sort(static (a, b) =>
        {
            var byTick = a.Tick.CompareTo(b.Tick);
            if (byTick != 0) return byTick;
            var aOff = a.Event is NoteOffEvent ? 0 : 1;
            var bOff = b.Event is NoteOffEvent ? 0 : 1;
            return aOff.CompareTo(bOff);
        });

        var events = new List<MidiEvent>(timed.Count);
        var lastTick = 0L;
        foreach (var (tick, ev) in timed)
        {
            ev.DeltaTime = tick - lastTick;
            lastTick = tick;
            events.Add(ev);
        }

        return new MidiFile(new TrackChunk(events))
        {
            TimeDivision = new TicksPerQuarterNoteTimeDivision(tpqn)
        };
    }

    public static string? GetOption(string[] args, string name)
    {
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase))
                return args[i + 1];
        }
        return null;
    }

    public static bool HasFlag(string[] args, string name)
        => args.Any(a => string.Equals(a, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>BUG-23 修复：布尔标志不会误吞后续位置参数。</summary>
    public static string? GetPositional(string[] args, int index)
    {
        var seen = 0;
        for (var i = 1; i < args.Length; i++)
        {
            var arg = args[i];
            if (arg.StartsWith('-'))
            {
                if (ValueOptions.Contains(arg))
                    i++;
                continue;
            }

            if (seen == index)
                return arg;
            seen++;
        }

        return null;
    }

    private void Check(bool condition, string description, string detail)
    {
        if (condition)
        {
            WriteLine("  [通过] " + description);
            return;
        }

        _failures++;
        WriteLine($"  [失败] {description} -> {detail}");
    }

    private void WriteLine(string text) => _output.AppendLine(text);

    private static int ParseInt(string? value, int fallback)
        => int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : fallback;

    private static double ParseDouble(string? value, double fallback)
        => double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) && double.IsFinite(parsed)
            ? parsed : fallback;

    private sealed class MemoryMockInput : IInputBackend
    {
        private readonly HashSet<HarmonicaKey> _keys = new();
        private readonly HashSet<MouseButton> _buttons = new();
        private bool _afterSeekResume;
        public int TimerBalance;
        public bool ObservedHighBeforeKeyDown;

        public int LastError => 0;
        public bool LastSendBlocked => false;
        public long KeyDownCount { get; private set; }
        public long KeyUpCount { get; private set; }
        public long MouseDownCount { get; private set; }
        public long MouseUpCount { get; private set; }

        public void EnsureKeyDown(HarmonicaKey key)
        {
            if (_keys.Add(key))
            {
                KeyDownCount++;
                if (_afterSeekResume && _buttons.Contains(MouseButton.Right))
                    ObservedHighBeforeKeyDown = true;
            }
        }

        public void EnsureKeyUp(HarmonicaKey key) { if (_keys.Remove(key)) KeyUpCount++; }
        public void EnsureMouseDown(MouseButton button) { if (_buttons.Add(button)) MouseDownCount++; }
        public void EnsureMouseUp(MouseButton button) { if (_buttons.Remove(button)) MouseUpCount++; }

        public void ReleaseAll()
        {
            if (_keys.Count == 0 && _buttons.Count == 0 && KeyDownCount > 0)
                _afterSeekResume = true;
            _keys.Clear();
            _buttons.Clear();
            if (KeyDownCount > 0)
                _afterSeekResume = true;
        }

        public bool IsTrackedKeyDown(HarmonicaKey key) => _keys.Contains(key);
        public bool IsTrackedMouseDown(MouseButton button) => _buttons.Contains(button);
        public HarmonicaKey[] HeldNoteKeys() => _keys.ToArray();
        public MouseButton[] HeldMouseButtons() => _buttons.ToArray();
        public bool IsPhysicalKeyDown(HarmonicaKey key) => _keys.Contains(key);
        public bool IsPhysicalMouseDown(MouseButton button) => _buttons.Contains(button);
        public HarmonicaModifier ObservePhysicalModifiers(bool invertOctaveButtons) => HarmonicaModifier.None;
        public bool IsProcessElevated() => false;

        public IDisposable AcquireHighResolutionTimer()
        {
            Interlocked.Increment(ref TimerBalance);
            return new TimerToken(this);
        }

        private sealed class TimerToken : IDisposable
        {
            private MemoryMockInput? _owner;
            public TimerToken(MemoryMockInput owner) => _owner = owner;
            public void Dispose()
            {
                var o = Interlocked.Exchange(ref _owner, null);
                if (o != null)
                    Interlocked.Decrement(ref o.TimerBalance);
            }
        }
    }
}
