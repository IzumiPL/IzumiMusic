using System;
using System.Diagnostics;
using System.Net.Http;
using System.Linq;
using System.Threading.Tasks;
using Hexa.NET.MiniAudio;
using Lunote.Models;
using Lunote.Services.Audio;
using Lunote.Services.QQMusic;

namespace Lunote.Cli;

/// <summary>
/// 无界面的端到端自检：搜索 → 取播放地址 → 边下边播解码。
/// 用空后端跑，所以没有声卡的环境（CI、容器）也能验证整条链路。
/// </summary>
public static class SelfTest
{
    public static async Task<int> RunAsync(string query)
    {
        // C 侧：MA_SUCCESS=0, MA_AT_END=-17。绑定的枚举值必须一致，否则判断会走错分支。
        Console.WriteLine($"[diag] Success={(int)MaResult.Success} AtEnd={(int)MaResult.AtEnd} "
                          + $"Error={(int)MaResult.Error} InvalidOperation={(int)MaResult.InvalidOperation}");

        QQMusicClient.RestoreAccount();
        Console.WriteLine(QQMusicClient.IsLoggedIn
            ? $"[账号] QQ {QQMusicClient.Account!.Uin}（{QQMusicClient.Account.MembershipText}）"
            : "[账号] 匿名（只测免费曲）");

        // 用 IZUMI_DROP=字节数 来模拟断流，验证 Range 续传。
        if (long.TryParse(Environment.GetEnvironmentVariable("IZUMI_DROP"), out var drop) && drop > 0)
        {
            DiskAudioSource.SimulateDropAfter = drop;
            Console.WriteLine($"[diag] 将在收到 {drop / 1024} KiB 时模拟连接断开");
        }

        Console.WriteLine($"[1/3] 搜索「{query}」…");
        var sw = Stopwatch.StartNew();
        var tracks = await QQMusicClient.SearchSongsAsync(query);
        sw.Stop();
        Console.WriteLine($"      返回 {tracks.Count} 条，用时 {sw.ElapsedMilliseconds} ms");

        if (tracks.Count == 0)
        {
            Console.WriteLine("      没有结果，接口可能被限流。");
            return 1;
        }

        foreach (var t in tracks)
        {
            Console.WriteLine($"      - [{(t.IsFree ? "免费" : "会员")}] {t.Name} | {t.ArtistName} | {t.AlbumName} | {t.DurationMs / 1000}s | mid={t.Mid}");
        }

        // 匿名状态只有免费曲能取到地址（付费曲一律空 purl）；
        // 登录后反过来，先挑会员曲，这样自检能真正走到账号那条分支。
        var ordered = QQMusicClient.IsLoggedIn
            ? tracks.OrderBy(t => t.IsFree)
            : tracks.OrderByDescending(t => t.IsFree);

        foreach (var track in ordered)
        {
            Console.WriteLine($"[2/3] 取播放地址：{track.Name}");
            QQMusicClient.StreamInfo? stream;
            try
            {
                stream = await QQMusicClient.GetStreamAsync(track);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"      失败：{ex.Message}");
                continue;
            }

            if (stream is null)
            {
                Console.WriteLine("      无权限（VIP / 版权 / 地区），换下一首");
                continue;
            }

            // URL 里带有时效签名，日志里只留路径，避免把凭据写出去。
            var uri = new Uri(stream.Url);
            Console.WriteLine($"      {uri.Host}{uri.AbsolutePath}");

            Console.WriteLine("[3/3] 边下边播解码 2 秒（空后端，不出声）…");
            var decoded = await ProbeAsync(stream.Url);
            if (!decoded.Ok)
            {
                Console.WriteLine($"      失败：{decoded.Reason}");
                continue;
            }

            var total = decoded.TotalBytes is { } t ? $"{t / 1024} KiB" : "未知";
            Console.WriteLine($"      总长 {total}，收到 {decoded.ReceivedBytes / 1024} KiB，解码 {decoded.Frames} 帧，"
                              + $"播放位置 {decoded.PositionMs:F0} ms");

            // 续传能力放到最后探：同一个签名 URL 再请求一次，
            // 可能会把主流程要用的连接挤掉，所以不能提前跑。
            Console.WriteLine($"      {await DescribeAsync(stream.Url)}");
            Console.WriteLine("      通过。");
            return 0;
        }

