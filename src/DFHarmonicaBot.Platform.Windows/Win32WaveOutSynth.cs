using System.Runtime.InteropServices;
using DFHarmonicaBot.Harmonica;
using DFHarmonicaBot.Midi;

namespace DFHarmonicaBot.Platform.Windows;

/// <summary>
/// Windows 原生 waveOut 低延迟四缓冲音频输出后端，驱动内置 HarmonicaReedSynthesizer。
///  - 全部 winmm.dll P/Invoke 显式声明小写 EntryPoint（避免 EntryPointNotFoundException）；
///  - 使用 Marshal.AllocHGlobal 分配非托管 WAVEHDR（避免值类型装箱拷贝导致的队列损坏）；
///  - Pause/Resume 调用 waveOutPause/waveOutRestart，Seek 调用 waveOutReset 瞬时清缓冲。
/// </summary>
public sealed class Win32WaveOutSynth : IAudioPreviewBackend
{
    private const int WaveMapper = -1;
    private const uint CallbackNull = 0;
    private const uint WhdrDone = 0x00000001;
    private const int BufferCount = 4;
    private const int BufferBytes = 44100 * 2 * 2 / 50; // 20ms @ 44.1kHz stereo 16-bit

    private readonly HarmonicaReedSynthesizer _synth = new();
    private readonly object _sync = new();
    private Thread? _renderThread;
    private volatile bool _playing;
    private volatile bool _paused;
    private volatile bool _seekRequested;
    private double _pendingSeekMs;
    private volatile bool _stopRequested;
    private bool _disposed;

    public string Name => "内置口琴音源（DSP）";
    public bool IsAvailable => OperatingSystem.IsWindows();
    public string UnavailableReason => OperatingSystem.IsWindows() ? "" : "内置 waveOut 输出仅支持 Windows。";
    public bool IsPlaying => _playing && !_paused;
    public double PositionMs => _synth.PositionMs;
    public double DurationMs => _synth.DurationMs;

    public event Action? Finished;

    public void Play(IReadOnlyList<TimedNote> notes, double startMs)
    {
        Stop();
        if (!OperatingSystem.IsWindows() || notes == null || notes.Count == 0)
            return;

        _synth.Load(notes, startMs);
        lock (_sync)
        {
            _stopRequested = false;
            _seekRequested = false;
            _paused = false;
            _playing = true;
            _renderThread = new Thread(AudioLoop)
            {
                IsBackground = true,
                Priority = ThreadPriority.AboveNormal,
                Name = "harmonica-dsp-waveout"
            };
            _renderThread.Start();
        }
    }

    public void Pause() => _paused = true;
    public void Resume() => _paused = false;

    public void Seek(double positionMs)
    {
        lock (_sync)
        {
            _pendingSeekMs = positionMs;
            _seekRequested = true;
        }
        _synth.Seek(positionMs);
    }

    public void Stop()
    {
        Thread? thread;
        lock (_sync)
        {
            _stopRequested = true;
            _playing = false;
            _paused = false;
            _seekRequested = false;
            thread = _renderThread;
            _renderThread = null;
        }

        if (thread != null && thread.IsAlive && thread != Thread.CurrentThread)
            thread.Join(500);
    }

