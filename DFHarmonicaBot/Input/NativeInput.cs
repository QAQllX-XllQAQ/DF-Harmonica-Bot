using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using DFHarmonicaBot.Harmonica;

namespace DFHarmonicaBot.Input
{
    /// <summary>
    /// 系统级输入注入（SendInput，键盘走扫描码）。游戏读的是物理键码，所以必须用扫描码而不是虚拟键。
    /// </summary>
    public static class NativeInput
    {
        private const uint InputMouse = 0;
        private const uint InputKeyboard = 1;

        private const uint KeyEventKeyUp = 0x0002;
        private const uint KeyEventScanCode = 0x0008;

        private const uint MouseEventLeftDown = 0x0002;
        private const uint MouseEventLeftUp = 0x0004;
        private const uint MouseEventRightDown = 0x0008;
        private const uint MouseEventRightUp = 0x0010;
        private const uint MouseEventMiddleDown = 0x0020;
        private const uint MouseEventMiddleUp = 0x0040;

        private const uint MapVkToVsc = 0;

        /// <summary>演练模式：只记录，不真正发送。</summary>
        public static bool SuppressOutput;

        /// <summary>最近一次发送的 win32 错误码（0 = 成功）。</summary>
        public static int LastError;

        /// <summary>上一次 SendInput 是否被系统拦截（常见原因：目标窗口权限比本程序高）。</summary>
        public static bool LastSendBlocked;

        public static long KeyDownCount;
        public static long KeyUpCount;
        public static long MouseDownCount;
        public static long MouseUpCount;

        private static readonly object Sync = new object();
        private static readonly HashSet<HarmonicaKey> HeldKeys = new HashSet<HarmonicaKey>();
        private static readonly HashSet<MouseButton> HeldButtons = new HashSet<MouseButton>();

        private static readonly Dictionary<HarmonicaKey, ushort> VirtualKeys = new Dictionary<HarmonicaKey, ushort>
        {
            { HarmonicaKey.Z, 0x5A },
            { HarmonicaKey.X, 0x58 },
            { HarmonicaKey.C, 0x43 },
            { HarmonicaKey.V, 0x56 },
            { HarmonicaKey.B, 0x42 },
            { HarmonicaKey.N, 0x4E },
            { HarmonicaKey.M, 0x4D },
            { HarmonicaKey.Comma, 0xBC }   // VK_OEM_COMMA
        };

        private static readonly Dictionary<HarmonicaKey, ushort> FallbackScanCodes = new Dictionary<HarmonicaKey, ushort>
        {
            { HarmonicaKey.Z, 0x2C },
            { HarmonicaKey.X, 0x2D },
            { HarmonicaKey.C, 0x2E },
            { HarmonicaKey.V, 0x2F },
            { HarmonicaKey.B, 0x30 },
            { HarmonicaKey.N, 0x31 },
            { HarmonicaKey.M, 0x32 },
            { HarmonicaKey.Comma, 0x33 }
        };

        private static readonly Dictionary<HarmonicaKey, ushort> ScanCodes = BuildScanCodes();

        private static Dictionary<HarmonicaKey, ushort> BuildScanCodes()
        {
            var map = new Dictionary<HarmonicaKey, ushort>();
            foreach (var pair in VirtualKeys)
            {
                var scan = (ushort)MapVirtualKey(pair.Value, MapVkToVsc);
                if (scan == 0)
                    scan = FallbackScanCodes[pair.Key];
                map[pair.Key] = scan;
            }

            return map;
        }

        public static ushort ScanCodeOf(HarmonicaKey key)
        {
            return ScanCodes[key];
        }

        public static ushort VirtualKeyOf(HarmonicaKey key)
        {
            return VirtualKeys[key];
        }

        /// <summary>读取按键当前是否处于按下状态（用于键位自测页与回环校验），包含用户自己按下的。</summary>
        public static bool IsKeyDown(HarmonicaKey key)
        {
            return (GetAsyncKeyState(VirtualKeys[key]) & 0x8000) != 0;
        }

