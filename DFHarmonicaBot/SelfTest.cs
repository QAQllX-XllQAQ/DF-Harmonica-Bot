using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows;
using DFHarmonicaBot.Harmonica;
using DFHarmonicaBot.Input;
using DFHarmonicaBot.Services;
using Melanchall.DryWetMidi.Core;
using Melanchall.DryWetMidi.Devices;

namespace DFHarmonicaBot
{
    /// <summary>
    /// 命令行模式：--selftest / --dryrun &lt;mid&gt; / --keys / --loopback
    /// 这些模式不打开界面，用于离线校验映射与按键注入。
    /// </summary>
    public static class SelfTest
    {
        private static readonly StringBuilder Output = new StringBuilder();
        private static int _failures;

        /// <summary>命令行子命令全集；App 用同一份判断决定是否开界面（避免加了命令忘了登记）。</summary>
        public static bool IsCommandLineCommand(string command)
        {
            switch (command)
            {
                case "keys":
                case "selftest":
                case "dryrun":
                case "loopback":
                case "mapnotes":
                case "previewfile":
                case "previewtest":
                    return true;
                default:
                    return false;
            }
        }

        public static int Run(string command, string[] args)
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
                        exitCode = RunDryRun(args);
                        break;
                    case "loopback":
                        exitCode = RunLoopback();
                        break;
                    case "mapnotes":
                        exitCode = RunMapNotes(args);
                        break;
                    case "previewfile":
                        exitCode = RunPreviewFile(args);
                        break;
                    case "previewtest":
                        exitCode = RunPreviewTest();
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
                path = Path.Combine(Path.GetTempPath(), "dfhb-" + command + ".txt");

            try
            {
                File.WriteAllText(path, Output.ToString(), new UTF8Encoding(true));
            }
            catch (Exception)
            {
                // 写不出报告就只打印
            }

            Console.Out.Write(Output.ToString());
            Console.Out.Write("报告已写入：" + path + Environment.NewLine);
            Console.Out.Flush();

            return exitCode;
        }

        #region 键位表

        private static void DumpKeyTable()
        {
            WriteLine("《三角洲行动》口琴键位表（基准音 = 中音 do，可演奏 38 个半音）");
            WriteLine("音位键：Z X C V B N M ,  修饰键：左键=降八度，右键=升八度，中键=升半音");
            WriteLine("");
            WriteLine("偏移  唱名      按键");
            WriteLine(HarmonicaKeyMap.DescribeAllPositions());
        }

        #endregion

        #region 自测

        private static int RunSelfTest()
        {
            WriteLine("=== 键位映射自测 ===");
            AssertMappingCoversEverySemitone();
            AssertResolveIsStable();
            AssertModifierButtons();
            AssertSolfegeNames();

            WriteLine("");
            WriteLine("=== 排程自测 ===");
            AssertScheduleInvariants();
            AssertChordModes();
            AssertOutOfRangeHandling();
            AssertLongNotesAreCut();
            AssertFingeringIsOptimal();
            AssertAutoTranspose();
            AssertChordWindow();
            AssertFocusHold();
            AssertPreviewNotes();
            AssertPreviewStopsNotes();
            AssertNumericInputLimits();
            AssertPreviewPositionMapping();
            AssertSpeedScaling();

            WriteLine("");
            WriteLine(_failures == 0 ? "全部通过。" : string.Format(CultureInfo.InvariantCulture, "失败 {0} 项。", _failures));
            return _failures == 0 ? 0 : 1;
        }

        private static void AssertMappingCoversEverySemitone()
        {
            var missing = new List<int>();
            for (var offset = HarmonicaKeyMap.MinOffset; offset <= HarmonicaKeyMap.MaxOffset; offset++)
            {
                HarmonicaPosition position;
                if (!HarmonicaKeyMap.TryResolve(offset, HarmonicaModifier.None, out position))
                    missing.Add(offset);
            }

            Check(missing.Count == 0,
                string.Format("低音 do 到 高高音 #do 全部 {0} 个半音可演奏", HarmonicaKeyMap.MaxOffset - HarmonicaKeyMap.MinOffset + 1),
                "缺失偏移：" + string.Join(",", missing));
        }

        private static void AssertResolveIsStable()
        {
            // 相同输入必须得到相同结果；无修饰时优先选不需要鼠标键的位置
            var a = Resolve(5);
            Check(a.Key == HarmonicaKey.V && a.Modifiers == HarmonicaModifier.None,
                "偏移 5 优先用 V（不需要修饰键）",
                "实际得到 " + a);

            var b = Resolve(1);
            Check(b.Modifiers == HarmonicaModifier.Sharp, "偏移 1 需要中键", "实际得到 " + b);

            var c = Resolve(-12);
            Check(c.Modifiers == HarmonicaModifier.Low, "偏移 -12 需要左键", "实际得到 " + c);

            var d = Resolve(25);
            Check(d.Modifiers == (HarmonicaModifier.High | HarmonicaModifier.Sharp) && d.Key == HarmonicaKey.Comma,
                "偏移 25 需要右键+中键+逗号", "实际得到 " + d);

            // 承接上一个状态时不应无谓切换修饰键
            var e = Resolve(17, HarmonicaModifier.High | HarmonicaModifier.Sharp);
            Check(e.Modifiers == (HarmonicaModifier.High | HarmonicaModifier.Sharp),
                "偏移 17 在已按住右键+中键时保持修饰键不变", "实际得到 " + e);
        }

        private static void AssertModifierButtons()
        {
            MouseButton[] buttons;

            HarmonicaKeyMap.GetMouseButtons(HarmonicaModifier.Low, false, out buttons);
            Check(buttons.Length == 1 && buttons[0] == MouseButton.Left, "默认：左键 = 降八度", string.Join(",", buttons));

            HarmonicaKeyMap.GetMouseButtons(HarmonicaModifier.High, false, out buttons);
            Check(buttons.Length == 1 && buttons[0] == MouseButton.Right, "默认：右键 = 升八度", string.Join(",", buttons));

            HarmonicaKeyMap.GetMouseButtons(HarmonicaModifier.High, true, out buttons);
            Check(buttons.Length == 1 && buttons[0] == MouseButton.Left, "反转后：左键 = 升八度", string.Join(",", buttons));

            HarmonicaKeyMap.GetMouseButtons(HarmonicaModifier.Low | HarmonicaModifier.Sharp, false, out buttons);
            Check(buttons.Length == 2, "降八度 + 半音 = 两个鼠标键", string.Join(",", buttons));
        }

        private static void AssertSolfegeNames()
        {
            Check(HarmonicaKeyMap.SolfegeName(0) == "do", "偏移 0 = do", HarmonicaKeyMap.SolfegeName(0));
            Check(HarmonicaKeyMap.SolfegeName(-12) == "低音do", "偏移 -12 = 低音do", HarmonicaKeyMap.SolfegeName(-12));
            Check(HarmonicaKeyMap.SolfegeName(12) == "do'", "偏移 12 = 高音do", HarmonicaKeyMap.SolfegeName(12));
            Check(HarmonicaKeyMap.SolfegeName(24) == "do''", "偏移 24 = 高高音do", HarmonicaKeyMap.SolfegeName(24));
            Check(HarmonicaKeyMap.SolfegeName(25) == "#do''", "偏移 25 = 高高音#do", HarmonicaKeyMap.SolfegeName(25));
        }

