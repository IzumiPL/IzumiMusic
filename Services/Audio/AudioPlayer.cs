using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using Hexa.NET.MiniAudio;

namespace IzumiMusic.Services.Audio;

/// <summary>
/// 用 miniaudio 播放 QQ 音乐流。三件事：
/// <list type="number">
/// <item>解码器从 <see cref="StreamBuffer"/> 拉字节，输出固定为 48kHz / 双声道 / float32；</item>
/// <item>声卡设备按同样格式拉 PCM，回调里直接把解码结果递过去；</item>
/// <item>音频回调只做拷贝，不分配、不加锁、不抛异常。</item>
/// </list>
///
/// 所有 miniaudio 结构体都分配在非托管堆上并当作不透明内存（原因见
/// <see cref="MiniAudioInterop"/>），托管侧不假定任何字段布局。
/// </summary>
public sealed unsafe class AudioPlayer : IDisposable
{
    private const int SampleRate = 48000;
    private const int Channels = 2;

    /// <summary>
    /// 原生回调只拿到结构体指针，而托管侧的字段偏移不可信，
    /// 所以用静态字段找回实例。当前场景同一时刻只有一个播放器。
    /// </summary>
    private static AudioPlayer? s_current;

    private void* _context;
    private void* _device;
    private void* _decoder;
    private void* _config;
    private void* _decoderConfig;
    private bool _disposed;

    private long _framesPlayed;
    private volatile bool _ended;
    private bool _deviceStarted;
    private float _volume = 1f;

    private AudioPlayer(StreamBuffer source) => Source = source;

    public StreamBuffer Source { get; }

    /// <summary>
    /// miniaudio 实际选中的后端。排查「没声音」时第一个要看的东西：
    /// 如果是 null，说明没找到任何可用声卡——时间照样走，但不出声。
    /// </summary>
    public string BackendName => _context is null
        ? "(未初始化)"
        : ((MaContext*)_context)->Backend.ToString().Replace("MaBackend", "");

    /// <summary>
    /// 设备实际协商出来的播放格式。写进配置的值不一定是最终值——
    /// miniaudio 会按后端能力调整，所以要看这里。
    ///
    /// 直接用原生偏移读：绑定里的 <c>MaDevice.Playback</c> 偏移同样不可靠
    ///（读出来恒为 Unknown / 0 声道）。偏移由 miniaudio.h 的 offsetof 量得。
    /// </summary>
    public string DeviceDescription
    {
        get
        {
            if (_device is null)
                return "(未初始化)";

            var sampleRate = *(int*)((byte*)_device + OffsetDeviceSampleRate);
            var format = *(int*)((byte*)_device + OffsetDevicePlaybackFormat);
            var channels = *(int*)((byte*)_device + OffsetDevicePlaybackChannels);
            return $"{sampleRate} Hz / {(MaFormat)format} / {channels} 声道";
        }
    }

    // ma_device 的字段偏移（miniaudio 0.11.25，offsetof 实测）：
    // sampleRate(12) playback(592) playback.format(1116) playback.channels(1120)
    private const int OffsetDeviceSampleRate = 12;
    private const int OffsetDevicePlaybackFormat = 1116;
    private const int OffsetDevicePlaybackChannels = 1120;

    /// <summary>已播出的帧数换算成毫秒。</summary>
    public double PositionMs => Interlocked.Read(ref _framesPlayed) * 1000.0 / SampleRate;

    /// <summary>
    /// 这首的总时长（毫秒）。本地文件能算出来，边下边播的流通常返回 0——
    /// 所以调用方要拿它和列表里的时长取较大的那个，不要直接把进度条分母换成它。
    /// </summary>
    public double DurationMs
    {
        get
        {
            if (_disposed || _decoder is null)
                return 0;

            ulong frames;
            var result = MiniAudioInterop.DecoderGetLengthInPcmFrames(_decoder, &frames);
            return result == MaResult.Success && frames > 0 ? frames * 1000.0 / SampleRate : 0;
        }
    }

    public bool Ended => _ended;

    /// <summary>
    /// 跳到某个时间点（毫秒）。
    ///
    /// 真正的换算交给解码器：flac 有 seek table、mp3 有 Xing TOC 或按码率估算，
    /// 它算出源字节偏移后回调 <see cref="OnDecoderSeek"/>，再由 StreamBuffer 挪读指针。
    /// 只有在后端不支持时（返回非 Success）才退化成「顺序解码丢弃」。
    ///
    /// 必须由调用方先把设备停下来再调：<see cref="_framesPlayed"/> 是音频线程在加，
    /// 一边跑一边改会让进度和实际出声对不上。
    /// </summary>
    public bool SeekTo(double positionMs)
    {
        if (_disposed || _decoder is null)
            return false;

        var frame = (ulong)Math.Max(0, Math.Round(Math.Max(0, positionMs) * SampleRate / 1000.0));

        var result = MiniAudioInterop.DecoderSeekToPcmFrame(_decoder, frame);
        if (result != MaResult.Success)
            return SkipToFrame(frame);

        Interlocked.Exchange(ref _framesPlayed, (long)frame);
        _ended = false;
        return true;
    }

