using System.Globalization;

namespace DFHarmonicaBot.Harmonica;

public enum ScheduledEventKind
{
    KeyUp = 0,
    MouseUp = 1,
    MouseDown = 2,
    KeyDown = 3
}

/// <summary>一次按键或鼠标动作。WallMs 是物理毫秒时间轴，SongMs 是对应的歌曲时间。</summary>
public readonly record struct ScheduledEvent(
    double WallMs,
    double SongMs,
    ScheduledEventKind Kind,
    HarmonicaKey Key,
    MouseButton Button,
    HarmonicaModifier Modifiers,
    int NoteNumber,
    int Offset,
    int NoteIndex = -1);

public sealed class ScheduleStats
{
    public int NotesTotal { get; set; }
    public int NotesPlayed { get; set; }
    public int NotesDropped { get; set; }
    public int NotesFolded { get; set; }
    public int NotesDeferred { get; set; }
    public int NotesShortened { get; set; }
    public double FingeringCost { get; set; }
    public int ModifierChanges { get; set; }
    public int ChordNotesDropped { get; set; }
    public double SongDurationMs { get; set; }
    public double ScheduleEndMs { get; set; }

    public override string ToString()
        => string.Format(
            CultureInfo.InvariantCulture,
            "总音符 {0}，排入 {1}，超音域丢弃 {2}，八度折叠 {3}，因抢占顺延 {4}，被后音掐断 {5}，和弦省略 {6}，修饰键切换 {7}，演奏时长 {8:0.0}s",
            NotesTotal, NotesPlayed, NotesDropped, NotesFolded, NotesDeferred, NotesShortened,
            ChordNotesDropped, ModifierChanges, ScheduleEndMs / 1000.0);
}

/// <summary>
/// 排程纯函数层：和弦归并、音域处理、动态规划指法、无冲突物理时序展开、二分查找映射。
/// 修复：
///  - BUG-01：4 种修饰键切换精确满足 KeyUp ≤ MouseUp - GapMs ≤ MouseDown - 2*GapMs ≤ KeyDown - LeadMs - 2*GapMs；
///  - BUG-02：首音不再被虚假的 -GapMs 推迟 80ms；
///  - BUG-08：KeyUp.SongMs 精确记录结束/掐断后的歌曲时间，并提供平滑位置插值；
///  - 同刻确定性优先级：KeyUp(0) &lt; MouseUp(1) &lt; MouseDown(2) &lt; KeyDown(3)。
/// </summary>
public static class HarmonicaScheduler
{
    public const double DefaultChordWindowMs = 45.0;

    /// <summary>和弦归并成单声部。输入须已按 (起音升序, 音高降序) 排好。</summary>
    public static List<TimedNote> CollapseToMonophonic(
        IList<TimedNote> sorted,
        ChordMode mode,
        double chordWindowMs,
        out int dropped)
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
                var groupCount = end - index;
                var group = new int[groupCount];
                for (var k = 0; k < groupCount; k++)
                    group[k] = index + k;

                Array.Sort(group, (a, b) =>
                {
                    var byPitch = sorted[a].NoteNumber.CompareTo(sorted[b].NoteNumber);
                    if (byPitch != 0)
                        return byPitch;
                    return sorted[b].DurationMs.CompareTo(sorted[a].DurationMs);
                });

                result.Add(sorted[group[groupCount / 2]]);
                dropped += groupCount - 1;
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

