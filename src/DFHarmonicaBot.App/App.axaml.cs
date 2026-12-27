using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Styling;
using DFHarmonicaBot.Harmonica;
using DFHarmonicaBot.Midi;
using DFHarmonicaBot.Platform.Windows;
using DFHarmonicaBot.Services;
using DFHarmonicaBot.ViewModels;
using DFHarmonicaBot.Views;

namespace DFHarmonicaBot;

public sealed partial class App : Application
{
    private Win32InputBackend? _inputBackend;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            _inputBackend = new Win32InputBackend();
            var focusGuard = new Win32FocusGuard();
            var hotkeyManager = new Win32HotkeyManager();
            var settingsStore = SettingsStore.Default;

            AppDomain.CurrentDomain.UnhandledException += (_, _) => _inputBackend.ReleaseAll();
            TaskScheduler.UnobservedTaskException += (_, args) =>
            {
                _inputBackend.ReleaseAll();
                args.SetObserved();
            };

            var vm = new MainViewModel(
                _inputBackend,
                focusGuard,
                hotkeyManager,
                CreatePreviewBackend,
                settingsStore,
                Program.StartupFile);

            ApplyTheme(vm.ThemeMode);
            vm.ThemeChanged += ApplyTheme;

            desktop.MainWindow = new MainWindow { DataContext = vm };
            desktop.Exit += (_, _) => _inputBackend.ReleaseAll();
        }

        base.OnFrameworkInitializationCompleted();
    }

    public void ApplyTheme(AppThemeMode mode)
    {
        RequestedThemeVariant = mode == AppThemeMode.Light ? ThemeVariant.Light : ThemeVariant.Dark;
    }

    private static IAudioPreviewBackend CreatePreviewBackend(PreviewAudioEngine engine)
    {
        if (!OperatingSystem.IsWindows())
            return new NullPreviewBackend("当前平台不支持音频输出。");

        return engine switch
        {
            PreviewAudioEngine.SystemMidi => new DryWetMidiPreviewBackend(),
            _ => new Win32WaveOutSynth()
        };
    }
}