        /// <summary>当前真实按下的修饰键（含用户自己按的，用于自测页显示）。</summary>
        public static HarmonicaModifier ObserveModifiers(bool invertOctaveButtons)
        {
            var low = IsMouseDown(MouseButton.Left);
            var high = IsMouseDown(MouseButton.Right);
            var sharp = IsMouseDown(MouseButton.Middle);

            if (invertOctaveButtons)
            {
                var swap = low;
                low = high;
                high = swap;
            }

            var modifiers = HarmonicaModifier.None;
            if (low) modifiers |= HarmonicaModifier.Low;
            if (high) modifiers |= HarmonicaModifier.High;
            if (sharp) modifiers |= HarmonicaModifier.Sharp;
            return modifiers;
        }

        public static bool IsMouseDown(MouseButton button)
        {
            int vk;
            switch (button)
            {
                case MouseButton.Left: vk = 0x01; break;
                case MouseButton.Right: vk = 0x02; break;
                default: vk = 0x04; break;
            }

            return (GetAsyncKeyState(vk) & 0x8000) != 0;
        }

        public static void KeyDown(HarmonicaKey key)
        {
            lock (Sync)
            {
                if (!SuppressOutput)
                    SendKeyboard(ScanCodes[key], false);
                HeldKeys.Add(key);
                KeyDownCount++;
            }
        }

        public static void KeyUp(HarmonicaKey key)
        {
            lock (Sync)
            {
                if (!SuppressOutput)
                    SendKeyboard(ScanCodes[key], true);
                HeldKeys.Remove(key);
                KeyUpCount++;
            }
        }

        public static void MouseDown(MouseButton button)
        {
            lock (Sync)
            {
                if (!SuppressOutput)
                    SendMouse(button, false);
                HeldButtons.Add(button);
                MouseDownCount++;
            }
        }

        /// <summary>已按下才发送（对同一个键重复按下只发一次），避免重复 KeyDown 造成游戏漏读。</summary>
        public static void EnsureKeyDown(HarmonicaKey key)
        {
            lock (Sync)
            {
                if (HeldKeys.Contains(key))
                    return;
            }

            KeyDown(key);
        }

        public static void EnsureKeyUp(HarmonicaKey key)
        {
            lock (Sync)
            {
                if (!HeldKeys.Contains(key))
                    return;
            }

            KeyUp(key);
        }

        public static void EnsureMouseDown(MouseButton button)
        {
            lock (Sync)
            {
                if (HeldButtons.Contains(button))
                    return;
            }

            MouseDown(button);
        }

        public static void EnsureMouseUp(MouseButton button)
        {
            lock (Sync)
            {
                if (!HeldButtons.Contains(button))
                    return;
            }

            MouseUp(button);
        }

        /// <summary>本程序当前按下的音位键快照。</summary>
        public static HarmonicaKey[] HeldNoteKeys()
        {
            lock (Sync)
                return new List<HarmonicaKey>(HeldKeys).ToArray();
        }

        /// <summary>本程序当前按下的鼠标键快照。</summary>
        public static MouseButton[] HeldMouseButtons()
        {
            lock (Sync)
                return new List<MouseButton>(HeldButtons).ToArray();
        }

        /// <summary>本程序是否正按着该鼠标键（不包含用户自己按下的）。</summary>
        public static bool IsTrackedMouseDown(MouseButton button)
        {
            lock (Sync)
                return HeldButtons.Contains(button);
        }

        public static void MouseUp(MouseButton button)
        {
            lock (Sync)
            {
                if (!SuppressOutput)
                    SendMouse(button, true);
                HeldButtons.Remove(button);
                MouseUpCount++;
            }
        }

        /// <summary>松开所有由本程序按下的键与鼠标键（停止、出错、退出时调用）。</summary>
        public static void ReleaseAll()
        {
            lock (Sync)
            {
                foreach (var key in new List<HarmonicaKey>(HeldKeys))
                    KeyUp(key);
                foreach (var button in new List<MouseButton>(HeldButtons))
                    MouseUp(button);
            }
        }

        /// <summary>请求 1ms 定时器精度，让按键时序更稳。</summary>
        public static void BeginHighResolutionTimer()
        {
            try
            {
                TimeBeginPeriod(1);
            }
            catch (Exception)
            {
                // 非致命：只是精度差一点
            }
        }

        private static void SendKeyboard(ushort scanCode, bool keyUp)
        {
            var input = new Input
            {
                Type = InputKeyboard,
                Data = new InputUnion
                {
                    Keyboard = new KeyboardInput
                    {
                        VirtualKey = 0,
                        ScanCode = scanCode,
                        Flags = KeyEventScanCode | (keyUp ? KeyEventKeyUp : 0),
                        Time = 0,
                        ExtraInfo = IntPtr.Zero
                    }
                }
            };

            Send(new[] { input });
        }