    /// <summary>
    /// 兜底定位：往前解码并丢弃，直到读到目标帧。
    /// 只支持向后（目标在当前之后）；往回退需要解码器重新从头建立状态，这里不做。
    /// </summary>
    private bool SkipToFrame(ulong target)
    {
        if ((ulong)Interlocked.Read(ref _framesPlayed) > target)
            return false;

        const int ChunkFrames = 4096;
        var buffer = new float[ChunkFrames * Channels];

        fixed (float* p = buffer)
        {
            while ((ulong)Interlocked.Read(ref _framesPlayed) < target)
            {
                ulong read = 0;
                var result = MiniAudioInterop.DecoderReadPcmFrames(_decoder, p, ChunkFrames, &read);
                if (read == 0)
                    return false;

                Interlocked.Add(ref _framesPlayed, (long)read);

                if (result != MaResult.Success && result != MaResult.AtEnd)
                    return false;
            }
        }

        _ended = false;
        return true;
    }

    /// <summary>0..1，走声卡主音量。</summary>
    public float Volume
    {
        get => _volume;
        set
        {
            _volume = Math.Clamp(value, 0f, 1f);
            if (_device is not null)
                MiniAudioInterop.DeviceSetMasterVolume(_device, _volume);
        }
    }

    /// <summary>
    /// 打开一个流。nullDevice 为 true 时用空后端，不出声，
    /// 用于没有音频设备的环境（CI、容器）跑端到端验证。
    /// </summary>
    public static AudioPlayer Open(StreamBuffer source, bool nullDevice = false)
    {
        var player = new AudioPlayer(source);
        try
        {
            player.Init(nullDevice);
            return player;
        }
        catch
        {
            player.Dispose();
            throw;
        }
    }

    private void Init(bool nullDevice)
    {
        _context = NativeMemory.AllocZeroed(MiniAudioInterop.ContextSize);
        _device = NativeMemory.AllocZeroed(MiniAudioInterop.DeviceSize);
        _decoder = NativeMemory.AllocZeroed(MiniAudioInterop.DecoderSize);

        // 上下文：nullDevice 时只启用空后端，否则交给 miniaudio 自己挑
        //（WASAPI / CoreAudio / PulseAudio / ALSA）。
        if (nullDevice)
        {
            var backend = MaBackend.Null;
            Check(MiniAudioInterop.ContextInit(&backend, 1, null, _context));
        }
        else
        {
            Check(MiniAudioInterop.ContextInit(null, 0, null, _context));
        }

        // 配置里带上回调与用户数据；其余字段保持零值 = 让 miniaudio 自己决定。
        var onData = (void*)(delegate* unmanaged[Cdecl]<void*, void*, void*, uint, void>)&OnDeviceData;
        _config = MiniAudioInterop.CreateDeviceConfig(SampleRate, Channels, onData, null);

        Check(MiniAudioInterop.DeviceInit(_context, _config, _device));

        // 必须在 DecoderInit 之前发布实例：ma_decoder_init 内部会调 onRead 探测格式，
        // 而 onRead 靠 s_current 找回本对象。放到后面等于让它读到 0 字节，报 InvalidFile。
        // 此时 _decoder 还是空指针，但 onRead 只用 Source 不用 _decoder；
        // 设备也没启动，OnDeviceData 不会跑，真跑了也有空指针防护。
        s_current = this;

        _decoderConfig = MiniAudioInterop.CreateDecoderConfig(SampleRate, Channels);
        var onRead = (void*)(delegate* unmanaged[Cdecl]<void*, void*, UIntPtr, UIntPtr*, MaResult>)&OnDecoderRead;
        var onSeek = (void*)(delegate* unmanaged[Cdecl]<void*, long, MaSeekOrigin, MaResult>)&OnDecoderSeek;
        Check(MiniAudioInterop.DecoderInit(onRead, onSeek, null, _decoderConfig, _decoder));

        MiniAudioInterop.DeviceSetMasterVolume(_device, _volume);
    }

