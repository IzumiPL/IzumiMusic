using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using IzumiMusic.Models;
using IzumiMusic.Services.Runtime;
using IzumiMusic.ViewModels;

namespace IzumiMusic.Cli;

/// <summary>
/// 播放条那颗心的同步，以及「添加到」判重用的歌单索引。
///
/// 1) 心的样式绑 <c>IsCurrentLiked</c> / <c>LikedData</c> / <c>LikedToolTip</c>，
///    值全部来自共享索引 <see cref="LikedCatalog"/>。索引有三个写入口
///    （心形按钮、曲目行右键、播放条 More 的「添加到」），
///    以前只有「点心形」那条路自己发通知，于是从菜单加进「我喜欢」之后
///    索引变了、心还是空心。这里对「正在播的那首」改索引，要求三个属性都发通知；
///    改别的歌则一个都不许发——播放条只关心正在播的这首。
/// 2) 判重：写接口对重复项是幂等的（见 <c>--addprobe</c> 的实测输出），
///    界面只能自己知道「这首在不在歌单里」。索引的登记 / 加减在这里钉住。
///
/// 不碰账号数据：用的是 <c>izumi-likeprobe</c> 这类假 mid，跑完就撤。
/// </summary>
public static class LikeCheck
{
    private const string ProbeMid = "izumi-likeprobe";
    private const string OtherMid = "izumi-likeprobe-other";
    private const string AddedMid = "izumi-likeprobe-added";

    /// <summary>假的歌单编号，不会和真实歌单撞上。</summary>
    private const long ProbeDissId = 424242;

    public static int Run(MainViewModel vm)
    {
        var ok = true;
        var previous = vm.CurrentTrack;

        try
        {
            // 假一首「正在播的」：只给 mid，专辑 / 封面留空，不会去联网取图。
            vm.CurrentTrack = new TrackRow(1, new Track { Id = 900001, Mid = ProbeMid, Name = "自检 · 心跳" });

            var seen = new List<string>();
            void Watch(object? sender, PropertyChangedEventArgs e)
            {
                if (e.PropertyName is not null)
                    seen.Add(e.PropertyName);
            }

            vm.PropertyChanged += Watch;
            try
            {
                // 先把基线清干净：Set 的值没变时不会广播，不清的话「加进来」那一步会空跑。
                LikedCatalog.Current.Set(ProbeMid, false);
                LikedCatalog.Current.Set(OtherMid, false);

                seen.Clear();
                LikedCatalog.Current.Set(ProbeMid, true);
                ok &= Expect(seen, "正在播的这首进「我喜欢」", "IsCurrentLiked", "LikedData", "LikedToolTip");
                if (!vm.IsCurrentLiked)
                {
                    Console.WriteLine("索引里已经收藏了，IsCurrentLiked 还是 false。");
                    ok = false;
                }
                if (!vm.LikedToolTip.Contains("移除", StringComparison.Ordinal))
                {
                    Console.WriteLine($"心形提示是「{vm.LikedToolTip}」，应为「从我喜欢移除」。");
                    ok = false;
                }

                // 别的歌改了收藏，播放条不该跟着闪——它只显示正在播的这首。
                seen.Clear();
                LikedCatalog.Current.Set(OtherMid, true);
                if (seen.Count > 0)
                {
                    Console.WriteLine($"别的歌变了却通知了播放条：{string.Join(" / ", seen)}");
                    ok = false;
                }

                // 登录 / 退出会把整份索引换掉（空 mid），正在播的这首也要重算。
                seen.Clear();
                LikedCatalog.Current.Refresh();
                ok &= Expect(seen, "整份索引刷新", "IsCurrentLiked", "LikedData", "LikedToolTip");

                seen.Clear();
                LikedCatalog.Current.Set(ProbeMid, false);
                ok &= Expect(seen, "从「我喜欢」移除正在播的这首", "IsCurrentLiked", "LikedData");
                if (vm.IsCurrentLiked)
                {
                    Console.WriteLine("取消收藏之后 IsCurrentLiked 还是 true。");
                    ok = false;
                }
            }
            finally
            {
                vm.PropertyChanged -= Watch;
                LikedCatalog.Current.Set(ProbeMid, false);
                LikedCatalog.Current.Set(OtherMid, false);
            }

            // ------------------------------------------------------------ 判重索引
            PlaylistCatalog.Current.SetMids(ProbeDissId, [ProbeMid, OtherMid]);
            if (!PlaylistCatalog.Current.TryGetMids(ProbeDissId, out var mids) || !mids.Contains(ProbeMid))
            {
                Console.WriteLine("整份登记之后，索引里查不到其中的歌。");
                ok = false;
            }

            PlaylistCatalog.Current.NoteSong(ProbeDissId, AddedMid, present: true);
            if (!PlaylistCatalog.Current.TryGetMids(ProbeDissId, out mids) || !mids.Contains(AddedMid))
            {
                Console.WriteLine("加歌成功之后，新加的那首没有进索引——重复添加还是拦不住。");
                ok = false;
            }

            PlaylistCatalog.Current.NoteSong(ProbeDissId, ProbeMid, present: false);
            if (PlaylistCatalog.Current.TryGetMids(ProbeDissId, out mids) && mids.Contains(ProbeMid))
            {
                Console.WriteLine("移除之后，索引里还留着这首。");
                ok = false;
            }

            // 没登记过的歌单是「不知道」，不是「空」——拿空的去判重会把所有添加都当成新歌。
            if (PlaylistCatalog.Current.TryGetMids(ProbeDissId + 1, out _))
            {
                Console.WriteLine("没登记过的歌单被当成已登记，判重会误拦。");
                ok = false;
            }

            Console.WriteLine(ok ? "喜欢 / 判重检查通过。" : "喜欢 / 判重检查失败。");
            return ok ? 0 : 1;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"喜欢 / 判重检查异常：{ex.Message}");
            return 4;
        }
        finally
        {
            vm.CurrentTrack = previous;
        }
    }

    /// <summary>要求这几个属性都发过通知，缺一个就画出是哪个。</summary>
    private static bool Expect(List<string> seen, string step, params string[] properties)
    {
        var missing = properties.Where(name => !seen.Contains(name)).ToList();
        if (missing.Count == 0)
        {
            Console.WriteLine($"  {step}：通知 {string.Join(" / ", properties)}");
            return true;
        }

        Console.WriteLine($"  {step}：少了 {string.Join(" / ", missing)}（只收到 {string.Join(" / ", seen)}）");
        return false;
    }
}
