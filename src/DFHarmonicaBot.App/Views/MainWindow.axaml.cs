using System.ComponentModel;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using DFHarmonicaBot.Services;
using DFHarmonicaBot.ViewModels;

namespace DFHarmonicaBot.Views;

public sealed partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();

        TimelineControl.SeekRequested += ms => ViewModel?.SeekToWallMs(ms);
        KeyboardControl.KeyAuditioned += (key, mod) => ViewModel?.AuditionKey(key, mod);

        SongProgressSlider.AddHandler(InputElement.PointerPressedEvent, OnSliderPointerPressed, RoutingStrategies.Tunnel | RoutingStrategies.Bubble, handledEventsToo: true);
        SongProgressSlider.AddHandler(InputElement.PointerReleasedEvent, OnSliderPointerReleased, RoutingStrategies.Tunnel | RoutingStrategies.Bubble, handledEventsToo: true);
        SongProgressSlider.AddHandler(InputElement.PointerCaptureLostEvent, OnSliderPointerCaptureLost, RoutingStrategies.Bubble, handledEventsToo: true);
        SongProgressSlider.KeyUp += OnSliderKeyUp;

        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AddHandler(DragDrop.DropEvent, OnDrop);
        Closing += OnWindowClosing;
    }

    private MainViewModel? ViewModel => DataContext as MainViewModel;

    private async void OnOpenFileClick(object? sender, RoutedEventArgs e)
    {
        var vm = ViewModel;
        if (vm == null) return;

        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "选择 MIDI 文件",
            AllowMultiple = false,
            FileTypeFilter = new[]
            {
                new FilePickerFileType("MIDI 文件") { Patterns = new[] { "*.mid", "*.midi", "*.kar", "*.rmi" } },
                FilePickerFileTypes.All
            }
        });

        var path = files.FirstOrDefault()?.TryGetLocalPath();
        if (!string.IsNullOrEmpty(path))
            await vm.LoadFileAsync(path);
    }

    private void OnRecentMenuClick(object? sender, RoutedEventArgs e)
    {
        var vm = ViewModel;
        if (vm == null || sender is not Control anchor)
            return;

        var menu = new ContextMenu();
        var items = new List<MenuItem>();
        if (vm.RecentFiles.Count == 0)
        {
            items.Add(new MenuItem { Header = "（暂无最近打开的文件）", IsEnabled = false });
        }
        else
        {
            foreach (var file in vm.RecentFiles)
            {
                var captured = file;
                var item = new MenuItem { Header = Path.GetFileName(captured) };
                ToolTip.SetTip(item, captured);
                item.Click += async (_, _) => await vm.LoadFileAsync(captured);
                items.Add(item);
            }
        }

        menu.ItemsSource = items;
        menu.Open(anchor);
    }

    private async void OnExportCsvClick(object? sender, RoutedEventArgs e)
    {
        var vm = ViewModel;
        if (vm == null) return;

        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "导出按键事件表 CSV",
            SuggestedFileName = vm.SongName + "-按键表.csv",
            FileTypeChoices = new[] { new FilePickerFileType("CSV 文件") { Patterns = new[] { "*.csv" } } }
        });

        var path = file?.TryGetLocalPath();
        if (!string.IsNullOrEmpty(path))
            vm.ExportCsvTo(path);
    }

    private async void OnExportMidiClick(object? sender, RoutedEventArgs e)
    {
        var vm = ViewModel;
        if (vm == null) return;

        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "导出试听 MIDI",
            SuggestedFileName = vm.SongName + "-试听.mid",
            FileTypeChoices = new[] { new FilePickerFileType("MIDI 文件") { Patterns = new[] { "*.mid" } } }
        });

        var path = file?.TryGetLocalPath();
        if (!string.IsNullOrEmpty(path))
            vm.ExportPreviewMidiTo(path);
    }

    private void OnOpenDataFolderClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            var dir = SettingsStore.Default.Folder;
            Directory.CreateDirectory(dir);
            if (OperatingSystem.IsWindows())
                Process.Start(new ProcessStartInfo("explorer.exe", dir) { UseShellExecute = true });
            else
                ViewModel?.AppendLog("设置目录：" + dir);
        }
        catch (Exception ex)
        {
            ViewModel?.AppendLog("打开设置目录失败：" + ex.Message);
        }
    }

    private void OnSliderPointerPressed(object? sender, PointerPressedEventArgs e)
        => ViewModel?.BeginSliderDrag();

    private void OnSliderPointerReleased(object? sender, PointerReleasedEventArgs e)
        => ViewModel?.EndSliderDrag(SongProgressSlider.Value);

    private void OnSliderPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
        => ViewModel?.EndSliderDrag(SongProgressSlider.Value);

    private void OnSliderKeyUp(object? sender, KeyEventArgs e)
    {
        if (e.Key is Key.Left or Key.Right or Key.Home or Key.End or Key.PageUp or Key.PageDown)
            ViewModel?.SeekToSeconds(SongProgressSlider.Value);
    }

    private void OnLogTextPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == TextBox.TextProperty && sender is TextBox tb)
            tb.CaretIndex = tb.Text?.Length ?? 0;
    }

    private static void OnDragOver(object? sender, DragEventArgs e)
    {
        e.DragEffects = e.DataTransfer.Contains(DataFormat.File) ? DragDropEffects.Copy : DragDropEffects.None;
    }

    private async void OnDrop(object? sender, DragEventArgs e)
    {
        var vm = ViewModel;
        if (vm == null) return;

        var path = e.DataTransfer.TryGetFiles()?.FirstOrDefault()?.TryGetLocalPath();
        if (!string.IsNullOrEmpty(path) && File.Exists(path))
            await vm.LoadFileAsync(path);
    }

    private void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        ViewModel?.Dispose();
    }
}