        private static void SendMouse(MouseButton button, bool up)
        {
            uint flag;
            switch (button)
            {
                case MouseButton.Left:
                    flag = up ? MouseEventLeftUp : MouseEventLeftDown;
                    break;
                case MouseButton.Right:
                    flag = up ? MouseEventRightUp : MouseEventRightDown;
                    break;
                default:
                    flag = up ? MouseEventMiddleUp : MouseEventMiddleDown;
                    break;
            }

            var input = new Input
            {
                Type = InputMouse,
                Data = new InputUnion
                {
                    Mouse = new MouseInput
                    {
                        Dx = 0,
                        Dy = 0,
                        MouseData = 0,
                        Flags = flag,
                        Time = 0,
                        ExtraInfo = IntPtr.Zero
                    }
                }
            };

            Send(new[] { input });
        }

        private static void Send(Input[] inputs)
        {
            var size = Marshal.SizeOf(typeof(Input));
            var sent = SendInput((uint)inputs.Length, inputs, size);
            LastError = sent == inputs.Length ? 0 : Marshal.GetLastWin32Error();
            LastSendBlocked = LastError == 5;   // ERROR_ACCESS_DENIED：目标窗口权限更高
        }

        public static IntPtr GetForegroundWindowHandle()
        {
            return GetForegroundWindow();
        }

        /// <summary>本进程是否以管理员身份运行（游戏以管理员运行时，本程序也必须提权）。</summary>
        public static bool IsProcessElevated()
        {
            try
            {
                IntPtr token;
                if (!OpenProcessToken(GetCurrentProcess(), TokenQuery, out token))
                    return false;

                try
                {
                    var elevation = new TokenElevation { TokenIsElevated = 0 };
                    int size;
                    if (!GetTokenInformation(token, TokenElevationClass, ref elevation,
                            Marshal.SizeOf(typeof(TokenElevation)), out size))
                        return false;

                    return elevation.TokenIsElevated != 0;
                }
                finally
                {
                    CloseHandle(token);
                }
            }
            catch (Exception)
            {
                return false;
            }
        }

        private struct TokenElevation
        {
            public int TokenIsElevated;
        }

        private const int TokenQuery = 0x0008;
        private const int TokenElevationClass = 20;

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool OpenProcessToken(IntPtr processHandle, int desiredAccess, out IntPtr tokenHandle);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool GetTokenInformation(IntPtr tokenHandle, int tokenInformationClass,
                                                       ref TokenElevation tokenInformation, int tokenInformationLength,
                                                       out int returnLength);

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentProcess();

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr handle);

        /// <summary>取指定窗口所属进程名（不含扩展名）；取不到返回空串。</summary>
        public static string GetWindowProcessName(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero)
                return string.Empty;

            int pid;
            GetWindowThreadProcessId(hwnd, out pid);
            if (pid == 0)
                return string.Empty;

            try
            {
                using (var process = Process.GetProcessById(pid))
                    return process.ProcessName ?? string.Empty;
            }
            catch (Exception)
            {
                return string.Empty;
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Input
        {
            public uint Type;
            public InputUnion Data;
        }

        [StructLayout(LayoutKind.Explicit)]
        private struct InputUnion
        {
            [FieldOffset(0)]
            public MouseInput Mouse;

            [FieldOffset(0)]
            public KeyboardInput Keyboard;

            [FieldOffset(0)]
            public HardwareInput Hardware;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MouseInput
        {
            public int Dx;
            public int Dy;
            public uint MouseData;
            public uint Flags;
            public uint Time;
            public IntPtr ExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct KeyboardInput
        {
            public ushort VirtualKey;
            public ushort ScanCode;
            public uint Flags;
            public uint Time;
            public IntPtr ExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct HardwareInput
        {
            public uint Msg;
            public ushort ParamL;
            public ushort ParamH;
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint SendInput(uint numberOfInputs, Input[] inputs, int sizeOfInputStructure);

        [DllImport("user32.dll")]
        private static extern uint MapVirtualKey(uint code, uint mapType);

        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int virtualKey);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out int processId);

        [DllImport("winmm.dll")]
        private static extern uint TimeBeginPeriod(uint period);
    }
}
