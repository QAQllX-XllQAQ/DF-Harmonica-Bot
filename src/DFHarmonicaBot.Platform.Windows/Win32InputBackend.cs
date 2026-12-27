using System.Runtime.InteropServices;
using System.Text;
using DFHarmonicaBot.Harmonica;
using DFHarmonicaBot.Input;

namespace DFHarmonicaBot.Platform.Windows;

/// <summary>
/// Windows 原生输入注入后端（修复 BUG-04, BUG-10, BUG-11 底层进程查询）：
///  - 单锁原子 EnsureKeyDown/Up 与 EnsureMouseDown/Up；
///  - ReleaseAll 将所有按住的键盘与鼠标键合并为单次批量 SendInput 原子释放；
///  - 引用计数配对 timeBeginPeriod(1) / timeEndPeriod(1)；
///  - QueryFullProcessImageNameW 快速读取前台窗口进程名（低权限也能识别管理员游戏）。
/// 非 Windows 平台仅维护内存状态，安全不抛异常。
/// </summary>
public sealed class Win32InputBackend : IInputBackend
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
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const int TokenQuery = 0x0008;
    private const int TokenElevationClass = 20;

    private static readonly ushort[] VirtualKeys =
    {
        0x5A, // Z
        0x58, // X
        0x43, // C
        0x56, // V
        0x42, // B
        0x4E, // N
        0x4D, // M
        0xBC  // VK_OEM_COMMA
    };

    private static readonly ushort[] FallbackScanCodes =
    {
        0x2C, 0x2D, 0x2E, 0x2F, 0x30, 0x31, 0x32, 0x33
    };

    private static readonly ushort[] ScanCodes = BuildScanCodes();

    private readonly object _sync = new();
    private readonly HashSet<HarmonicaKey> _heldKeys = new();
    private readonly HashSet<MouseButton> _heldButtons = new();
    private int _timerRefCount;
    private int _lastError;
    private bool _lastSendBlocked;
    private long _keyDownCount;
    private long _keyUpCount;
    private long _mouseDownCount;
    private long _mouseUpCount;

    public bool SuppressOutput { get; set; }

    public int LastError => Volatile.Read(ref _lastError);
    public bool LastSendBlocked => Volatile.Read(ref _lastSendBlocked);
    public long KeyDownCount => Interlocked.Read(ref _keyDownCount);
    public long KeyUpCount => Interlocked.Read(ref _keyUpCount);
    public long MouseDownCount => Interlocked.Read(ref _mouseDownCount);
    public long MouseUpCount => Interlocked.Read(ref _mouseUpCount);

    private static ushort[] BuildScanCodes()
    {
        var result = new ushort[VirtualKeys.Length];
        for (var i = 0; i < VirtualKeys.Length; i++)
        {
            if (OperatingSystem.IsWindows())
            {
                var scan = (ushort)MapVirtualKey(VirtualKeys[i], MapVkToVsc);
                result[i] = scan != 0 ? scan : FallbackScanCodes[i];
            }
            else
            {
                result[i] = FallbackScanCodes[i];
            }
        }
        return result;
    }

    public static ushort ScanCodeOf(HarmonicaKey key) => ScanCodes[(int)key];
    public static ushort VirtualKeyOf(HarmonicaKey key) => VirtualKeys[(int)key];

    public void EnsureKeyDown(HarmonicaKey key)
    {
        lock (_sync)
        {
            if (!_heldKeys.Add(key))
                return;

            if (!SuppressOutput && OperatingSystem.IsWindows())
                SendBatch(new[] { MakeKeyInput(ScanCodes[(int)key], false) });

            Interlocked.Increment(ref _keyDownCount);
        }
    }

    public void EnsureKeyUp(HarmonicaKey key)
    {
        lock (_sync)
        {
            if (!_heldKeys.Remove(key))
                return;

            if (!SuppressOutput && OperatingSystem.IsWindows())
                SendBatch(new[] { MakeKeyInput(ScanCodes[(int)key], true) });

            Interlocked.Increment(ref _keyUpCount);
        }
    }

    public void EnsureMouseDown(MouseButton button)
    {
        lock (_sync)
        {
            if (!_heldButtons.Add(button))
                return;

            if (!SuppressOutput && OperatingSystem.IsWindows())
                SendBatch(new[] { MakeMouseInput(button, false) });

            Interlocked.Increment(ref _mouseDownCount);
        }
    }

    public void EnsureMouseUp(MouseButton button)
    {
        lock (_sync)
        {
            if (!_heldButtons.Remove(button))
                return;

            if (!SuppressOutput && OperatingSystem.IsWindows())
                SendBatch(new[] { MakeMouseInput(button, true) });

            Interlocked.Increment(ref _mouseUpCount);
        }
    }

    public void ReleaseAll()
    {
        lock (_sync)
        {
            if (_heldKeys.Count == 0 && _heldButtons.Count == 0)
                return;

            var batch = new Input[_heldKeys.Count + _heldButtons.Count];
            var idx = 0;

            foreach (var key in _heldKeys)
            {
                batch[idx++] = MakeKeyInput(ScanCodes[(int)key], true);
                Interlocked.Increment(ref _keyUpCount);
            }

            foreach (var button in _heldButtons)
            {
                batch[idx++] = MakeMouseInput(button, true);
                Interlocked.Increment(ref _mouseUpCount);
            }

            _heldKeys.Clear();
            _heldButtons.Clear();

            if (!SuppressOutput && OperatingSystem.IsWindows() && batch.Length > 0)
                SendBatch(batch);
        }
    }

    public bool IsTrackedKeyDown(HarmonicaKey key)
    {
        lock (_sync) return _heldKeys.Contains(key);
    }

    public bool IsTrackedMouseDown(MouseButton button)
    {
        lock (_sync) return _heldButtons.Contains(button);
    }

    public HarmonicaKey[] HeldNoteKeys()
    {
        lock (_sync) return _heldKeys.ToArray();
    }

    public MouseButton[] HeldMouseButtons()
    {
        lock (_sync) return _heldButtons.ToArray();
    }

    public bool IsPhysicalKeyDown(HarmonicaKey key)
        => OperatingSystem.IsWindows() && (GetAsyncKeyState(VirtualKeys[(int)key]) & 0x8000) != 0;

    public bool IsPhysicalMouseDown(MouseButton button)
    {
        if (!OperatingSystem.IsWindows())
            return false;

        var vk = button switch
        {
            MouseButton.Left => 0x01,
            MouseButton.Right => 0x02,
            _ => 0x04
        };
        return (GetAsyncKeyState(vk) & 0x8000) != 0;
    }

    public HarmonicaModifier ObservePhysicalModifiers(bool invertOctaveButtons)
    {
        var low = IsPhysicalMouseDown(MouseButton.Left);
        var high = IsPhysicalMouseDown(MouseButton.Right);
        var sharp = IsPhysicalMouseDown(MouseButton.Middle);

        if (invertOctaveButtons)
            (low, high) = (high, low);

        var mod = HarmonicaModifier.None;
        if (low) mod |= HarmonicaModifier.Low;
        if (high) mod |= HarmonicaModifier.High;
        if (sharp) mod |= HarmonicaModifier.Sharp;
        return mod;
    }

    public IDisposable AcquireHighResolutionTimer()
    {
        if (OperatingSystem.IsWindows())
        {
            if (Interlocked.Increment(ref _timerRefCount) == 1)
            {
                try { _ = TimeBeginPeriod(1); } catch { }
            }
            return new TimerScope(this);
        }

        return NoopDisposable.Instance;
    }

    private void ReleaseHighResolutionTimer()
    {
        if (Interlocked.Decrement(ref _timerRefCount) == 0)
        {
            try { _ = TimeEndPeriod(1); } catch { }
        }
    }

    public bool IsProcessElevated()
    {
        if (!OperatingSystem.IsWindows())
            return false;

        try
        {
            if (!OpenProcessToken(GetCurrentProcess(), TokenQuery, out var token))
                return false;

            try
            {
                var elevation = new TokenElevation();
                if (!GetTokenInformation(token, TokenElevationClass, ref elevation, Marshal.SizeOf<TokenElevation>(), out _))
                    return false;
                return elevation.TokenIsElevated != 0;
            }
            finally
            {
                CloseHandle(token);
            }
        }
        catch
        {
            return false;
        }
    }

    public static IntPtr GetForegroundWindowHandle()
        => OperatingSystem.IsWindows() ? GetForegroundWindow() : IntPtr.Zero;

    public static uint GetWindowPid(IntPtr hwnd)
    {
        if (!OperatingSystem.IsWindows() || hwnd == IntPtr.Zero)
            return 0;
        GetWindowThreadProcessId(hwnd, out var pid);
        return pid;
    }

    public static string GetProcessNameByPid(uint pid)
    {
        if (!OperatingSystem.IsWindows() || pid == 0)
            return string.Empty;

        var handle = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (handle == IntPtr.Zero)
            return string.Empty;

        try
        {
            var sb = new StringBuilder(512);
            var size = sb.Capacity;
            if (!QueryFullProcessImageName(handle, 0, sb, ref size) || size <= 0)
                return string.Empty;

            var fullPath = sb.ToString(0, size);
            return Path.GetFileNameWithoutExtension(fullPath);
        }
        catch
        {
            return string.Empty;
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    private static Input MakeKeyInput(ushort scanCode, bool keyUp) => new()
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

    private static Input MakeMouseInput(MouseButton button, bool up)
    {
        var flag = button switch
        {
            MouseButton.Left => up ? MouseEventLeftUp : MouseEventLeftDown,
            MouseButton.Right => up ? MouseEventRightUp : MouseEventRightDown,
            _ => up ? MouseEventMiddleUp : MouseEventMiddleDown
        };

        return new Input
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
    }

    private void SendBatch(Input[] inputs)
    {
        var size = Marshal.SizeOf<Input>();
        var sent = SendInput((uint)inputs.Length, inputs, size);
        var err = sent == inputs.Length ? 0 : Marshal.GetLastWin32Error();
        Volatile.Write(ref _lastError, err);
        Volatile.Write(ref _lastSendBlocked, err == 5);
    }

    private sealed class TimerScope : IDisposable
    {
        private Win32InputBackend? _owner;
        public TimerScope(Win32InputBackend owner) => _owner = owner;
        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.ReleaseHighResolutionTimer();
    }

    private sealed class NoopDisposable : IDisposable
    {
        public static readonly NoopDisposable Instance = new();
        public void Dispose() { }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TokenElevation
    {
        public int TokenIsElevated;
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
        [FieldOffset(0)] public MouseInput Mouse;
        [FieldOffset(0)] public KeyboardInput Keyboard;
        [FieldOffset(0)] public HardwareInput Hardware;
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
    private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint desiredAccess, bool inheritHandle, uint processId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryFullProcessImageName(IntPtr hProcess, int flags, StringBuilder exeName, ref int size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr processHandle, int desiredAccess, out IntPtr tokenHandle);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(IntPtr tokenHandle, int tokenInformationClass,
        ref TokenElevation tokenInformation, int tokenInformationLength, out int returnLength);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("winmm.dll", EntryPoint = "timeBeginPeriod")]
    private static extern uint TimeBeginPeriod(uint period);

    [DllImport("winmm.dll", EntryPoint = "timeEndPeriod")]
    private static extern uint TimeEndPeriod(uint period);
}
