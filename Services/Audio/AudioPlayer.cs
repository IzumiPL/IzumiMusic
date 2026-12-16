using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using Hexa.NET.MiniAudio;

namespace Lunote.Services.Audio;

/// <summary>
/// miniaudio 播放设备：只负责从固定的 <see cref="PcmRingBuffer"/> 取 PCM 送给声卡。
///
/// 设备回调里只做三件事：清零输出、从环形缓冲区复制 PCM、缓冲区不够时保留静音。
/// 不做解码、不做网络 / 磁盘操作、不加锁、不等待、不分配托管内存。
///
/// 原生实例上下文通过设备配置的 <c>pUserData</c>（GCHandle）传给回调，
/// 不再使用静态字段找回实例；上下文在所有原生回调都退出（<c>ma_device_uninit</c>）之后才释放。
/// </summary>
public sealed unsafe class AudioPlayer : IDisposable
{
    private const int SampleRate = 48000;
    private const int Channels = 2;

    // 用 C 的 offsetof 对着 miniaudio 0.11.25 头文件量出来的偏移。
    // 前缀字段布局稳定，pUserData 在 48；后面的 playback 结构随版本变化较大，
    // 所以设备描述单独按原始偏移读取（见 DeviceDescription）。
    private const int OffsetDeviceUserData = 48;

    // ma_device 的字段偏移（miniaudio 0.11.25，offsetof 实测）：
    // sampleRate(12) playback(592) playback.format(1116) playback.channels(1120)
    private const int OffsetDeviceSampleRate = 12;
    private const int OffsetDevicePlaybackFormat = 1116;
    private const int OffsetDevicePlaybackChannels = 1120;

    private readonly PcmRingBuffer _ring;
    private readonly AudioDecoder _decoder;

    private void* _context;
    private void* _device;
    private void* _config;
    private GCHandle _selfHandle;
    private bool _hasHandle;
    private bool _contextInitialized;
    private bool _deviceInitialized;
    private bool _disposed;

    private long _framesPlayed;
    private long _underrunCount;
    private volatile bool _ended;
    private volatile bool _deviceStarted;
    private float _volume = 1f;

    /// <summary>
    /// 测试用：强制设备初始化在分配完上下文 / 配置后失败，用来验证初始化失败的回滚路径。
    /// 0 表示关闭。不参与正常播放。
    /// </summary>
    public static bool SimulateInitFailure { get; set; }

    private AudioPlayer(AudioDecoder decoder, PcmRingBuffer ring)
    {
        _decoder = decoder;
        _ring = ring;
    }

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

    /// <summary>已播出的帧数换算成毫秒。</summary>
    public double PositionMs => Interlocked.Read(ref _framesPlayed) * 1000.0 / SampleRate;

    /// <summary>设备回调里环形缓冲区数据不够、输出静音的次数（排查卡顿 / 断流用）。</summary>
    public long UnderrunCount => Interlocked.Read(ref _underrunCount);

    /// <summary>
    /// 这首的总时长（毫秒）。由解码器初始化时缓存，这里只是转发，
    /// 不会在 UI 线程上调用原生解码器。
    /// </summary>
    public double DurationMs => _decoder.DurationMs;

    /// <summary>设备把已解码的数据全部消费完（或解码失败且剩余数据播完）。</summary>
    public bool Ended => _ended;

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
    /// 打开一个播放设备。nullDevice 为 true 时用空后端，不出声，
    /// 用于没有音频设备的环境（CI、容器）跑端到端验证。
    /// </summary>
    public static AudioPlayer Open(AudioDecoder decoder, PcmRingBuffer ring, bool nullDevice = false)
    {
        var player = new AudioPlayer(decoder, ring);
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

        _contextInitialized = true;

        // 设备回调通过 pUserData 拿到本实例的 GCHandle，不再依赖静态字段。
        // GCHandle 在 Init 失败时也要释放，所以先挂上标记。
        _selfHandle = GCHandle.Alloc(this);
        _hasHandle = true;

        var onData = (void*)(delegate* unmanaged[Cdecl]<void*, void*, void*, uint, void>)&OnDeviceData;
        _config = MiniAudioInterop.CreateDeviceConfig(
            SampleRate, Channels, onData, (void*)GCHandle.ToIntPtr(_selfHandle));

        // 测试钩子：模拟无声卡 / 后端初始化失败，验证回滚不会泄露上下文和句柄。
        if (SimulateInitFailure)
            throw new InvalidOperationException("miniaudio 设备初始化失败（模拟）");

        Check(MiniAudioInterop.DeviceInit(_context, _config, _device));
        _deviceInitialized = true;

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
        // 停设备：不再拉数据。ma_device_stop 同步等待后端线程退出，
        // 返回后保证没有正在执行的回调，调用方才能安全清空缓冲区或定位。
        MiniAudioInterop.DeviceStop(_device);
        _deviceStarted = false;
    }