        private static void AssertScheduleInvariants()
        {
            var settings = new PlayerSettings { BaseNote = 60, LeadMs = 25, MinHoldMs = 40, GapMs = 20, Speed = 1.0 };
            var notes = new List<TimedNote>
            {
                new TimedNote(0, 200, 60, 0),
                new TimedNote(250, 400, 62, 0),
                new TimedNote(420, 500, 64, 0),
                new TimedNote(1000, 1200, 72, 0)
            };

            ScheduleStats stats;
            var schedule = HarmonicaPlayer.BuildSchedule(notes, 1300, settings, out stats);

            Check(stats.NotesPlayed == notes.Count, "全部音符排入", stats.ToString());

            // 同一个键不能在上一次松开之前又被按下
            var pressedAt = new Dictionary<HarmonicaKey, double>();
            var problems = new List<string>();
            foreach (var e in schedule)
            {
                if (e.Kind == ScheduledEventKind.KeyDown)
                {
                    double releasedAt;
                    if (pressedAt.TryGetValue(e.Key, out releasedAt) && e.WallMs < releasedAt)
                        problems.Add(string.Format("键 {0} 在 {1:0.0}ms 处重叠按下（上次 {2:0.0}ms 松开）",
                            HarmonicaKeyMap.KeyLabel(e.Key), e.WallMs, releasedAt));
                    pressedAt[e.Key] = double.MaxValue;
                }
                else if (e.Kind == ScheduledEventKind.KeyUp)
                {
                    pressedAt[e.Key] = e.WallMs;
                }
            }

            Check(problems.Count == 0, "同一音位键不会重叠按下", string.Join("; ", problems));

            // 每个 KeyDown 都要有对应的 KeyUp，且按住时长不低于下限
            var downs = schedule.FindAll(e => e.Kind == ScheduledEventKind.KeyDown);
            foreach (var down in downs)
            {
                var up = schedule.Find(e => e.Kind == ScheduledEventKind.KeyUp &&
                                            e.Key == down.Key && e.WallMs >= down.WallMs &&
                                            Math.Abs(e.SongMs - down.SongMs) < 0.001);
                if (up.Key != down.Key || up.WallMs <= 0)
                {
                    Check(false, "每个音都有对应的松开事件", "缺失：" + HarmonicaKeyMap.KeyLabel(down.Key));
                    continue;
                }

                Check(up.WallMs - down.WallMs >= settings.MinHoldMs - 0.001,
                    string.Format("按住时长不低于下限（{0:0.0}ms）", up.WallMs - down.WallMs),
                    string.Format("{0} 只有 {1:0.0}ms", HarmonicaKeyMap.KeyLabel(down.Key), up.WallMs - down.WallMs));
            }

            // 修饰键必须在音位键之前按下
            foreach (var down in downs)
            {
                var expected = ResolveOffset(down.Offset, HarmonicaModifier.None).Modifiers;
                if (expected == HarmonicaModifier.None)
                    continue;

                MouseButton[] needed;
                HarmonicaKeyMap.GetMouseButtons(expected, false, out needed);
                foreach (var button in needed)
                {
                    var pressed = schedule.Find(e => e.Kind == ScheduledEventKind.MouseDown &&
                                                     e.Button == button && e.WallMs <= down.WallMs);
                    Check(pressed.Button == button, string.Format("{0} 已在音位键之前按下", button),
                        string.Format("偏移 {0} 缺少提前按下的 {1}", down.Offset, button));
                }
            }
        }

        private static void AssertChordModes()
        {
            var notes = new List<TimedNote>
            {
                new TimedNote(0, 300, 60, 0),   // do
                new TimedNote(0, 300, 64, 0),   // mi
                new TimedNote(0, 300, 67, 0)    // sol
            };

            ScheduleStats stats;
            var highest = HarmonicaPlayer.BuildSchedule(notes, 300,
                new PlayerSettings { Chord = ChordMode.Highest }, out stats);
            var highDown = highest.Find(e => e.Kind == ScheduledEventKind.KeyDown);
            Check(highDown.Offset == 7, "和弦「最高音」取 sol", "实际偏移 " + highDown.Offset);
            Check(stats.ChordNotesDropped == 2, "和弦省略 2 个音", stats.ToString());

            var lowest = HarmonicaPlayer.BuildSchedule(notes, 300,
                new PlayerSettings { Chord = ChordMode.Lowest }, out stats);
            var lowDown = lowest.Find(e => e.Kind == ScheduledEventKind.KeyDown);
            Check(lowDown.Offset == 0, "和弦「最低音」取 do", "实际偏移 " + lowDown.Offset);

            var middle = HarmonicaPlayer.BuildSchedule(notes, 300,
                new PlayerSettings { Chord = ChordMode.Middle }, out stats);
            var middleDown = middle.Find(e => e.Kind == ScheduledEventKind.KeyDown);
            Check(middleDown.Offset == 4, "三音和弦「中间音」取 mi", "实际偏移 " + middleDown.Offset);
            Check(stats.ChordNotesDropped == 2, "中间音模式同样只保留一个音", stats.ToString());

            var seventh = new List<TimedNote>
            {
                new TimedNote(0, 300, 60, 0),   // do
                new TimedNote(0, 300, 64, 0),   // mi
                new TimedNote(0, 300, 67, 0),   // sol
                new TimedNote(0, 300, 71, 0)    // si（七和弦）
            };
            var seventhMiddle = HarmonicaPlayer.BuildSchedule(seventh, 300,
                new PlayerSettings { Chord = ChordMode.Middle }, out stats);
            Check(seventhMiddle.Find(e => e.Kind == ScheduledEventKind.KeyDown).Offset == 7,
                "四音和弦「中间音」取靠上的那个（sol）",
                seventhMiddle.Find(e => e.Kind == ScheduledEventKind.KeyDown).Offset.ToString(CultureInfo.InvariantCulture));

            var interval = new List<TimedNote>
            {
                new TimedNote(0, 300, 60, 0),
                new TimedNote(0, 300, 67, 0)
            };
            var intervalMiddle = HarmonicaPlayer.BuildSchedule(interval, 300,
                new PlayerSettings { Chord = ChordMode.Middle }, out stats);
            Check(intervalMiddle.Find(e => e.Kind == ScheduledEventKind.KeyDown).Offset == 7,
                "两音和弦「中间音」取高的那个",
                intervalMiddle.Find(e => e.Kind == ScheduledEventKind.KeyDown).Offset.ToString(CultureInfo.InvariantCulture));

            var defer = HarmonicaPlayer.BuildSchedule(notes, 300,
                new PlayerSettings { Chord = ChordMode.Defer, MinHoldMs = 40, GapMs = 20 }, out stats);
            var deferDowns = defer.FindAll(e => e.Kind == ScheduledEventKind.KeyDown);
            Check(deferDowns.Count == 3, "「顺延」保留 3 个音", "实际 " + deferDowns.Count);
            Check(deferDowns[1].WallMs >= deferDowns[0].WallMs + 40, "顺延的音排在前一个之后",
                deferDowns[0].WallMs + " → " + deferDowns[1].WallMs);
        }

        private static void AssertOutOfRangeHandling()
        {
            var notes = new List<TimedNote>
            {
                new TimedNote(0, 200, 30, 0),    // 远低于音域
                new TimedNote(300, 500, 110, 0)  // 远高于音域
            };

            ScheduleStats stats;
            var folded = HarmonicaPlayer.BuildSchedule(notes, 600,
                new PlayerSettings { FoldOctaves = true }, out stats);
            Check(stats.NotesFolded == 2 && stats.NotesDropped == 0, "超音域音被八度折叠", stats.ToString());
            Check(folded.FindAll(e => e.Kind == ScheduledEventKind.KeyDown).Count == 2, "折叠后仍能演奏", "");

            var dropped = HarmonicaPlayer.BuildSchedule(notes, 600,
                new PlayerSettings { FoldOctaves = false }, out stats);
            Check(stats.NotesDropped == 2, "关闭折叠时丢弃超音域音", stats.ToString());
            Check(dropped.Count == 0, "丢弃后没有事件", dropped.Count.ToString(CultureInfo.InvariantCulture));
        }

