using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Hexa.NET.MiniAudio;

namespace Lunote.Services.Audio;

/// <summary>
/// 独立的后台解码器：拥有 miniaudio Decoder 的原生资源，在一个专用线程里
/// 从 <see cref="AudioSource"/> 读原始字节、解码成 Float32 PCM 写入 <see cref="PcmRingBuffer"/>。
///
/// 和解码器相关的所有原生调用（初始化、读取、定位、释放）都只发生在这一个线程上，
/// 因此不存在多线程并发调用同一个 Decoder 的问题；声卡回调只消费环形缓冲区，不接触 Decoder。
///
/// 水位控制：缓冲区降到低水位以下开始补充，补到高水位停止，避免无意义地持续解码。
/// </summary>
public sealed class AudioDecoder : IDisposable, IAsyncDisposable
{
    /// <summary>每次解码使用的固定临时缓冲区帧数（约 85ms @48kHz）。只分配一次。</summary>
    private const int ScratchFrames = 4096;

    /// <summary>
    /// 原生 ma_decoder 结构体之后额外留的一个指针槽，用来存本实例的 GCHandle。
    /// 实测这个 miniaudio 版本调用解码回调时第一个参数传的是 ma_decoder* 本身，
    /// 不是 ma_decoder_init 的 pUserData；把上下文挂在结构体尾部就能按实例找回对象，
    /// 多个解码器并发时也不会串。
    /// </summary>
    private const int DecoderContextOffset = MiniAudioInterop.DecoderSize;

    private readonly AudioSource _source;
    private readonly PcmRingBuffer _ring;
    private readonly AudioBufferConfig _config;
    private readonly float[] _scratch;
    private readonly CancellationTokenSource _cts;
    private readonly SemaphoreSlim _seekGate = new(1, 1);
    private readonly object _seekLock = new();

    private Task? _decodeTask;
    private int _started;
    private int _disposed;

    // 原生资源：只由解码线程创建和释放。
    private IntPtr _decoderPtr;
    private IntPtr _decoderConfigPtr;
    private bool _decoderInitialized;
    private GCHandle _selfHandle;
    private bool _hasHandle;

    // 跨线程状态。
    private volatile bool _initialized;
    private volatile bool _completed;
    private volatile bool _failed;
    private string? _error;
    private double _durationMs;

    /// <summary>解码线程自己维护：已经解码输出到的绝对帧位置（含环形缓冲里尚未播放的帧）。</summary>
    private long _nextOutputFrame;

    private readonly TaskCompletionSource _ready =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private SeekRequest? _pendingSeek;

    public AudioDecoder(AudioSource source, PcmRingBuffer ring, AudioBufferConfig? config = null,
        CancellationToken ct = default)
    {
        _source = source;
        _ring = ring;
        _config = config ?? AudioBufferConfig.Default;
        _config.Validate();
        if (_config.SampleRate != AudioBufferConfig.DefaultSampleRate ||
            _config.Channels != AudioBufferConfig.DefaultChannels)
        {
            throw new NotSupportedException("解码器输出固定为 48000 Hz / 双声道，请只调整缓冲时长与水位");
        }

        _scratch = new float[ScratchFrames * _config.Channels];
        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
    }

    public PcmRingBuffer Ring => _ring;

    public AudioSource Source => _source;

    public AudioBufferConfig Config => _config;

    public bool IsInitialized => _initialized;

    /// <summary>输入数据已全部解码完（环形缓冲区里可能还有没播完的数据）。</summary>
    public bool Completed => _completed;

    public bool Failed => _failed;

    /// <summary>解码结束或失败，不会再有新数据进缓冲区。</summary>
    public bool Finished => _completed || _failed;

    public string? Error => Volatile.Read(ref _error);

    /// <summary>
    /// 总时长（毫秒），在解码器初始化时算一次并缓存。
    /// 之后只读这个缓存值，UI 线程不会跨线程调用原生 Decoder。
    /// </summary>
    public double DurationMs => _initialized ? _durationMs : 0;