    /// <summary>
    /// 定位成功后更新播放位置（毫秒）。必须由调用方先把设备停下来再调，
    /// 否则音频线程还在累加帧数，进度会和实际出声对不上。
    /// </summary>
    public void SetPositionFrame(ulong frame)
    {
        Interlocked.Exchange(ref _framesPlayed, (long)frame);
        _ended = false;
    }

    // ------------------------------------------------------------ 音频线程

    /// <summary>
    /// 声卡每 20ms 调一次。这里只允许无锁复制和填静音：
    /// 不分配、不加锁、不等待、不碰网络 / 磁盘 / 解码器原生对象。
    /// </summary>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnDeviceData(void* device, void* output, void* input, uint frameCount)
    {
        var buffer = (float*)output;
        var samples = (int)(frameCount * Channels);

        // 先清零：缓冲区给不满一整块时，剩下的是静音而不是上一轮的残留。
        new Span<float>(buffer, samples).Clear();

        // 通过设备里的 pUserData 找回实例。GCHandle 的生命周期覆盖所有回调：
        // 先 ma_device_uninit（等待回调线程退出）之后才释放。
        var userData = *(void**)((byte*)device + OffsetDeviceUserData);
        if (userData is null)
            return;

        AudioPlayer? player = null;
        try
        {
            player = GCHandle.FromIntPtr((IntPtr)userData).Target as AudioPlayer;
        }
        catch (Exception)
        {
            return;
        }

        // 实例已释放、或者这一帧来自别的设备（旧设备线程的在途回调）都直接输出静音。
        if (player is null || player._disposed || player._device != device)
            return;

        var read = player._ring.Read(new Span<float>(buffer, samples));
        if (read >= Channels)
            Interlocked.Add(ref player._framesPlayed, read / Channels);

        // 缓冲区给不满时剩余部分保持静音；解码还没结束却出现缺口，说明发生了断流，记一笔。
        if (read < samples && !player._decoder.Finished)
            Interlocked.Increment(ref player._underrunCount);

        // 一个采样都没读到，而且解码线程已经结束（正常放完或失败）：
        // 说明缓冲区彻底排空，可以标记播放结束。缓冲不足但解码还在跑时只输出静音，不误判结束。
        if (read == 0 && player._decoder.Finished)
            player._ended = true;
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

        if (_deviceStarted && _device is not null)
        {
            MiniAudioInterop.DeviceStop(_device);
            _deviceStarted = false;
        }

        // 顺序不能反：先停设备并 uninit（等待后端线程与回调退出），
        // 再释放 GCHandle、配置和设备内存，最后释放上下文。
        if (_device is not null)
        {
            if (_deviceInitialized)
            {
                MiniAudioInterop.DeviceUninit(_device);
                _deviceInitialized = false;
            }

            NativeMemory.Free(_device);
            _device = null;
        }

        if (_config is not null)
        {
            NativeMemory.Free(_config);
            _config = null;
        }

        if (_hasHandle)
        {
            try { _selfHandle.Free(); } catch (Exception) { }
            _hasHandle = false;
        }

        if (_context is not null)
        {
            if (_contextInitialized)
            {
                MiniAudioInterop.ContextUninit(_context);
                _contextInitialized = false;
            }

            NativeMemory.Free(_context);
            _context = null;
        }
    }
}