        /// <summary>长音不能把后面的音越推越远：新音应当掐断旧音。</summary>
        private static void AssertLongNotesAreCut()
        {
            var notes = new List<TimedNote>
            {
                new TimedNote(0, 2000, 60, 0),    // 两拍长音
                new TimedNote(500, 700, 62, 0),
                new TimedNote(900, 1000, 64, 0)
            };

            ScheduleStats stats;
            var schedule = HarmonicaPlayer.BuildSchedule(notes, 2100,
                new PlayerSettings { MinHoldMs = 40, GapMs = 20, LeadMs = 25 }, out stats);

            var downs = schedule.FindAll(e => e.Kind == ScheduledEventKind.KeyDown);
            var ups = schedule.FindAll(e => e.Kind == ScheduledEventKind.KeyUp);

            Check(downs.Count == 3 && ups.Count == 3, "三个音都排入", downs.Count + "/" + ups.Count);
            Check(Math.Abs(downs[1].WallMs - 500) < 0.001, "第二个音按原时间发声（不被长音推迟）",
                downs[1].WallMs.ToString(CultureInfo.InvariantCulture));
            Check(Math.Abs(downs[2].WallMs - 900) < 0.001, "第三个音按原时间发声",
                downs[2].WallMs.ToString(CultureInfo.InvariantCulture));
            Check(Math.Abs(ups[0].WallMs - 480) < 0.001, "长音被掐断在前一个间隔处",
                ups[0].WallMs.ToString(CultureInfo.InvariantCulture));
            Check(ups[0].WallMs - downs[0].WallMs >= 40 - 0.001, "掐断后仍满足最短按住时长",
                (ups[0].WallMs - downs[0].WallMs).ToString(CultureInfo.InvariantCulture));
            Check(stats.ScheduleEndMs < 1100, "整曲时长不会被长音拉长",
                stats.ScheduleEndMs.ToString(CultureInfo.InvariantCulture));
            Check(stats.NotesShortened >= 1, "统计里记录了掐断次数", stats.ToString());
        }

        /// <summary>动态规划必须给出与穷举相同的最小指法代价。</summary>
        private static void AssertFingeringIsOptimal()
        {
            var sequences = new[]
            {
                new[] { 0, 2, 4, 5, 7, 9, 11, 12 },        // C 大调音阶
                new[] { 5, 6, 5, 6, 7, 8, 7 },              // 半音邻接
                new[] { 12, 11, 12, 13, 12, 11, 10 },       // 高音区
                new[] { -12, -10, -7, -3, -1, 0, 1, 2 },    // 低音区
                new[] { 5, 4, 5, 4, 5, 4 }                  // fa / mi 交替（同音异键）
            };

            foreach (var sequence in sequences)
            {
                var result = HarmonicaOptimizer.Optimize(sequence);
                var bruteForce = BruteForceCost(sequence);
                var label = string.Join(",", sequence);
                Check(Math.Abs(result.Cost - bruteForce) < 1e-9,
                    "指法代价等于穷举最优 [" + label + "]",
                    result.Cost.ToString("0.######", CultureInfo.InvariantCulture) + " vs " +
                    bruteForce.ToString("0.######", CultureInfo.InvariantCulture));
                Check(result.UnplayableCount == 0, "序列全部可演奏 [" + label + "]",
                    result.UnplayableCount.ToString(CultureInfo.InvariantCulture));
            }

            // 单个音：自然音位优先于“半音修饰”
            var single = HarmonicaOptimizer.Optimize(new List<int> { 5 });
            Check(single.Positions[0].Key == HarmonicaKey.V && single.Positions[0].Modifiers == HarmonicaModifier.None,
                "偏移 5 选 V（不按修饰键）", single.Positions[0].ToString());

            // 同音异键：4（fa）与 #3 同音，D 大调感觉的句子不该无谓地按中键
            var mixture = HarmonicaOptimizer.Optimize(new List<int> { 4, 5, 7, 9 });
            Check(mixture.ModifierChanges == 0, "全自然音句子不切换修饰键", mixture.ModifierChanges.ToString(CultureInfo.InvariantCulture));
        }

        private static double BruteForceCost(IList<int> offsets)
        {
            var sets = new List<List<HarmonicaPosition>>();
            foreach (var offset in offsets)
            {
                var candidates = HarmonicaKeyMap.CandidatesForOffset(offset);
                if (candidates.Count == 0)
                    return double.PositiveInfinity;
                sets.Add(candidates);
            }

            var best = double.PositiveInfinity;
            var indices = new int[sets.Count];

            while (true)
            {
                var cost = HarmonicaOptimizer.LocalCost(sets[0][indices[0]]);
                for (var i = 1; i < sets.Count; i++)
                {
                    cost += HarmonicaOptimizer.TransitionCost(sets[i - 1][indices[i - 1]], sets[i][indices[i]]);
                    cost += HarmonicaOptimizer.LocalCost(sets[i][indices[i]]);
                }

                if (cost < best)
                    best = cost;

                var position = sets.Count - 1;
                while (position >= 0)
                {
                    indices[position]++;
                    if (indices[position] < sets[position].Count)
                        break;
                    indices[position] = 0;
                    position--;
                }

                if (position < 0)
                    break;
            }

            return best;
        }

        /// <summary>自动移调：太高/太低的曲子应该被移回音域，正常曲子不动。</summary>
        private static void AssertAutoTranspose()
        {
            var settings = new PlayerSettings { BaseNote = 60, FoldOctaves = false };

            // 注意：音符要按时间铺开，否则会被当成和弦归并成一个音
            var high = new List<TimedNote>();
            var highIndex = 0;
            foreach (var pitch in new[] { 88, 89, 90, 91, 92 })
                high.Add(new TimedNote(highIndex++ * 300, highIndex * 300 - 50, pitch, 0));
            var highBest = HarmonicaPlayer.SuggestTranspose(high, settings);
            Check(highBest <= -1, "高音区曲子自动向下移调", highBest.ToString(CultureInfo.InvariantCulture));

            // 低音区：42 起需要 +6 才能进音域（与参考实现一样，只在 ±12 内搜索）
            var low = new List<TimedNote>();
            var lowIndex = 0;
            foreach (var pitch in new[] { 42, 43, 44, 45 })
                low.Add(new TimedNote(lowIndex++ * 300, lowIndex * 300 - 50, pitch, 0));
            var lowBest = HarmonicaPlayer.SuggestTranspose(low, settings);
            Check(lowBest >= 6, "低音区曲子自动向上移调", lowBest.ToString(CultureInfo.InvariantCulture));

            // 完全够不着的曲子（30~33 需要 +18）：老实返回 0，不做无用移调
            var unreachable = new List<TimedNote>();
            var unreachableIndex = 0;
            foreach (var pitch in new[] { 30, 31, 32, 33 })
                unreachable.Add(new TimedNote(unreachableIndex++ * 300, unreachableIndex * 300 - 50, pitch, 0));
            Check(HarmonicaPlayer.SuggestTranspose(unreachable, settings) == 0,
                "搜索范围内够不着时保持原样（与参考实现一致）",
                HarmonicaPlayer.SuggestTranspose(unreachable, settings).ToString(CultureInfo.InvariantCulture));

            var scale = new List<TimedNote>();
            var pitches = new[] { 60, 62, 64, 65, 67, 69, 71, 72 };
            for (var i = 0; i < pitches.Length; i++)
                scale.Add(new TimedNote(i * 300, i * 300 + 250, pitches[i], 0));
            var scaleBest = HarmonicaPlayer.SuggestTranspose(scale, settings);
            Check(scaleBest == 0, "刚好在音域内的曲子不移调", scaleBest.ToString(CultureInfo.InvariantCulture));
        }

        /// <summary>和弦窗口：45ms 内算和弦（只留一个音），更远的算旋律音（都保留）。</summary>
        private static void AssertChordWindow()
        {
            ScheduleStats stats;

            var chord = new List<TimedNote>
            {
                new TimedNote(0, 200, 60, 0),
                new TimedNote(30, 230, 64, 0)
            };
            var chordSchedule = HarmonicaPlayer.BuildSchedule(chord, 300, new PlayerSettings(), out stats);
            Check(stats.NotesPlayed == 1 && stats.ChordNotesDropped == 1, "30ms 内的两个音算和弦，只留一个",
                stats.NotesPlayed + "/" + stats.ChordNotesDropped);

            var melody = new List<TimedNote>
            {
                new TimedNote(0, 200, 60, 0),
                new TimedNote(60, 260, 64, 0)
            };
            var melodySchedule = HarmonicaPlayer.BuildSchedule(melody, 400, new PlayerSettings(), out stats);
            Check(stats.NotesPlayed == 2, "60ms 间隔的两个音都保留", stats.NotesPlayed.ToString(CultureInfo.InvariantCulture));
        }

