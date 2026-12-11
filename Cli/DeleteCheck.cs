using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using IzumiMusic.Models;
using IzumiMusic.Services;
using IzumiMusic.Services.QQMusic;
using IzumiMusic.ViewModels;

namespace IzumiMusic.Cli;

/// <summary>
/// 删除歌单的端到端检查。
///
/// 真的会动账号, 所以先建一张临时歌单来删: 建 → 选中 → 走界面的删除入口 → 服务端确认没这张了。
/// 顺带验证内置的「我喜欢」删不掉、本地记的封面映射跟着清掉。
/// 任何时候退出都在 finally 里收拾干净。
/// </summary>
public static class DeleteCheck
{
    public static async Task<int> RunAsync(MainViewModel vm)
    {
        if (!vm.IsLoggedIn)
        {
            Console.WriteLine("未登录, 跳过删除歌单检查。");
            return 0;
        }

        // 成功 / 失败提示都走 InfoBar, 宿主 Loaded 之后才注册。
        for (var i = 0; i < 100 && InfoBarService.InfoBarManager is null; i++)
            await Task.Delay(100);

        var backupCovers = new Dictionary<string, string>(AppSettings.Current.PlaylistCovers, StringComparer.Ordinal);
        var coverPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "izumi-delete-check.jpg");

        long tid = 0;
        try
        {
            // 内置歌单不能被删: 这条不碰网络, 先确认拦得住。
            try
            {
                await QQMusicClient.DeletePlaylistByDirIdAsync(QQMusicClient.FavoriteDirId);
                Console.WriteLine("「我喜欢」竟然被删了, 不该发生。");
                return 2;
            }
            catch (QQMusicException ex)
            {
                Console.WriteLine($"内置歌单已挡住: {ex.Message}");
            }

            var name = $"Izumi删除{DateTime.Now:HHmmss}";
            tid = await QQMusicClient.CreatePlaylistAsync(name);
            Console.WriteLine($"临时歌单: {name} (tid={tid})");

            // 给它挂一条本地封面映射, 删完这条应该跟着消失。
            System.IO.File.WriteAllBytes(coverPath, [0xFF, 0xD8, 0xFF, 0xD9]);
            AppSettings.Current.SetPlaylistCover(tid, coverPath);

            await vm.ShowPageAsync(MusicPage.Playlists);
            await vm.PlaylistsPage.LoadAsync(force: true);

            PlaylistRow? row = null;
            for (var i = 0; i < 20 && row is null; i++)
            {
                row = vm.Playlists.FirstOrDefault(p => p.Brief.DissId == tid);
                if (row is null)
                    await Task.Delay(600);
            }

            if (row is null)
            {
                Console.WriteLine("歌单页里没找到刚建的歌单。");
                return 3;
            }

            await vm.PlaylistsPage.SelectPlaylistCommand.ExecuteAsync(row);
            Console.WriteLine($"已选中: {row.Name} (dirId={row.Brief.DirId})");

            if (!await vm.PlaylistsPage.DeleteSelectedAsync())
            {
                Console.WriteLine("删除失败(上面应该有提示条说明了原因)。");
                return 4;
            }

            // 服务端那边真的没了。
            var remains = (await QQMusicClient.GetMyPlaylistsAsync()).Any(p => p.DissId == tid);
            Console.WriteLine($"账号里还有这张歌单: {(remains ? "是" : "否")}");
            if (remains)
                return 5;

            // 集合里的那一行也没了。
            if (vm.Playlists.Any(p => p.Brief.DissId == tid))
            {
                Console.WriteLine("歌单页的列表里还留着这一行。");
                return 6;
            }

            // 选中项得挪开, 不能还指着已经删掉的那张。
            if (vm.PlaylistsPage.SelectedPlaylist?.Brief.DissId == tid)
            {
                Console.WriteLine("选中项还停在已删除的歌单上。");
                return 7;
            }

            // 本地封面映射跟着清掉。
            if (AppSettings.Current.PlaylistCovers.ContainsKey(tid.ToString()))
            {
                Console.WriteLine("本地封面映射没清掉。");
                return 8;
            }

            tid = 0;
            Console.WriteLine($"当前选中: {vm.PlaylistsPage.SelectedPlaylist?.Name ?? "(没有歌单)"}");
            Console.WriteLine("通过: 歌单已删除, 列表 / 选中项 / 本地映射都跟着更新");
            return 0;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"删除检查异常: {ex.Message}");
            return 9;
        }
        finally
        {
            // 中途失败也要把临时歌单清掉, 别把用户的账号弄脏。
            if (tid > 0)
            {
                try
                {
                    await QQMusicClient.DeletePlaylistAsync(tid);
                    Console.WriteLine("临时歌单已删除");
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"临时歌单没删掉, 请手动删除 tid={tid}: {ex.Message}");
                }
            }

            AppSettings.Current.PlaylistCovers.Clear();
            foreach (var (key, value) in backupCovers)
                AppSettings.Current.PlaylistCovers[key] = value;
            AppSettings.Current.Save();

            try
            {
                if (System.IO.File.Exists(coverPath))
                    System.IO.File.Delete(coverPath);
            }
            catch (System.IO.IOException)
            {
                // 临时文件删不掉不影响结论。
            }

            try
            {
                await vm.PlaylistsPage.LoadAsync(force: true);
            }
            catch (Exception)
            {
                // 收尾时列表拉不动也无所谓。
            }
        }
    }
}
