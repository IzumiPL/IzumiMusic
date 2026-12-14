using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using IzumiMusic.Messaging;
using IzumiMusic.Models;
using IzumiMusic.Services.QQMusic;

namespace IzumiMusic.ViewModels.Pages;

/// <summary>
/// 排行榜：左边一排榜单胶囊，选中哪个就拉哪张榜。
///
/// 一张榜通常上百首，接口支持 <c>song_begin</c> + <c>song_num</c>，
/// 所以先取 50 首，滚到底再挪起点取下一段——不一次性把整张榜拉下来。
/// </summary>
public sealed partial class ToplistPageViewModel : PageViewModel
{
    private const int PageSize = 50;

    public ToplistPageViewModel()
    {
        // 首页的榜单卡片只发一条「选中这张榜」，不用认识这一页。
        AppMessage.Handle<ToplistSelectRequestMessage>(this, message =>
        {
            var row = Toplists.FirstOrDefault(item => item.Entry.Id == message.TopId);
            if (row is not null)
                _ = SelectToplistAsync(row);
        });
    }

    /// <summary>当前正在看的榜。翻页要按它的 topid 去取，不能看 SelectedToplist 有没有被换掉。</summary>
    private ToplistRow? _activeRow;

    public override MusicPage Kind => MusicPage.Toplist;

    public override string Title => "排行榜";

    public override string Subtitle =>
        SelectedToplist is { } t ? $"{t.Caption} · {t.Name}" : "巅峰榜与地区榜";

    public ObservableCollection<ToplistRow> Toplists { get; } = [];

    [ObservableProperty]
    public partial ToplistRow? SelectedToplist { get; set; }

    public override async Task LoadAsync(bool force = false)
    {
        if (Loaded && !force)
            return;

        if (Toplists.Count == 0)
        {
            foreach (var entry in QQMusicClient.Toplists)
                Toplists.Add(new ToplistRow(entry));
        }

        await (SelectedToplist is null
            ? SelectToplistAsync(Toplists.Count > 0 ? Toplists[0] : null)
            : LoadToplistAsync(SelectedToplist));
    }

    [RelayCommand]
    private async Task SelectToplistAsync(ToplistRow? row)
    {
        if (row is null)
            return;

        foreach (var item in Toplists)
            item.IsSelected = ReferenceEquals(item, row);
        SelectedToplist = row;
        OnPropertyChanged(nameof(Subtitle));
        MarkLoaded();

        await LoadToplistAsync(row);
    }

    private async Task LoadToplistAsync(ToplistRow row)
    {
        _activeRow = row;
        HasMore = false;
        EmptyText = $"「{row.Name}」暂时取不到内容";

        await LoadTracksAsync($"正在加载「{row.Name}」…",
            ct => QQMusicClient.GetToplistSongsAsync(row.Entry.Id, PageSize, 0, ct));

        // 取满一页才可能有下一页；不满说明这张榜就到这儿了。
        if (ReferenceEquals(_activeRow, row))
            HasMore = Tracks.Count >= PageSize;
    }

    protected override async Task FetchMoreAsync()
    {
        if (_activeRow is not { } row)
            return;

        var begin = Tracks.Count;
        var more = await QQMusicClient.GetToplistSongsAsync(row.Entry.Id, PageSize, begin);

        if (!ReferenceEquals(_activeRow, row))
            return; // 翻页途中用户换了一张榜，这一批不要了

        if (more.Count == 0)
        {
            HasMore = false;
            Status = $"「{row.Name}」已经到底了（{Tracks.Count} 首）";
            return;
        }

        AppendTracks(more);
        HasMore = more.Count >= PageSize;
        Status = $"已加载 {Tracks.Count} 首，滚到底继续加载";
    }

    protected override void OnTracksAppended() => OnPropertyChanged(nameof(Subtitle));
}