    public void Play()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_deviceStarted)
            return;
        Check(MiniAudioInterop.DeviceStart(_device));
        _deviceStarted = true;
    }

    public void Pause()
    {
        if (_disposed || !_deviceStarted)
            return;
        // 停设备而不是静音：不再拉数据，也不继续消耗网络缓冲。
        MiniAudioInterop.DeviceStop(_device);
        _deviceStarted = false;
    }

    // ------------------------------------------------------------ 音频线程

    /// <summary>
    /// 声卡每 20ms 调一次。这里只允许拷贝与解码，
    /// 任何分配都会增加爆音风险，所以没有 LINQ、没有闭包、没有日志。
    /// </summary>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnDeviceData(void* device, void* output, void* input, uint frameCount)
    {
        var player = Volatile.Read(ref s_current);
        var buffer = (float*)output;
        var samples = (int)(frameCount * Channels);

        // 先清零：解码器给不满一整块时，剩下的是静音而不是上一轮的残留。
        new Span<float>(buffer, samples).Clear();

        // 三种情况都直接输出静音：
        // 1) 没有实例；2) 实例已释放；3) 解码器还没就绪。
        if (player is null || player._disposed || player._decoder is null)
            return;

        // 4) 这一帧来自别的设备。切歌时旧设备的线程可能还有一帧在途，
        //    那时 s_current 已经指向新实例了，不校验就会拿旧回调去解新解码器。
        if (player._device != device)
            return;

        ulong read = 0;
        var result = MiniAudioInterop.DecoderReadPcmFrames(player._decoder, buffer, frameCount, &read);
        if (read > 0)
            Interlocked.Add(ref player._framesPlayed, (long)read);

        // AtEnd 是「这一条流真的读到末尾了」：StreamBuffer 在没数据时最多等 200ms，
        // 只有流结束或出错才返回 0 字节，所以这里不会把缓冲暂缺误判成播完。
        // 之前只把失败码当结束，导致播完永远不置 Ended，上层也就不会自动续下一首。
        if (result != MaResult.Success)
            player._ended = true;
    }

    /// <summary>解码器要数据时调。等网络是允许的——那正是「边下边播」的含义。</summary>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static MaResult OnDecoderRead(void* decoder, void* bufferOut, UIntPtr bytesToRead, UIntPtr* bytesRead)
    {
        var player = Volatile.Read(ref s_current);
        if (player is null)
        {
            *bytesRead = 0;
            return MaResult.AtEnd;
        }

        var n = player.Source.Read(new Span<byte>(bufferOut, (int)bytesToRead));
        *bytesRead = (UIntPtr)n;
        return n > 0 ? MaResult.Success : MaResult.AtEnd;
    }

    /// <summary>
    /// 定位。必须提供——miniaudio 内部会无条件调用它，传 null 直接崩。
    ///
    /// 播放中不需要用户拖动进度，但解码器初始化和 flac 的 metadata 跳过都要靠它：
    /// 跳过封面块是「向前 seek」，实现成读掉若干字节即可；
    /// 真正的向后拖动只有缓冲里还留着时才允许，不然回 NotImplemented 让它降级。
    /// </summary>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static MaResult OnDecoderSeek(void* decoder, long offset, MaSeekOrigin origin)
    {
        var player = Volatile.Read(ref s_current);
        if (player is null)
            return MaResult.NotImplemented;

        var target = origin switch
        {
            MaSeekOrigin.Start => offset,
            MaSeekOrigin.Current => player.Source.ConsumedBytes + offset,
            // End 需要知道总长度，网络流在开播前根本不知道，直接拒绝。
            _ => -1L,
        };

        if (target < 0)
            return MaResult.NotImplemented;

        return player.Source.TrySeekTo(target) ? MaResult.Success : MaResult.NotImplemented;
    }

    private static void Check(MaResult result)
    {
        if (result != MaResult.Success)
            throw new InvalidOperationException($"miniaudio 调用失败（{result}）");
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        if (_deviceStarted)
        {
            MiniAudioInterop.DeviceStop(_device);
            _deviceStarted = false;
        }

        // 顺序不能反：先停设备，再拆解码器，最后释放上下文。
        if (_device is not null)
        {
            MiniAudioInterop.DeviceUninit(_device);
            NativeMemory.Free(_device);
            _device = null;
        }
        if (_decoder is not null)
        {
            MiniAudioInterop.DecoderUninit(_decoder);
            NativeMemory.Free(_decoder);
            _decoder = null;
        }
        if (_context is not null)
        {
            MiniAudioInterop.ContextUninit(_context);
            NativeMemory.Free(_context);
            _context = null;
        }
        if (_decoderConfig is not null)
        {
            NativeMemory.Free(_decoderConfig);
            _decoderConfig = null;
        }
        if (_config is not null)
        {
            NativeMemory.Free(_config);
            _config = null;
        }

        Interlocked.CompareExchange(ref s_current, null, this);
    }
}
