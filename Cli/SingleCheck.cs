using System;
using System.IO;
using System.Threading;
using IzumiMusic.Services;

namespace IzumiMusic.Cli;

/// <summary>
/// --singlecheck：验证两件「用户不提就应该默默做好」的事。
///
/// 1) 单实例闸门：再启动一次不该起新进程，而把激活请求送进已经在跑的那份。
///    这条链断了的表现就是——点系统媒体卡会多出一个空播放器，那张卡上的上一首/下一首
///    对着一个没有队列的播放器，按了当然没反应。
/// 2) 桌面条目自动安装：媒体卡要显示名字和图标，全靠 XDG 目录里有那份 .desktop。
///    这里写进临时目录，不碰用户真实的 ~/.local/share。
/// </summary>
public static class SingleCheck
{
    public static int Run()
    {
        var socketName = $"izumi-singlecheck-{Environment.ProcessId}";

        if (!CheckSingleInstance(socketName))
            return 1;

        if (!CheckDesktopEntry())
            return 2;

        Console.WriteLine("检查通过：单实例闸门能转发激活请求，桌面条目与图标会自动装好且不重复写盘。");
        return 0;
    }

    // ---------------------------------------------------------------- 单实例

    private static bool CheckSingleInstance(string socketName)
    {
        var activated = 0;

        var first = SingleInstance.TryAcquire(() => Interlocked.Increment(ref activated), out var primary, socketName);
        if (first != SingleInstance.AcquireResult.Primary || primary is null)
        {
            Console.WriteLine($"第一份没抢到闸门（{first}），单实例没生效。");
            return false;
        }

        Console.WriteLine("第一份拿到闸门");

        try
        {
            var second = SingleInstance.TryAcquire(() => { }, out var other, socketName);
            if (second != SingleInstance.AcquireResult.AlreadyRunning || other is not null)
            {
                Console.WriteLine($"第二份本该被挡下，实际是 {second}——桌面点一下就会多开一个进程。");
                return false;
            }

            // 请求是走 socket 送的，给它一点时间落到回调里。
            for (var i = 0; i < 100 && Volatile.Read(ref activated) == 0; i++)
                Thread.Sleep(20);

            if (Volatile.Read(ref activated) == 0)
            {
                Console.WriteLine("第二份被挡下了，但第一份没收到激活请求——窗口不会自己跳出来。");
                return false;
            }

            Console.WriteLine("第二份被挡下，第一份收到激活请求");
            return true;
        }
        finally
        {
            primary.Dispose();
        }
    }

    // ---------------------------------------------------------------- 桌面条目

    private static bool CheckDesktopEntry()
    {
        // 不用 /tmp 的固定名字：同一台机器上可能同时跑两份自检。
        var root = Path.Combine(Path.GetTempPath(), "izumi-singlecheck-" + Guid.NewGuid().ToString("N")[..8]);

        try
        {
            DesktopEntryInstaller.Ensure(root);

            var entry = Path.Combine(root, "applications", "izumimusic.desktop");
            if (!File.Exists(entry))
            {
                Console.WriteLine("桌面条目没写出来：" + entry);
                return false;
            }

            var text = File.ReadAllText(entry);
            foreach (var required in new[] { "Name=IzumiMusic", "Icon=izumimusic", "StartupWMClass=IzumiMusic", "Exec=\"" })
            {
                if (!text.Contains(required, StringComparison.Ordinal))
                {
                    Console.WriteLine($"桌面条目缺了「{required}」：\n{text}");
                    return false;
                }
            }

            // Exec 必须指向本机的真实可执行文件，否则双击图标会「找不到命令」。
            var exec = Environment.ProcessPath;
            if (exec is not null && !text.Contains(Path.GetFileName(exec), StringComparison.Ordinal))
            {
                Console.WriteLine($"Exec 没指向当前可执行文件（{exec}）：\n{text}");
                return false;
            }

            var icon = Path.Combine(root, "icons", "hicolor", "256x256", "apps", "izumimusic.png");
            if (!File.Exists(icon) || new FileInfo(icon).Length == 0)
            {
                Console.WriteLine("图标没写出来：" + icon);
                return false;
            }

            Console.WriteLine($"桌面条目已就位：Exec 指向 {exec}，图标 {new FileInfo(icon).Length / 1024} KB");

            // 幂等：内容没变就不该再写一次（mtime 一变，桌面会把图标重新加载一遍）。
            // 先把 mtime 拨到很久以前，再调一次——真写了的话 mtime 会变成现在。
            var sentinel = new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(entry, sentinel);
            DesktopEntryInstaller.Ensure(root);

            if (File.GetLastWriteTimeUtc(entry) != sentinel)
            {
                Console.WriteLine("内容没变却又写了一遍桌面条目（mtime 被刷新）。");
                return false;
            }

            Console.WriteLine("重复启动不会重写桌面条目");
            return true;
        }
        finally
        {
            try
            {
                if (Directory.Exists(root))
                    Directory.Delete(root, true);
            }
            catch (Exception)
            {
            }
        }
    }
}
