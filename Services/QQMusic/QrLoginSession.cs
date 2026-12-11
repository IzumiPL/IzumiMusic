namespace IzumiMusic.Services.QQMusic;

/// <summary>扫码渠道。QQ 音乐网页版的登录弹窗就这两种。</summary>
public enum QrProvider
{
    /// <summary>手机 QQ 扫码，走 ptlogin2。</summary>
    Qq,

    /// <summary>微信扫码，走 open.weixin 的 qrconnect。</summary>
    WeChat,
}

/// <summary>
/// 两种扫码共有的形状。有了它，ViewModel 的状态机只写一份，
/// 换渠道时不需要复制轮询循环。
/// </summary>
public interface IQrLoginSession : System.IDisposable
{
    /// <summary>二维码图片原始字节（QQ 是 PNG，微信是 JPEG），交给显示层解码。</summary>
    byte[] Image { get; }

    /// <summary>本地兜底的过期时刻，真正的失效以接口返回为准。</summary>
    System.DateTimeOffset ExpiresAt { get; }

    /// <summary>查一次扫码状态；调用方自己循环。</summary>
    System.Threading.Tasks.Task<QrStatus> PollOnceAsync(
        System.Threading.CancellationToken ct = default);
}