    private void AudioLoop()
    {
        var format = new WaveFormatEx
        {
            FormatTag = 1, // PCM
            Channels = HarmonicaReedSynthesizer.Channels,
            SamplesPerSec = HarmonicaReedSynthesizer.SampleRate,
            BitsPerSample = 16,
            BlockAlign = (ushort)(HarmonicaReedSynthesizer.Channels * 2),
            AvgBytesPerSec = HarmonicaReedSynthesizer.SampleRate * HarmonicaReedSynthesizer.Channels * 2,
            Size = 0
        };

        var openRes = WaveOutOpen(out var hWaveOut, WaveMapper, ref format, IntPtr.Zero, IntPtr.Zero, CallbackNull);
        if (openRes != 0 || hWaveOut == IntPtr.Zero)
        {
            _playing = false;
            return;
        }

        var hdrSize = Marshal.SizeOf<WaveHdr>();
        var flagsOffset = Marshal.OffsetOf<WaveHdr>(nameof(WaveHdr.Flags)).ToInt32();
        var buffers = new byte[BufferCount][];
        var bufferHandles = new GCHandle[BufferCount];
        var hdrPtrs = new IntPtr[BufferCount];
        var hdrPrepared = new bool[BufferCount];
        var hdrInFlight = new bool[BufferCount];
        var reachedEnd = false;
        var driverPaused = false;

        try
        {
            for (var i = 0; i < BufferCount; i++)
            {
                buffers[i] = new byte[BufferBytes];
                bufferHandles[i] = GCHandle.Alloc(buffers[i], GCHandleType.Pinned);
                hdrPtrs[i] = Marshal.AllocHGlobal(hdrSize);

                var hdr = new WaveHdr
                {
                    Data = bufferHandles[i].AddrOfPinnedObject(),
                    BufferLength = BufferBytes,
                    Flags = 0
                };
                Marshal.StructureToPtr(hdr, hdrPtrs[i], false);
                if (WaveOutPrepareHeader(hWaveOut, hdrPtrs[i], hdrSize) == 0)
                {
                    hdrPrepared[i] = true;
                }
            }

            while (!_stopRequested)
            {
                if (_seekRequested)
                {
                    double targetMs;
                    lock (_sync)
                    {
                        _seekRequested = false;
                        targetMs = _pendingSeekMs;
                    }
                    WaveOutReset(hWaveOut);
                    _synth.Seek(targetMs);
                    reachedEnd = false;
                    driverPaused = false;
                    Array.Clear(hdrInFlight);
                }

                if (_paused)
                {
                    if (!driverPaused)
                    {
                        WaveOutPause(hWaveOut);
                        driverPaused = true;
                    }
                    Thread.Sleep(15);
                    continue;
                }

                if (driverPaused)
                {
                    WaveOutRestart(hWaveOut);
                    driverPaused = false;
                }

                var anyBusy = false;
                for (var i = 0; i < BufferCount; i++)
                {
                    if (!hdrPrepared[i])
                        continue;

                    if (hdrInFlight[i])
                    {
                        var flags = (uint)Marshal.ReadInt32(hdrPtrs[i], flagsOffset);
                        if ((flags & WhdrDone) == 0)
                        {
                            anyBusy = true;
                            continue;
                        }
                        hdrInFlight[i] = false;
                    }

                    if (!reachedEnd)
                    {
                        reachedEnd = _synth.RenderPcm16(buffers[i], 0, BufferBytes);
                        if (WaveOutWrite(hWaveOut, hdrPtrs[i], hdrSize) == 0)
                        {
                            hdrInFlight[i] = true;
                            anyBusy = true;
                        }
                    }
                }

                if (reachedEnd && !anyBusy)
                    break;

                Thread.Sleep(8);
            }

            WaveOutReset(hWaveOut);
        }
        finally
        {
            for (var i = 0; i < BufferCount; i++)
            {
                if (hdrPtrs[i] != IntPtr.Zero)
                {
                    if (hdrPrepared[i])
                        WaveOutUnprepareHeader(hWaveOut, hdrPtrs[i], hdrSize);
                    Marshal.FreeHGlobal(hdrPtrs[i]);
                }
                if (bufferHandles[i].IsAllocated)
                    bufferHandles[i].Free();
            }

            WaveOutClose(hWaveOut);
            var wasNaturalFinish = reachedEnd && !_stopRequested;
            _playing = false;
            if (wasNaturalFinish)
                Finished?.Invoke();
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        Stop();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WaveFormatEx
    {
        public ushort FormatTag;
        public ushort Channels;
        public uint SamplesPerSec;
        public uint AvgBytesPerSec;
        public ushort BlockAlign;
        public ushort BitsPerSample;
        public ushort Size;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WaveHdr
    {
        public IntPtr Data;
        public uint BufferLength;
        public uint BytesRecorded;
        public IntPtr User;
        public uint Flags;
        public uint Loops;
        public IntPtr Next;
        public IntPtr Reserved;
    }

    [DllImport("winmm.dll", EntryPoint = "waveOutOpen")]
    private static extern int WaveOutOpen(out IntPtr hWaveOut, int deviceId, ref WaveFormatEx format, IntPtr callback, IntPtr instance, uint flags);

    [DllImport("winmm.dll", EntryPoint = "waveOutPrepareHeader")]
    private static extern int WaveOutPrepareHeader(IntPtr hWaveOut, IntPtr header, int size);

    [DllImport("winmm.dll", EntryPoint = "waveOutWrite")]
    private static extern int WaveOutWrite(IntPtr hWaveOut, IntPtr header, int size);

    [DllImport("winmm.dll", EntryPoint = "waveOutUnprepareHeader")]
    private static extern int WaveOutUnprepareHeader(IntPtr hWaveOut, IntPtr header, int size);

    [DllImport("winmm.dll", EntryPoint = "waveOutReset")]
    private static extern int WaveOutReset(IntPtr hWaveOut);

    [DllImport("winmm.dll", EntryPoint = "waveOutPause")]
    private static extern int WaveOutPause(IntPtr hWaveOut);

    [DllImport("winmm.dll", EntryPoint = "waveOutRestart")]
    private static extern int WaveOutRestart(IntPtr hWaveOut);

    [DllImport("winmm.dll", EntryPoint = "waveOutClose")]
    private static extern int WaveOutClose(IntPtr hWaveOut);
}
