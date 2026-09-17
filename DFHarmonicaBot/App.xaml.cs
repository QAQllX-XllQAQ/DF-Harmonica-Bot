using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Threading;

namespace DFHarmonicaBot
{
    public partial class App : Application
    {
        /// <summary>true = 命令行模式（不打开界面）。</summary>
        public static bool CommandLineMode;

        /// <summary>界面启动时直接载入的 MIDI 文件（把文件拖到 exe 上或作为参数传入）。</summary>
        public static string StartupFile = "";

        protected override void OnStartup(StartupEventArgs e)
        {
            if (e.Args.Length > 0)
            {
                var command = e.Args[0].TrimStart('-', '/').ToLowerInvariant();
                if (SelfTest.IsCommandLineCommand(command))
                {
                    CommandLineMode = true;
                    AttachConsole(-1);           // 借用父进程控制台，方便直接看输出
                    var exitCode = SelfTest.Run(command, e.Args);
                    Shutdown(exitCode);
                    return;
                }
            }

            if (e.Args.Length > 0 && File.Exists(e.Args[0]))
                StartupFile = e.Args[0];

            DispatcherUnhandledException += OnDispatcherUnhandledException;
            base.OnStartup(e);
        }

        private static void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
        {
            try
            {
                DFHarmonicaBot.Services.SettingsStore.AppendLog("界面异常：" + e.Exception);
            }
            catch (Exception)
            {
                // 记录失败也不能再抛
            }

            MessageBox.Show("程序遇到异常：\n" + e.Exception.Message + "\n\n已写入日志。若无法继续，请重启程序。",
                "DF 口琴自动演奏器", MessageBoxButton.OK, MessageBoxImage.Warning);
            e.Handled = true;
        }

        [DllImport("kernel32.dll")]
        private static extern bool AttachConsole(int processId);
    }
}
