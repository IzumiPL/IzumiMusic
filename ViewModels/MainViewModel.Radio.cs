using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using IzumiMusic.Models;
using IzumiMusic.Services.QQMusic;

namespace IzumiMusic.ViewModels;

/// <summary>
/// 电台：无限续播，一次只补一小批。
///
/// 种子只取「按账号推荐」的推荐流（<c>get_recommend_feed</c>），不掺每日推荐——
/// 日推是固定那 30 首，先从它开始放，听起来就是「点了电台却在放每日 30 首」。
///
/// 不预取一大串：开台只取 <see cref="RadioBatchSize"/> 首，队列快见底了再取下一批。
/// 一次取几十首有两个毛病——首屏要多等两三次网络，用户点「换一批」时又白拉一堆用不上的歌。
///
/// 「无限」要靠三层兜底，缺一层就会停在某一首上：
/// <list type="number">
/// <item>推荐流往后翻页；</item>
/// <item>翻到底（接口只有三页有歌）就把去重表清空、回到第一页重新筛；</item>
/// <item>接口整页给空或网络失败，退到热歌 / 飙升凑一批。</item>
/// </list>
/// 补货失败也**不关电台**——一关就再也不会自己响，用户只能干看着。
/// </summary>
public partial class MainViewModel
{
    /// <summary>一次往队列里补几首。太少会一直走网络，太多首屏要等。</summary>
    private const int RadioBatchSize = 10;

    /// <summary>已经进过队列的歌，续播时按 mid 去重，防止来回打转。</summary>
    private readonly HashSet<string> _radioSeen = new(StringComparer.Ordinal);

    /// <summary>
    /// 取到但还没进队列的歌。
    /// 推荐流一页给的是二十几首，按批放出去，剩下的留在这儿等下一批，
    /// 不然「一次补 10 首」就成了空话——补货一次等于把整页塞进去。
    /// </summary>
    private readonly List<Track> _radioBuffer = [];

    /// <summary>补货串行化：自动续播和手动点「下一首」可能同时想补。</summary>
    private readonly SemaphoreSlim _radioGate = new(1, 1);

    /// <summary>下一次续播要拉推荐流的第几页。</summary>
    private int _radioPage;

    /// <summary>电台模式开着的时候，播到队尾会自动续，而不是回绕到第一首。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RadioTip))]
    public partial bool IsRadioMode { get; set; }

    public string RadioTip => IsRadioMode ? "无限电台" : "";

    partial void OnIsRadioModeChanged(bool value) => PublishPlayback();

    /// <summary>从电台页「开始收听」：取第一批 10 首直接开播。</summary>
    public async Task StartRadioAsync()
    {
        _radioSeen.Clear();
        _radioBuffer.Clear();
        _radioPage = 0;

        Say("正在按你的口味排歌…");

        var batch = await TakeRadioBatchAsync(RadioBatchSize);

        // 推荐流要靠账号画像，未登录 / 新号常常是空的：热歌兜底，别让电台开不起来。
        if (batch.Count == 0)
        {
            _radioBuffer.AddRange(await FetchFallbackAsync());
            TakeFromBuffer(batch, RadioBatchSize);
        }

        if (batch.Count == 0)
        {
            IsRadioMode = false;
            SayWarn("没拿到推荐，换个时间再试");
            return;
        }

        var rows = batch.Select((t, i) => NewRow(t, i + 1)).ToList();

        // 会员曲在匿名 / 非会员下拿不到 purl，起播会直接卡在「需要绿钻」上；
        // 但会员自己是有权限的，无条件跳过它就成了「点了电台却在放第二首」。
        // 所以只在确实没权限时把会员曲挪到队尾——队列第一行永远是正在放的那首，
        // _queueIndex 也就始终指得到它（否则点「下一首」会原地重播第二首）。
        if (!IsVip && rows.Exists(r => r.NeedsVip))
        {
            rows = [.. rows.Where(r => !r.NeedsVip), .. rows.Where(r => r.NeedsVip)];

            // 重排之后序号要跟着重编，列表上的「#」才不会跳号。
            for (var i = 0; i < rows.Count; i++)
                rows[i].Index = i + 1;
        }

        _queue.Clear();
        _queue.AddRange(rows);
        _queueIndex = 0;
        SyncQueueView();

        IsRadioMode = true;
        Say($"电台已开：先放这 {rows.Count} 首，听完自动续");

        await PlayCoreAsync(rows[0], rebuildQueue: false);
    }

