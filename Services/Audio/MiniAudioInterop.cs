using System.Runtime.InteropServices;
using Hexa.NET.MiniAudio;

namespace IzumiMusic.Services.Audio;

/// <summary>
/// 直连 libminiaudio 的最小互操作层。
///
/// 为什么不用 Hexa.NET.MiniAudio 的托管封装（1.0.1）：
/// <list type="bullet">
/// <item><c>ma_device_config</c> 里的 playback / capture 匿名结构体被生成为
/// <c>Explicit</c> 联合（整个 playback 只有 40 字节，而 C 侧是顺序布局、1500 字节上下），
/// 于是「设置采样率、声道」写到了错误的偏移，<c>ma_device_init</c> 拿到的是垃圾配置；</item>
/// <item>它把 <c>ma_decoder_config</c> 生成为 144 字节，小于 C 侧，同样会写穿。</item>
/// </list>
///
/// 所以这里按 miniaudio 头文件自己声明函数与偏移量。策略是：
/// <list type="bullet">
/// <item>结构体一律当作不透明缓冲区，按 C 侧大小给足并清零——绝不读取托管端假定的字段；</item>
/// <item>只往配置里写几个偏移确定的标量字段（前缀部分与 C 头文件一一对应）；</item>
/// <item>回调通过静态字段找回托管实例，不依赖 <c>device-&gt;pUserData</c> 的偏移。</item>
/// </list>
///
/// 踩过的两个坑，记在这里免得重复：
/// <list type="number">
/// <item><c>ma_decoder_init</c> 的 <c>onSeek</c> <b>不能为 null</b>，
/// 内部会直接调用它，传空指针就是 SIGSEGV；网络流不可回退，
/// 但初始化阶段的 seek 都是「回到 0」，照返回成功即可。</item>
/// <item>本版本是 5 个参数（没有 <c>onTell</c>），照着 6 个参数声明会写坏堆。</item>
/// </list>
/// </summary>
internal static unsafe class MiniAudioInterop
{
    private const string Lib = "miniaudio";

    // ---- ma_device_config 的字段偏移 ----
    // 用 C 的 offsetof 对着 miniaudio.h 量出来的（0.11.25）：
    //   sizeof(ma_device_config) = 296
    //   deviceType(0) sampleRate(4) periodSizeInMilliseconds(12)
    //   dataCallback(32) pUserData(56) resampling(64..111) playback(112..)
    //   playback = pDeviceID(8) + format(4) + channels(4) + ...
    //
    // 注意：老版本 miniaudio 的 playback 里还内嵌了 deviceID[256] 和 name[256]，
    // 那时 format 在 636；新版把这两个字段移走了，format 提前到 120。
    // 按旧偏移写会"成功"落到 296 之后的零区——不报错，但格式设置完全失效，
    // 设备只好用 native 格式（多半是 s16），而解码器输出的是 float32，
    // 结果就是刺耳的电声。这一处踩过，别再凭印象算。
    private const int OffsetDeviceType = 0;
    private const int OffsetSampleRate = 4;
    private const int OffsetPeriodMs = 12;
    private const int OffsetOnData = 32;
    private const int OffsetUserData = 56;
    private const int OffsetPlaybackFormat = 120;
    private const int OffsetPlaybackChannels = 124;

    /// <summary>C 侧结构体都比下面这些上限小；给足即可，全部清零后交给原生填。</summary>
    public const int ConfigSize = 1024;
    public const int ContextSize = 2048;
    public const int DeviceSize = 16384;
    public const int DecoderSize = 4096;
    public const int DecoderConfigSize = 512;

    // ---- 上下文 ----

    [DllImport(Lib, EntryPoint = "ma_context_init", CallingConvention = CallingConvention.Cdecl)]
    public static extern MaResult ContextInit(void* backends, uint backendCount, void* config, void* context);

    [DllImport(Lib, EntryPoint = "ma_context_uninit", CallingConvention = CallingConvention.Cdecl)]
    public static extern void ContextUninit(void* context);

    // ---- 设备 ----

    [DllImport(Lib, EntryPoint = "ma_device_init", CallingConvention = CallingConvention.Cdecl)]
    public static extern MaResult DeviceInit(void* context, void* config, void* device);

    [DllImport(Lib, EntryPoint = "ma_device_start", CallingConvention = CallingConvention.Cdecl)]
    public static extern MaResult DeviceStart(void* device);

    [DllImport(Lib, EntryPoint = "ma_device_stop", CallingConvention = CallingConvention.Cdecl)]
    public static extern MaResult DeviceStop(void* device);