    /// <summary>启动解码线程（幂等）。</summary>
    public void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) != 0)
            return;

        // 专用线程：解码过程中可能阻塞等待网络，不能占着线程池线程。
        _decodeTask = Task.Factory.StartNew(
            DecodeThreadMain,
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
    }

    /// <summary>等解码器初始化完成（拿到格式、时长），超时抛 <see cref="TimeoutException"/>。</summary>
    public async Task WaitReadyAsync(TimeSpan timeout, CancellationToken ct = default)
    {
        await _ready.Task.WaitAsync(timeout, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 等环形缓冲区达到指定采样数；解码结束 / 失败时也会提前返回，由调用方检查状态。
    /// 返回 false 表示超时。
    /// </summary>
    public async Task<bool> WaitBufferedAsync(int samples, TimeSpan timeout, CancellationToken ct = default)
    {
        if (samples <= 0)
            return true;

        var deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
        while (true)
        {
            ct.ThrowIfCancellationRequested();

            if (_ring.Available >= samples || _failed || _completed)
                return true;

            if (Environment.TickCount64 >= deadline)
                return false;

            await Task.Delay(5, ct).ConfigureAwait(false);
        }
    }

    // ------------------------------------------------------------ 解码线程

    private unsafe void DecodeThreadMain()
    {
        try
        {
            _selfHandle = GCHandle.Alloc(this);
            _hasHandle = true;

            void* decoderConfig = NativeMemory.AllocZeroed(MiniAudioInterop.DecoderConfigSize);
            // 多分配一个指针槽，存实例上下文。
            void* decoder = NativeMemory.AllocZeroed((nuint)(DecoderContextOffset + sizeof(nint)));
            *(nint*)((byte*)decoder + DecoderContextOffset) = GCHandle.ToIntPtr(_selfHandle);
            _decoderConfigPtr = (IntPtr)decoderConfig;
            _decoderPtr = (IntPtr)decoder;
            MiniAudioInterop.InitDecoderConfig(decoderConfig, _config.SampleRate, _config.Channels);

            var onRead = (void*)(delegate* unmanaged[Cdecl]<void*, void*, UIntPtr, UIntPtr*, MaResult>)&OnDecoderRead;
            var onSeek = (void*)(delegate* unmanaged[Cdecl]<void*, long, MaSeekOrigin, MaResult>)&OnDecoderSeek;

            var result = MiniAudioInterop.DecoderInit(
                onRead, onSeek, (void*)GCHandle.ToIntPtr(_selfHandle), decoderConfig, decoder);

            if (result != MaResult.Success)
            {
                if (!_cts.IsCancellationRequested)
                    SetFailure(_source.Error ?? $"miniaudio 解码器初始化失败（{result}）");
                return;
            }

            _decoderInitialized = true;
            ulong frames = 0;
            if (MiniAudioInterop.DecoderGetLengthInPcmFrames(decoder, &frames) == MaResult.Success && frames > 0)
                _durationMs = frames * 1000.0 / _config.SampleRate;

            _initialized = true;
            _ready.TrySetResult();

            DecodeLoop();
        }
        catch (OperationCanceledException)
        {
            // 切歌 / 停止，不算错误。
        }
        catch (Exception ex)
        {
            if (!_cts.IsCancellationRequested)
                SetFailure(_source.Error ?? ex.Message);
        }
        finally
        {
            _ready.TrySetResult();
            FailPendingSeek();
            UninitNative();
        }
    }

    private unsafe void DecodeLoop()
    {
        var channels = _config.Channels;
        var low = _config.LowWaterSamples;
        var high = _config.HighWaterSamples;

        // 启动 / Seek 后先补到高水位；之后降到低水位以下才开始下一轮补充。
        var filling = true;

        while (!_cts.IsCancellationRequested)
        {
            if (TryHandleSeek())
            {
                filling = true;
                continue;
            }

            // 解码到末尾后线程继续留着等 Seek / 取消：缓冲区里可能还有没播完的尾音，
            // 用户此时往回拖进度条仍然要能定位，不能因为线程退出而让 Seek 无人处理。
            if (_completed)
            {
                Thread.Sleep(5);
                continue;
            }

            var available = _ring.Available;

            if (!filling)
            {
                if (available > low)
                {
                    Thread.Sleep(3);
                    continue;
                }

                filling = true;
            }

            if (available >= high)
            {
                filling = false;
                continue;
            }

            // 每次最多解码到高水位，同时不超过环形缓冲区的剩余空间。
            var room = Math.Min(high - available, _ring.Free);
            if (room < channels)
            {
                Thread.Sleep(3);
                continue;
            }

            var frameBudget = Math.Min(ScratchFrames, room / channels);
            ulong read = 0;

            MaResult result;
            fixed (float* p = _scratch)
            {
                result = MiniAudioInterop.DecoderReadPcmFrames(
                    (void*)_decoderPtr, p, (ulong)frameBudget, &read);
            }

            if (read > 0)
            {
                _ring.Write(_scratch.AsSpan(0, (int)read * channels));
                _nextOutputFrame += (long)read;
            }

            // 读取过程中可能收到 Seek 请求并把读取打断（返回 0 / AtEnd），
            // 这种情况优先处理定位，不能误判成播放结束。
            if (TryHandleSeek())
            {
                filling = true;
                continue;
            }

            if (result == MaResult.Success && read > 0)
                continue;

            if (result == MaResult.AtEnd || (result == MaResult.Success && read == 0))
            {
                if (_cts.IsCancellationRequested)
                    break;

                if (_source.Error is { } sourceError)
                {
                    SetFailure(sourceError);
                    break;
                }

                _completed = true;
                continue;
            }

            if (_cts.IsCancellationRequested)
                break;

            SetFailure(_source.Error ?? $"解码失败（{result}）");
            break;
        }
    }

    private void SetFailure(string message)
    {
        if (_failed)
            return;

        Volatile.Write(ref _error, message);
        _failed = true;
    }

    // ------------------------------------------------------------ 定位

    /// <summary>定位到指定毫秒。调用前必须已暂停设备消费，避免清空缓冲区时还有回调在读。</summary>
    public async Task<SeekOutcome> SeekAsync(double positionMs, CancellationToken ct = default)
    {
        if (Volatile.Read(ref _disposed) != 0 || !_initialized || _failed)
            return default;

        var frame = (ulong)Math.Max(0, Math.Round(Math.Max(0, positionMs) * _config.SampleRate / 1000.0));
        var request = new SeekRequest(frame);

        await _seekGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _disposed) != 0 || _failed)
                return default;

            lock (_seekLock)
                _pendingSeek = request;

            // 唤醒可能正阻塞在「等待未下载区域」上的解码线程，让它尽快来处理 Seek。
            _source.Interrupt();

            return await request.Completion.Task.WaitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            lock (_seekLock)
            {
                if (ReferenceEquals(_pendingSeek, request))
                    _pendingSeek = null;
            }

            _seekGate.Release();
        }
    }

    private bool TryHandleSeek()
    {
        SeekRequest? request;
        lock (_seekLock)
        {
            request = _pendingSeek;
            _pendingSeek = null;
        }

        if (request is null)
            return false;

        request.Completion.TrySetResult(PerformSeek(request.Frame));
        return true;
    }

    private unsafe SeekOutcome PerformSeek(ulong targetFrame)
    {
        // 打断标志只用于把可能阻塞在旧位置上的读取叫醒；现在已经在解码线程里执行定位，
        // 必须先恢复读取——flac 查 seek table、mp3 同步帧都可能在定位过程中读源。
        _source.ResumeReads();

        if (_decoderPtr == IntPtr.Zero || _cts.IsCancellationRequested)
            return new SeekOutcome(false, 0);

        var result = MiniAudioInterop.DecoderSeekToPcmFrame((void*)_decoderPtr, targetFrame);
        if (result == MaResult.Success)
        {
            _ring.Clear();
            _nextOutputFrame = (long)targetFrame;
            _completed = false;
            return new SeekOutcome(true, targetFrame);
        }

        // 后端不支持时退化成「顺序解码丢弃」，只保证向后跳。
        if (TrySkipForward(targetFrame, out var actualFrame))
        {
            _ring.Clear();
            _nextOutputFrame = (long)actualFrame;
            _completed = false;
            return new SeekOutcome(true, actualFrame);
        }

        return new SeekOutcome(false, 0);
    }

    private unsafe bool TrySkipForward(ulong targetFrame, out ulong actualFrame)
    {
        actualFrame = (ulong)Math.Max(0, _nextOutputFrame);

        if (_nextOutputFrame > (long)targetFrame)
            return false;

        while ((ulong)_nextOutputFrame < targetFrame)
        {
            if (_cts.IsCancellationRequested)
                return false;

            ulong read = 0;
            MaResult result;
            fixed (float* p = _scratch)
            {
                result = MiniAudioInterop.DecoderReadPcmFrames((void*)_decoderPtr, p, ScratchFrames, &read);
            }

            if (read == 0)
            {
                actualFrame = (ulong)Math.Max(0, _nextOutputFrame);
                return (ulong)_nextOutputFrame >= targetFrame;
            }

            _nextOutputFrame += (long)read;

            if (result != MaResult.Success && result != MaResult.AtEnd)
                return false;
        }

        actualFrame = (ulong)Math.Max(0, _nextOutputFrame);
        return true;
    }

    private void FailPendingSeek()
    {
        SeekRequest? request;
        lock (_seekLock)
        {
            request = _pendingSeek;
            _pendingSeek = null;
        }

        request?.Completion.TrySetResult(new SeekOutcome(false, 0));
    }

    // ------------------------------------------------------------ 原生回调（解码线程）

    /// <summary>从原生回调拿到的 ma_decoder* 尾部指针槽里取回托管实例。</summary>
    private static unsafe AudioDecoder? Resolve(void* decoderPtr)
    {
        if (decoderPtr is null)
            return null;

        try
        {
            var handlePtr = *(nint*)((byte*)decoderPtr + DecoderContextOffset);
            if (handlePtr == 0)
                return null;

            return GCHandle.FromIntPtr(handlePtr).Target as AudioDecoder;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>miniaudio 要字节时调用。等待网络是允许的——这里不是声卡回调线程。</summary>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe MaResult OnDecoderRead(void* decoderPtr, void* bufferOut, UIntPtr bytesToRead, UIntPtr* bytesRead)
    {
        *bytesRead = 0;

        var decoder = Resolve(decoderPtr);
        if (decoder is null)
            return MaResult.AtEnd;

        try
        {
            var n = decoder._source.Read(new Span<byte>(bufferOut, checked((int)bytesToRead)));
            *bytesRead = (UIntPtr)n;
            return n > 0 ? MaResult.Success : MaResult.AtEnd;
        }
        catch (Exception ex)
        {
            // 非托管回调里不能把异常抛出去；记下错误并当成流结束，由解码线程统一上报。
            decoder.SetFailure(ex.Message);
            *bytesRead = 0;
            return MaResult.Error;
        }
    }

    /// <summary>
    /// 定位回调。flac 跳过 metadata、mp3 定位都会走到这里；
    /// Start / Current / End 三种基准都换算成绝对字节偏移，再交给 <see cref="AudioSource.Seek"/>。
    /// </summary>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe MaResult OnDecoderSeek(void* decoderPtr, long offset, MaSeekOrigin origin)
    {
        var decoder = Resolve(decoderPtr);
        if (decoder is null)
            return MaResult.NotImplemented;

        try
        {
            var source = decoder._source;
            var target = origin switch
            {
                MaSeekOrigin.Start => offset,
                MaSeekOrigin.Current => source.Position + offset,
                MaSeekOrigin.End => source.Length is { } length ? length + offset : -1L,
                _ => -1L,
            };

            if (target < 0)
                return MaResult.NotImplemented;

            return source.Seek(target) ? MaResult.Success : MaResult.NotImplemented;
        }
        catch (Exception)
        {
            return MaResult.NotImplemented;
        }
    }

    private unsafe void UninitNative()
    {
        if (_decoderPtr != IntPtr.Zero)
        {
            if (_decoderInitialized)
            {
                MiniAudioInterop.DecoderUninit((void*)_decoderPtr);
                _decoderInitialized = false;
            }

            NativeMemory.Free((void*)_decoderPtr);
            _decoderPtr = IntPtr.Zero;
        }

        if (_decoderConfigPtr != IntPtr.Zero)
        {
            NativeMemory.Free((void*)_decoderConfigPtr);
            _decoderConfigPtr = IntPtr.Zero;
        }

        if (_hasHandle)
        {
            try { _selfHandle.Free(); } catch (Exception) { }
            _hasHandle = false;
        }
    }

    // ------------------------------------------------------------ 释放

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _cts.Cancel();

        // 打断可能正阻塞在等网络上的解码线程；它之后会看到取消并退出。
        _source.Interrupt();
        FailPendingSeek();

        var task = _decodeTask;
        if (task is not null)
        {
            try { await task.ConfigureAwait(false); } catch (Exception) { }
        }

        _ready.TrySetResult();
        _cts.Dispose();
        _seekGate.Dispose();
    }

    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();

    private sealed class SeekRequest(ulong frame)
    {
        public ulong Frame { get; } = frame;

        public TaskCompletionSource<SeekOutcome> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}

/// <summary>一次定位的结果：是否成功，以及实际落到的帧位置（兜底前跳可能略微超过目标）。</summary>
public readonly record struct SeekOutcome(bool Success, ulong Frame);
