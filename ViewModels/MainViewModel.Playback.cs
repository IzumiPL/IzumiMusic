using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using InputSharpHook;
using IzumiUI.Icons;
using Lunote.Messaging;
using Lunote.Models;
using Lunote.Services;
using Lunote.Services.Audio;
using Lunote.Services.QQMusic;
using Lunote.Services.Runtime;
using SharpHook.Data;

namespace Lunote.ViewModels;

/// <summary>播放顺序。</summary>
public enum RepeatMode
{
    /// <summary>播完最后一首就停。</summary>
    Off,

    /// <summary>列表循环。</summary>
    All,

    /// <summary>单曲循环。</summary>
    One,
}

/// <summary>播放、进度、队列。</summary>
public partial class MainViewModel
{
    private PlaybackSession? _session;

    /// <summary>播放请求的代号。每次播放/停止都自增，用来作废迟到的请求。</summary>
    private int _playGeneration;

    /// <summary>
    /// 播放队列快照。点播放时把当前页面列表拷一份，
    /// 之后切页、搜索都不会影响正在听的这一串——和网易云的行为一致。
    /// </summary>
    private readonly List<TrackRow> _queue = [];

    private int _queueIndex = -1;

    /// <summary>
    /// 右键「下一首播放」点名的那一首。顺序播放时它本来就在当前曲目后面，
    /// 只有随机播放会无视位置乱挑，所以单独记一份让 PickIndex 优先交出来；
    /// 真正切歌或用户自己点了别的歌就作废。
    /// </summary>
    private TrackRow? _playNextRow;

    private double _durationMs;

    /// <summary>
    /// 上次退出时停在这一首、这个位置。开播那一刻用一次就清空——
    /// 只对「接着上次听」的那一首有效，用户自己点了别的歌就不该再跳。
    /// </summary>
    private string _resumeKey = "";

    private double _resumeMs;

    [ObservableProperty]
    public partial TrackRow? Selected { get; set; }

