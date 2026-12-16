using System;
using System.Threading;
using System.Threading.Tasks;

namespace Lunote.Services.Audio;

/// <summary>
/// 音频原始字节来源的统一抽象：在线流与本地文件都从同一组接口读取。
///
/// 解码器只认「能顺序读、能定位、能随机读」的源，不关心数据来自网络还是磁盘。
/// 在线源在数据尚未下载到指定位置时允许阻塞等待（只会发生在解码线程，不在声卡回调里）；
/// 本地源直接对文件做随机读取，不会把整首音频加载进托管内存。
///
/// 顺序读取（<see cref="Read"/> / <see cref="ReadAsync"/>）只应由单一线程（解码线程）调用；
/// <see cref="ReadAt"/> 是独立的随机位置读取，不改变顺序读指针。
/// </summary>
public abstract class AudioSource : IDisposable, IAsyncDisposable
{
    /// <summary>是否来自本地文件（不经过网络下载）。</summary>
    public abstract bool IsLocal { get; }

    /// <summary>音频总字节数；长度未知（例如未声明 Content-Length 的流）时为 null。</summary>
    public abstract long? Length { get; }

    /// <summary>已经可用的字节数（在线源是已下载长度，本地源等于文件长度）。</summary>
    public abstract long DownloadedBytes { get; }

    /// <summary>顺序读取的当前位置（绝对字节偏移）。</summary>
    public abstract long Position { get; }

    /// <summary>数据是否已经全部结束（下载完成、失败、取消或本地文件读完）。</summary>
    public abstract bool Ended { get; }

    /// <summary>下载 / 读取错误信息；没有错误时为 null。</summary>
    public abstract string? Error { get; }

    /// <summary>
    /// 同步顺序读取，返回实际读到的字节数（0 表示结束、失败或被中断）。
    /// 在线源在目标区域尚未下载时会等待；只能在解码线程调用。
    /// </summary>
    public abstract int Read(Span<byte> destination);

    /// <summary>异步顺序读取。</summary>
    public abstract ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken ct = default);

    /// <summary>
    /// 随机位置读取：从 <paramref name="offset"/> 读取当前已可用的数据，不改变顺序读指针。
    /// 在线源对未下载区域返回 0；本地源按文件长度读取。
    /// </summary>
    public abstract int ReadAt(long offset, Span<byte> destination);

    /// <summary>定位顺序读指针到绝对字节偏移。</summary>
    public abstract bool Seek(long offset);

    /// <summary>异步定位（默认与同步实现一致）。</summary>
    public virtual ValueTask<bool> SeekAsync(long offset, CancellationToken ct = default)
        => ValueTask.FromResult(Seek(offset));

    /// <summary>
    /// 打断正在阻塞的 <see cref="Read"/>（用于切歌、销毁或 Seek 前唤醒解码线程）。
    /// 被打断的读取返回 0；之后需要调用 <see cref="ResumeReads"/> 恢复。
    /// </summary>
    public abstract void Interrupt();

    /// <summary>清除 <see cref="Interrupt"/> 造成的打断状态。</summary>
    public abstract void ResumeReads();

    public virtual void Dispose()
    {
        DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    public abstract ValueTask DisposeAsync();
}