        /// <summary>
        /// 前台保护不允许用「暂停」实现：用户点「继续」时人还在工具窗口里，
        /// 会被立刻再暂停一次，表现就是「暂停后无法继续」。这里验证等待/自动继续的行为。
        /// </summary>
        private static void AssertFocusHold()
        {
            var notes = new List<TimedNote>
            {
                new TimedNote(0, 100, 60, 0),
                new TimedNote(200, 300, 62, 0),
                new TimedNote(400, 500, 64, 0)
            };

            var focusAllowed = false;
            var keyDownsBefore = Input.NativeInput.KeyDownCount;

            Input.NativeInput.SuppressOutput = true;   // 只测状态机，不真的往系统发按键
            try
            {
                var player = new HarmonicaPlayer();
                player.FocusCheck = () => focusAllowed;
                player.SetSong(notes, 600);
                player.Play();

                System.Threading.Thread.Sleep(250);

                Check(player.IsWaitingForFocus, "游戏不在前台时进入等待", "IsWaitingForFocus=" + player.IsWaitingForFocus);
                Check(player.IsActive, "等待期间不算暂停（用户意图保持不变）", "IsActive=" + player.IsActive);
                Check(player.PositionMs <= 1, "等待期间时间轴冻结", player.PositionMs.ToString("0.0", CultureInfo.InvariantCulture));
                Check(Input.NativeInput.KeyDownCount == keyDownsBefore, "等待期间不发送任何按键",
                    (Input.NativeInput.KeyDownCount - keyDownsBefore).ToString(CultureInfo.InvariantCulture));

                // 等待期间用户点了「暂停」：切回游戏也不该自己继续吹
                player.Pause();
                Check(player.IsPaused, "等待期间点暂停会进入手动暂停", "IsPaused=" + player.IsPaused);
                focusAllowed = true;
                System.Threading.Thread.Sleep(400);
                Check(player.PositionMs <= 1 && !player.IsWaitingForFocus,
                    "手动暂停优先于自动继续（切回游戏也不动）",
                    "pos=" + player.PositionMs.ToString("0.0", CultureInfo.InvariantCulture));

                // 「继续」：人在工具窗口里也能恢复；切回游戏自动接着吹
                focusAllowed = false;
                player.Resume();
                System.Threading.Thread.Sleep(250);
                Check(player.IsWaitingForFocus, "点继续后先进入等待（不会把按键发给别的窗口）",
                    "IsWaitingForFocus=" + player.IsWaitingForFocus);

                focusAllowed = true;               // 模拟「切回游戏」
                System.Threading.Thread.Sleep(1200);

                Check(!player.IsWaitingForFocus, "切回前台后自动解除等待", "IsWaitingForFocus=" + player.IsWaitingForFocus);
                Check(!player.IsActive, "切回前台后能一路吹到结束", "IsActive=" + player.IsActive);
                Check(player.PositionMs >= 400, "位置推进到曲末", player.PositionMs.ToString("0.0", CultureInfo.InvariantCulture));
                Check(Input.NativeInput.KeyDownCount - keyDownsBefore == 3, "三个音都吹出去了",
                    (Input.NativeInput.KeyDownCount - keyDownsBefore).ToString(CultureInfo.InvariantCulture));

                player.Dispose();
            }
            finally
            {
                Input.NativeInput.SuppressOutput = false;
                Input.NativeInput.ReleaseAll();
            }
        }

        /// <summary>试听音符表必须与「实际会按出去的键」一一对应（含折叠后的音高与时值）。</summary>
        private static void AssertPreviewNotes()
        {
            var settings = new PlayerSettings { BaseNote = 60, MinHoldMs = 45, GapMs = 40, LeadMs = 40 };
            var notes = new List<TimedNote>
            {
                new TimedNote(0, 120, 60, 0),
                new TimedNote(200, 260, 64, 0),
                new TimedNote(400, 900, 67, 0)
            };

            ScheduleStats stats;
            var schedule = HarmonicaPlayer.BuildSchedule(notes, 1000, settings, out stats);
            var preview = HarmonicaPlayer.BuildPreviewNotes(schedule, settings.BaseNote);

            Check(preview.Count == stats.NotesPlayed, "试听音数 = 实际按键数",
                preview.Count + " vs " + stats.NotesPlayed);
            Check(preview.Count == 3 && preview[0].NoteNumber == 60 && preview[1].NoteNumber == 64 && preview[2].NoteNumber == 67,
                "试听音高与实际按键一致", string.Join(",", preview.ConvertAll(n => n.NoteNumber.ToString(CultureInfo.InvariantCulture))));
            Check(Math.Abs(preview[0].StartMs - 0) < 0.001, "第一个音从 0 开始",
                preview[0].StartMs.ToString("0.0", CultureInfo.InvariantCulture));
            Check(preview[0].DurationMs >= settings.MinHoldMs - 0.001, "短音在试听里也被撑到最短按住",
                preview[0].DurationMs.ToString("0.0", CultureInfo.InvariantCulture));
            Check(preview[2].DurationMs >= 400, "长音的时值保留",
                preview[2].DurationMs.ToString("0.0", CultureInfo.InvariantCulture));

            // 超音域音：试听听到的应该是折叠之后的音高
            var high = new List<TimedNote> { new TimedNote(0, 300, 88, 0) };
            var folded = HarmonicaPlayer.BuildSchedule(high, 400,
                new PlayerSettings { BaseNote = 60, FoldOctaves = true }, out stats);
            var foldedPreview = HarmonicaPlayer.BuildPreviewNotes(folded, 60);
            Check(foldedPreview.Count == 1 && foldedPreview[0].NoteNumber == 76,
                "试听里听到的是折叠后的音高（88 → 76）",
                foldedPreview.Count > 0 ? foldedPreview[0].NoteNumber.ToString(CultureInfo.InvariantCulture) : "空");

            // 移调同理
            var shifted = HarmonicaPlayer.BuildSchedule(new List<TimedNote> { new TimedNote(0, 300, 60, 0) }, 400,
                new PlayerSettings { BaseNote = 60, Transpose = 3 }, out stats);
            var shiftedPreview = HarmonicaPlayer.BuildPreviewNotes(shifted, 60);
            Check(shiftedPreview.Count == 1 && shiftedPreview[0].NoteNumber == 63,
                "试听里听到的是移调后的音高（60 +3 → 63）",
                shiftedPreview.Count > 0 ? shiftedPreview[0].NoteNumber.ToString(CultureInfo.InvariantCulture) : "空");
        }