    /// <summary>
    /// 真正在播的那一行。它和 <see cref="Selected"/> 不是一回事：
    /// Selected 只是「当前页面列表里指向同一首的那一行」，换页 / 从首页卡片开播后
    /// 当前页里根本没有这一行，Selected 就是 null。
    /// 播放条上的收藏、歌词页的收藏都读这里，才不会出现「有些歌没有收藏按钮」。
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCurrentTrack))]
    [NotifyPropertyChangedFor(nameof(IsCurrentLiked))]
    [NotifyPropertyChangedFor(nameof(LikedToolTip))]
    [NotifyPropertyChangedFor(nameof(LikedData))]
    [NotifyPropertyChangedFor(nameof(QueuePositionText))]
    public partial TrackRow? CurrentTrack { get; set; }

    public bool HasCurrentTrack => CurrentTrack is not null;

    /// <summary>正在播的这首是否已经在「我喜欢」里。收藏按钮的实心 / 空心读它。</summary>
    public bool IsCurrentLiked => CurrentTrack is { } track && IsLiked(track.Track.Mid);

    public string LikedToolTip => IsCurrentLiked ? "从我喜欢移除" : "添加到我喜欢";

    public Geometry LikedData => IsCurrentLiked ? IzumiIcon.HeartFill : IzumiIcon.Heart;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CurrentLyricText))]
    [NotifyPropertyChangedFor(nameof(NextLyricText))]
    [NotifyPropertyChangedFor(nameof(DesktopLyricsSecondText))]
    public partial string NowPlayingTitle { get; set; } = "未在播放";

    [ObservableProperty]
    public partial string NowPlayingArtist { get; set; } = "选一首歌开始";

    /// <summary>播放条左侧封面；没有封面时界面显示占位图。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNowPlayingCover))]
    public partial Bitmap? NowPlayingCover { get; set; }

    public bool HasNowPlayingCover => NowPlayingCover is not null;

    /// <summary>
    /// 歌词页左侧那张大封面。播放条那份是按 108px 解码的，铺到 330 的卡片上就糊了，
    /// 所以这里单独按 720 解一份——只在歌词页用得到，不占列表的内存。
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasLyricsCover))]
    public partial Bitmap? LyricsCover { get; set; }

    public bool HasLyricsCover => LyricsCover is not null;

    [ObservableProperty]
    public partial string PositionText { get; set; } = "0:00";

    [ObservableProperty]
    public partial string DurationText { get; set; } = "0:00";

    /// <summary>
    /// 当前播放位置（毫秒）。
    ///
    /// 界面上只用到格式化好的 <see cref="PositionText"/>，但系统媒体卡（MPRIS）要的是数值：
    /// 它得按播放态自己插值，不能拿「1:23」这种字符串反解。
    /// </summary>
    public double PositionMilliseconds => _session?.PositionMs ?? 0;

    /// <summary>当前曲目总时长（毫秒）；0 表示还没拿到。同上，给系统媒体卡换算进度用。</summary>
    public double DurationMilliseconds => _durationMs;

    /// <summary>0..1，绑定进度条。</summary>
    [ObservableProperty]
    public partial double Progress { get; set; }

    [ObservableProperty]
    public partial bool IsPlaying { get; set; }

    /// <summary>当前流的音质，播放条上标一下。</summary>
    [ObservableProperty]
    public partial string QualityText { get; set; } = "";

    /// <summary>
    /// 音量 0–100（整数）。播放条 Slider、百分比文本、AppSettings、配置文件都用这一套单位。
    /// 只有往下传给设备 API（<c>AudioPlayer.Volume</c>，0..1）时才除以 100。
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(VolumeIcon))]
    [NotifyPropertyChangedFor(nameof(VolumeText))]
    public partial int Volume { get; set; } = 80;

    /// <summary>
    /// 按整数步进调音量（全局快捷键用）。统一走 <c>Volume + delta</c> 再夹到 0–100：
    /// 原来按加减分两个分支、负增量写成 <c>Volume -= value</c>，实际会反向把音量加上去。
    /// </summary>
    private void AdjustVolume(int delta = 5) =>
        Volume = Math.Clamp(Volume + delta, 0, 100);

    public Geometry VolumeIcon => Volume == 0 ? IzumiIcon.Mute : IzumiIcon.Volume;
    
    public string VolumeText => $"{Volume}";

    partial void OnVolumeChanged(int value)
    {
        // 写入路径（初始化 / Slider / AdjustVolume）都已夹过 0–100，这里再夹一次兜底：
        // 设备 API 只吃 0..1，配置里也别存出界的整数。
        var level = Math.Clamp(value, 0, 100);
        if (_session is not null)
            _session.Player.Volume = level / 100f;

        AppSettings.Current.Volume = level;
        AppSettings.Current.Save();
    }

    /// <summary>当前播放器用的音频后端；没声音时先看这个是不是 "null"。</summary>
    public string AudioBackend => _session?.Player.BackendName ?? "(未播放)";

    /// <summary>设备实际协商出的播放格式，排查音质问题时用。</summary>
    public string DeviceFormat => _session?.Player.DeviceDescription ?? "(未播放)";

    // ---------------------------------------------------------------- 播放模式

    [ObservableProperty]
    public partial bool IsShuffleOn { get; set; }

    [RelayCommand]
    private void ToggleShuffle()
    {
        IsShuffleOn = !IsShuffleOn;
        InfoBarService.Info(IsShuffleOn ? "随机播放: 开" : "随机播放: 关");
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsRepeatOn))]
    [NotifyPropertyChangedFor(nameof(IsRepeatOne))]
    [NotifyPropertyChangedFor(nameof(RepeatTip))]
    public partial RepeatMode Repeat { get; set; } = RepeatMode.Off;

    public bool IsRepeatOn => Repeat != RepeatMode.Off;

    /// <summary>单曲循环时在循环图标上叠一个「1」。</summary>
    public bool IsRepeatOne => Repeat == RepeatMode.One;

    public string RepeatTip => Repeat switch
    {
        RepeatMode.All => "列表循环",
        RepeatMode.One => "单曲循环",
        _ => "循环播放：关",
    }; 

    /// <summary>循环按钮是三态的：关 → 列表循环 → 单曲循环 → 关。</summary>
    [RelayCommand]
    private void CycleRepeat()
    {
        Repeat = Repeat switch
        {
            RepeatMode.Off => RepeatMode.All,
            RepeatMode.All => RepeatMode.One,
            _ => RepeatMode.Off,
        };
        InfoBarService.Info($"循环：{RepeatTip}");
    }

    // ---------------------------------------------------------------- 播放列表抽屉

    /// <summary>右侧抽屉是否打开（PopupDrawer）。</summary>
    [ObservableProperty]
    public partial bool IsQueueOpen { get; set; }

    /// <summary>抽屉里显示的那份队列，和 <see cref="_queue"/> 同步。</summary>
    public ObservableCollection<TrackRow> QueueItems { get; } = [];

    /// <summary>队列里有没有歌。XAML 没有值转换器，绑不了 Count，只能给个 bool。</summary>
    public bool HasQueue => QueueItems.Count > 0;

    /// <summary>
    /// 抽屉抬头那行小字: 「第 3 / 42 首」, 正在播的那首不在队列里时退回「共 42 首」。
    /// 抽屉默认会滚到当前项, 这行字是它的文字版, 滚丢了也知道自己在队列的第几首。
    /// </summary>
    public string QueuePositionText
    {
        get
        {
            if (CurrentTrack is not { } current)
                return $"共 {QueueItems.Count} 首";

            var index = QueueItems.IndexOf(current);
            return index < 0 ? $"共 {QueueItems.Count} 首" : $"第 {index + 1} / {QueueItems.Count} 首";
        }
    }

    [RelayCommand]
    private void ToggleQueue() => IsQueueOpen = !IsQueueOpen;

    /// <summary>抽屉一打开就滚到正在播的那一首——窗口那边做滚动，这里只发请求。</summary>
    partial void OnIsQueueOpenChanged(bool value)
    {
        if (value)
            AppMessage.Send(new Messaging.ScrollQueueToCurrentMessage());
    }

    private void SyncQueueView()
    {
        QueueItems.Clear();
        foreach (var row in _queue)
            QueueItems.Add(row);

        MarkQueueCurrent();
        OnPropertyChanged(nameof(HasQueue));
        OnPropertyChanged(nameof(QueuePositionText));
    }

    /// <summary>
    /// 抽屉里那一行是不是正在播。
    ///
    /// <see cref="MarkNowPlaying"/> 只扫各页面的列表，而电台的队列行是另建的
    /// （不在任何页面里），所以抽屉里那个「正在播放」的标记得单独补一遍。
    /// </summary>
    private void MarkQueueCurrent()
    {
        foreach (var row in _queue)
        {
            row.IsCurrent = ReferenceEquals(row, CurrentTrack);
            row.IsPlayingNow = row.IsCurrent && IsPlaying;
        }
    }

    /// <summary>切歌之后队列里的高亮跟着走（电台队列行不在页面列表里，MarkNowPlaying 管不到）。</summary>
    partial void OnCurrentTrackChanged(TrackRow? value)
    {
        MarkQueueCurrent();
        PublishPlayback();
    }

    /// <summary>
    /// 暂停 / 继续时把跳动的小条一起冻住 / 放开。
    ///
    /// 队列行（<see cref="MarkQueueCurrent"/>）和页面列表行（<see cref="MarkNowPlaying"/>）
    /// 是两拨对象：前者是电台自建的队列，后者属于各个页面，所以两边都要刷。
    /// </summary>
    partial void OnIsPlayingChanged(bool value)
    {
        MarkNowPlaying();
        MarkQueueCurrent();
    }

    /// <summary>
    /// 把播放状态发布到共享快照。
    ///
    /// 页面、电台卡片、系统媒体卡都读这一份，谁也不需要认识外壳。
    /// 只有外壳能写——它握着音频会话，别的角色没有「真相」。
    /// </summary>
    private void PublishPlayback()
        => PlaybackSnapshot.Current.Publish(
            NowPlayingMid,
            CurrentTrack,
            IsPlaying,
            IsRadioMode,
            LyricsCover,
            QueueItems.Count,
            NowPlayingTitle,
            NowPlayingArtist);

    // ---------------------------------------------------------------- 上次听到哪儿

    /// <summary>
    /// 把上次退出时的现场摆回来：队列、正在播的那首、停在的位置。
    ///
    /// 只摆「样子」，不起音频会话——启动就联网取流、自动出声都太越界。
    /// 用户点播放键时走 <c>PlayCoreAsync(rebuildQueue: false)</c>，
    /// 那里会把 <see cref="_resumeMs"/> 跳过去，从上次的位置接着放。
    /// </summary>
    internal void RestorePlaybackMemory()
    {
        // 自检里不接上次的现场：它们要的是确定性的空 Queue / 固定页面，
        // 上一次真人退出留下的队列会把断言搅乱。
        if (Program.AnySelfCheck && !Program.PlaybackCheckMode)
            return;

        var memory = PlaybackMemory.Load();
        if (memory is null || memory.Queue.Count == 0)
            return;

        // 上一次停在队列里第几首。丢了几首（文件没了）之后这个下标会漂，
        // 所以边还原边记「目标那一首落到新队列的哪个位置」。
        var target = Math.Clamp(memory.Index, 0, memory.Queue.Count - 1);
        var restoredIndex = -1;

        _queue.Clear();
        for (var i = 0; i < memory.Queue.Count; i++)
        {
            // 本地文件从盘上没了（移动硬盘没插 / 被删）：这一首跳过，其余的照恢复。
            if (memory.Queue[i].ToTrack() is not { } track)
                continue;

            if (i == target)
                restoredIndex = _queue.Count;

            _queue.Add(new TrackRow(_queue.Count + 1, track));
        }

        if (_queue.Count == 0)
            return;

        _queueIndex = Math.Clamp(restoredIndex < 0 ? 0 : restoredIndex, 0, _queue.Count - 1);
        var row = _queue[_queueIndex];

        _durationMs = Math.Max(row.Track.DurationMs, 1);
        NowPlayingMid = row.Track.Key;
        NowPlayingTitle = row.Title;
        NowPlayingArtist = row.Artist;
        _resumeKey = row.Track.Key;
        _resumeMs = Math.Max(0, memory.PositionMs);
        PositionText = Format(_resumeMs);
        Progress = _durationMs > 0 ? Math.Clamp(_resumeMs / _durationMs, 0, 1) : 0;

        // 赋值放在最后：它触发 PublishPlayback，那时标题 / 时长都已经是这一首的了。
        CurrentTrack = row;

        SyncQueueView();
        MarkNowPlaying();
        PublishPlayback();

        var generation = _playGeneration;
        _ = LoadNowPlayingCoverAsync(row, generation);
    }

    /// <summary>退出前把现场记下来。自检不算——它会开播几首歌验证，不该写进用户的现场。</summary>
    internal void SavePlaybackMemory()
    {
        if (SuppressPlaybackMemorySave)
            return;

        if (Program.AnySelfCheck && !Program.PlaybackCheckMode)
            return;

        var position = _session?.PositionMs ?? _resumeMs;
        PlaybackMemory.Capture(_queue, _queueIndex, position).Save();
    }

    /// <summary>
    /// 自检用完现场之后置上：它在收尾时会把 playback.json 还原成跑之前的样子，
    /// 紧接着的 <see cref="Dispose"/> 不能再把它写一遍，否则还原等于白做。
    /// </summary>
    internal bool SuppressPlaybackMemorySave { get; set; }

    /// <summary>点抽屉里的某一首：就地跳过去，不重建队列。</summary>
    [RelayCommand]
    private async Task PlayQueueRowAsync(TrackRow? row)
    {
        if (row is null)
            return;

        var index = _queue.IndexOf(row);
        if (index >= 0)
            _queueIndex = index;

        await PlayCoreAsync(row, rebuildQueue: false);
    }

    /// <summary>
    /// 右键「添加到播放列表」: 把这一行追加到队列末尾。
    ///
    /// 队列是开播时拍的快照, 所以只改这一份, 不碰页面列表;
    /// 队列本来是空的(还没播过任何歌)时, 把它摆成第一首, 这样下一首 / 上一首有得可算。
    /// </summary>
    public Task AddToQueueAsync(TrackRow? row)
    {
        if (row is null)
            return Task.CompletedTask;

        if (_queue.Contains(row))
        {
            InfoBarService.Warn($"「{row.Title}」已经在播放列表里了");
            return Task.CompletedTask;
        }

        _queue.Add(row);
        if (_queueIndex < 0)
            _queueIndex = 0;

        SyncQueueView();
        InfoBarService.Success($"已添加到播放列表（第 {_queue.Count} 首）");
        return Task.CompletedTask;
    }

    /// <summary>
    /// 右键「下一首播放」: 把这一行插到当前曲目后面。
    ///
    /// 同一实例已经在队列里就挪过来, 不再添一份重复的;
    /// 队列是空的(还没播过任何歌)时把它摆成第一首, 和「添加到播放列表」一致。
    /// </summary>
    public Task PlayNextAsync(TrackRow? row)
    {
        if (row is null)
            return Task.CompletedTask;

        var existing = _queue.IndexOf(row);
        if (_queueIndex >= 0 && existing == _queueIndex)
        {
            InfoBarService.Info($"「{row.Title}」正在播放");
            return Task.CompletedTask;
        }

        if (_queueIndex >= 0 && existing == _queueIndex + 1)
        {
            InfoBarService.Info($"「{row.Title}」已经是下一首了");
            return Task.CompletedTask;
        }

        if (existing >= 0)
        {
            _queue.RemoveAt(existing);
            if (existing < _queueIndex)
                _queueIndex--;
        }

        var insertAt = _queueIndex < 0 ? 0 : Math.Min(_queueIndex + 1, _queue.Count);
        _queue.Insert(insertAt, row);
        if (_queueIndex < 0)
            _queueIndex = 0;

        _playNextRow = row;
        SyncQueueView();
        InfoBarService.Success($"「{row.Title}」将在下一首播放");
        return Task.CompletedTask;
    }

    /// <summary>
    /// 抽屉里右键「从播放列表移除」。
    ///
    /// 正在播的那首也能移: 音频会话握着它自己那一份, 移掉之后歌照放,
    /// 只是不再出现在队列里; 下标原地不动, 正好指向原来的下一首。
    /// </summary>
    [RelayCommand]
    private void RemoveFromQueue(TrackRow? row)
    {
        if (row is null)
            return;

        var index = _queue.IndexOf(row);
        if (index < 0)
            return;

        _queue.RemoveAt(index);

        if (index < _queueIndex)
            _queueIndex--;
        else if (_queueIndex >= _queue.Count)
            _queueIndex = _queue.Count - 1;

        SyncQueueView();
        InfoBarService.Info($"已从播放列表移除「{row.Title}」");
    }

    // ---------------------------------------------------------------- 播放

    [RelayCommand]
    private Task PlayAsync(TrackRow? row) => PlayCoreAsync(row, rebuildQueue: true);

    /// <summary>歌单抬头上的「播放」：从第一首开始。</summary>
    [RelayCommand]
    private Task PlayAllAsync()
    {
        var tracks = CurrentPage.Tracks;
        return tracks.Count == 0 ? Task.CompletedTask : PlayCoreAsync(tracks[0], rebuildQueue: true);
    }

    /// <summary>
    /// 用一份「不属于当前页面」的列表开播（首页的精选歌单卡片、电台补货都走这里）。
    /// 队列就是传进来的这份，不碰 CurrentPage.Tracks。
    /// </summary>
    public async Task PlayListAsync(IReadOnlyList<TrackRow> rows, TrackRow? start = null)
    {
        if (rows.Count == 0)
            return;

        LeaveRadio();

        _queue.Clear();
        _queue.AddRange(rows);
        _queueIndex = start is null ? 0 : Math.Max(0, _queue.IndexOf(start));
        SyncQueueView();

        await PlayCoreAsync(rows[_queueIndex], rebuildQueue: false);
    }

    /// <summary>
    /// 歌单抬头上的「随机播放」。
    ///
    /// 只打乱播放队列，不动界面上的顺序——列表还是歌单原本的排法，
    /// 和网易云那个按钮的行为一样。
    /// </summary>
    [RelayCommand]
    private async Task ShufflePlayAsync()
    {
        var tracks = CurrentPage.Tracks;
        if (tracks.Count == 0)
        {
            InfoBarService.Warn("列表是空的，先刷新一下");
            return;
        }

        await PlayCoreAsync(tracks[Random.Shared.Next(tracks.Count)], rebuildQueue: true);
        ShuffleQueueAroundCurrent();
        InfoBarService.Info($"随机播放（共 {_queue.Count} 首）");
    }

    /// <summary>把当前曲目钉在队首，其余打乱顺序。</summary>
    private void ShuffleQueueAroundCurrent()
    {
        // 队列没跟着这次点击重建（比如这首没权限、根本没播起来）就别动它。
        if (_queue.Count <= 1 || _queueIndex < 0 || _queueIndex >= _queue.Count)
            return;

        var current = _queue[_queueIndex];
        var rest = _queue.Where(r => !ReferenceEquals(r, current)).ToList();
        for (var i = rest.Count - 1; i > 0; i--)
        {
            var j = Random.Shared.Next(i + 1);
            (rest[i], rest[j]) = (rest[j], rest[i]);
        }

        _queue.Clear();
        _queue.Add(current);
        _queue.AddRange(rest);
        _queueIndex = 0;
        SyncQueueView();
    }

    /// <summary>
    /// 真正开播。<paramref name="rebuildQueue"/> 为 true 表示这是一次新的点击——
    /// 用当前页面列表重置队列；自动续播时传 false，队列不能被打断。
    /// </summary>
    private async Task PlayCoreAsync(TrackRow? row, bool rebuildQueue)
    {
        row ??= Selected;
        if (row is null)
        {
            InfoBarService.Warn("先选一首歌");
            return;
        }

        if (row.NeedsVip && !IsLoggedIn)
        {
            // 匿名状态下 vkey 一定返回空 purl，提前说清楚并指路，比点了没反应好。
            InfoBarService.Warn($"「{row.Title}」需要绿钻：点左下角头像登录");
            await SkipAfterFailureAsync(row);
            return;
        }

        // 无论下一首是排队来的还是点选来的, 一开播就把「点名下一首」的记号清掉,
        // 免得上一次点过的歌在之后某次切歌时又被翻出来。
        _playNextRow = null;

        // 先停掉正在播的，再领一个代号。快速连点时会话不能共存——
        // 旧会话必须等设备、解码线程和下载线程全部退出并释放后，才能初始化新会话。
        StopSession();
        var generation = ++_playGeneration;

        if (rebuildQueue)
        {
            // 用户自己挑了歌，电台就到此为止：否则列表播完还会自动续上新歌。
            LeaveRadio();

            _queue.Clear();
            _queue.AddRange(CurrentPage.Tracks);
            _queueIndex = _queue.IndexOf(row);
            SyncQueueView();
        }

        Selected = row;
        PlaybackSession? session = null;
        try
        {
            // 先给个空串：下面三条路（本地 / 缓存 / 网络）都会覆盖它，
            // 但编译器看不穿「catch 之后 session 一定为空」这层关系，得先初始化。
            var quality = "";
            if (row.Track.IsLocal)
            {
                // 本地文件：不取地址、不下载，直接开解码器。
                session = await PlaybackSession.StartLocalAsync(row.Track.LocalPath);
                if (generation != _playGeneration)
                {
                    session.Dispose(); // 迟到的会话，别让它出声
                    return;
                }

                quality = "本地文件";
            }
            else
            {
                // 先看磁盘缓存：同一首歌、同一个音质只要播过一次，本地就有完整文件，
                // 这次既不用取地址也不用再下一遍。缓存键用 mid + 音质，不用流地址
                // ——purl 里的 vkey 每次都变，按 URL 存永远不会命中。
                var cacheKey = CacheStore.AudioKey(row.Track, AppSettings.Current.Quality);
                var cachedPath = CacheStore.TryGetPath(CacheStore.AudioKind, cacheKey);

                if (cachedPath is not null)
                {
                    try
                    {
                        session = await PlaybackSession.StartLocalAsync(cachedPath);
                        if (generation != _playGeneration)
                        {
                            session.Dispose();
                            return;
                        }

                        quality = "缓存";
                    }
                    catch (Exception)
                    {
                        // 缓存文件坏了（上次写了一半、磁盘出错）：删掉重下。
                        // 不删的话每次点这首都会撞同一个坏文件。
                        CacheStore.Forget(cachedPath);
                        session = null;
                    }
                }

                if (session is null)
                {
                    var stream = await QQMusicClient.GetStreamAsync(row.Track, AppSettings.Current.PreferredQuality);
                    if (generation != _playGeneration)
                        return; // 已经被后来的点击取代

                    if (stream is null)
                    {
                        InfoBarService.Warn(IsLoggedIn
                            ? "这个账号也拿不到：版权 / 地区限制，或会员已到期"
                            : "没有权限（VIP / 版权 / 地区）");
                        await SkipAfterFailureAsync(row);
                        return;
                    }

                    session = await PlaybackSession.StartAsync(stream.Url, cacheKey, stream.Format);
                    if (generation != _playGeneration)
                    {
                        session.Dispose();
                        return;
                    }

                    quality = stream.QualityText;
                }
            }

            session.Player.Volume = Volume / 100f;
            _session = session;
            NowPlayingMid = row.Track.Key;
            CurrentTrack = row;
            // 本地文件常常没有可靠标签时长，解码器算出来的才是准的；流的长度一般是 0，取不到就退回列表里的值。
            _durationMs = Math.Max(Math.Max(row.Track.DurationMs, session.Player.DurationMs), 1);
            NowPlayingTitle = row.Title;
            NowPlayingArtist = row.Artist;
            NowPlayingCover = row.Cover;
            QualityText = quality;
            if (row.Cover is null)
                _ = LoadNowPlayingCoverAsync(row, generation);

            if (row.Track.IsLocal)
            {
                // 本地文件没有在线歌词。这里要主动清一次：
                // 不清的话歌词页会继续显示上一首的句子，和正在放的歌完全对不上。
                ResetLyrics();
            }
            else
            {
                // 歌词页那张大图单独取：播放条的小图铺不开。
                _ = LoadLyricsCoverAsync(row, generation);

                // 歌词异步取：慢一点不影响出声，回来之后再按当前播放位置定位到对应行。
                _ = LoadLyricsAsync(row.Track, generation);
            }

            // 上一首 / 下一首之后，列表里高亮的那一行也要跟过来。
            MarkNowPlaying();

            DurationText = Format(_durationMs);

            // 上次退出时停在这一首这个位置：开播的第一下直接跳过去。
            // 只认一次——之后用户自己点了别的歌，就不该再往老位置跳。
            if (_resumeKey.Length > 0 && _resumeKey == row.Track.Key)
            {
                var resume = _resumeMs;
                _resumeKey = "";
                _resumeMs = 0;

                if (resume > 0)
                {
                    // 跳不过去就从头放：接不上上次的位置，也比整首歌报「播放失败」强。
                    try
                    {
                        if (await session.SeekAsync(resume))
                        {
                            if (generation != _playGeneration)
                                return;

                            var pos = session.PositionMs;
                            PositionText = Format(pos);
                            Progress = Math.Clamp(pos / _durationMs, 0, 1);
                        }
                    }
                    catch (Exception)
                    {
                        // 跳不过去就从头放：seek 失败不能让整首被判成「播放失败」而连跳几首。
                    }
                }
            }

            IsPlaying = true;
            _failureStreak = 0;
        }
        catch (Exception ex)
        {
            session?.Dispose();
            if (generation != _playGeneration)
                return;

            InfoBarService.Error($"播放失败：{ex.Message}");
            await SkipAfterFailureAsync(row);
        }
    }

    /// <summary>连续失败到这么多首就停手: 再往下跳只会一路报错。</summary>
    private const int MaxFailureStreak = 4;

    /// <summary>这一轮连着失败了几首。成功播起来就清零。</summary>
    private int _failureStreak;

    /// <summary>
    /// 这一首放不出来时自动接上下一首。
    ///
    /// 队列是用户点开播时的那一串, 一首版权到期或者流断掉不该让整张专辑停在这里;
    /// 从它后面那一首接着找, 到队尾绕回队首。连着失败太多就停手报错,
    /// 免得在几首坏歌之间来回刷屏。只对多首的队列生效, 单独一首失败还是原地不动。
    /// </summary>
    private async Task SkipAfterFailureAsync(TrackRow failed)
    {
        if (++_failureStreak > MaxFailureStreak)
        {
            _failureStreak = 0;
            InfoBarService.Error("连续几首都放不出来, 先停在这里: 换一首试试, 或者检查网络");
            return;
        }

        if (_queue.Count <= 1)
            return;

        var index = _queue.IndexOf(failed);
        if (index < 0)
            index = _queueIndex;
        if (index < 0)
            return;

        // 电台里最后一首放不出来：先补货，补到了就从新歌接着放，别回绕到第一首
        // ——回绕在电台里等于「听了一小时又回到开头」，用户会觉得电台自己停了。
        if (IsRadioMode && index + 1 >= _queue.Count && await ExtendRadioForNextAsync())
            return;

        var next = (index + 1) % _queue.Count;
        if (next == index)
            return;

        _queueIndex = next;

        // 留一点时间让错误提示条露个面, 也免得几首坏歌连成一串瞬间刷过去。
        await Task.Delay(700);
        await PlayCoreAsync(_queue[next], rebuildQueue: false);
    }

    /// <summary>
    /// 行封面还没下完就点了播放：等它回来再补到播放条上。
    /// 用代号校验，切歌后迟到的封面不会盖住新的。
    /// </summary>
    private async Task LoadNowPlayingCoverAsync(TrackRow row, int generation)
    {
        var bitmap = await RemoteImage.LoadAsync(row.Track.CoverUrl, RemoteImage.NowPlayingWidth);
        if (bitmap is not null && generation == _playGeneration)
            NowPlayingCover = bitmap;
    }

    /// <summary>
    /// 歌词页的大封面。源图取 800（相册封面只有 300 / 500 / 800 三档，
    /// 600 会 404），解码到 720——330 的卡片在 2 倍屏上需要 660 像素，够清楚。
    /// </summary>
    private async Task LoadLyricsCoverAsync(TrackRow row, int generation)
    {
        if (row.Track.AlbumMid.Length == 0)
            return;

        var bitmap = await RemoteImage.LoadAsync(row.Track.CoverUrlOf(800), RemoteImage.LyricsWidth);
        if (bitmap is not null && generation == _playGeneration)
            LyricsCover = bitmap;
    }

    // ---------------------------------------------------------------- 拖动进度

    /// <summary>正在定位。定位期间再点进度条会被忽略，避免多次 seek 抢同一个解码器。</summary>
    private bool _seeking;

    /// <summary>
    /// 进度条点 / 拖之后定位到 <paramref name="fraction"/>（0..1）。
    ///
    /// 播放条和歌词页的进度条共用它——两边都是同一条绑定，不各自实现一遍。
    /// </summary>
    [RelayCommand]
    private async Task SeekAsync(double fraction)
    {
        if (_session is not { } session)
        {
            InfoBarService.Warn("先播放一首歌再拖进度");
            return;
        }

        if (_durationMs <= 0 || _seeking)
            return;

        _seeking = true;
        var generation = _playGeneration;
        var target = Math.Clamp(fraction, 0, 1) * _durationMs;

        try
        {
            var ok = await session.SeekAsync(target);

            if (generation != _playGeneration)
                return;

            if (!ok)
            {
                InfoBarService.Warn("这首暂时跳不到这个位置");
                return;
            }

            // 立刻把进度挪过去，别等下一次 Tick 才动。
            var pos = session.PositionMs;
            PositionText = Format(pos);
            Progress = Math.Clamp(pos / _durationMs, 0, 1);
            UpdateLyricIndex(pos);
        }
        finally
        {
            _seeking = false;
        }
    }

    [RelayCommand]
    private void TogglePlay()
    {
        if (_session is null)
        {
            // 恢复出来的那一首：按播放要从它接着放。
            // 不能走 rebuildQueue —— 那会用当前页面的列表把恢复的队列冲掉。
            if (CurrentTrack is { } restored)
            {
                _ = PlayCoreAsync(restored, rebuildQueue: false);
                return;
            }

            // 没有会话时，播当前选中项（或列表第一首）。
            var target = Selected ?? CurrentPage.Tracks.FirstOrDefault();
            if (target is not null)
                _ = PlayAsync(target);
            return;
        }

        _session.TogglePlay();
        IsPlaying = _session.IsPlaying;
    }

    /// <summary>只停播放器，保留队列（自动续播和切歌都用它）。</summary>
    private void StopSession()
    {
        // 代号前进一位，让还在路上的播放请求作废。
        _playGeneration++;
        _session?.Dispose();
        _session = null;
        NowPlayingMid = "";
        CurrentTrack = null;
        IsPlaying = false;
        Progress = 0;
        PositionText = "0:00";
        NowPlayingTitle = "未在播放";
        NowPlayingArtist = "选一首歌开始";
        NowPlayingCover = null;
        LyricsCover = null;
        QualityText = "";
        ResetLyrics();
        MarkNowPlaying();
    }

    [RelayCommand]
    private Task NextTrackAsync() => StepTrackAsync(1);

    [RelayCommand]
    private Task PrevTrackAsync() => StepTrackAsync(-1);

    /// <summary>
    /// 播放条上两颗切歌键的提示文案。
    /// 键位在本类 <see cref="RegisterGlobalShortcutKey"/> 里按平台注册（Linux 用 Shift、
    /// Windows 用 Alt），文案得跟着走——写死了会让 Linux 用户照着按发现没反应。
    /// </summary>
    public string PrevShortcutTip => OperatingSystem.IsLinux() ? "上一首(Ctrl+Shift+Left)" : "上一首(Ctrl+Alt+Left)";

    /// <inheritdoc cref="PrevShortcutTip"/>
    public string NextShortcutTip => OperatingSystem.IsLinux() ? "下一首(Ctrl+Shift+Right)" : "下一首(Ctrl+Alt+Right)";

    protected void RegisterGlobalShortcutKey()
    {
        // TODO: 暂时只能使用固定快捷键...
        var isLinux = OperatingSystem.IsLinux();
        _=GlobalShortcutKeyService.KeySubscriber
            .Register(
                isLinux ? new Shortcut(KeyCode.VcLeft, EventMask.Ctrl | EventMask.Shift) : new Shortcut(KeyCode.VcLeft, EventMask.Ctrl | EventMask.Alt),
                _ => Dispatcher.UIThread.InvokeAsync(PrevTrackAsync))
            .Register(
                isLinux ? new Shortcut(KeyCode.VcRight, EventMask.Ctrl | EventMask.Shift) : new Shortcut(KeyCode.VcRight, EventMask.Ctrl | EventMask.Alt),
                _ => Dispatcher.UIThread.InvokeAsync(NextTrackAsync))
            .Register(
                new Shortcut(KeyCode.VcSpace, EventMask.Ctrl | EventMask.Alt),
                _ => Dispatcher.UIThread.Post(TogglePlay))
            .Register(
                new Shortcut(KeyCode.VcL, EventMask.Ctrl | EventMask.Alt),
                _ => Dispatcher.UIThread.InvokeAsync(ToggleLikeCurrentAsync)
            )
            .Register(
                new Shortcut(KeyCode.VcL, EventMask.Ctrl | EventMask.Alt | EventMask.Shift),
                _ => Dispatcher.UIThread.Post(ToggleDesktopLyrics)
            )
            .Register(
                new Shortcut(KeyCode.VcNumPadAdd, EventMask.Ctrl | EventMask.Alt | EventMask.Shift),
                _ => Dispatcher.UIThread.Post(() => AdjustVolume()))
            .Register(
                new Shortcut(KeyCode.VcNumPadSubtract, EventMask.Ctrl | EventMask.Alt | EventMask.Shift),
                _ => Dispatcher.UIThread.Post(() => AdjustVolume(-5)))
            .RunAsync();
        Console.WriteLine("Global Key Is Run!");
    }

    private async Task StepTrackAsync(int delta)
    {
        if (_queue.Count == 0)
        {
            var tracks = CurrentPage.Tracks;
            if (tracks.Count > 0)
            {
                await PlayAsync(delta > 0 ? tracks[0] : tracks[^1]);
                return;
            }

            // 既没有播放队列、当前页也没曲目：以前这里直接 return，
            // 点了上一首/下一首静悄悄什么都不发生，看起来就像按钮坏了。
            InfoBarService.Warn("当前页面没有可以播放的歌曲");
            return;
        }

        var index = PickIndex(delta, auto: false);
        if (index < 0)
        {
            // 电台没有「最后一首」：点下一首就现补一页，补到就从新歌接着放。
            if (delta > 0 && await ExtendRadioForNextAsync())
                return;

            InfoBarService.Warn(delta > 0
                ? IsRadioMode ? "电台暂时没有新歌了" : "已经是最后一首了"
                : "已经是第一首了");
            return;
        }

        _queueIndex = index;
        await PlayCoreAsync(_queue[index], rebuildQueue: false);
    }

    /// <summary>
    /// 下一首 / 上一首该放哪一首。返回 -1 表示到此为止。
    /// 随机和循环在这里一起处理，自动续播（<paramref name="auto"/>）多一条「单曲循环」。
    /// </summary>
    private int PickIndex(int delta, bool auto)
    {
        if (_queue.Count == 0)
            return -1;

        if (auto && Repeat == RepeatMode.One)
            return _queueIndex;

        // 右键点名的「下一首播放」优先于随机：否则开了随机之后它永远不会是下一首。
        if (delta > 0 && _playNextRow is { } pinned)
        {
            _playNextRow = null;
            var pinnedIndex = _queue.IndexOf(pinned);
            if (pinnedIndex >= 0 && pinnedIndex != _queueIndex)
                return pinnedIndex;
        }

        if (IsShuffleOn)
        {
            if (_queue.Count == 1)
                return Repeat == RepeatMode.Off && !auto ? -1 : 0;

            var next = Random.Shared.Next(_queue.Count - 1);
            // 随到当前这首就顺次往后挪一格，免得「下一首」原地不动。
            return next >= _queueIndex ? next + 1 : next;
        }

        var index = _queueIndex + delta;
        if (index >= 0 && index < _queue.Count)
            return index;

        // 走到头了：只有列表循环才回绕。
        // 自动续播（auto）也一样——「顺序播放」放完最后一首就该停，
        // 想一直连下去请把循环切到列表循环。
        return Repeat == RepeatMode.All ? (index + _queue.Count) % _queue.Count : -1;
    }

    private void Tick()
    {
        if (_session is null)
            return;

        var pos = _session.PositionMs;
        PositionText = Format(pos);
        Progress = Math.Clamp(pos / _durationMs, 0, 1);
        UpdateLyricIndex(pos);

        if (!_session.Player.Ended)
            return;

        IsPlaying = false;

        // 分清「真的播完了」和「中途断了」，后者不该说成播完。
        var total = _session.TotalBytes;
        var finished = _session.Error is null
                       && (total is null || _session.ReceivedBytes >= total)
                       && pos >= _durationMs * 0.8;

        if (!finished)
        {
            // 断流是用户要立刻知道的事（歌没放完），按错误弹，不混在普通提示里。
            InfoBarService.Error(_session.Error is { } error
                ? $"播放中断：{error}"
                : total is { } t && _session.ReceivedBytes < t
                    ? $"播放中断：只收到 {_session.ReceivedBytes / 1024} / {t / 1024} KiB"
                    : "播放中断（数据流提前结束）");
        }

        // 先记住这一首和下一首是谁，StopSession 之后 CurrentTrack 会被清掉、队列还在。
        var failedRow = _queueIndex >= 0 && _queueIndex < _queue.Count ? _queue[_queueIndex] : null;
        var nextIndex = finished ? PickIndex(1, auto: true) : -1;

        // 电台：出队只剩几首时先去补货，补到就接着放；补不到才让 PickIndex 的结果收尾。
        // 这里不看 finished——断流、被服务器提前掐断同样是一首结束，
        // 只认「播完」的话电台会在某一次断流之后彻底停住。
        // 留 5 首余量：补货要走一次网络，卡在最后一首再补就会有明显的空档。
        if (IsRadioMode && _queue.Count - 1 - _queueIndex <= 4)
        {
            StopSession();
            _ = ContinueRadioAsync();
            return;
        }

        StopSession();

        // 正常播完就顺着队列往下走一首，网易云也是这个行为。
        if (nextIndex >= 0 && nextIndex < _queue.Count)
        {
            _queueIndex = nextIndex;
            _ = PlayCoreAsync(_queue[nextIndex], rebuildQueue: false);
            return;
        }

        // 中途断掉：这一首听不完了，自动接上下一首，别把列表卡在坏歌上。
        if (!finished && failedRow is not null)
            _ = SkipAfterFailureAsync(failedRow);
    }

    private static string Format(double ms)
    {
        var t = TimeSpan.FromMilliseconds(Math.Max(0, ms));
        return $"{(int)t.TotalMinutes}:{t.Seconds:D2}";
    }
}
