namespace DFHarmonicaBot.Services;

/// <summary>前台窗口检测抽象。</summary>
public interface IFocusGuard
{
    string ForegroundProcessName();
    bool IsForeground(string keyword);
}

/// <summary>单项热键注册结果。</summary>
public readonly record struct HotkeyRegistrationResult(string Id, string Gesture, bool Success, string Message);

/// <summary>全局热键管理抽象。</summary>
public interface IHotkeyManager : IDisposable
{
    IReadOnlyList<HotkeyRegistrationResult> RegisterAll(
        string playPauseGesture, Action onPlayPause,
        string stopGesture, Action onStop,
        string rewindGesture, Action onRewind);

    void UnregisterAll();
}

/// <summary>跨平台空实现（Linux / 无头测试用）。</summary>
public sealed class NullFocusGuard : IFocusGuard
{
    public string ForegroundProcessName() => string.Empty;
    public bool IsForeground(string keyword) => true;
}

/// <summary>跨平台空热键管理器。</summary>
public sealed class NullHotkeyManager : IHotkeyManager
{
    public IReadOnlyList<HotkeyRegistrationResult> RegisterAll(
        string playPauseGesture, Action onPlayPause,
        string stopGesture, Action onStop,
        string rewindGesture, Action onRewind)
        => Array.Empty<HotkeyRegistrationResult>();

    public void UnregisterAll() { }
    public void Dispose() { }
}