        /// <summary>
        /// 「试听按停止后一直延音」的回归测试：用录制型输出设备接住 MIDI 事件，
        /// 检查停止之后没有任何音还停在「按下」状态。
        /// </summary>
        private static void AssertPreviewStopsNotes()
        {
            var notes = new List<TimedNote>
            {
                new TimedNote(0, 1500, 64, 0),      // 长音，停下时它正响着
                new TimedNote(200, 1800, 67, 0),
                new TimedNote(2000, 2100, 72, 0)
            };

            var device = new RecordingOutputDevice();
            var player = new Services.PreviewPlayer(device, "test-device", "");

            Check(player.IsAvailable, "测试用输出设备可用", player.UnavailableReason);

            player.Play(notes, 0);
            System.Threading.Thread.Sleep(400);          // 此时第一个音已经按下、还没松开

            var beforeStop = device.Snapshot();
            Check(beforeStop.Exists(e => e is NoteOnEvent), "停止前确实有音在响",
                beforeStop.Count.ToString(CultureInfo.InvariantCulture));

            // 开头必须先把通道「弄出声」：音量/表情在程序化的合成器上被留成 0 时，
            // 不补这几个控制器就会「明明在放、却完全没声音」。
            var firstNoteOn = beforeStop.FindIndex(e => e is NoteOnEvent);
            var volumeBeforeNote = beforeStop.Take(firstNoteOn).OfType<ControlChangeEvent>()
                .Any(e => (int)e.ControlNumber == 7 && (int)e.ControlValue > 0);
            var programBeforeNote = beforeStop.Take(firstNoteOn).Any(e => e is ProgramChangeEvent);
            Check(volumeBeforeNote, "发第一个音之前先设好通道音量（CC7>0）", "首个 NoteOn 在索引 " + firstNoteOn);
            Check(programBeforeNote, "发第一个音之前先选好音色（Program Change）", "");

            // 分辨率写错（默认 96 而按 480 换算）会让整段慢 5 倍——听起来就是「一直在延音」
            var division = Services.PreviewPlayer.BuildPreviewFile(notes).TimeDivision as TicksPerQuarterNoteTimeDivision;
            Check(division != null && division.TicksPerQuarterNote == 480, "试听 MIDI 分辨率固定为 480",
                division == null ? "非 TicksPerQuarterNote 分辨率" : division.TicksPerQuarterNote.ToString(CultureInfo.InvariantCulture));

            player.Stop();
            System.Threading.Thread.Sleep(80);

            var events = device.Snapshot();
            var stuck = StuckNotes(events);
            Check(stuck.Count == 0, "点停止后没有仍在发声的音（不会无限延音）",
                stuck.Count == 0 ? "" : "仍按下的音：" + string.Join(",", stuck));
            Check(events.Exists(e => e is ControlChangeEvent), "停止时补发了 All Sound Off / All Notes Off",
                events.Count.ToString(CultureInfo.InvariantCulture));

            // 暂停也一样：不能留着音在响
            device.Clear();
            player.Play(notes, 0);
            System.Threading.Thread.Sleep(400);
            player.Pause();
            System.Threading.Thread.Sleep(80);
            var pausedStuck = StuckNotes(device.Snapshot());
            Check(pausedStuck.Count == 0, "暂停时也不留残音",
                pausedStuck.Count == 0 ? "" : "仍按下的音：" + string.Join(",", pausedStuck));

            // 换一首曲子（重新试听）不能把上一首的音落下
            device.Clear();
            player.Play(notes, 0);
            System.Threading.Thread.Sleep(300);
            player.Play(new List<TimedNote> { new TimedNote(0, 300, 60, 0) }, 0);
            System.Threading.Thread.Sleep(300);
            player.Stop();
            System.Threading.Thread.Sleep(80);
            Check(StuckNotes(device.Snapshot()).Count == 0, "重新试听/停止后同样没有残音", "");

            player.Dispose();
        }

        /// <summary>按事件回放，返回停止后仍处于「按下」状态的音。</summary>
        private static List<int> StuckNotes(IList<MidiEvent> events)
        {
            var on = new HashSet<int>();
            foreach (var midiEvent in events)
            {
                var noteOn = midiEvent as NoteOnEvent;
                if (noteOn != null)
                {
                    if (noteOn.Velocity > 0)
                        on.Add((int)noteOn.NoteNumber);
                    else
                        on.Remove((int)noteOn.NoteNumber);
                    continue;
                }

                var noteOff = midiEvent as NoteOffEvent;
                if (noteOff != null)
                {
                    on.Remove((int)noteOff.NoteNumber);
                    continue;
                }

                var control = midiEvent as ControlChangeEvent;
                if (control != null && ((int)control.ControlNumber == 120 || (int)control.ControlNumber == 123))
                    on.Clear();
            }

            return on.ToList();
        }

        private sealed class RecordingOutputDevice : IOutputDevice
        {
            private readonly List<MidiEvent> _events = new List<MidiEvent>();

            public event EventHandler<MidiEventSentEventArgs> EventSent;

            public void PrepareForEventsSending()
            {
            }

            public void SendEvent(MidiEvent midiEvent)
            {
                lock (_events)
                    _events.Add(midiEvent);

                var handler = EventSent;
                if (handler != null)
                    handler(this, new MidiEventSentEventArgs(midiEvent));
            }

            public List<MidiEvent> Snapshot()
            {
                lock (_events)
                    return new List<MidiEvent>(_events);
            }

            public void Clear()
            {
                lock (_events)
                    _events.Clear();
            }
        }

        /// <summary>数值框：越界取最近边界（不再弹回默认值），全角数字与非法字符要被规整掉。</summary>
        private static void AssertNumericInputLimits()
        {
            var settings = new PlayerSettings { MinHoldMs = 3, LeadMs = -5, GapMs = 900, CountdownSeconds = 99, Transpose = 60, ChordWindowMs = 0.2 };
            SettingsStore.Clamp(settings);

            Check(settings.MinHoldMs == 5, "最短按住 3 → 就近取 5（不是弹回默认 45）",
                settings.MinHoldMs.ToString(CultureInfo.InvariantCulture));
            Check(settings.LeadMs == 0, "修饰键提前 -5 → 0", settings.LeadMs.ToString(CultureInfo.InvariantCulture));
            Check(settings.GapMs == 200, "事件间隔 900 → 200", settings.GapMs.ToString(CultureInfo.InvariantCulture));
            Check(settings.CountdownSeconds == 30, "倒计时 99 → 30", settings.CountdownSeconds.ToString(CultureInfo.InvariantCulture));
            Check(settings.Transpose == 48, "移调 60 → 48", settings.Transpose.ToString(CultureInfo.InvariantCulture));
            Check(Math.Abs(settings.ChordWindowMs - 1.0) < 0.001, "和弦窗口 0.2 → 1",
                settings.ChordWindowMs.ToString("0.###", CultureInfo.InvariantCulture));

            var speed = new PlayerSettings { Speed = 9.0 };
            SettingsStore.Clamp(speed);
            Check(Math.Abs(speed.Speed - 2.5) < 0.001, "速度 9.0 → 2.50（滑条上限）",
                speed.Speed.ToString("0.00", CultureInfo.InvariantCulture));
            var slow = new PlayerSettings { Speed = 0.05 };
            SettingsStore.Clamp(slow);
            Check(Math.Abs(slow.Speed - 0.25) < 0.001, "速度 0.05 → 0.25（滑条下限）",
                slow.Speed.ToString("0.00", CultureInfo.InvariantCulture));

            var valid = new PlayerSettings { MinHoldMs = 60, LeadMs = 25, GapMs = 30 };
            SettingsStore.Clamp(valid);
            Check(valid.MinHoldMs == 60 && valid.LeadMs == 25 && valid.GapMs == 30, "范围内的值原样保留",
                valid.MinHoldMs + "/" + valid.LeadMs + "/" + valid.GapMs);

            Check(Services.NumericBox.Normalize(" １２３ ") == "123", "全角数字转半角",
                Services.NumericBox.Normalize(" １２３ "));
            Check(Services.NumericBox.Normalize("－12") == "-12", "全角负号转半角",
                Services.NumericBox.Normalize("－12"));
            Check(Services.NumericBox.Normalize("abc") == "" && Services.NumericBox.Normalize("４５ms") == "45",
                "字母被丢弃、数字保留", Services.NumericBox.Normalize("４５ms"));

            // 聚焦即全选：直接打字就是替换，不会变成「22 + 30 = 2230」
            var box = new System.Windows.Controls.TextBox { Text = "22" };
            Services.NumericBox.SetEnable(box, true);
            box.RaiseEvent(new System.Windows.Input.KeyboardFocusChangedEventArgs(
                System.Windows.Input.Keyboard.PrimaryDevice, 0, null, box)
            {
                RoutedEvent = System.Windows.Input.Keyboard.GotKeyboardFocusEvent
            });
            Check(box.SelectionLength == 2, "数值框获得焦点时自动全选", "选中 " + box.SelectionLength + " 个字符");
        }

        /// <summary>试听位置换算：改速度时「排程时间 ↔ 歌曲时间」必须能来回对上。</summary>
        private static void AssertPreviewPositionMapping()
        {
            var notes = new List<TimedNote>();
            for (var i = 0; i < 8; i++)
                notes.Add(new TimedNote(i * 500, i * 500 + 300, 60 + i * 2, 0));

            var player = new HarmonicaPlayer();

            player.Settings = new PlayerSettings { Speed = 1.0 };
            player.SetSong(notes, 4000);
            player.RefreshSettings();

            double songMs;
            string note;
            var described = player.TryDescribeAt(2500, out songMs, out note);
            Check(described && Math.Abs(songMs - 2500) < 600, "1.0x 时排程 2500ms 对应歌曲 ~2500ms",
                songMs.ToString("0", CultureInfo.InvariantCulture));

            // 换成 2.0x：同样的歌曲位置应该落在新排程的一半处
            player.Settings = new PlayerSettings { Speed = 2.0 };
            player.RefreshSettings();

            double wallMs;
            var mapped = player.TryWallAt(2500, out wallMs);
            Check(mapped && Math.Abs(wallMs - 1250) < 300, "2.0x 时歌曲 2500ms 落到排程 ~1250ms",
                wallMs.ToString("0", CultureInfo.InvariantCulture));

            var roundTrip = player.TryDescribeAt(wallMs, out songMs, out note);
            Check(roundTrip && Math.Abs(songMs - 2500) < 600, "换算往返一致（排程 → 歌曲）",
                songMs.ToString("0", CultureInfo.InvariantCulture));

            player.Dispose();
        }