        Console.WriteLine("所有候选都拿不到可播放的地址。");
        return 2;
    }

    private readonly record struct ProbeResult(
        bool Ok, string Reason, long ReceivedBytes, long? TotalBytes, long Frames, double PositionMs);

    private static readonly HttpClient ProbeHttp = new(new SocketsHttpHandler { UseProxy = false })
    {
        Timeout = TimeSpan.FromSeconds(15),
    };

    /// <summary>
    /// 看看这条流支不支持 Range 续传——断流后能不能接上全看这个。
    /// </summary>
    private static async Task<string> DescribeAsync(string url)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("User-Agent", "QQMusic 14090008(android 10)");
            req.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(1000, null);

            using var res = await ProbeHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead);
            var partial = res.StatusCode == System.Net.HttpStatusCode.PartialContent;
            var len = res.Content.Headers.ContentLength;
            return $"HTTP {(int)res.StatusCode}，Range {(partial ? "支持" : "不支持")}，"
                   + $"Content-Length {(len is null ? "未声明" : $"{len / 1024} KiB")}";
        }
        catch (Exception ex)
        {
            return $"探测失败：{ex.Message}";
        }
    }

    private static async Task<ProbeResult> ProbeAsync(string url)
    {
        DiskAudioSource? source = null;
        AudioDecoder? decoder = null;
        AudioPlayer? player = null;

        try
        {
            source = new DiskAudioSource(url);
            var pump = source.Start();

            var config = AudioBufferConfig.Default;
            var ring = new PcmRingBuffer(config.CapacitySamples);
            decoder = new AudioDecoder(source, ring, config);
            decoder.Start();

            // 先等解码器初始化（拿到格式 / 时长）和一小段预缓冲，模拟真实启动流程。
            try
            {
                await decoder.WaitReadyAsync(TimeSpan.FromSeconds(10));
            }
            catch (TimeoutException)
            {
                return new ProbeResult(false, $"初始化超时：{source.Error ?? "未收到数据"}",
                    source.DownloadedBytes, source.Length, 0, 0);
            }

            if (decoder.Failed)
                return new ProbeResult(false, $"解码失败：{decoder.Error ?? source.Error}",
                    source.DownloadedBytes, source.Length, 0, 0);

            if (!await decoder.WaitBufferedAsync(config.LowWaterSamples, TimeSpan.FromSeconds(10)))
                return new ProbeResult(false, $"下载失败：{source.Error ?? "预缓冲超时"}",
                    source.DownloadedBytes, source.Length, 0, 0);

            if (decoder.Failed)
                return new ProbeResult(false, $"解码失败：{decoder.Error ?? source.Error}",
                    source.DownloadedBytes, source.Length, 0, 0);

            Console.WriteLine($"      缓冲头 {source.Sniff}，总长 {source.Length}，已收 {source.DownloadedBytes}");

            player = AudioPlayer.Open(decoder, ring, nullDevice: true);
            player.Play();

            var clock = Stopwatch.StartNew();
            while (clock.Elapsed < TimeSpan.FromSeconds(6))
            {
                await Task.Delay(100);
                if (player.PositionMs >= 2000)
                    break;
                if (source.Error is { } err)
                    return new ProbeResult(false, err, source.DownloadedBytes, source.Length, 0, player.PositionMs);
                if (pump.IsCompleted && player.Ended && player.PositionMs < 200)
                    return new ProbeResult(false, "解码器没有推进，可能格式不支持",
                        source.DownloadedBytes, source.Length, 0, player.PositionMs);
            }

            var position = player.PositionMs;
            if (position < 500)
                return new ProbeResult(false, $"只解出 {position:F0} ms",
                    source.DownloadedBytes, source.Length, 0, position);

            // 顺便看一眼下载层有没有报错（断流会在这里暴露）。
            await Task.WhenAny(pump, Task.Delay(TimeSpan.FromSeconds(3)));
            Console.WriteLine($"      [下载] 总长 {source.Length?.ToString() ?? "?"}，"
                              + $"实收 {source.DownloadedBytes}，错误 {source.Error ?? "无"}，"
                              + $"{(source.Ended ? "已结束" : "进行中")}");

            return new ProbeResult(true, "", source.DownloadedBytes, source.Length,
                (long)(position * 48), position);
        }
        finally
        {
            player?.Dispose();
            if (decoder is not null)
                await decoder.DisposeAsync();
            if (source is not null)
                await source.DisposeAsync();
        }
    }
}
