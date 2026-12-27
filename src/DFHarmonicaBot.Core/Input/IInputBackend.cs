using DFHarmonicaBot.Harmonica;

namespace DFHarmonicaBot.Input;

/// <summary>
/// 系统输入注入与状态查询抽象，便于在无 Windows 环境下完整单测演奏引擎。
/// </summary>
public interface IInputBackend
{
    int LastError { get; }
    bool LastSendBlocked { get; }
    long KeyDownCount { get; }
    long KeyUpCount { get; }
    long MouseDownCount { get; }
    long MouseUpCount { get; }

    void EnsureKeyDown(HarmonicaKey key);
    void EnsureKeyUp(HarmonicaKey key);
    void EnsureMouseDown(MouseButton button);
    void EnsureMouseUp(MouseButton button);
    void ReleaseAll();

    bool IsTrackedKeyDown(HarmonicaKey key);
    bool IsTrackedMouseDown(MouseButton button);
    HarmonicaKey[] HeldNoteKeys();
    MouseButton[] HeldMouseButtons();

    bool IsPhysicalKeyDown(HarmonicaKey key);
    bool IsPhysicalMouseDown(MouseButton button);
    HarmonicaModifier ObservePhysicalModifiers(bool invertOctaveButtons);

    /// <summary>请求高精度定时器（1ms），Dispose 时必须配对释放。</summary>
    IDisposable AcquireHighResolutionTimer();

    bool IsProcessElevated();
}
