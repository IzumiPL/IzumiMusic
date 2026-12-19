using System.Collections.Generic;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Lunote.Models;
using Lunote.Services.QQMusic;
using Lunote.Views;

namespace Lunote.Messaging;

/// <summary>由 View 开的三种弹窗。ViewModel 只说「要开哪个」，不碰窗口。</summary>
public enum DialogKind
{
    Login,
    CreatePlaylist,
    RenamePlaylist,
    LogoutConfirm,
}

/// <summary>播放层面的无参命令。带数据的一律用专门的消息。</summary>
public enum PlaybackCommandKind
{
    Toggle,
    Next,
    Previous,
    Shuffle,
    ShufflePlay,
    CycleRepeat,
    ToggleLikeCurrent,
    StartRadio,
}

/// <summary>曲目右键菜单可以触发的动作。View 只负责把菜单画出来。</summary>
public enum TrackMenuAction
{
    CopyTitle,
    CopyTitleAndArtist,
    ViewArtist,
    ViewAlbum,
    PlayNext,
    AddToQueue,
    AddToPlaylist,
    RemoveFromPlaylist,
    RemoveFromLocal,
}

// ==================================================================== 导航

/// <summary>请求切到某一页。页面之间互不引用，靠这条消息找外壳。</summary>
public sealed record NavigationRequestMessage(MusicPage Page, bool Force = false);

/// <summary>请求回到上一页（标题栏返回箭头、Esc 关闭歌词后回退）。</summary>
public sealed record BackRequestMessage;

/// <summary>
/// 外壳告诉页面「你被激活了」，由页面自己决定要不要拉数据。
///
/// 带一个 <see cref="Completion"/> 槽位：自检脚本和切换动作需要等这一页真的加载完，
/// 但外壳又不能直接调页面的方法。页面收到消息后把 Task 放进来，外壳 await 它，
/// 双方仍然只通过消息认识。
/// </summary>
public sealed class PageActivatedMessage(MusicPage page, bool force)
{
    public MusicPage Page { get; } = page;

    public bool Force { get; } = force;

    /// <summary>这一页的加载任务。没有页面认领时保持已完成。</summary>
    public System.Threading.Tasks.Task Completion { get; set; } = System.Threading.Tasks.Task.CompletedTask;
}


/// <summary>标题栏搜索框提交。</summary>
public sealed record SearchRequestMessage(string Query);

/// <summary>请求排行榜页选中某一张榜（首页的榜单卡片用）。</summary>
public sealed record ToplistSelectRequestMessage(int TopId);

/// <summary>请求歌单页打开一张推荐歌单（首页「今日为你推荐」「精选歌单」用）。</summary>
public sealed record OpenRecommendedPlaylistMessage(PlaylistBrief Brief);

/// <summary>请求详情页打开一张专辑 (搜索页点专辑卡片用).</summary>
public sealed record OpenAlbumDetailMessage(AlbumSearchResult Album);

/// <summary>请求详情页打开一位歌手 (搜索页点歌手卡片用).</summary>
public sealed record OpenSingerDetailMessage(SingerSearchResult Singer);

/// <summary>请求歌单页选中当前账号里的某个歌单（首页「我的歌单」卡片用）。</summary>
public sealed record PlaylistSelectedMessage(PlaylistRow Row);

/// <summary>歌单结构变了之后让歌单页整页重拉，并可选地选中某个 dissId。</summary>
public sealed record PlaylistReloadRequestMessage(long SelectDissId = -1, bool Force = true);

/// <summary>改名成功了，歌单页就地换显示名（不重拉列表，免得顺序被打乱）。</summary>
public sealed record PlaylistRenamedMessage(PlaylistRow Row, string Name);

/// <summary>
/// 视图要弹「删除歌单」确认框，但确认文案得知道这是谁的歌单、有几首。
/// 视图发一条请求，歌单页把能删不能删、叫什么、多少首填回来，自己不认识 ViewModel。
/// </summary>
public sealed class PlaylistDeleteInfoRequestMessage
{
    public string Name { get; set; } = "";

    public int SongCount { get; set; }

    public bool IsFavorite { get; set; }

    public bool CanDelete { get; set; }

    /// <summary>不能删的原因（内置歌单 / 别人的歌单 / 还没同步好）。</summary>
    public string Reason { get; set; } = "";
}

/// <summary>用户在确认框里点了「删除」。</summary>
public sealed record ConfirmDeletePlaylistMessage;

/// <summary>用户选好了一张新封面，交给歌单页上传并写进账号。</summary>
public sealed record ChangePlaylistCoverMessage(string Path);

