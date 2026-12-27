using Avalonia;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using DFHarmonicaBot.Harmonica;
using DFHarmonicaBot.Services;
using DFHarmonicaBot.ViewModels;
using DFHarmonicaBot.Views;
using Xunit;

[assembly: AvaloniaTestApplication(typeof(DFHarmonicaBot.Tests.TestAppBuilder))]

namespace DFHarmonicaBot.Tests;

public sealed class TestAppBuilder
{
    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions());
}

public sealed class HeadlessUiTests
{
    [AvaloniaFact]
    public void MainWindowLoadsAndFixesUiBugs_Bug15_Bug19()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "dfhb-ui-test-" + Guid.NewGuid().ToString("N"));
        var input = new FakeInputBackend();
        var preview = new FakePreviewBackend();
        var store = new SettingsStore(tempDir);

        try
        {
            using var vm = new MainViewModel(
                input,
                new NullFocusGuard(),
                new NullHotkeyManager(),
                _ => preview,
                store);

            var window = new MainWindow { DataContext = vm };
            window.Show();

            // 定位仓库内示例 MIDI 文件
            var dir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string? sampleMidi = null;
            for (var i = 0; i < 8 && dir != null; i++)
            {
                var candidate = Path.Combine(dir, "docs", "示例-音阶与半音.mid");
                if (File.Exists(candidate))
                {
                    sampleMidi = candidate;
                    break;
                }
                dir = Directory.GetParent(dir)?.FullName;
            }
            Assert.NotNull(sampleMidi);

            vm.LoadFileSync(sampleMidi!);
            Assert.NotEmpty(vm.MidiTracks);
            // BUG-19(1)：推荐音轨必须真正显示 ★
            Assert.Contains(vm.MidiTracks, t => t.DisplayName.StartsWith("★ ", StringComparison.Ordinal));

            // BUG-19(3)：手改 MinHoldMs 必须立即把档位切换为「自定义」（索引 3）
            vm.MinHoldMs = 37;
            Assert.Equal(3, vm.SelectedTimingTierIndex);

            // BUG-15：试听模式下以 2.0x 倍速播放，MaximumTime / TotalTime 与进度条口径统一为排程物理毫秒
            vm.Speed = 2.0;
            vm.PreviewToggle();
            Assert.True(vm.PreviewActive);
            var expectedWallSec = vm.Player.Stats.ScheduleEndMs / 1000.0;
            Assert.Equal(expectedWallSec, vm.MaximumTime, 2);

            // StepForward / Rewind 在试听模式下均可生效（BUG-19(4)）
            vm.StepForward();
            Assert.True(preview.SeekCount >= 1);
            vm.Rewind();
            Assert.Equal(0.0, vm.SongSlider, 3);

            vm.Stop();
            Assert.False(vm.PreviewActive);

            // 主题切换正常工作（含浅色主题渲染验证）
            var prevTheme = vm.ThemeMode;
            vm.ToggleTheme();
            Assert.NotEqual(prevTheme, vm.ThemeMode);
            window.RequestedThemeVariant = vm.ThemeMode == AppThemeMode.Light
                ? Avalonia.Styling.ThemeVariant.Light
                : Avalonia.Styling.ThemeVariant.Dark;
            window.UpdateLayout();

            // SeekToWallMs 在非试听模式下 2.0x 速度应正确映射为歌曲时间
            vm.SeekToWallMs(1000.0);
            Assert.InRange(vm.Player.PositionMs, 1900.0, 2100.0);

            // AuditionKey 应按 BaseNote + offset 发声（不受歌曲移调影响），结束后清除高亮
            vm.Transpose = 5;
            vm.BaseNote = 60;
            vm.AuditionKey(HarmonicaKey.X, HarmonicaModifier.None);
            Assert.Equal(HarmonicaKey.X, vm.ActiveKey);
            Assert.Equal(62, preview.LastNotes[0].NoteNumber);
            preview.TriggerFinished();
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.Null(vm.ActiveKey);
            Assert.Equal(HarmonicaModifier.None, vm.ActiveModifiers);

            window.Close();
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, true);
        }
    }
}
