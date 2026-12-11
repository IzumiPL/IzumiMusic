using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using IzumiMusic.Services.QQMusic;
using IzumiMusic.Models;

namespace IzumiMusic.Cli;

/// <summary>
/// 命令行扫码登录。
///
/// 二维码走「存成图片再交给系统看图程序」，不在终端里画字符：
/// 图片是 470×470，就算按半块字符压缩到 40 行以内，
/// 每个模块不足两个像素，手机根本扫不出来。糊的二维码只会浪费用户时间。
///
/// 真正的扫码界面在 Avalonia 里（登录面板），这里只是无 GUI 环境的兜底。
/// </summary>
public static class QrLoginCli
{
    public static async Task<int> RunAsync(QrProvider provider, bool openImage)
    {
        IQrLoginSession qr;
        Console.WriteLine($"正在申请{(provider == QrProvider.Qq ? " QQ " : "微信")}二维码…");
        try
        {
            qr = provider == QrProvider.Qq
                ? await QqQrLogin.StartAsync()
                : await WeChatQrLogin.StartAsync();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"失败：{ex.Message}");
            return 1;
        }

        using (qr)
        {
            // QQ 下发的是 PNG，微信是 JPEG，扩展名别写死。
            var ext = provider == QrProvider.Qq ? "png" : "jpg";
            var path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(), $"izumi-qr-{provider}-{DateTime.Now:HHmmss}.{ext}");
            await File.WriteAllBytesAsync(path, qr.Image);
            var full = System.IO.Path.GetFullPath(path);

            Console.WriteLine();
            Console.WriteLine($"二维码已保存：{full}");
            if (openImage)
                TryOpen(full);
            Console.WriteLine(provider == QrProvider.Qq
                ? "用手机 QQ「扫一扫」扫描，二维码约两分钟有效。"
                : "用微信「扫一扫」扫描，二维码约两分钟有效。");
            Console.WriteLine();

            using var cts = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) =>
            {
                e.Cancel = true; // 让它自己退，别直接杀进程，否则会话来不及释放。
                cts.Cancel();
            };

            var lastMessage = "等待扫码";
            Console.WriteLine("  · 等待扫码");
            while (!cts.IsCancellationRequested)
            {
                QrStatus status;
                try
                {
                    status = await qr.PollOnceAsync(cts.Token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"轮询出错：{ex.Message}");
                    return 1;
                }

                // 状态文案变了才打一行，否则长轮询会把终端刷满。
                if (status.Message != lastMessage)
                {
                    Console.WriteLine($"  · {status.Message}");
                    lastMessage = status.Message;
                }

                if (status.State == QrState.Confirmed && status.Code is { Length: > 0 } code)
                {
                    Console.WriteLine();
                    Console.WriteLine("正在换取登录态…");
                    return await CompleteAsync(code, provider);
                }

                if (status.State == QrState.Expired)
                {
                    Console.WriteLine("二维码已过期，请重新执行。");
                    return 2;
                }

                if (status.State == QrState.Failed)
                    return 1;
            }

            Console.WriteLine("已取消。");
            return 3;
        }
    }

    private static async Task<int> CompleteAsync(string code, QrProvider provider)
    {
        try
        {
            var session = provider == QrProvider.Qq
                ? await QQMusicClient.LoginByQqCodeAsync(code)
                : await QQMusicClient.LoginByWeChatCodeAsync(code);
            QQMusicClient.SetAccount(session);

            var info = await QQMusicClient.QueryAccountAsync();
            session.Membership = info?.Membership ?? "unknown";

            Console.WriteLine($"登录成功：{session.Nickname}（{session.Uin}）");
            Console.WriteLine($"会员：{session.MembershipText}" +
                              (session.CanRefresh ? "，已保存续期凭证" : ""));
            if (session.ExpiresAt > 0)
            {
                var left = DateTimeOffset.FromUnixTimeSeconds(session.ExpiresAt) - DateTimeOffset.UtcNow;
                Console.WriteLine($"密钥剩余：{(int)left.TotalDays} 天");
            }
            Console.WriteLine($"凭证：{CredentialStore.Path}");
            return 0;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"登录失败：{ex.Message}");
            return 1;
        }
    }

    private static void TryOpen(string path)
    {
        try
        {
            var (cmd, arg) = OperatingSystem.IsWindows()
                ? ("explorer", path)
                : OperatingSystem.IsMacOS()
                    ? ("open", path)
                    : ("xdg-open", path);

            Process.Start(new ProcessStartInfo(cmd, arg) { UseShellExecute = false });
        }
        catch (Exception)
        {
            // 没有图形环境或没装看图程序都很正常，路径已经打印过了。
        }
    }
}
