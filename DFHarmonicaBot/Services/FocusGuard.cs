using System;
using System.Collections.Generic;
using DFHarmonicaBot.Input;

namespace DFHarmonicaBot.Services
{
    /// <summary>
    /// 只在游戏窗口处于前台时发送按键。匹配前台窗口的进程名（不区分大小写，子串匹配）。
    /// </summary>
    public static class FocusGuard
    {
        private static readonly object Sync = new object();
        private static readonly Dictionary<IntPtr, string> Cache = new Dictionary<IntPtr, string>();

        public static string ForegroundProcessName()
        {
            var hwnd = NativeInput.GetForegroundWindowHandle();
            if (hwnd == IntPtr.Zero)
                return string.Empty;

            lock (Sync)
            {
                string name;
                if (Cache.TryGetValue(hwnd, out name))
                    return name;

                name = NativeInput.GetWindowProcessName(hwnd);
                if (Cache.Count > 64)
                    Cache.Clear();
                Cache[hwnd] = name;
                return name;
            }
        }

        public static bool IsForeground(string keyword)
        {
            if (string.IsNullOrEmpty(keyword))
                return true;

            var process = ForegroundProcessName();
            return process.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) >= 0;
        }
    }
}
