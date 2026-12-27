using System.Globalization;
using System.Threading.Channels;

namespace DFHarmonicaBot.Services;

/// <summary>
/// 异步缓冲日志器：避免演奏线程/UI 线程同步写盘，并按文件大小自动轮转（默认 2MB）。
/// </summary>
public sealed class RollingLogger : IDisposable
{
    private const long DefaultMaxBytes = 2 * 1024 * 1024;
    private readonly string _logPath;
    private readonly long _maxBytes;
    private readonly Channel<string> _channel;
    private readonly Task _writerTask;
    private int _disposed;

    public RollingLogger(string logPath, long maxBytes = DefaultMaxBytes)
    {
        _logPath = logPath;
        _maxBytes = Math.Max(4096, maxBytes);
        _channel = Channel.CreateBounded<string>(new BoundedChannelOptions(2048)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.DropOldest
        });
        _writerTask = Task.Run(FlushLoopAsync);
    }

    public void Log(string message)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        var line = $"{DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture)}  {message}{Environment.NewLine}";
        _channel.Writer.TryWrite(line);
    }

    private async Task FlushLoopAsync()
    {
        var batch = new List<string>(32);
        try
        {
            while (await _channel.Reader.WaitToReadAsync().ConfigureAwait(false))
            {
                batch.Clear();
                while (batch.Count < 64 && _channel.Reader.TryRead(out var line))
                    batch.Add(line);

                if (batch.Count == 0)
                    continue;

                WriteBatch(batch);
            }
        }
        catch
        {
            // 日志失败绝不影响主流程
        }
    }

    private void WriteBatch(List<string> lines)
    {
        try
        {
            var dir = Path.GetDirectoryName(_logPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            var info = new FileInfo(_logPath);
            if (info.Exists && info.Length > _maxBytes)
            {
                var rotated = _logPath + ".1";
                File.Move(_logPath, rotated, overwrite: true);
            }

            File.AppendAllText(_logPath, string.Concat(lines));
        }
        catch
        {
            // 忽略磁盘只读/权限异常
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _channel.Writer.TryComplete();
        try
        {
            _writerTask.Wait(TimeSpan.FromSeconds(1));
        }
        catch
        {
            // 退出不抛出
        }
    }
}
