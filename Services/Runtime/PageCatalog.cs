using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using IzumiMusic.Messaging;
using IzumiMusic.Models;
using IzumiMusic.ViewModels.Pages;

namespace IzumiMusic.Services.Runtime;

/// <summary>
/// 页面注册表。
///
/// 页面对象都在这张表里，但**互相之间不引用**：
/// 谁要切页就发 <c>NavigationRequestMessage</c>，外壳查到对象之后只做两件事——
/// 把它交给 <c>StackContent</c> 做转场、发 <c>PageActivatedMessage</c> 让页面自己加载。
/// 页面拿不到别的页面，也就不可能去调别人的方法。
///
/// 这是组合根，不是 ViewModel：它只负责「按 Kind 找到实例」，
/// 业务状态全部在各自的页面与 <c>Services.Runtime</c> 里。
/// </summary>
public sealed class PageCatalog
{
    private readonly Dictionary<MusicPage, PageViewModel> _pages = [];

    public static PageCatalog Current { get; } = new();

    /// <summary>当前显示的页面。只给 Content 绑定用，不参与任何业务调用。</summary>
    public PageViewModel? CurrentPage { get; private set; }

    public MusicPage CurrentKind => CurrentPage?.Kind ?? MusicPage.Home;

    public IEnumerable<PageViewModel> All => _pages.Values;

    public void Register(PageViewModel page) => _pages[page.Kind] = page;

    public PageViewModel this[MusicPage kind] => _pages[kind];

    /// <summary>只切对象、不发加载消息（自检把界面摆到某一页再断言时用）。</summary>
    public void SetCurrent(MusicPage kind)
    {
        if (!_pages.TryGetValue(kind, out var page))
            return;

        var changed = !ReferenceEquals(CurrentPage, page);
        CurrentPage = page;

        if (changed)
            CurrentPageChanged?.Invoke(this, kind);
    }

    public PageViewModel? Find(MusicPage kind) => _pages.GetValueOrDefault(kind);

    /// <summary>
    /// 切到某一页并等它加载完。返回 true 表示真的换了页（不是「已经在这一页」）。
    ///
    /// 加载由页面自己响应 <c>PageActivatedMessage</c> 完成，这里拿到的只是
    /// 页面塞回消息里的任务——外壳全程没有碰过页面的方法。
    /// </summary>
    public async Task<bool> ActivateAsync(MusicPage kind, bool force)
    {
        if (!_pages.TryGetValue(kind, out var page))
            return false;

        return await ActivateAsync(page, force);
    }

    /// <summary>历史回退时用：目标页已经确定，不再按 Kind 查表。</summary>
    public async Task<bool> ActivateAsync(PageViewModel page, bool force)
    {
        var changed = !ReferenceEquals(CurrentPage, page);
        CurrentPage = page;

        if (changed)
            CurrentPageChanged?.Invoke(this, page.Kind);

        var message = new PageActivatedMessage(page.Kind, force);
        AppMessage.Send(message);
        await message.Completion;

        return changed;
    }

    public event EventHandler<MusicPage>? CurrentPageChanged;

    /// <summary>让所有页面作废缓存（登录、退出、歌单结构变了之后）。</summary>
    public void InvalidateAll()
    {
        foreach (var page in _pages.Values)
            page.Invalidate();
    }

    /// <summary>
    /// 把「闲置超过 idle 且不是当前页」的页面数据放掉，返回放掉了几页。
    ///
    /// 当前页永远跳过：用户正看着它，清空列表等于当着人的面把内容抹掉。
    /// 放掉之后页面自己作废加载标记，下次切回来照常重新加载。
    /// </summary>
    public int TrimIdlePages(TimeSpan idle)
    {
        var released = 0;

        foreach (var page in _pages.Values)
        {
            if (ReferenceEquals(page, CurrentPage))
                continue;

            if (page.ReleaseIdleData(idle))
                released++;
        }

        return released;
    }
}