    /// <summary>手动挑了歌就不再是电台了，否则列表播完还会莫名其妙冒出别的歌。</summary>
    private void LeaveRadio()
    {
        if (!IsRadioMode)
            return;

        IsRadioMode = false;
        _radioSeen.Clear();
        _radioBuffer.Clear();
    }

    private TrackRow NewRow(Track track, int index) =>
        new(index, track) { IsLiked = IsLiked(track.Mid) };

    /// <summary>
    /// 凑一批新的：先吃缓冲，不够再翻页，一页吃完还没凑够就继续翻。
    ///
    /// 返回的可能是空列表（接口真的给不出东西），调用方再决定要不要退到热歌。
    /// 不会为了凑满 10 首无限翻页——最多八轮，翻到底就回第一页重筛。
    /// </summary>
    private async Task<List<Track>> TakeRadioBatchAsync(int want)
    {
        var batch = new List<Track>();

        for (var attempt = 0; attempt < 8 && batch.Count < want; attempt++)
        {
            TakeFromBuffer(batch, want);
            if (batch.Count >= want)
                break;

            var page = await FetchRadioBatchAsync();
            if (page is null)
            {
                // 网络失败：光标没动，下一轮还是这一页，别把它当成「翻到底了」。
                await Task.Delay(300);
                continue;
            }

            if (page.Count == 0)
            {
                // 这一页确实没有歌：信息流翻到底了，清掉去重表回第一页重筛。
                ResetRadioCursor();
                continue;
            }

            _radioBuffer.AddRange(page);
        }

        TakeFromBuffer(batch, want);
        return batch;
    }

    /// <summary>从缓冲里取到 <paramref name="batch"/> 里，最多取到 <paramref name="want"/> 首。</summary>
    private void TakeFromBuffer(List<Track> batch, int want)
    {
        while (_radioBuffer.Count > 0 && batch.Count < want)
        {
            var track = _radioBuffer[0];
            _radioBuffer.RemoveAt(0);

            if (track.Mid.Length > 0 && _radioSeen.Add(track.Mid))
                batch.Add(track);
        }
    }

    /// <summary>
    /// 拉一页推荐流的歌。
    /// 返回 null 表示这次请求失败——和「这一页确实没有歌」是两回事，
    /// 前者要重试同一页（所以光标不动），后者才该把光标拨回第一页。
    /// </summary>
    private async Task<List<Track>?> FetchRadioBatchAsync()
    {
        var page = _radioPage;
        try
        {
            var sections = await QQMusicClient.GetRecommendSectionsAsync(page);
            _radioPage = page + 1;
            return sections.SelectMany(s => s.Tracks).ToList();
        }
        catch (Exception ex) when (ex is QQMusicException or HttpRequestException or System.Text.Json.JsonException)
        {
            return null;
        }
    }

    /// <summary>热歌 + 飙升混一批。推荐流给不出东西时的最后一手，保证电台还有歌可放。</summary>
    private async Task<List<Track>> FetchFallbackAsync()
    {
        try
        {
            return [.. await QQMusicClient.GetForYouAsync()];
        }
        catch (Exception ex) when (ex is QQMusicException or HttpRequestException or System.Text.Json.JsonException)
        {
            return [];
        }
    }