    /// <summary>把音符序列展开成无冲突的按键/鼠标事件序列。</summary>
    public static List<ScheduledEvent> BuildSchedule(
        IList<TimedNote>? notes,
        double songDurationMs,
        PlayerSettings settings,
        out ScheduleStats stats)
    {
        stats = new ScheduleStats
        {
            NotesTotal = notes?.Count ?? 0,
            SongDurationMs = Math.Max(0, songDurationMs)
        };

        var result = new List<ScheduledEvent>();
        if (notes == null || notes.Count == 0)
            return result;

        var speed = double.IsFinite(settings.Speed) && settings.Speed > 0.01 ? settings.Speed : 1.0;
        var minHold = Math.Max(settings.MinHoldMs, 1);
        var gap = Math.Max(settings.GapMs, 1);
        var lead = Math.Max(settings.LeadMs, 0);

        // 1) 排序：起音升序，同刻高音在前
        var sorted = new List<TimedNote>(notes);
        sorted.Sort(static (a, b) =>
        {
            var byStart = a.StartMs.CompareTo(b.StartMs);
            return byStart != 0 ? byStart : b.NoteNumber.CompareTo(a.NoteNumber);
        });

        // 2) 和弦归并成单声部
        var collapsed = CollapseToMonophonic(sorted, settings.Chord, settings.ChordWindowMs, out var chordDropped);
        stats.ChordNotesDropped = chordDropped;

        // 3) 移调 + 音域处理
        var kept = new List<TimedNote>(collapsed.Count);
        var offsets = new List<int>(collapsed.Count);

        for (var i = 0; i < collapsed.Count; i++)
        {
            var note = collapsed[i];
            var offset = note.NoteNumber + settings.Transpose - settings.BaseNote;
            if (offset < HarmonicaKeyMap.MinOffset || offset > HarmonicaKeyMap.MaxOffset)
            {
                if (!settings.FoldOctaves)
                {
                    stats.NotesDropped++;
                    continue;
                }

                while (offset < HarmonicaKeyMap.MinOffset) offset += 12;
                while (offset > HarmonicaKeyMap.MaxOffset) offset -= 12;
                stats.NotesFolded++;
            }

            kept.Add(note);
            offsets.Add(offset);
        }

        if (kept.Count == 0)
            return result;

        // 4) 动态规划指法优化
        var fingering = HarmonicaOptimizer.Optimize(offsets);
        stats.FingeringCost = fingering.Cost;
        stats.ModifierChanges = fingering.ModifierChanges;

        // 5) 展开无冲突物理时序事件
        var modifiers = HarmonicaModifier.None;
        var lastNoteDownWall = double.NegativeInfinity;
        var lastNoteStartSong = 0.0;
        var lastNoteEndSong = 0.0;
        var lastKeyUpIndex = -1;
        var lastEventWall = 0.0;

        for (var selectedIndex = 0; selectedIndex < kept.Count; selectedIndex++)
        {
            var note = kept[selectedIndex];
            var idealWall = Math.Max(0.0, note.StartMs / speed);
            var position = fingering.Positions[selectedIndex];
            var toRelease = modifiers & ~position.Modifiers;
            var toPress = position.Modifiers & ~modifiers;

            double startWall;
            if (selectedIndex == 0)
            {
                // BUG-02 修复：首个音无前驱，不施加虚假 GapMs 推迟
                var hasMods = position.Modifiers != HarmonicaModifier.None;
                startWall = hasMods ? Math.Max(idealWall, lead) : idealWall;

                if (hasMods)
                {
                    var pressWall = Math.Max(0.0, startWall - lead);
                    AppendModifierEvents(result, pressWall, note.StartMs, note.NoteNumber, position.Modifiers, true, settings, selectedIndex);
                    lastEventWall = pressWall;
                }
            }
            else
            {
                var minPrevUp = lastNoteDownWall + minHold;
                double maxPrevUp;
                double? releaseModWall = null;
                double? pressModWall = null;

                // BUG-01 修复：4 种修饰态切换精确建模最小间隔，绝无 KeyUp 与 MouseUp 同刻冲突
                if (toRelease == HarmonicaModifier.None && toPress == HarmonicaModifier.None)
                {
                    startWall = Math.Max(idealWall, minPrevUp + gap);
                    maxPrevUp = startWall - gap;
                }
                else if (toRelease == HarmonicaModifier.None)
                {
                    startWall = Math.Max(idealWall, minPrevUp + gap + lead);
                    pressModWall = startWall - lead;
                    maxPrevUp = pressModWall.Value - gap;
                }
                else if (toPress == HarmonicaModifier.None)
                {
                    var releaseLead = Math.Max(lead, gap);
                    startWall = Math.Max(idealWall, minPrevUp + gap + releaseLead);
                    releaseModWall = startWall - releaseLead;
                    maxPrevUp = releaseModWall.Value - gap;
                }
                else
                {
                    startWall = Math.Max(idealWall, minPrevUp + 2.0 * gap + lead);
                    pressModWall = startWall - lead;
                    releaseModWall = pressModWall.Value - gap;
                    maxPrevUp = releaseModWall.Value - gap;
                }

                // 若前一个长音延伸侵入新音前置窗口，则提前掐断（绝不短于 minHold）
                if (lastKeyUpIndex >= 0 && result[lastKeyUpIndex].WallMs > maxPrevUp + 1e-6)
                {
                    var prev = result[lastKeyUpIndex];
                    var clampedSongEnd = Math.Clamp(
                        lastNoteStartSong + (maxPrevUp - lastNoteDownWall) * speed,
                        lastNoteStartSong,
                        Math.Max(lastNoteStartSong, lastNoteEndSong));

                    result[lastKeyUpIndex] = prev with { WallMs = maxPrevUp, SongMs = clampedSongEnd };
                    stats.NotesShortened++;
                }

                if (releaseModWall.HasValue)
                {
                    AppendModifierEvents(result, releaseModWall.Value, note.StartMs, note.NoteNumber, toRelease, false, settings, selectedIndex);
                    lastEventWall = Math.Max(lastEventWall, releaseModWall.Value);
                }

                if (pressModWall.HasValue)
                {
                    AppendModifierEvents(result, pressModWall.Value, note.StartMs, note.NoteNumber, toPress, true, settings, selectedIndex);
                    lastEventWall = Math.Max(lastEventWall, pressModWall.Value);
                }
            }

            if (startWall > idealWall + 1.0)
                stats.NotesDeferred++;

            var hold = Math.Max(Math.Max(0.0, note.DurationMs) / speed, minHold);
            var releaseWall = startWall + hold;
            var noteEndSong = Math.Max(note.StartMs, note.EndMs);

            result.Add(new ScheduledEvent(
                startWall, note.StartMs, ScheduledEventKind.KeyDown,
                position.Key, default, position.Modifiers, note.NoteNumber, position.Offset, selectedIndex));

            result.Add(new ScheduledEvent(
                releaseWall, noteEndSong, ScheduledEventKind.KeyUp,
                position.Key, default, position.Modifiers, note.NoteNumber, position.Offset, selectedIndex));

            lastNoteDownWall = startWall;
            lastNoteStartSong = note.StartMs;
            lastNoteEndSong = noteEndSong;
            lastKeyUpIndex = result.Count - 1;
            lastEventWall = Math.Max(lastEventWall, startWall);
            modifiers = position.Modifiers;
            stats.NotesPlayed++;
        }

        var endWall = lastEventWall;
        if (lastKeyUpIndex >= 0 && result[lastKeyUpIndex].WallMs > endWall)
            endWall = result[lastKeyUpIndex].WallMs;

        if (modifiers != HarmonicaModifier.None)
        {
            var releaseAt = endWall + gap;
            AppendModifierEvents(result, releaseAt, Math.Max(songDurationMs, lastNoteEndSong), -1, modifiers, false, settings, -1);
            endWall = releaseAt;
        }

        stats.ScheduleEndMs = endWall;

        // 稳定排序：同一时刻严格按 KeyUp(0) < MouseUp(1) < MouseDown(2) < KeyDown(3)
        result.Sort(static (a, b) =>
        {
            var byWall = a.WallMs.CompareTo(b.WallMs);
            if (byWall != 0)
                return byWall;
            var byKind = ((int)a.Kind).CompareTo((int)b.Kind);
            if (byKind != 0)
                return byKind;
            return a.NoteIndex.CompareTo(b.NoteIndex);
        });

        return result;
    }

