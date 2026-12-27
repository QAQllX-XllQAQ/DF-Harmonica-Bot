using System.Runtime.InteropServices;
using Avalonia;
using DFHarmonicaBot.Cli;
using DFHarmonicaBot.Platform.Windows;

namespace DFHarmonicaBot;

internal static class Program
{
    public static string StartupFile { get; private set; } = "";

    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Length > 0)
        {
            var command = args[0].TrimStart('-', '/').ToLowerInvariant();
            if (SelfTestRunner.IsCommandLineCommand(command))
            {
                if (OperatingSystem.IsWindows())
                    TryAttachConsole();

                var input = new Win32InputBackend();
                var focus = new Win32FocusGuard();
                return SelfTestRunner.Run(
                    command,
                    args,
                    input,
                    focus,
                    previewTester: DryWetMidiPreviewBackend.RunDeviceSelfTest);
            }

            if (File.Exists(args[0]))
                StartupFile = args[0];
        }

        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        return 0;
    }

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();

    private static void TryAttachConsole()
    {
        try { _ = AttachConsole(-1); } catch { }
    }

    [DllImport("kernel32.dll")]
    private static extern bool AttachConsole(int processId);
}
