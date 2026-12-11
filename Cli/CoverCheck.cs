using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using IzumiMusic.Models;
using IzumiMusic.Services;
using IzumiMusic.Services.QQMusic;
using IzumiMusic.ViewModels;
using SkiaSharp;

namespace IzumiMusic.Cli;

/// <summary>
/// 歌单封面同步到账号的端到端检查。
///
/// 这条链路会真的写账号, 所以自建一个临时歌单来跑: 建 → 传图 → 写进歌单 → 读回来确认 → 删掉。
/// 任何时候退出都会在 finally 里清理, 用户的歌单和本地映射都还原。
/// </summary>
public static class CoverCheck
{
    public static async Task<int> RunAsync(MainViewModel vm)
    {
        if (!vm.IsLoggedIn)
        {
            Console.WriteLine("未登录, 跳过封面同步检查。");
            return 0;
        }

        // 提示条宿主 Loaded 之后才注册, 换封面的成功/失败都要用它, 先等一等。
        for (var i = 0; i < 100 && InfoBarService.InfoBarManager is null; i++)
            await Task.Delay(100);

        var backupCovers = new Dictionary<string, string>(AppSettings.Current.PlaylistCovers, StringComparer.Ordinal);
        var coverPath = Path.Combine(Path.GetTempPath(), "izumi-cover-check.jpg");

        long tid = 0;
        try
        {
            WriteTestJpeg(coverPath);

            var name = $"Izumi封面{DateTime.Now:HHmmss}";
            tid = await QQMusicClient.CreatePlaylistAsync(name);
            Console.WriteLine($"临时歌单: {name} (tid={tid})");

            // 刚建好的歌单要等列表刷新才有 dirId, 写接口只认 dirId。
            var dirId = await WaitForDirIdAsync(tid);
            if (dirId == 0)
            {
                Console.WriteLine("等不到新歌单的 dirId, 放弃。");
                return 2;
            }
            Console.WriteLine($"dirId={dirId}");

            // 走界面那条路: 选中歌单 → 换封面。内部是 上传 + 写歌单 + 存本地映射。
            await vm.ShowPageAsync(MusicPage.Playlists);
            await vm.PlaylistsPage.LoadAsync(force: true);
            for (var i = 0; i < 100 && vm.PlaylistsPage.SelectedPlaylist is null && vm.IsBusy; i++)
                await Task.Delay(150);

            var row = vm.Playlists.FirstOrDefault(p => p.Brief.DissId == tid);
            if (row is null)
            {
                Console.WriteLine("歌单页里没找到刚建的歌单。");
                return 3;
            }

            await vm.PlaylistsPage.SelectPlaylistCommand.ExecuteAsync(row);
            await Task.Delay(400);

            if (!await vm.PlaylistsPage.ApplySelectedCoverAsync(coverPath))
            {
                Console.WriteLine("换封面失败(上面应该有提示条说明了原因)。");
                return 4;
            }

            if (!string.Equals(AppSettings.Current.GetPlaylistCover(tid), coverPath, StringComparison.OrdinalIgnoreCase))
            {
                Console.WriteLine("本地映射没写进去。");
                return 5;
            }

            // 关键一步: 服务端读回来, 确认封面真的换了, 而不是只改了本机。
            var meta = await QQMusicClient.GetPlaylistMetaAsync(dirId);
            var cover = meta?.CoverUrl ?? "";
            Console.WriteLine($"账号里的封面: {(cover.Length > 0 ? cover : "(空)")}");
            if (cover.Length == 0)
            {
                Console.WriteLine("QQ 音乐那边没有封面, 没同步上去。");
                return 6;
            }

            Console.WriteLine("通过: 封面已上传并写进歌单, 本地也记了一份");
            return 0;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"封面检查异常: {ex.Message}");
            return 9;
        }
        finally
        {
            // 删临时歌单。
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

            // 还原本地映射, 顺手让歌单页按还原后的名单重拉。
            AppSettings.Current.PlaylistCovers.Clear();
            foreach (var (key, value) in backupCovers)
                AppSettings.Current.PlaylistCovers[key] = value;
            AppSettings.Current.Save();

            try
            {
                if (File.Exists(coverPath))
                    File.Delete(coverPath);
            }
            catch (IOException)
            {
                // 临时图删不掉不影响结论。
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

    /// <summary>轮询列表直到新歌单带上 dirId。新建之后服务端有时要一两秒才给。</summary>
    private static async Task<long> WaitForDirIdAsync(long tid)
    {
        for (var i = 0; i < 15; i++)
        {
            var brief = (await QQMusicClient.GetMyPlaylistsAsync()).FirstOrDefault(p => p.DissId == tid);
            if (brief is { DirId: > 0 })
                return brief.DirId;
            await Task.Delay(600);
        }
        return 0;
    }

    /// <summary>造一张纯色 256×256 JPEG 当封面, 不往仓库里塞测试图。</summary>
    private static void WriteTestJpeg(string path)
    {
        using var bitmap = new SKBitmap(256, 256);
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(new SKColor(0x89, 0x52, 0xEE));
        }

        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Jpeg, 92);
        File.WriteAllBytes(path, data.ToArray());
    }
}