/// <summary>
/// 设置页改完目录之后要求本地页重扫。
/// 设置页要等扫完才能刷「N 个目录 · M 个文件」，所以带一个完成槽位。
/// </summary>
public sealed class LocalRescanRequestMessage
{
    public System.Threading.Tasks.Task Completion { get; set; } = System.Threading.Tasks.Task.CompletedTask;
}

/// <summary>
/// 侧栏点了某个本地目录（<c>null</c> 表示「全部本地音乐」）。
/// 只改「看哪个目录」并把本地页作废——真正重扫由随后的导航触发，
/// 否则「已经在本地页时再点另一个目录」会走不到任何一次加载。
/// </summary>
public sealed record LocalFolderSelectedMessage(string? FolderId);

/// <summary>请求日推页把抬头封面 / 首数准备一下（首页那张大卡要用）。</summary>
public sealed record DailyHighlightRequestMessage;

/// <summary>
/// 新建歌单弹窗点了「创建」。执行完把错误文案填回来，
/// 窗口据此决定让不让对话框关掉——它自己不认识 ViewModel。
/// </summary>
public sealed class SubmitCreatePlaylistMessage
{
    public string Error { get; set; } = "";

    public System.Threading.Tasks.Task Completion { get; set; } = System.Threading.Tasks.Task.CompletedTask;
}

/// <summary>改名弹窗点了「保存」。语义同上。</summary>
public sealed class SubmitRenamePlaylistMessage
{
    public string Error { get; set; } = "";

    public System.Threading.Tasks.Task Completion { get; set; } = System.Threading.Tasks.Task.CompletedTask;
}

/// <summary>请求关掉歌词整页覆盖层（Esc）。</summary>
public sealed record CloseLyricsRequestMessage;

/// <summary>程序要退了：外壳收掉音频会话、全局钩子这些跨窗口资源。</summary>
public sealed record ShutdownMessage;

/// <summary>请求打开「重命名歌单」弹窗（当前选中的歌单）。</summary>
public sealed record RenamePlaylistRequestMessage;

// ---------------------------------------------------------------- 设置页

/// <summary>添加一个本地音乐目录（设置页选完文件夹之后）。</summary>
public sealed record AddLocalFolderRequestMessage(string Path, string Name);

/// <summary>移除一个本地音乐目录（磁盘文件不动）。</summary>
public sealed record RemoveLocalFolderRequestMessage(LocalFolder Folder);

/// <summary>恢复某个目录里被移除的歌。</summary>
public sealed record RestoreHiddenLocalRequestMessage(LocalFolder Folder);

/// <summary>设置页要求重新扫一遍所有本地目录。</summary>
public sealed record RescanLocalFoldersRequestMessage;

/// <summary>缓存上限换了一档（索引对应设置页下拉）。</summary>
public sealed record CacheLimitChangeMessage(int Index);

/// <summary>换缓存目录；<c>null</c> 表示恢复默认位置。</summary>
public sealed record CacheDirectoryChangeMessage(string? Path);

/// <summary>清空缓存。</summary>
public sealed record ClearCacheRequestMessage;

// ==================================================================== 播放

/// <summary>播放一行（双击、行首播放键、播放条）。</summary>
public sealed record PlayTrackMessage(TrackRow? Row);

/// <summary>用一份不属于当前页面的列表开播（专辑、歌单卡片、电台）。</summary>
public sealed record PlayTracksMessage(IReadOnlyList<TrackRow> Rows, TrackRow? Start = null);

/// <summary>播放条上的无参按钮。</summary>
public sealed record PlaybackCommandMessage(PlaybackCommandKind Command);

/// <summary>把音量设成某个整数（0–100）。</summary>
public sealed record VolumeMessage(int Level);

/// <summary>从播放队列里去掉一首。</summary>
public sealed record RemoveFromQueueMessage(TrackRow Row);

/// <summary>请求把播放列表抽屉滚到正在播的那一首。</summary>
public sealed record ScrollQueueToCurrentMessage;

// ==================================================================== 收藏

/// <summary>收藏 / 取消收藏某一行。</summary>
public sealed record ToggleLikeRequestMessage(TrackRow Row);

/// <summary>
/// 把某一行从它所在的列表里摘掉（取消收藏、从歌单移除、本地移除）。
/// 页面自己判断这一行在不在自己的列表里，外壳不碰别人的集合。
/// </summary>
public sealed record DropTrackRowMessage(TrackRow Row);

/// <summary>
/// 曲目表快滚到底了，请加载下一页。
///
/// 消息带着列表控件正在显示的那份集合：<c>Source</c> 对得上自己的 <c>Tracks</c>
/// 的页面才去翻页。视图因此不需要知道自己是哪个页面的视图。
/// </summary>
public sealed record LoadMoreTracksMessage(object Source);

