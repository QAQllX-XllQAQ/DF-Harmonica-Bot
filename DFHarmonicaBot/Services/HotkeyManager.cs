using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;

namespace DFHarmonicaBot.Services
{
    /// <summary>
    /// 全局热键（RegisterHotKey，不用钩子）。全局生效，包括游戏在前台时。
    /// 默认：F6 开始/继续、F7 停止并松开全部、F8 回到开头。
    /// </summary>
    public sealed class HotkeyManager : IDisposable
    {
        private const int WmHotkey = 0x0312;
        private const uint ModNoRepeat = 0x4000;

        private readonly Dictionary<int, Action> _callbacks = new Dictionary<int, Action>();
        private readonly List<int> _registered = new List<int>();
        private HwndSource _source;
        private bool _disposed;

        public string LastError = "";

        public bool Attach(Window window)
        {
            var handle = new WindowInteropHelper(window).Handle;
            if (handle == IntPtr.Zero)
                return false;

            _source = HwndSource.FromHwnd(handle);
            if (_source == null)
                return false;

            _source.AddHook(WndProc);
            return true;
        }

        public bool Register(int id, Key key, ModifierKeys modifiers, Action callback)
        {
            if (_source == null)
            {
                LastError = "热键管理器尚未附加到窗口。";
                return false;
            }

            var virtualKey = KeyInterop.VirtualKeyFromKey(key);
            var registered = RegisterHotKey(_source.Handle, id, (uint)modifiers | ModNoRepeat, (uint)virtualKey);
            if (!registered)
            {
                LastError = string.Format("热键注册失败（{0}）：可能已被其它程序占用。", key);
                return false;
            }

            _callbacks[id] = callback;
            _registered.Add(id);
            return true;
        }

        private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == WmHotkey)
            {
                Action callback;
                if (_callbacks.TryGetValue(wParam.ToInt32(), out callback))
                {
                    handled = true;
                    try
                    {
                        callback();
                    }
                    catch (Exception)
                    {
                        // 热键回调里不允许抛出
                    }
                }
            }

            return IntPtr.Zero;
        }

        public void Dispose()
        {
            if (_disposed)
                return;

            _disposed = true;

            if (_source != null)
            {
                foreach (var id in _registered)
                    UnregisterHotKey(_source.Handle, id);

                _source.RemoveHook(WndProc);
                _source = null;
            }

            _callbacks.Clear();
            _registered.Clear();
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool UnregisterHotKey(IntPtr hWnd, int id);
    }
}
