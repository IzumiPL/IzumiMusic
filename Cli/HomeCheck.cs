using System;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using IzumiMusic.Models;
using IzumiMusic.ViewModels;
using IzumiMusic.ViewModels.Pages;
using IzumiMusic.Views.Controls;

namespace IzumiMusic.Cli;

/// <summary>
/// 验证首页 / 电台页两处回归：
/// 1) 首页底部「同步你的音乐 / 扫码登录」只在未登录时出现；
/// 2) 电台页收成一张「正在放」的大卡：没有曲目表，封面按「没开台 → 耳机 / 开台 → 当前封面」切换。
///
/// 只改内存里的登录态、播放状态和 LyricsCover，不写配置、不发网络请求，
/// 跑完全部还原，自检进程随即退出，不影响用户真实数据。
/// </summary>
public static class HomeCheck
{
    public static async Task<int> RunAsync(Window window, MainViewModel vm)
    {
        // 等 Opened 和首页首轮布局，确保页面控件已经进可视树。
        await Task.Delay(600);

        var gate = await Dispatcher.UIThread.InvokeAsync(() => CheckGate(window, vm));
        if (gate != 0)
            return gate;

        // 电台页是换页时才建的视图，先切过去。
        await vm.SwitchToAsync(vm.RadioPage);
        await Task.Delay(900);

        var radio = await Dispatcher.UIThread.InvokeAsync(() => CheckRadio(window, vm));

        await vm.SwitchToAsync(vm.Home);

        if (radio != 0)
            return radio;

        Console.WriteLine("检查通过（首页登录引导按登录态显隐；电台页是一张卡、没有曲目表）。");
        return 0;
    }

    private static Control? Find(Window window, string name) => window.GetVisualDescendants()
        .OfType<Control>()
        .FirstOrDefault(c => c.Name == name);

    private static int CheckGate(Window window, MainViewModel vm)
    {
        var gate = Find(window, "LoginGate");
        if (gate is null)
            return Fail("找不到首页底部登录引导卡片 LoginGate");

        // 页面读的是共享的 AccountState（解耦之后不再读外壳），所以这里必须改那一份；
        // 光改 vm.IsLoggedIn 只会让外壳自己以为登录了，页面上的门禁纹丝不动。
        var account = Services.Runtime.AccountState.Current;
        var original = (account.IsLoggedIn, account.Nickname, account.Subtitle,
                        account.MembershipTag, account.IsVip, account.AvatarInitial);
        var originalShellLogin = vm.IsLoggedIn;

        try
        {
            vm.IsLoggedIn = false;
            account.Apply(false, "未登录", "登录后可听会员曲", "", false, "?");

            if (!gate.IsVisible)
                return Fail("未登录时「同步你的音乐」卡片应可见");
            Console.WriteLine("未登录：同步你的音乐 / 扫码登录 可见");

            vm.IsLoggedIn = true;
            account.Apply(true, "自检", "QQ 登录", "vip", true, "自");

            if (gate.IsVisible)
                return Fail("登录后「同步你的音乐」卡片应隐藏");
            Console.WriteLine("已登录：同步你的音乐 / 扫码登录 隐藏");
        }
        finally
        {
            vm.IsLoggedIn = originalShellLogin;
            account.Apply(original.IsLoggedIn, original.Nickname, original.Subtitle,
                          original.MembershipTag, original.IsVip, original.AvatarInitial);
        }

        return 0;
    }