/// <summary>搜索结果页的专辑 / 歌单 / 歌手列表滚到底了, 让页面自己翻下一页.</summary>
public sealed record LoadMoreSearchMessage;

// ==================================================================== 账号

/// <summary>要开登录面板。</summary>
public sealed record LoginRequestMessage;

/// <summary>要退出登录（由 View 确认之后才发出）。</summary>
public sealed record LogoutRequestMessage;

// ==================================================================== View 才有资格做的事

/// <summary>请求开 / 关一个弹窗。</summary>
public sealed record DialogRequestMessage(DialogKind Kind, string? Title = null);

/// <summary>请求把某个弹窗关掉（登录成功、自检脚本改状态之后）。</summary>
public sealed record DialogCloseRequestMessage(DialogKind Kind);

/// <summary>弹窗被用户关掉了（右上角 / Esc），ViewModel 要把状态收回去。</summary>
public sealed record DialogClosedMessage(DialogKind Kind);

/// <summary>歌词整页覆盖层开 / 关。</summary>
public sealed record LyricsOverlayRequestMessage(bool Open);

/// <summary>桌面歌词窗口开 / 关。</summary>
public sealed record ToggleDesktopLyricsMessage;

/// <summary>桌面歌词窗口显示 / 隐藏。带明确的目标状态，窗口不用再猜。</summary>
public sealed record DesktopLyricsVisibilityMessage(bool Open);

/// <summary>桌面歌词窗口被用户关掉了，ViewModel 要把开关收回去。</summary>
public sealed record DesktopLyricsClosedMessage;

/// <summary>桌面歌词的外观（字体、字号、行数、颜色）变了，窗口要重排。</summary>
public sealed record DesktopLyricsStyleChangedMessage;

/// <summary>桌面歌词的对齐位置变了。</summary>
public sealed record DesktopLyricsPositionRequestMessage(DesktopLyricsPosition Position);

/// <summary>把主窗口抬到前台（系统媒体卡、第二次启动的转发请求）。</summary>
public sealed record ActivateWindowMessage;

/// <summary>标题栏全屏按钮的显隐设置变了。</summary>
public sealed record FullScreenButtonMessage(bool Visible);

// ==================================================================== 曲目右键菜单

/// <summary>
/// 一行可以做的动作由 ViewModel 收集：View 发出这条消息，谁有资格就往
/// <see cref="Commands"/> 里加一项，View 只负责渲染和回发
/// <see cref="TrackMenuInvokedMessage"/>。
/// </summary>
public sealed class TrackMenuRequestMessage(TrackRow row)
{
    public TrackRow Row { get; } = row;

    /// <summary>一级菜单里的动作，按加的先后顺序摆出来。</summary>
    public List<TrackMenuCommand> Commands { get; } = [];

    /// <summary>
    /// 「添加到」二级菜单里的目标歌单（含「我喜欢」）。
    ///
    /// 和 <see cref="Commands"/> 分开放：歌单是账号里的运行期数据，可能几十条，
    /// 平铺进一级菜单会把它顶到屏幕外面去，也没法一眼看出「这些都是加进歌单」。
    /// 一级只留一个「添加到」入口，这里交给 View 做二级菜单。
    /// </summary>
    public List<TrackMenuCommand> PlaylistTargets { get; } = [];
}

/// <summary>右键菜单里的一项。动作由枚举表达，View 不认识任何 ViewModel 类型。</summary>
public sealed record TrackMenuCommand(string Header, TrackMenuAction Action, bool IsDanger = false, PlaylistRow? Playlist = null);

/// <summary>用户点了右键菜单里的某一项。</summary>
public sealed record TrackMenuInvokedMessage(TrackMenuAction Action, TrackRow Row, PlaylistRow? Playlist = null);

/// <summary>新建歌单时选好的封面（视图解码完之后交回 ViewModel）。</summary>
public sealed record NewPlaylistCoverMessage(Bitmap Bitmap, string Path);

/// <summary>把新建歌单对话框里已经选好的封面清掉。</summary>
public sealed record ClearNewPlaylistCoverMessage;

/// <summary>
/// 歌词当前唱到第几行 / 一共几行。
///
/// 歌词的滚动只有视图能做，但「该滚到哪」由播放进度决定；
/// 发一条消息把行号与总数交给歌词控件，它就不必去读 ViewModel 的集合。
/// </summary>
public sealed record LyricsLineChangedMessage(int Index, int Count);

public sealed record UnlockDesktopLyricsMessage;

public sealed record PlayIslandBackgroundStyleChangedMessage(WindowTransparencyLevel Level);