    [DllImport(Lib, EntryPoint = "ma_device_uninit", CallingConvention = CallingConvention.Cdecl)]
    public static extern void DeviceUninit(void* device);

    [DllImport(Lib, EntryPoint = "ma_device_set_master_volume", CallingConvention = CallingConvention.Cdecl)]
    public static extern MaResult DeviceSetMasterVolume(void* device, float volume);

    // ---- 解码器 ----

    /// <summary>
    /// <c>ma_result ma_decoder_init(ma_read_proc onRead, ma_seek_proc onSeek,
    /// void* pUserData, const ma_decoder_config* pConfig, ma_decoder* pDecoder)</c>
    ///
    /// <paramref name="onSeek"/> 必须给一个真实函数，传 null 会当场崩溃。
    /// </summary>
    [DllImport(Lib, EntryPoint = "ma_decoder_init", CallingConvention = CallingConvention.Cdecl)]
    public static extern MaResult DecoderInit(
        void* onRead, void* onSeek, void* userData, void* config, void* decoder);

    [DllImport(Lib, EntryPoint = "ma_decoder_uninit", CallingConvention = CallingConvention.Cdecl)]
    public static extern void DecoderUninit(void* decoder);

    [DllImport(Lib, EntryPoint = "ma_decoder_read_pcm_frames", CallingConvention = CallingConvention.Cdecl)]
    public static extern MaResult DecoderReadPcmFrames(void* decoder, void* framesOut, ulong frameCount, ulong* framesRead);

    /// <summary>
    /// <c>ma_result ma_decoder_seek_to_pcm_frame(ma_decoder* pDecoder, ma_uint64 frameIndex)</c>
    ///
    /// 帧号按输出格式算（48k / 双声道）。后端会把它换算成源字节偏移，
    /// 再回调我们注册的 onSeek——所以 <see cref="StreamBuffer.TrySeekTo"/> 必须能跳过去。
    /// </summary>
    [DllImport(Lib, EntryPoint = "ma_decoder_seek_to_pcm_frame", CallingConvention = CallingConvention.Cdecl)]
    public static extern MaResult DecoderSeekToPcmFrame(void* decoder, ulong frameIndex);

    /// <summary>
    /// <c>ma_result ma_decoder_get_length_in_pcm_frames(ma_decoder* pDecoder, ma_uint64* pLength)</c>
    ///
    /// 本地文件能直接算出来；边下边播的流往往拿不到（后端不知道总长度），返回 0。
    /// </summary>
    [DllImport(Lib, EntryPoint = "ma_decoder_get_length_in_pcm_frames", CallingConvention = CallingConvention.Cdecl)]
    public static extern MaResult DecoderGetLengthInPcmFrames(void* decoder, ulong* length);

    // ---- 配置构造 ----

    /// <summary>
    /// 造一份 ma_device_config。零值在 miniaudio 里就表示「自动」，
    /// 所以只需要显式写明播放类型、采样率、回调，以及 playback 的格式与声道。
    /// </summary>
    public static void* CreateDeviceConfig(int sampleRate, int channels, void* onData, void* userData)
    {
        var config = NativeMemory.AllocZeroed(ConfigSize);
        *(int*)((byte*)config + OffsetDeviceType) = (int)MaDeviceType.Playback;
        *(int*)((byte*)config + OffsetSampleRate) = sampleRate;
        *(int*)((byte*)config + OffsetPeriodMs) = 20; // 20ms 一个周期：延迟与抗断续的折中
        *(nint*)((byte*)config + OffsetOnData) = (nint)onData;
        *(nint*)((byte*)config + OffsetUserData) = (nint)userData;
        *(int*)((byte*)config + OffsetPlaybackFormat) = (int)MaFormat.F32;
        *(int*)((byte*)config + OffsetPlaybackChannels) = channels;
        return config;
    }

    /// <summary>
    /// 造一份 ma_decoder_config：输出固定成 float32 / 双声道 / 48kHz。
    ///
    /// 同样不用托管结构体：它只有 144 字节，而 C 侧更大，
    /// <c>ma_decoder_init</c> 会写到结构体之外，直接破坏原生堆。
    /// 前三个字段之后全部留零 —— 零在 miniaudio 里就是默认值
    ///（编码格式自动识别、无抖动、默认分配器）。
    /// </summary>
    public static void* CreateDecoderConfig(int sampleRate, int channels)
    {
        var config = NativeMemory.AllocZeroed(DecoderConfigSize);
        *(int*)(byte*)config = (int)MaFormat.F32;
        *(uint*)((byte*)config + 4) = (uint)channels;
        *(uint*)((byte*)config + 8) = (uint)sampleRate;
        return config;
    }
}
