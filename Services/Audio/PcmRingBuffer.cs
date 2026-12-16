using System;
using System.Threading;

namespace Lunote.Services.Audio;

/// <summary>
/// 固定容量的单生产者 / 单消费者（SPSC）PCM 环形缓冲区。
///
/// 解码线程是唯一生产者，声卡回调是唯一消费者；两端都只做无锁的
/// <see cref="Volatile"/> 读写和内存复制，因此可以安全地在音频回调里使用：
/// 不分配、不加锁、不等待。缓冲区在构造时一次性分配，运行期间绝不扩容。
///
/// 容量按配置精确分配（不再取整扩容）；内部用单调递增的读写下标记录进度，
/// 跨数组末尾的读写会拆成两段连续拷贝。
/// </summary>
public sealed class PcmRingBuffer
{
    private readonly float[] _samples;

    /// <summary>累计写入的采样数（单调递增，永不回绕归零，除非 <see cref="Clear"/>）。</summary>
    private long _writePosition;

    /// <summary>累计读出的采样数（单调递增）。</summary>
    private long _readPosition;

    public PcmRingBuffer(int capacitySamples)
    {
        if (capacitySamples <= 0)
            throw new ArgumentOutOfRangeException(nameof(capacitySamples), "缓冲区容量必须大于 0");

        _samples = new float[capacitySamples];
    }

    /// <summary>缓冲区总容量（采样数，不是帧数；双声道时要除以 2）。</summary>
    public int Capacity => _samples.Length;

    /// <summary>当前可读采样数。</summary>
    public int Available
    {
        get
        {
            var write = Volatile.Read(ref _writePosition);
            var read = Volatile.Read(ref _readPosition);
            var used = write - read;
            return used <= 0 ? 0 : used >= Capacity ? Capacity : (int)used;
        }
    }

    /// <summary>当前可写采样数。</summary>
    public int Free => Capacity - Available;

    /// <summary>
    /// 写入采样，返回实际写入的数量。缓冲区满时只写到满为止，绝不覆盖未读数据。
    /// </summary>
    public int Write(ReadOnlySpan<float> source)
    {
        if (source.IsEmpty)
            return 0;

        var write = Volatile.Read(ref _writePosition);
        var read = Volatile.Read(ref _readPosition);
        var free = Capacity - (write - read);
        if (free <= 0)
            return 0;

        var count = (int)Math.Min(source.Length, free);
        var start = (int)(write % Capacity);
        var first = Math.Min(count, Capacity - start);

        source[..first].CopyTo(_samples.AsSpan(start, first));
        if (count > first)
            source[first..count].CopyTo(_samples.AsSpan(0, count - first));

        // release 语义：保证消费者看到下标前，采样数据已经写完。
        Volatile.Write(ref _writePosition, write + count);
        return count;
    }

    /// <summary>
    /// 读取采样，返回实际读取的数量。缓冲区为空时返回 0，绝不读出未写入的数据。
    /// </summary>
    public int Read(Span<float> destination)
    {
        if (destination.IsEmpty)
            return 0;

        var read = Volatile.Read(ref _readPosition);
        var write = Volatile.Read(ref _writePosition);
        var available = write - read;
        if (available <= 0)
            return 0;

        var count = (int)Math.Min(destination.Length, available);
        var start = (int)(read % Capacity);
        var first = Math.Min(count, Capacity - start);

        _samples.AsSpan(start, first).CopyTo(destination[..first]);
        if (count > first)
            _samples.AsSpan(0, count - first).CopyTo(destination[first..count]);

        // release 语义：保证生产者看到下标前，旧数据已经读走。
        Volatile.Write(ref _readPosition, read + count);
        return count;
    }

    /// <summary>
    /// 清空缓冲区。只在生产者和消费者都停止时调用（例如设备已暂停、解码线程已停下），
    /// 不要在并发读写过程中调用。
    /// </summary>
    public void Clear()
    {
        Volatile.Write(ref _readPosition, 0);
        Volatile.Write(ref _writePosition, 0);
    }
}