    private static int CheckRadio(Window window, MainViewModel vm)
    {
        // 电台页不再铺曲目表：有 TrackList 就说明列表还留在页面上。
        if (window.GetVisualDescendants().OfType<TrackList>().Any())
            return Fail("电台页不该再有曲目表");

        var idle = Find(window, "RadioIdleIcon");
        var cover = Find(window, "RadioCoverImage");
        var playIcon = Find(window, "RadioPlayIcon");
        var pauseIcon = Find(window, "RadioPauseIcon");
        if (idle is null || cover is null || playIcon is null || pauseIcon is null)
            return Fail("找不到电台卡片的耳机 / 封面 / 播放键三层");

        var radio = vm.RadioPage;

        // 卡片读的是 PlaybackSnapshot（解耦之后不再读外壳），所以这里改快照、最后整份写回，
        // 而不是去改 vm 上的那几个镜像属性。
        var snapshot = Services.Runtime.PlaybackSnapshot.Current;
        var original = (snapshot.NowPlayingKey, snapshot.Track, snapshot.IsPlaying, snapshot.IsRadioMode,
                        snapshot.LyricsCover, snapshot.QueueCount, snapshot.Title, snapshot.Artist);

        try
        {
            // 没开台：只有耳机占位，卡片写着「听见更多好音乐」。
            // 同时把快照设成「在放别的歌单」——这是最容易出错的一种状态：
            // 卡片不归电台管，主按钮就该是播放键，不能跟着全局状态显示暂停。
            snapshot.Publish("", null, true, false, null, 0, "别人的歌", "别人的歌手");
            Dispatcher.UIThread.RunJobs();

            if (radio.OnAir || radio.HasCover)
                return Fail("没开台时卡片不该有曲目和封面");
            if (!idle.IsVisible || cover.IsVisible)
                return Fail("没开台时应只显示耳机占位");
            if (radio.TrackTitle != "听见更多好音乐")
                return Fail($"没开台时标题应回落，实际是「{radio.TrackTitle}」");
            if (radio.IsPlaying || !playIcon.IsVisible || pauseIcon.IsVisible)
                return Fail("没开台时就算别的歌单在放，主按钮也该是播放键");
            if (radio.PrimaryText != "开始收听")
                return Fail($"没开台时主按钮文案应是「开始收听」，实际是「{radio.PrimaryText}」");
            Console.WriteLine("没开台：耳机占位 + 「听见更多好音乐」，主按钮是播放键（不受全局播放状态影响）");

            // 开台：卡片换成当前这首，封面盖住耳机。上一步特意把播放态设成了 true，
            // 这里先落回「开台但暂停」，否则测不出「没在放」那一档。
            var row = new TrackRow(1, new Track { Mid = "homecheck", Name = "自检占位" });
            var art = new RenderTargetBitmap(new PixelSize(2, 2), new Vector(96, 96));
            snapshot.Publish("homecheck", row, false, true, art, 3, "自检占位", "自检歌手");
            Dispatcher.UIThread.RunJobs();

            if (!radio.OnAir || !radio.HasCover)
                return Fail("开台后卡片应显示当前曲目和封面");
            if (!cover.IsVisible || idle.IsVisible)
                return Fail("封面就绪后应盖住耳机占位");
            if (radio.TrackTitle != "自检占位")
                return Fail($"开台后标题应是当前曲目，实际是「{radio.TrackTitle}」");
            if (radio.IsPlaying || !playIcon.IsVisible || pauseIcon.IsVisible)
                return Fail("开台但没在放时主按钮应是播放键");

            // 真在放：主按钮换成暂停键。
            snapshot.Publish("homecheck", row, true, true, art, 3, "自检占位", "自检歌手");
            Dispatcher.UIThread.RunJobs();
            if (!radio.IsPlaying || playIcon.IsVisible || !pauseIcon.IsVisible)
                return Fail("电台在放时主按钮应换成暂停键");

            Console.WriteLine("开台：当前曲目 + 封面，耳机占位隐藏，主按钮随播放 / 暂停切换");
        }
        finally
        {
            snapshot.Publish(original.NowPlayingKey, original.Track, original.IsPlaying, original.IsRadioMode,
                             original.LyricsCover, original.QueueCount, original.Title, original.Artist);
        }

        return 0;
    }

    private static int Fail(string why)
    {
        Console.WriteLine($"检查失败：{why}");
        return 1;
    }
}