        private static void AssertSpeedScaling()
        {
            var notes = new List<TimedNote> { new TimedNote(0, 200, 60, 0), new TimedNote(1000, 1200, 62, 0) };

            ScheduleStats stats;
            var normal = HarmonicaPlayer.BuildSchedule(notes, 1300, new PlayerSettings { Speed = 1.0 }, out stats);
            var fast = HarmonicaPlayer.BuildSchedule(notes, 1300, new PlayerSettings { Speed = 2.0 }, out stats);

            var normalSecond = normal.FindAll(e => e.Kind == ScheduledEventKind.KeyDown)[1];
            var fastSecond = fast.FindAll(e => e.Kind == ScheduledEventKind.KeyDown)[1];

            Check(Math.Abs(normalSecond.WallMs - 1000) < 0.001, "1x 速度下第二个音在 1000ms", normalSecond.WallMs.ToString(CultureInfo.InvariantCulture));
            Check(Math.Abs(fastSecond.WallMs - 500) < 0.001, "2x 速度下第二个音在 500ms", fastSecond.WallMs.ToString(CultureInfo.InvariantCulture));

            // 最短按住在两种速度下都是物理毫秒
            var normalHold = normal.FindAll(e => e.Kind == ScheduledEventKind.KeyUp)[0].WallMs;
            var fastHold = fast.FindAll(e => e.Kind == ScheduledEventKind.KeyUp)[0].WallMs;
            Check(Math.Abs(normalHold - 200) < 0.001 && Math.Abs(fastHold - 100) < 0.001,
                "音符时值随速度缩放（100ms vs 200ms）",
                normalHold + " / " + fastHold);

            var shortNotes = new List<TimedNote> { new TimedNote(0, 5, 60, 0) };
            var shortSchedule = HarmonicaPlayer.BuildSchedule(shortNotes, 100,
                new PlayerSettings { Speed = 4.0, MinHoldMs = 40 }, out stats);
            var shortUp = shortSchedule.FindAll(e => e.Kind == ScheduledEventKind.KeyUp)[0];
            Check(shortUp.WallMs >= 40 - 0.001, "极短音也被撑到最短按住时长", shortUp.WallMs.ToString(CultureInfo.InvariantCulture));
        }

        #endregion

        #region 试听设备自测（排查“试听没声音”）

        /// <summary>
        /// 真实设备试听自测：用系统合成器放出 4 个音，并把「实际发给设备的事件」逐条打印出来。
        /// 听不到声音时用它判断：是没发事件、还是设备/音量的问题。
        /// </summary>
        private static int RunPreviewTest()
        {
            WriteLine("=== 试听设备自测（会真的出声，约 2 秒）===");

            var notes = new List<TimedNote>
            {
                new TimedNote(0, 400, 60, 0),
                new TimedNote(500, 900, 64, 0),
                new TimedNote(1000, 1400, 67, 0),
                new TimedNote(1500, 1900, 72, 0)
            };

            var player = new Services.PreviewPlayer();
            WriteLine("输出设备：" + (player.IsAvailable ? player.DeviceName : "(不可用) " + player.UnavailableReason));
            if (!player.IsAvailable)
                return 2;

            // 先看这段试听会被写成什么（分辨率/时刻），再真的发出去
            var previewFile = Services.PreviewPlayer.BuildPreviewFile(notes);
            var division = previewFile.TimeDivision as TicksPerQuarterNoteTimeDivision;
            WriteLine("MIDI 分辨率：" + (division != null ? division.TicksPerQuarterNote.ToString() : "?") + " tick/四分音符（应为 480）");

            var sent = new List<string>();
            var device = Services.PreviewPlayer.CurrentDevice;
            if (device != null)
            {
                device.EventSent += (sender, args) =>
                {
                    var e = args.Event;
                    var note = e as NoteOnEvent;
                    var noteOff = e as NoteOffEvent;
                    var control = e as ControlChangeEvent;

                    string text;
                    if (note != null) text = string.Format("NoteOn  {0} vel={1}", (int)note.NoteNumber, (int)note.Velocity);
                    else if (noteOff != null) text = string.Format("NoteOff {0}", (int)noteOff.NoteNumber);
                    else if (control != null) text = string.Format("CC{0}={1}", (int)control.ControlNumber, (int)control.ControlValue);
                    else text = e.EventType.ToString();

                    lock (sent) sent.Add(text);
                };
            }

            player.Play(notes, 0);
            System.Threading.Thread.Sleep(2400);
            player.Stop();

            WriteLine("");
            WriteLine("实际发给设备的 " + sent.Count + " 条事件：");
            foreach (var line in sent)
                WriteLine("  " + line);

            var noteOns = sent.FindAll(s => s.StartsWith("NoteOn"));
            var noteOffs = sent.FindAll(s => s.StartsWith("NoteOff"));
            WriteLine("");
            WriteLine("NoteOn " + noteOns.Count + " 条，NoteOff " + noteOffs.Count + " 条");

            var ok = noteOns.Count == notes.Count;
            WriteLine(ok
                ? "设备已收到全部音符。若此时听不到声音：检查 Windows 音量合成器里 “Microsoft GS Wavetable Synth / SWMIDI” 的音量，或系统默认输出设备是否切到了别的声卡。"
                : "事件没有全部发出去，问题在程序侧。");

            player.Dispose();
            return ok ? 0 : 1;
        }

        #endregion

        #region 试听文件导出（排查“试听没声音”）

        /// <summary>
        /// 把「试听会发给合成器的那段 MIDI」写成文件，便于外部工具核对事件与时刻。
        /// 用法：--previewfile &lt;曲目.mid&gt; [--out 输出.mid] [--speed 1.0] [--transpose 0]
        /// </summary>
        private static int RunPreviewFile(string[] args)
        {
            var path = GetPositional(args, 0);
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
            {
                WriteLine("用法：--previewfile <曲目.mid> [--midi 输出.mid] [--speed 1.0] [--transpose 0]  （--out 留给报告文件）");
                return 2;
            }

            var settings = new PlayerSettings
            {
                Speed = ParseDouble(GetOption(args, "--speed"), 1.0),
                Transpose = ParseInt(GetOption(args, "--transpose"), 0),
                BaseNote = ParseInt(GetOption(args, "--base"), 60)
            };

            var file = SongLibrary.Load(path);
            var tracks = SongLibrary.DescribeTracks(file);
            var recommended = SongLibrary.RecommendTrack(tracks);
            var notes = SongLibrary.ExtractNotes(file, recommended >= 0 ? new List<int> { recommended } : new List<int>());

            var player = new HarmonicaPlayer();
            player.Settings = settings;
            player.SetSong(notes, SongLibrary.GetDurationMs(file));

            var preview = player.BuildPreviewNotes();
            var outPath = GetOption(args, "--midi");
            if (string.IsNullOrEmpty(outPath))
                outPath = Path.Combine(Path.GetTempPath(), "dfhb-preview.mid");

            if (File.Exists(outPath))
                File.Delete(outPath);

            Services.PreviewPlayer.BuildPreviewFile(preview).Write(outPath);

            WriteLine("曲目音符 " + notes.Count + "，试听音符 " + preview.Count + "（已按和弦归并/移调/折叠）");
            WriteLine("速度 " + settings.Speed + "，移调 " + settings.Transpose + "，音域基准 " + settings.BaseNote);
            WriteLine("试听 MIDI 已写入：" + outPath);
            WriteLine("第一个音：" + (preview.Count > 0
                ? string.Format(CultureInfo.InvariantCulture, "MIDI {0}，{1:0.0}ms ~ {2:0.0}ms", preview[0].NoteNumber, preview[0].StartMs, preview[0].EndMs)
                : "(无)"));

            player.Dispose();
            return preview.Count > 0 ? 0 : 1;
        }

