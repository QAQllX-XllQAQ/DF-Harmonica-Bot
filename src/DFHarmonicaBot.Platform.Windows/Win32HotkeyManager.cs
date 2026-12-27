using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using DFHarmonicaBot.Services;

namespace DFHarmonicaBot.Platform.Windows;

/// <summary>
/// 独立消息线程上的全局热键管理器（无 GCHandle 泄露、无超时竞争）：
///  - 使用 ConcurrentQueue + TaskCompletionSource 投递线程消息；
///  - 启动时调用 PeekMessage 强制创建线程消息队列，直接绑定线程热键（hwnd = IntPtr.Zero）；
///  - F7 回调在消息线程直连同步执行 EmergencyStop()。
/// </summary>
public sealed class Win32HotkeyManager : IHotkeyManager
{
    private const int WmHotkey = 0x0312;
    private const int WmQuit = 0x0012;
    private const int WmAppRunQueue = 0x8001;
    private const uint PmNoRemove = 0x0000;
    private const uint ModAlt = 0x0001;
    private const uint ModControl = 0x0002;
    private const uint ModShift = 0x0004;
    private const uint ModNoRepeat = 0x4000;

    private readonly object _sync = new();
    private readonly ConcurrentQueue<Action> _pumpActions = new();
    private readonly Dictionary<int, Action> _callbacks = new();
    private readonly List<int> _registeredIds = new();
    private readonly ManualResetEventSlim _ready = new(false);

    private Thread? _pumpThread;
    private uint _threadId;
    private bool _disposed;

    public IReadOnlyList<HotkeyRegistrationResult> RegisterAll(
        string playPauseGesture, Action onPlayPause,
        string stopGesture, Action onStop,
        string rewindGesture, Action onRewind)
    {
        if (!OperatingSystem.IsWindows())
            return Array.Empty<HotkeyRegistrationResult>();

        EnsurePumpStarted();
        UnregisterAll();

        return new List<HotkeyRegistrationResult>(3)
        {
            RegisterOne(1, "PlayPause", playPauseGesture, onPlayPause),
            RegisterOne(2, "Stop", stopGesture, onStop),
            RegisterOne(3, "Rewind", rewindGesture, onRewind)
        };
    }

    public void UnregisterAll()
    {
        if (!OperatingSystem.IsWindows() || _threadId == 0)
            return;

        _ = InvokeOnPumpThread(() =>
        {
            UnregisterAllOnPumpThread();
            return true;
        }, timeoutFallback: false, timeoutMs: 500);
    }

    private HotkeyRegistrationResult RegisterOne(int numericId, string id, string gesture, Action callback)
    {
        if (!TryParseGesture(gesture, out var mods, out var vk))
            return new HotkeyRegistrationResult(id, gesture, false, $"无效热键格式：{gesture}");

        return InvokeOnPumpThread(() =>
        {
            if (RegisterHotKey(IntPtr.Zero, numericId, mods | ModNoRepeat, vk))
            {
                lock (_sync)
                {
                    _callbacks[numericId] = callback;
                    if (!_registeredIds.Contains(numericId))
                        _registeredIds.Add(numericId);
                }
                return new HotkeyRegistrationResult(id, gesture, true, $"已注册 {gesture}");
            }

            var err = Marshal.GetLastWin32Error();
            return new HotkeyRegistrationResult(id, gesture, false,
                $"热键 {gesture} 注册失败（错误码 {err}，可能被其它程序占用）");
        },
        timeoutFallback: new HotkeyRegistrationResult(id, gesture, false, $"热键注册超时：{gesture}"),
        timeoutMs: 1000);
    }

    private T InvokeOnPumpThread<T>(Func<T> func, T timeoutFallback, int timeoutMs)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pumpActions.Enqueue(() =>
        {
            try { tcs.TrySetResult(func()); }
            catch (Exception ex) { tcs.TrySetException(ex); }
        });

        if (!PostThreadMessage(_threadId, WmAppRunQueue, IntPtr.Zero, IntPtr.Zero))
            return timeoutFallback;

