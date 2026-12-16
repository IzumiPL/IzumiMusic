using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Lunote.Services.Audio;

/// <summary>
/// 本地音频文件来源：直接对文件做随机读取，不把整首文件读进内存。
///
/// 顺序读用一个同步句柄（供解码线程的同步回调），异步读用一个异步句柄；
/// 两者都按绝对偏移读取，不共享文件位置，所以定位和读取互不干扰。
/// </summary>
public sealed class LocalAudioSource : AudioSource
{
    private readonly string _path;
    private FileStream? _readStream;
    private FileStream? _asyncStream;
    private readonly object _gate = new();
    private long _position;
    private readonly long _length;
    private int _disposed;
    private volatile bool _interrupted;

    public LocalAudioSource(string path)
    {
        _path = path;
        _readStream = new FileStream(
            path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
            64 << 10, FileOptions.None);
        _length = _readStream.Length;
    }

    public override bool IsLocal => true;

    public override long? Length => _length;

    public override long DownloadedBytes => _length;

    public override long Position => Interlocked.Read(ref _position);

    public override bool Ended => true;

    public override string? Error => null;

    public override int Read(Span<byte> destination)
    {
        if (destination.IsEmpty || Volatile.Read(ref _disposed) != 0 || _interrupted)
            return 0;

        var position = Interlocked.Read(ref _position);
        if (position >= _length)
            return 0;

        var want = (int)Math.Min(destination.Length, _length - position);
        int read;
        try
        {
            read = RandomAccess.Read(_readStream!.SafeFileHandle, destination[..want], position);
        }
        catch (Exception)
        {
            return 0;
        }

        if (read > 0)
            Interlocked.Add(ref _position, read);

        return read;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken ct = default)
    {
        if (destination.IsEmpty || Volatile.Read(ref _disposed) != 0 || _interrupted)
            return 0;

        var position = Interlocked.Read(ref _position);
        if (position >= _length)
            return 0;

        var want = (int)Math.Min(destination.Length, _length - position);

        FileStream stream;
        lock (_gate)
        {
            if (_asyncStream is null && _readStream is not null)
            {
                // 异步读取单独开一个带 FILE_FLAG_OVERLAPPED 的句柄，避免和同步读抢同一个句柄状态。
                _asyncStream = new FileStream(
                    _path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                    64 << 10, FileOptions.Asynchronous);
            }

            stream = _asyncStream!;
        }

        int read;
        try
        {
            read = await RandomAccess.ReadAsync(stream.SafeFileHandle, destination[..want], position, ct)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return 0;
        }

        if (read > 0)
            Interlocked.Add(ref _position, read);

        return read;
    }

    public override int ReadAt(long offset, Span<byte> destination)
    {
        if (destination.IsEmpty || offset < 0 || offset >= _length || Volatile.Read(ref _disposed) != 0)
            return 0;

        var want = (int)Math.Min(destination.Length, _length - offset);
        try
        {
            return RandomAccess.Read(_readStream!.SafeFileHandle, destination[..want], offset);
        }
        catch (Exception)
        {
            return 0;
        }
    }

    public override bool Seek(long offset)
    {
        if (Volatile.Read(ref _disposed) != 0 || offset < 0 || offset > _length)
            return false;

        Interlocked.Exchange(ref _position, offset);
        return true;
    }

    public override void Interrupt() => _interrupted = true;

    public override void ResumeReads() => _interrupted = false;

    public override async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        FileStream? sync;
        FileStream? async;
        lock (_gate)
        {
            sync = _readStream;
            async = _asyncStream;
            _readStream = null;
            _asyncStream = null;
        }

        try { if (sync is not null) await sync.DisposeAsync().ConfigureAwait(false); } catch (Exception) { }
        try { if (async is not null) await async.DisposeAsync().ConfigureAwait(false); } catch (Exception) { }
    }
}