        #endregion

        #region 指法映射（供外部脚本/黄金样本交叉验证）

        /// <summary>
        /// 读入一份音符表（每行 pitch[,startMs,durationMs]），跑完整条乐理链路
        /// （和弦归并 → 移调/音域 → 动态规划指法），输出每个音选定的按键与修饰键。
        /// 参数：--transpose N（默认 0）、--base N（默认 60）、--fold（默认关）、--best（额外输出最佳移调）
        /// </summary>
        private static int RunMapNotes(string[] args)
        {
            var path = GetPositional(args, 0);
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
            {
                WriteLine("用法：--mapnotes <音符表.csv> [--csv 结果.csv] [--transpose N] [--base N] [--fold] [--best]");
                return 2;
            }

            var notes = new List<TimedNote>();
            foreach (var raw in File.ReadAllLines(path))
            {
                var line = raw.Trim();
                if (line.Length == 0 || line.StartsWith("#") || line.StartsWith("pitch"))
                    continue;

                var parts = line.Split(new[] { ',', ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 0)
                    continue;

                int pitch;
                if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out pitch))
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
            sorted.Sort(delegate(TimedNote a, TimedNote b)
            {
                var byStart = a.StartMs.CompareTo(b.StartMs);
                return byStart != 0 ? byStart : b.NoteNumber.CompareTo(a.NoteNumber);
            });

            int chordDropped;
            var collapsed = HarmonicaPlayer.CollapseToMonophonic(sorted, settings.Chord, settings.ChordWindowMs, out chordDropped);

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

            var sb = new StringBuilder();
            sb.AppendLine("index,pitch,pitch_effective,start,duration,key,octave,sharp,cost_total,modifier_changes,playable");
            for (var i = 0; i < kept.Count; i++)
            {
                var position = fingering.Positions[i];
                sb.AppendLine(string.Join(",",
                    HarmonicaPlayer.CsvField(i.ToString(CultureInfo.InvariantCulture)),
                    HarmonicaPlayer.CsvField(kept[i].NoteNumber.ToString(CultureInfo.InvariantCulture)),
                    HarmonicaPlayer.CsvField((kept[i].NoteNumber + settings.Transpose).ToString(CultureInfo.InvariantCulture)),
                    HarmonicaPlayer.CsvField(kept[i].StartMs.ToString("0.###", CultureInfo.InvariantCulture)),
                    HarmonicaPlayer.CsvField(kept[i].DurationMs.ToString("0.###", CultureInfo.InvariantCulture)),
                    HarmonicaPlayer.CsvField(HarmonicaKeyMap.KeyLabel(position.Key)),
                    HarmonicaPlayer.CsvField(HarmonicaKeyMap.OctaveModifierOf(position.Modifiers).ToString(CultureInfo.InvariantCulture)),
                    HarmonicaPlayer.CsvField(HarmonicaKeyMap.IsSharp(position.Modifiers) ? "1" : "0"),
                    HarmonicaPlayer.CsvField(fingering.Cost.ToString("0.######", CultureInfo.InvariantCulture)),
                    HarmonicaPlayer.CsvField(fingering.ModifierChanges.ToString(CultureInfo.InvariantCulture)),
                    HarmonicaPlayer.CsvField(fingering.Playable[i] ? "1" : "0")));
            }

            File.WriteAllText(outputPath, sb.ToString(), new UTF8Encoding(true));

            WriteLine("输入音符 " + notes.Count + "，和弦归并后 " + collapsed.Count + "，音域外丢弃 " + dropped +
                      "，和弦省略 " + chordDropped);
            WriteLine("指法代价 " + fingering.Cost.ToString("0.######", CultureInfo.InvariantCulture) +
                      "，修饰键切换 " + fingering.ModifierChanges);
            WriteLine("结果已写入：" + outputPath);

            if (HasFlag(args, "--best"))
                WriteLine("bestTranspose=" + HarmonicaPlayer.SuggestTranspose(notes, settings).ToString(CultureInfo.InvariantCulture));

            if (HasFlag(args, "--best-reference"))
            {
                WriteLine("bestTransposeReference=" + HarmonicaPlayer
                    .SuggestTranspose(notes, settings, HarmonicaOptimizer.TransposeStrategy.Reference)
                    .ToString(CultureInfo.InvariantCulture));
            }

            return 0;
        }