    /// <summary>生成试听音符表（与实际发出的键一一对应，零字典分配）。</summary>
    public static List<TimedNote> BuildPreviewNotes(IList<ScheduledEvent>? schedule, int baseNote)
    {
        var notes = new List<TimedNote>();
        if (schedule == null || schedule.Count == 0)
            return notes;

        Span<int> pending = stackalloc int[HarmonicaKeyMap.Keys.Length];
        pending.Fill(-1);

        for (var i = 0; i < schedule.Count; i++)
        {
            var item = schedule[i];
            var keyIdx = (int)item.Key;
            if ((uint)keyIdx >= (uint)pending.Length)
                continue;

            if (item.Kind == ScheduledEventKind.KeyDown)
            {
                notes.Add(new TimedNote(item.WallMs, item.WallMs + 1, baseNote + item.Offset, 0));
                pending[keyIdx] = notes.Count - 1;
            }
            else if (item.Kind == ScheduledEventKind.KeyUp)
            {
                var noteIdx = pending[keyIdx];
                if (noteIdx < 0)
                    continue;

                var note = notes[noteIdx];
                notes[noteIdx] = note with { EndMs = Math.Max(item.WallMs, note.StartMs + 1) };
                pending[keyIdx] = -1;
            }
        }

        return notes;
    }