    /// <summary>
    /// 往队尾补一小批，返回新加了几首。
    ///
    /// 三层兜底依次试：下一页 → 回第一页重筛 → 热歌，都收在 <see cref="TakeRadioBatchAsync"/> 里。
    /// </summary>
    private async Task<int> ExtendRadioAsync()
    {
        await _radioGate.WaitAsync();
        try
        {
            var batch = await TakeRadioBatchAsync(RadioBatchSize);

            // 推荐流彻底给不出东西（新号没画像 / 接口抽风）：退到热歌，别让电台停在这儿。
            if (batch.Count == 0)
            {
                _radioBuffer.AddRange(await FetchFallbackAsync());
                TakeFromBuffer(batch, RadioBatchSize);
            }

            var added = Append(batch);

            // 自动续播是后台自己发生的事，别弹条打断视线（状态里记一笔给自检看）。
            if (added > 0)
                SetStatus($"电台续了 {added} 首");

            return added;
        }
        finally
        {
            _radioGate.Release();
        }
    }

    /// <summary>
    /// 回到信息流第一页重筛。
    /// 只记住最近 8 首别重复，其余放行——推荐流一共就三页有歌，
    /// 不放行的话第二次翻到底就再也补不出东西了。
    /// </summary>
    private void ResetRadioCursor()
    {
        _radioSeen.Clear();
        foreach (var row in _queue.TakeLast(8))
            _radioSeen.Add(row.Track.Mid);

        _radioPage = 0;
    }

    /// <summary>
    /// 把一批歌接到队尾，返回加了几首。
    ///
    /// 去重不在这里做：<see cref="TakeFromBuffer"/> 取的时候已经按 mid 记过账了，
    /// 这里再判一次会把刚取的这一批整批当成熟歌扔掉。
    ///
    /// 只往 <see cref="QueueItems"/> 尾部 Add，不整份重建：抽屉里的列表是虚拟化的，
    /// Reset 一下视口就跳回顶部，电台每补一批正在翻抽屉的人就被弹回去一次。
    /// </summary>
    private int Append(IEnumerable<Track> tracks)
    {
        var added = 0;
        foreach (var track in tracks)
        {
            var row = NewRow(track, _queue.Count + 1);
            _queue.Add(row);
            QueueItems.Add(row);
            added++;
        }

        if (added > 0)
        {
            OnPropertyChanged(nameof(HasQueue));
            OnPropertyChanged(nameof(QueuePositionText));
        }

        return added;
    }

    /// <summary>队尾快到了：补一批，接着放下一首。</summary>
    private async Task ContinueRadioAsync()
    {
        await ExtendRadioAsync();

        var next = _queueIndex + 1;
        if (next < _queue.Count)
        {
            _queueIndex = next;
            await PlayCoreAsync(_queue[next], rebuildQueue: false);
            return;
        }

        // 一次补不到就把电台关掉是不对的：关掉之后它再也不会自己响，
        // 用户看到的就是「电台放完这一批就没了」。留个状态，过几秒再试一次。
        SetStatus("电台正在找下一首…");
        await Task.Delay(TimeSpan.FromSeconds(6));

        if (!IsRadioMode)
            return;

        await ExtendRadioAsync();
        next = _queueIndex + 1;
        if (next < _queue.Count)
        {
            _queueIndex = next;
            await PlayCoreAsync(_queue[next], rebuildQueue: false);
            return;
        }

        // 电台还开着，只是这一轮没接上：下次点「下一首」或再播完一首还会继续试。
        SayWarn("网络好像不太顺，电台暂时接不上，稍后点「下一首」继续");
    }

    /// <summary>手动点「下一首」时队列见底：现补一批，补到就从新歌接着放。</summary>
    public async Task<bool> ExtendRadioForNextAsync()
    {
        if (!IsRadioMode)
            return false;

        await ExtendRadioAsync();
        if (_queueIndex + 1 >= _queue.Count)
            return false;

        _queueIndex++;
        await PlayCoreAsync(_queue[_queueIndex], rebuildQueue: false);
        return true;
    }
}
