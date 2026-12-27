using DFHarmonicaBot.Services;

namespace DFHarmonicaBot.Platform.Windows;

/// <summary>
/// BUG-11 修复：使用 (HWND, PID) 复合键 + 500ms 短 TTL 缓存，绝不缓存失败空串。
/// </summary>
public sealed class Win32FocusGuard : IFocusGuard
{
    private const long CacheTtlMs = 500;
    private readonly object _sync = new();
    private readonly Dictionary<(IntPtr Hwnd, uint Pid), (string Name, long TimestampMs)> _cache = new();

    public string ForegroundProcessName()
    {
        if (!OperatingSystem.IsWindows())
            return string.Empty;

        var hwnd = Win32InputBackend.GetForegroundWindowHandle();
        if (hwnd == IntPtr.Zero)
            return string.Empty;

        var pid = Win32InputBackend.GetWindowPid(hwnd);
        if (pid == 0)
            return string.Empty;

        var now = Environment.TickCount64;
        var key = (hwnd, pid);

        lock (_sync)
        {
            if (_cache.TryGetValue(key, out var cached) && now - cached.TimestampMs < CacheTtlMs)
                return cached.Name;
        }

        var name = Win32InputBackend.GetProcessNameByPid(pid);
        if (string.IsNullOrEmpty(name))
            return string.Empty; // 永不缓存失败空串

        lock (_sync)
        {
            if (_cache.Count > 64)
                _cache.Clear();
            _cache[key] = (name, now);
        }

        return name;
    }

    public bool IsForeground(string keyword)
    {
        if (string.IsNullOrEmpty(keyword))
            return true;

        var process = ForegroundProcessName();
        return process.Contains(keyword, StringComparison.OrdinalIgnoreCase);
    }
}