        private static bool HasFlag(string[] args, string name)
        {
            foreach (var arg in args)
            {
                if (string.Equals(arg, name, StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            return false;
        }

        #endregion

        #region 演练

        private static int RunDryRun(string[] args)
        {
            var path = GetPositional(args, 0);
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
            {
                WriteLine("用法：--dryrun <midi 文件> [--out <报告>] [--csv <导出>] [--speed 1.0] [--transpose 0] [--base 60] [--chord highest|lowest|defer]");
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
                settings.Chord = (ChordMode)Enum.Parse(typeof(ChordMode), chord, true);

            var file = SongLibrary.Load(path);
            var tracks = SongLibrary.DescribeTracks(file);
            WriteLine("文件：" + path);
            foreach (var track in tracks)
                WriteLine(string.Format("  音轨 {0}：{1}，{2} 个音{3}", track.Index,
                    string.IsNullOrEmpty(track.Name) ? "（未命名）" : track.Name, track.NoteCount,
                    track.IsPercussion ? "（打击乐）" : ""));

            var recommended = SongLibrary.RecommendTrack(tracks);
            WriteLine("推荐音轨：" + recommended);

            var selected = recommended >= 0 ? new List<int> { recommended } : new List<int>();
            var notes = SongLibrary.ExtractNotes(file, selected);
            var duration = SongLibrary.GetDurationMs(file);

            ScheduleStats stats;
            var schedule = HarmonicaPlayer.BuildSchedule(notes, duration, settings, out stats);

            WriteLine("");
            WriteLine("设置：速度 " + settings.Speed + "，移调 " + settings.Transpose + "，基准音 " + settings.BaseNote +
                      "，和弦 " + settings.Chord);
            WriteLine(stats.ToString());
            WriteLine("");
            WriteLine("前 24 个事件：");
            WriteLine("  wall_ms  song_ms  动作        按键");
            for (var i = 0; i < Math.Min(24, schedule.Count); i++)
            {
                var e = schedule[i];
                WriteLine(string.Format(CultureInfo.InvariantCulture, "  {0,7:0.0}  {1,7:0.0}  {2,-10}  {3}",
                    e.WallMs, e.SongMs, e.Kind,
                    e.Kind == ScheduledEventKind.KeyDown || e.Kind == ScheduledEventKind.KeyUp
                        ? HarmonicaKeyMap.KeyLabel(e.Key) + " " + HarmonicaKeyMap.ModifierLabel(e.Modifiers) +
                          " → " + HarmonicaKeyMap.SolfegeName(e.Offset)
                        : e.Button.ToString()));
            }

            var csv = GetOption(args, "--csv");
            if (!string.IsNullOrEmpty(csv))
            {
                var player = new HarmonicaPlayer();
                player.SetSong(notes, duration);
                player.Settings = settings;
                player.ExportCsv(csv);
                WriteLine("");
                WriteLine("事件表已导出：" + csv);
                player.Dispose();
            }

            WriteLine("");
            WriteLine(stats.NotesPlayed > 0 ? "演练通过（未发送任何按键）。" : "没有可演奏的音符。");
            return stats.NotesPlayed > 0 ? 0 : 1;
        }

        #endregion

        #region 回环（真实发送 + 读回）

        private static int RunLoopback()
        {
            WriteLine("=== 输入回环自测（会真实发送按键，请勿在游戏前台运行）===");

            var originalForeground = NativeInput.GetForegroundWindowHandle();
            var foregroundProcess = FocusGuard.ForegroundProcessName();
            WriteLine("当前前台进程：" + (string.IsNullOrEmpty(foregroundProcess) ? "(未知)" : foregroundProcess));

            // 环境自检：注入的按键能否被自己读回。若前台是另一个（通常权限更高的）窗口，
            // 低权限进程注入的输入不会生效也不会被自己观察到 —— 这是 Windows 的规则，不是故障。
            NativeInput.EnsureKeyDown(HarmonicaKey.Z);
            System.Threading.Thread.Sleep(20);
            var probeOk = NativeInput.IsKeyDown(HarmonicaKey.Z);
            NativeInput.EnsureKeyUp(HarmonicaKey.Z);

            if (!probeOk)
            {
                WriteLine("");
                WriteLine("环境不满足：按下 Z 后读回不到按下状态。");
                WriteLine("  前台窗口进程：" + (string.IsNullOrEmpty(foregroundProcess) ? "(未知)" : foregroundProcess));
                WriteLine("  本程序是否以管理员运行：" + (NativeInput.IsProcessElevated() ? "是" : "否"));
                WriteLine("");
                WriteLine("这通常发生在：前台是权限更高的窗口（例如以管理员运行的游戏），");
                WriteLine("低权限进程注入的按键既不会到达它，也不会被自己读到。");
                WriteLine("请把前台切到桌面或本程序窗口后重跑；要往游戏里发按键，请以管理员运行正式版。");
                return 2;   // 环境不满足，不算失败
            }

            var failures = 0;

            // 1) 每个音位键
            foreach (var key in HarmonicaKeyMap.Keys)
            {
                NativeInput.EnsureKeyDown(key);
                System.Threading.Thread.Sleep(20);
                var downObserved = NativeInput.IsKeyDown(key);
                NativeInput.EnsureKeyUp(key);
                System.Threading.Thread.Sleep(20);
                var upObserved = !NativeInput.IsKeyDown(key);

                var ok = downObserved && upObserved && NativeInput.LastError == 0;
                WriteLine(string.Format("  键 {0}: 按下={1} 松开={2} 错误={3} {4}",
                    HarmonicaKeyMap.KeyLabel(key), downObserved, upObserved, NativeInput.LastError, ok ? "OK" : "失败"));
                if (!ok) failures++;
            }

            // 2) 鼠标三键
            foreach (var button in new[] { MouseButton.Left, MouseButton.Middle, MouseButton.Right })
            {
                NativeInput.EnsureMouseDown(button);
                System.Threading.Thread.Sleep(20);
                var downObserved = NativeInput.IsMouseDown(button);
                NativeInput.EnsureMouseUp(button);
                System.Threading.Thread.Sleep(20);
                var upObserved = !NativeInput.IsMouseDown(button);

                var ok = downObserved && upObserved && NativeInput.LastError == 0;
                WriteLine(string.Format("  鼠标 {0}: 按下={1} 松开={2} 错误={3} {4}",
                    button, downObserved, upObserved, NativeInput.LastError, ok ? "OK" : "失败"));
                if (!ok) failures++;
            }

            // 3) 组合：右键 + 逗号（高高音 do），确认修饰键与音位键能同时按下
            NativeInput.EnsureMouseDown(MouseButton.Right);
            System.Threading.Thread.Sleep(25);
            NativeInput.EnsureKeyDown(HarmonicaKey.Comma);
            System.Threading.Thread.Sleep(20);
            var comboOk = NativeInput.IsMouseDown(MouseButton.Right) && NativeInput.IsKeyDown(HarmonicaKey.Comma);
            NativeInput.EnsureKeyUp(HarmonicaKey.Comma);
            NativeInput.EnsureMouseUp(MouseButton.Right);
            System.Threading.Thread.Sleep(20);
            var comboReleased = !NativeInput.IsMouseDown(MouseButton.Right) && !NativeInput.IsKeyDown(HarmonicaKey.Comma);
            WriteLine(string.Format("  组合键（右键 + 逗号）: 同时按下={0} 同时松开={1} {2}",
                comboOk, comboReleased, comboOk && comboReleased ? "OK" : "失败"));
            if (!comboOk || !comboReleased) failures++;

            // 4) 时序：按排程发三个音，测量实际间隔
            var notes = new List<TimedNote>
            {
                new TimedNote(0, 60, 60, 0),
                new TimedNote(200, 260, 62, 0),
                new TimedNote(400, 460, 64, 0)
            };
            var settings = new PlayerSettings { Speed = 1.0, MinHoldMs = 40, GapMs = 20, LeadMs = 25 };
            var player = new HarmonicaPlayer();
            player.SetSong(notes, 500);

            ScheduleStats stats;
            var schedule = HarmonicaPlayer.BuildSchedule(notes, 500, settings, out stats);
            var expectedKeyDowns = schedule.FindAll(e => e.Kind == ScheduledEventKind.KeyDown).Count;

            var captured = new List<double>();
            var watch = System.Diagnostics.Stopwatch.StartNew();
            foreach (var e in schedule)
            {
                var waitFor = e.WallMs - watch.Elapsed.TotalMilliseconds;
                while (waitFor > 1.5)
                {
                    System.Threading.Thread.Sleep(1);
                    waitFor = e.WallMs - watch.Elapsed.TotalMilliseconds;
                }

                while (watch.Elapsed.TotalMilliseconds < e.WallMs)
                    System.Threading.Thread.Yield();

                switch (e.Kind)
                {
                    case ScheduledEventKind.KeyDown:
                        NativeInput.EnsureKeyDown(e.Key);
                        captured.Add(watch.Elapsed.TotalMilliseconds);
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

            watch.Stop();
            var timingOk = captured.Count == expectedKeyDowns;
            WriteLine("");
            WriteLine(string.Format("  排程执行：期望 {0} 次按键，实际 {1} 次", expectedKeyDowns, captured.Count));
            for (var i = 0; i < captured.Count && i < 5; i++)
                WriteLine(string.Format("    第 {0} 个音在 {1:0.0}ms", i + 1, captured[i]));
            if (!timingOk) failures++;

            NativeInput.ReleaseAll();
            player.Dispose();

            if (originalForeground != IntPtr.Zero)
            {
                // 不主动抢焦点，只报告
                WriteLine("（前台窗口未改动）");
            }

            WriteLine("");
            WriteLine(failures == 0 ? "回环自测通过：输入注入与读回一致。" : string.Format("回环自测失败 {0} 项。", failures));
            return failures == 0 ? 0 : 1;
        }

        #endregion

        #region 工具

        private static HarmonicaPosition Resolve(int offset)
        {
            return ResolveOffset(offset, HarmonicaModifier.None);
        }

        private static HarmonicaPosition Resolve(int offset, HarmonicaModifier current)
        {
            return ResolveOffset(offset, current);
        }

        private static HarmonicaPosition ResolveOffset(int offset, HarmonicaModifier current)
        {
            HarmonicaPosition position;
            HarmonicaKeyMap.TryResolve(offset, current, out position);
            return position;
        }

        private static void Check(bool condition, string description, string detail)
        {
            if (condition)
            {
                WriteLine("  [通过] " + description);
                return;
            }

            _failures++;
            WriteLine("  [失败] " + description + " -> " + detail);
        }

        private static void WriteLine(string text)
        {
            Output.AppendLine(text);
        }

        private static string GetOption(string[] args, string name)
        {
            for (var i = 0; i < args.Length - 1; i++)
            {
                if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase))
                    return args[i + 1];
            }

            return null;
        }

        private static string GetPositional(string[] args, int index)
        {
            var seen = 0;
            for (var i = 1; i < args.Length; i++)
            {
                if (args[i].StartsWith("-", StringComparison.Ordinal))
                {
                    i++;   // 跳过选项的值
                    continue;
                }

                if (seen == index)
                    return args[i];
                seen++;
            }

            return null;
        }

        private static int ParseInt(string value, int fallback)
        {
            int parsed;
            return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed) ? parsed : fallback;
        }

        private static double ParseDouble(string value, double fallback)
        {
            double parsed;
            return double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out parsed) ? parsed : fallback;
        }

        #endregion
    }
}
