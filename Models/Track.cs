namespace IzumiMusic.Models;

/// <summary>
/// 一首歌。字段对应 QQ 音乐接口里的取值别名，见 <see cref="QQMusicClient"/> 的解析代码。
/// </summary>
public sealed class Track
{
    public long Id { get; init; }

    /// <summary>歌曲 MID，取播放地址时作为 songmid。</summary>
    public string Mid { get; init; } = "";

    /// <summary>媒体 MID，文件名拼接用；搜索结果是精简的，可能为空，需要详情接口补齐。</summary>
    public string MediaMid { get; set; } = "";

    public string Name { get; init; } = "";

    /// <summary>
    /// 本地文件的绝对路径。在线歌曲这里是空串。
    ///
    /// 有值就说明这首歌不走 QQ 音乐接口：播放地址、歌词、收藏都不适用，
    /// 由 <see cref="IsLocal"/> 统一判断，调用方不去看字段本身。
    /// </summary>
    public string LocalPath { get; init; } = "";

    public bool IsLocal => LocalPath.Length > 0;

    /// <summary>
    /// 一首歌的稳定标识。在线歌用 mid，本地歌用路径——
    /// 「正在播放的是哪一行」全靠它比对，本地歌没有 mid，不能拿空串去比。
    /// </summary>
    public string Key => Mid.Length > 0 ? Mid : LocalPath;

    public string ArtistName { get; init; } = "";

    public string AlbumName { get; init; } = "";

    /// <summary>专辑 MID。封面地址由它拼出来，<c>T002R300x300M000{mid}.jpg</c>。</summary>
    public string AlbumMid { get; init; } = "";

    /// <summary>
    /// 专辑封面地址（300×300）。拿不到 AlbumMid 时为空串，
    /// 界面此时退回「渐变色块 + 音符」的占位图，不会显示破图。
    /// </summary>
    public string CoverUrl => CoverUrlOf(300);

    /// <summary>
    /// 指定边长的封面地址。CDN 按 URL 里的尺寸现裁，所以大图只要换个数字，
    /// 不必另发请求——首页卡片放大到 140+ 还糊，就是因为一直取的 300 源图。
    /// </summary>
    public string CoverUrlOf(int size) => AlbumMid.Length == 0
        ? ""
        : $"https://y.gtimg.cn/music/photo_new/T002R{size}x{size}M000{AlbumMid}.jpg";

    /// <summary>时长，毫秒。</summary>
    public long DurationMs { get; init; }

    public long Size128 { get; init; }

    /// <summary>320k mp3 的文件大小，登录后才拿得到。</summary>
    public long Size320 { get; init; }

    /// <summary>无损 flac 的文件大小，登录后才拿得到。</summary>
    public long SizeFlac { get; init; }

    /// <summary>
    /// 付款标记：0 表示免费可播，1 表示需要绿钻。
    /// 匿名请求付费歌曲时接口仍返回 200，但 purl 为空、result=104003，
    /// 所以必须在界面上提前区分，否则用户点了没反应。
    /// </summary>
    public int PayPlay { get; init; }

    public bool IsFree => PayPlay == 0;

    public override string ToString() => $"{Name} - {ArtistName}";
}
