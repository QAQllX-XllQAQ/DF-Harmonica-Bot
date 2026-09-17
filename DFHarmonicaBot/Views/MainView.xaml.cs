using System;
using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using DFHarmonicaBot.Services;
using DFHarmonicaBot.ViewModels;

namespace DFHarmonicaBot.Views
{
    /// <summary>
    /// 主窗口。界面逻辑（拖动、全局热键、关闭清理）放在这里，ViewModel 只管演奏。
    /// </summary>
    public partial class MainView : Window
    {
        private readonly HotkeyManager _hotkeys = new HotkeyManager();
        private bool _cleanedUp;

        public MainView()
        {
            InitializeComponent();
            SourceInitialized += OnSourceInitialized;
            Closing += OnClosing;
        }

        private MainViewModel ViewModel
        {
            get { return DataContext as MainViewModel; }
        }

        private void OnSourceInitialized(object sender, EventArgs e)
        {
            // 屏幕不够高时收窄，内容有滚动条兜底
            var area = SystemParameters.WorkArea;
            if (Height > area.Height - 20)
                Height = Math.Max(400, area.Height - 20);
            if (Width > area.Width - 20)
                Width = Math.Max(360, area.Width - 20);

            CenterWindow();
            try
            {
                if (!_hotkeys.Attach(this))
                    return;

                _hotkeys.Register(1, Key.F6, ModifierKeys.None, () =>
                {
                    var vm = ViewModel;
                    if (vm != null) vm.HotkeyToggle();
                });

                _hotkeys.Register(2, Key.F7, ModifierKeys.None, () =>
                {
                    var vm = ViewModel;
                    if (vm != null) vm.HotkeyStop();
                });

                _hotkeys.Register(3, Key.F8, ModifierKeys.None, () =>
                {
                    var vm = ViewModel;
                    if (vm != null) vm.HotkeyRewind();
                });

                if (!string.IsNullOrEmpty(_hotkeys.LastError))
                {
                    var vm = ViewModel;
                    if (vm != null)
                        vm.ReportHotkey(_hotkeys.LastError);
                }
            }
            catch (Exception)
            {
                // 热键失败不影响主功能
            }
        }

        protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
        {
            base.OnMouseLeftButtonDown(e);

            try
            {
                DragMove();
            }
            catch (InvalidOperationException)
            {
                // 鼠标已松开时 DragMove 会抛异常，忽略
            }
        }

        private void CenterWindow()
        {
            var area = SystemParameters.WorkArea;
            Left = area.Left + (area.Width - Width) / 2;
            Top = area.Top + (area.Height - Height) / 2;
        }

        private void OnCloseProgram(object sender, RoutedEventArgs e)
        {
            Close();
        }

        private void OnMinimizeProgram(object sender, RoutedEventArgs e)
        {
            WindowState = WindowState.Minimized;
        }

        private void OnClosing(object sender, CancelEventArgs e)
        {
            if (_cleanedUp)
                return;

            _cleanedUp = true;
            _hotkeys.Dispose();

            var vm = ViewModel;
            if (vm != null)
                vm.Cleanup();
        }
    }
}
