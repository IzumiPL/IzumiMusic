using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using IzumiMusic.Models;

namespace IzumiMusic.Services;

/// <summary>
/// 上次退出时的播放现场：队列、播到第几首、播到哪儿。
///
/// 单独存 <c>playback.json</c>，不塞进 <c>settings.json</c>：
/// 它每次退出都会变一次，混在偏好设置里只会让配置全是噪音；队列可能有几百首，
/// 设置页读偏好时也没必要顺带把它整份反序列化。
///
/// 只恢复「现场」，不替用户按下播放——启动就出声太吵，也白白打一次取流接口。
/// 恢复出来的歌摆在播放条上、进度停在原处，点一下播放键就从那儿接着放。
/// </summary>
public sealed class PlaybackMemory
{
    /// <summary>隔了这么久就不接上了：半个月前的「刚才听到哪儿」没有意义。</summary>
    private static readonly TimeSpan MaxAge = TimeSpan.FromDays(7);

    /// <summary>队列最多记这么多首，防止一张几千首的歌单把配置文件撑大。</summary>
    public const int MaxQueue = 500;

    public static string Path { get; } = System.IO.Path.Combine(
        System.IO.Path.GetDirectoryName(AppSettings.Path)!,
        "playback.json");

    public List<PlaybackTrack> Queue { get; set; } = [];

    /// <summary>播的是队列里第几首（越界时按 0 处理）。</summary>
    public int Index { get; set; }

    /// <summary>这一首播到的位置，毫秒。</summary>
    public double PositionMs { get; set; }

    /// <summary>保存时刻。太久以前的现场不再恢复。</summary>
    public DateTime SavedAt { get; set; }

    public static PlaybackMemory? Load()
    {
        try
        {
            if (!File.Exists(Path))
                return null;

            var memory = JsonSerializer.Deserialize(File.ReadAllText(Path), PlaybackJsonContext.Default.PlaybackMemory);
            if (memory is null || memory.Queue.Count == 0)
                return null;

            if (memory.SavedAt != default && DateTime.Now - memory.SavedAt > MaxAge)
                return null;

            return memory;
        }
        catch (Exception)
        {
            // 文件写坏 / 手改出语法错：当作没有现场，别让程序起不来。
            return null;
        }
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
            SavedAt = DateTime.Now;
            File.WriteAllText(Path, JsonSerializer.Serialize(this, PlaybackJsonContext.Default.PlaybackMemory));
        }
        catch (Exception)
        {
            // 存不下去只影响下次能不能接上，不该影响退出。
        }
    }

    /// <summary>队列里只留得下这么多：从正在播的那首往后数，前面的截掉。</summary>
    public static PlaybackMemory Capture(IReadOnlyList<TrackRow> queue, int index, double positionMs)
    {
        var memory = new PlaybackMemory();
        if (queue.Count == 0)
            return memory;

        // 从当前这一首往前留一点上下文，超出上限时优先保住「正在播的」和它后面的。
        var start = Math.Max(0, Math.Min(index, queue.Count - 1) - MaxQueue / 2);
        var end = Math.Min(queue.Count, start + MaxQueue);
        start = Math.Max(0, end - MaxQueue);

        for (var i = start; i < end; i++)
            memory.Queue.Add(PlaybackTrack.FromTrack(queue[i].Track));

        memory.Index = Math.Clamp(index - start, 0, memory.Queue.Count - 1);
        memory.PositionMs = Math.Max(0, positionMs);
        return memory;
    }
}

/// <summary>
/// 队列里一首歌的可存版本。
///
/// 不直接序列化 <see cref="Track"/>：它带着一堆算出来的属性（封面地址、IsLocal、Key），
/// 存进去是冗余，读回来又没有 setter；这里只留「重放这首需要的字段」。
/// </summary>
public sealed class PlaybackTrack
{
    public long Id { get; set; }

    public string Mid { get; set; } = "";

    public string MediaMid { get; set; } = "";

    public string Name { get; set; } = "";

    public string ArtistName { get; set; } = "";

    public string AlbumName { get; set; } = "";

    public string AlbumMid { get; set; } = "";

    public long DurationMs { get; set; }

    public int PayPlay { get; set; }

    public long Size128 { get; set; }

    public long Size320 { get; set; }

    public long SizeFlac { get; set; }

    /// <summary>本地文件的绝对路径；在线歌曲为空串。</summary>
    public string LocalPath { get; set; } = "";

    public static PlaybackTrack FromTrack(Track track) => new()
    {
        Id = track.Id,
        Mid = track.Mid,
        MediaMid = track.MediaMid,
        Name = track.Name,
        ArtistName = track.ArtistName,
        AlbumName = track.AlbumName,
        AlbumMid = track.AlbumMid,
        DurationMs = track.DurationMs,
        PayPlay = track.PayPlay,
        Size128 = track.Size128,
        Size320 = track.Size320,
        SizeFlac = track.SizeFlac,
        LocalPath = track.LocalPath,
    };

    /// <summary>
    /// 还原成 <see cref="Track"/>。本地文件先看一眼还在不在——
    /// 移动硬盘没插的时候恢复它，点了播放只会报「打不开」。
    /// </summary>
    public Track? ToTrack()
    {
        if (LocalPath.Length > 0 && !File.Exists(LocalPath))
            return null;

        return new Track
        {
            Id = Id,
            Mid = Mid,
            MediaMid = MediaMid,
            Name = Name,
            ArtistName = ArtistName,
            AlbumName = AlbumName,
            AlbumMid = AlbumMid,
            DurationMs = DurationMs,
            PayPlay = PayPlay,
            Size128 = Size128,
            Size320 = Size320,
            SizeFlac = SizeFlac,
            LocalPath = LocalPath,
        };
    }
}