        return tcs.Task.Wait(timeoutMs) ? tcs.Task.Result : timeoutFallback;
    }

    private void EnsurePumpStarted()
    {
        lock (_sync)
        {
            if (_pumpThread != null && _pumpThread.IsAlive)
                return;

            _ready.Reset();
            _pumpThread = new Thread(MessagePump) { IsBackground = true, Name = "win32-hotkeys" };
            _pumpThread.Start();
            _ready.Wait(1500);
        }
    }

    private void MessagePump()
    {
        // 强制创建线程消息队列，确保 RegisterHotKey(IntPtr.Zero, ...) 与 PostThreadMessage 可靠工作
        PeekMessage(out _, IntPtr.Zero, 0, 0, PmNoRemove);
        _threadId = GetCurrentThreadId();
        _ready.Set();

        while (GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
        {
            if (msg.Message == WmHotkey)
            {
                Action? callback;
                lock (_sync)
                    _callbacks.TryGetValue(msg.WParam.ToInt32(), out callback);

                try { callback?.Invoke(); } catch { }
            }
            else if (msg.Message == WmAppRunQueue)
            {
                while (_pumpActions.TryDequeue(out var action))
                {
                    try { action(); } catch { }
                }
            }
            else
            {
                TranslateMessage(ref msg);
                DispatchMessage(ref msg);
            }
        }

        UnregisterAllOnPumpThread();
    }

    private void UnregisterAllOnPumpThread()
    {
        List<int> ids;
        lock (_sync)
        {
            ids = new List<int>(_registeredIds);
            _registeredIds.Clear();
            _callbacks.Clear();
        }

        foreach (var id in ids)
            UnregisterHotKey(IntPtr.Zero, id);
    }

    public static bool TryParseGesture(string gesture, out uint modifiers, out uint virtualKey)
    {
        modifiers = 0;
        virtualKey = 0;
        if (string.IsNullOrWhiteSpace(gesture))
            return false;

        var parts = gesture.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0)
            return false;

        for (var i = 0; i < parts.Length - 1; i++)
        {
            var m = parts[i].ToUpperInvariant();
            if (m is "CTRL" or "CONTROL") modifiers |= ModControl;
            else if (m == "ALT") modifiers |= ModAlt;
            else if (m == "SHIFT") modifiers |= ModShift;
            else return false;
        }

        var keyName = parts[^1].ToUpperInvariant();
        if (keyName.Length >= 2 && keyName[0] == 'F' && int.TryParse(keyName[1..], out var fn) && fn is >= 1 and <= 24)
        {
            virtualKey = (uint)(0x70 + fn - 1);
            return true;
        }

        if (keyName.Length == 1 && keyName[0] is >= 'A' and <= 'Z')
        {
            virtualKey = keyName[0];
            return true;
        }

        if (keyName.Length == 1 && keyName[0] is >= '0' and <= '9')
        {
            virtualKey = keyName[0];
            return true;
        }

        return keyName switch
        {
            "SPACE" => (virtualKey = 0x20) != 0,
            "ESC" or "ESCAPE" => (virtualKey = 0x1B) != 0,
            "HOME" => (virtualKey = 0x24) != 0,
            "END" => (virtualKey = 0x23) != 0,
            "PAUSE" => (virtualKey = 0x13) != 0,
            _ => false
        };
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        if (OperatingSystem.IsWindows() && _threadId != 0)
        {
            PostThreadMessage(_threadId, WmQuit, IntPtr.Zero, IntPtr.Zero);
            _pumpThread?.Join(500);
        }

        _ready.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeMsg
    {
        public IntPtr Hwnd;
        public uint Message;
        public IntPtr WParam;
        public IntPtr LParam;
        public uint Time;
        public int PtX;
        public int PtY;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    [DllImport("user32.dll")]
    private static extern bool PeekMessage(out NativeMsg lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax, uint wRemoveMsg);

    [DllImport("user32.dll")]
    private static extern int GetMessage(out NativeMsg lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref NativeMsg lpMsg);

    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessage(ref NativeMsg lpMsg);

    [DllImport("user32.dll")]
    private static extern bool PostThreadMessage(uint idThread, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();
}