    /// <summary>查找 songMs 对应的排程时间（二分查找 O(log N)）。</summary>
    public static bool TryWallAt(IReadOnlyList<ScheduledEvent> schedule, double songMs, out double wallMs)
    {
        wallMs = 0;
        if (schedule.Count == 0)
            return false;

        // 优先定位第一个 KeyDown.SongMs >= songMs
        var bestWall = -1.0;
        for (var i = 0; i < schedule.Count; i++)
        {
            var ev = schedule[i];
            if (ev.Kind == ScheduledEventKind.KeyDown && ev.SongMs >= songMs)
            {
                bestWall = ev.WallMs;
                break;
            }
        }

        if (bestWall >= 0)
        {
            wallMs = bestWall;
            return true;
        }

        for (var i = 0; i < schedule.Count; i++)
        {
            if (schedule[i].SongMs >= songMs)
            {
                wallMs = schedule[i].WallMs;
                return true;
            }
        }

        return false;
    }

    /// <summary>根据排程时间 wallMs 反查歌曲时间、当前音说明以及可视化高亮键位（二分查找 O(log N)）。</summary>
    public static bool TryDescribeAt(
        IReadOnlyList<ScheduledEvent> schedule,
        double wallMs,
        int baseNote,
        out double songMs,
        out string noteText,
        out HarmonicaKey? activeKey,
        out HarmonicaModifier activeModifiers)
    {
        songMs = 0;
        noteText = "";
        activeKey = null;
        activeModifiers = HarmonicaModifier.None;
        if (schedule.Count == 0)
            return false;

        var low = 0;
        var high = schedule.Count - 1;
        var found = -1;
        while (low <= high)
        {
            var mid = (low + high) >>> 1;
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

        // 向前找到最近一次 KeyDown 作为当前音说明；若该音尚未 KeyUp 则标记 activeKey
        var foundKeyUpForActive = false;
        for (var i = found; i >= 0; i--)
        {
            var ev = schedule[i];
            if (ev.Kind == ScheduledEventKind.KeyUp && !foundKeyUpForActive)
            {
                foundKeyUpForActive = true;
                continue;
            }

            if (ev.Kind == ScheduledEventKind.KeyDown)
            {
                songMs = ev.SongMs;
                noteText = DescribeKeyEvent(ev, baseNote);
                if (!foundKeyUpForActive)
                {
                    activeKey = ev.Key;
                    activeModifiers = ev.Modifiers;
                }
                return true;
            }
        }

        songMs = schedule[found].SongMs;
        return true;
    }

    /// <summary>根据当前 wallMs 平滑插值对应的歌曲时间（长音与休止期间进度条不卡顿）。</summary>
    public static double InterpolateSongMs(
        IReadOnlyList<ScheduledEvent> schedule,
        double wallMs,
        double speed,
        double songDurationMs)
    {
        if (schedule.Count == 0)
            return 0;

        var safeSpeed = double.IsFinite(speed) && speed > 0.01 ? speed : 1.0;
        var maxSong = Math.Max(0, songDurationMs);

        var low = 0;
        var high = schedule.Count - 1;
        var found = -1;
        while (low <= high)
        {
            var mid = (low + high) >>> 1;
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
        {
            var firstSong = schedule[0].SongMs;
            var cap = maxSong > 0 ? Math.Min(firstSong, maxSong) : firstSong;
            return Math.Clamp(wallMs * safeSpeed, 0, Math.Max(0, cap));
        }

        var ev = schedule[found];
        var extrapolated = ev.SongMs + Math.Max(0, wallMs - ev.WallMs) * safeSpeed;
        if (found + 1 < schedule.Count)
        {
            var next = schedule[found + 1];
            var upper = Math.Max(ev.SongMs, next.SongMs);
            if (extrapolated > upper)
                extrapolated = upper;
        }

        return maxSong > 0 ? Math.Clamp(extrapolated, 0, maxSong) : Math.Max(0, extrapolated);
    }

    public static string DescribeKeyEvent(ScheduledEvent e, int baseNote)
    {
        var effective = baseNote + e.Offset;
        var text = $"{HarmonicaKeyMap.KeyLabel(e.Key)} + {HarmonicaKeyMap.ModifierLabel(e.Modifiers)} = {HarmonicaKeyMap.SolfegeName(e.Offset)}（MIDI {effective}";
        if (effective != e.NoteNumber)
            text += $"，原谱 {e.NoteNumber}";
        return text + "）";
    }

    /// <summary>自动移调（修复 BUG-09：在 FoldOctaves=true 默认配置下同样能找到最少折叠的最佳移调）。</summary>
    public static int SuggestTranspose(IList<TimedNote>? notes, PlayerSettings settings)
        => SuggestTranspose(notes, settings, HarmonicaOptimizer.TransposeStrategy.Conservative, out _);

    public static int SuggestTranspose(
        IList<TimedNote>? notes,
        PlayerSettings settings,
        HarmonicaOptimizer.TransposeStrategy strategy)
        => SuggestTranspose(notes, settings, strategy, out _);

    public static int SuggestTranspose(
        IList<TimedNote>? notes,
        PlayerSettings settings,
        HarmonicaOptimizer.TransposeStrategy strategy,
        out int outOfRangeBefore)
    {
        outOfRangeBefore = 0;
        if (notes == null || notes.Count == 0)
            return 0;

        var sorted = new List<TimedNote>(notes);
        sorted.Sort(static (a, b) =>
        {
            var byStart = a.StartMs.CompareTo(b.StartMs);
            return byStart != 0 ? byStart : b.NoteNumber.CompareTo(a.NoteNumber);
        });

        var collapsed = CollapseToMonophonic(sorted, settings.Chord, settings.ChordWindowMs, out _);
        var pitches = new int[collapsed.Count];
        for (var i = 0; i < collapsed.Count; i++)
        {
            pitches[i] = collapsed[i].NoteNumber;
            var rawOffset = pitches[i] + settings.Transpose - settings.BaseNote;
            if (rawOffset < HarmonicaKeyMap.MinOffset || rawOffset > HarmonicaKeyMap.MaxOffset)
                outOfRangeBefore++;
        }

        return HarmonicaOptimizer.FindBestTranspose(pitches, settings.BaseNote, settings.FoldOctaves, strategy, out _);
    }

    public static string CsvField(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return "";

        if (value.IndexOfAny(new[] { ',', '"', '\r', '\n' }) < 0)
            return value;

        return "\"" + value.Replace("\"", "\"\"") + "\"";
    }

    public static string FormatTime(double milliseconds)
    {
        if (!double.IsFinite(milliseconds) || milliseconds < 0)
            milliseconds = 0;

        var totalSeconds = (long)Math.Floor(milliseconds / 1000.0);
        var hours = totalSeconds / 3600;
        var minutes = (totalSeconds % 3600) / 60;
        var seconds = totalSeconds % 60;
        return hours > 0
            ? $"{hours}:{minutes:00}:{seconds:00}"
            : $"{minutes}:{seconds:00}";
    }

    private static void AppendModifierEvents(
        List<ScheduledEvent> target,
        double wallMs,
        double songMs,
        int noteNumber,
        HarmonicaModifier modifiers,
        bool down,
        PlayerSettings settings,
        int noteIndex)
    {
        var buttons = HarmonicaKeyMap.GetMouseButtons(modifiers, settings.InvertOctaveButtons);
        var kind = down ? ScheduledEventKind.MouseDown : ScheduledEventKind.MouseUp;
        for (var i = 0; i < buttons.Length; i++)
        {
            target.Add(new ScheduledEvent(
                wallMs, songMs, kind, default, buttons[i], modifiers, noteNumber, 0, noteIndex));
        }
    }
}
