using System;
using IzumiMusic.Services.Runtime;

namespace IzumiMusic.Services;

/// <summary>
/// 闲置数据定期释放。
///
/// 「翻过的列表、滚过的封面」在用户切走之后就只是内存里的垃圾：一张 264px 的卡片封面
/// 解下来 280KB，一屏日推就有几十张；本地库那三千多行也整份挂在页面里。这些都不该
/// 一直留着——但也不该一切页就扔：多数时候用户是来回切，每次都重拉既费流量又闪一下。
///
/// 折中是按「闲置时长」处理：超过 <see cref="IdleFor"/> 没再被用到的封面从缓存里摘掉，
/// 没再被切到的页面把曲目行与自己的卡片放掉（<c>Loaded</c> 一起作废），下次切回来
/// 走原本的加载路径重新取。
///
/// 时长写死 5 分钟, 不开设置项: 这是个 "省内存" 的兜底, 不是一个用户真的会去调的偏好.
/// 摆到设置页只会多一行没人看的下拉, 还得为 "0 = 不释放" 这种状态维护一条分支.
///
/// 只做「摘引用」，不 Dispose 位图：界面上可能还有一行正显示着它，主动释放会让那一行
/// 变空白甚至抛异常。摘掉之后等最后一个持有者（行、页面）也不抱它，GC 会连
/// Skia 那边的非托管位图一起回收。
/// </summary>
public static class IdleRelease
{
    /// <summary>闲置多久算 "不用了". 切走五分钟再回来, 重新拉一次不算打扰.</summary>
    public const int IdleMinutes = 5;

    /// <summary>当前策略的闲置时长。</summary>
    public static TimeSpan IdleFor { get; } = TimeSpan.FromMinutes(IdleMinutes);

    /// <summary>最近一次扫描放掉的封面数。</summary>
    public static int LastReleasedImages { get; private set; }

    /// <summary>最近一次扫描放掉的页面数。</summary>
    public static int LastReleasedPages { get; private set; }

    /// <summary>累计扫描次数。自检靠它确认扫描真的在跑（而不是「刚好没东西可放」）。</summary>
    public static int Sweeps { get; private set; }

    /// <summary>
    /// 扫一遍。<paramref name="idle"/> 不给就用 <see cref="IdleFor"/>（自检会传一个很短的）。
    /// 返回是否真的放掉了东西——调用方据此决定要不要顺手把内存还给系统。
    /// </summary>
    public static bool Sweep(TimeSpan? idle = null)
    {
        var span = idle ?? IdleFor;
        Sweeps++;

        LastReleasedImages = RemoteImage.TrimIdle(span);
        LastReleasedPages = PageCatalog.Current.TrimIdlePages(span);

        return LastReleasedImages > 0 || LastReleasedPages > 0;
    }
}
