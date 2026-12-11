using System;
using System.IO;
using System.Text;
using Avalonia.Platform;

namespace IzumiMusic.Services;

/// <summary>
/// 把桌面条目和图标写进 XDG 数据目录，让系统媒体卡能显示「IzumiMusic + 图标」。
///
/// MPRIS 的 <c>DesktopEntry</c> 只是一个文件名，桌面环境拿它去
/// <c>$XDG_DATA_DIRS/applications</c> 里翻对应条目；翻不到就显示 Unknown。
/// 以前这一步靠 <c>Packaging/install-desktop.sh</c> 手动跑，忘了就一直是 Unknown，
/// 所以改成启动时自己检查一遍——已经是最新就一个字节都不写，
/// 免得每次启动都刷新 mtime（桌面会跟着重扫条目、图标闪一下）。
/// </summary>
public static class DesktopEntryInstaller
{
    private const string AssemblyName = "IzumiMusic";
    private const string EntryFileName = "izumimusic.desktop";
    private const string IconFileName = "izumimusic.png";

    /// <summary>启动时调用一次：该写的写，不该写的什么都不做。</summary>
    public static void Ensure() => Ensure(null);

    /// <param name="dataHome">
    /// 自检用：把文件写到指定目录，别动用户真实的 <c>~/.local/share</c>。
    /// 传 null 就按 XDG 规则找。
    /// </param>
    public static void Ensure(string? dataHome)
    {
        if (!OperatingSystem.IsLinux())
            return;

        try
        {
            var root = dataHome ?? DataHome();
            if (string.IsNullOrEmpty(root))
                return;

            var exec = CurrentExecutable();
            if (exec is null)
                return;

            WriteIfChanged(Path.Combine(root, "applications", EntryFileName), Encoding.UTF8.GetBytes(BuildEntry(exec)));
            WriteIfChanged(Path.Combine(root, "icons", "hicolor", "256x256", "apps", IconFileName), ReadAsset("Assets/app.png"));
        }
        catch (Exception ex)
        {
            // 家目录只读、磁盘满之类：媒体卡顶多显示成 Unknown，不该拖累启动。
            Console.WriteLine($"[desktop] 写桌面条目失败：{ex.Message}");
        }
    }

    // ---------------------------------------------------------------- 内容

    private static string BuildEntry(string exec)
    {
        using var stream = AssetLoader.Open(new Uri($"avares://{AssemblyName}/Assets/{EntryFileName}"));
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var template = reader.ReadToEnd().Replace("\r\n", "\n", StringComparison.Ordinal);

        var builder = new StringBuilder(template.Length + exec.Length);

        foreach (var line in template.Split('\n'))
        {
            if (line.Length == 0)
                continue;

            // Exec 一定要换成本机真实路径：条目里写的 izumimusic 只在装进 PATH 之后才成立。
            if (line.StartsWith("Exec=", StringComparison.Ordinal))
                builder.Append("Exec=").Append(QuoteExec(exec));
            else
                builder.Append(line);

            builder.Append('\n');
        }

        return builder.ToString();
    }

    /// <summary>按 desktop entry 规范给 Exec 加引号：空格、引号、反引号、$ 都要转义。</summary>
    private static string QuoteExec(string path)
    {
        var escaped = path
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal)
            .Replace("`", "\\`", StringComparison.Ordinal)
            .Replace("$", "\\$", StringComparison.Ordinal);

        return $"\"{escaped}\"";
    }

    /// <summary>当前进程的可执行文件。用 <c>dotnet IzumiMusic.dll</c> 跑时退到同目录的 apphost。</summary>
    private static string? CurrentExecutable()
    {
        var path = Environment.ProcessPath;

        if (!string.IsNullOrEmpty(path))
        {
            var name = Path.GetFileNameWithoutExtension(path);
            if (!string.Equals(name, "dotnet", StringComparison.OrdinalIgnoreCase))
                return path;
        }

        var apphost = Path.Combine(AppContext.BaseDirectory, AssemblyName);
        return File.Exists(apphost) ? apphost : null;
    }

    private static byte[] ReadAsset(string relative)
    {
        using var stream = AssetLoader.Open(new Uri($"avares://{AssemblyName}/{relative}"));
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray();
    }

    // ---------------------------------------------------------------- 落盘

    private static string? DataHome()
    {
        var xdg = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
        if (!string.IsNullOrEmpty(xdg))
            return xdg;

        var home = Environment.GetEnvironmentVariable("HOME");
        return string.IsNullOrEmpty(home) ? null : Path.Combine(home, ".local", "share");
    }

    private static void WriteIfChanged(string path, byte[] bytes)
    {
        if (File.Exists(path))
        {
            try
            {
                // 内容一致就别碰：mtime 一变，桌面会把图标重新加载一遍。
                if (new FileInfo(path).Length == bytes.Length &&
                    File.ReadAllBytes(path).AsSpan().SequenceEqual(bytes))
                {
                    return;
                }
            }
            catch (Exception)
            {
                // 读不出来就当不一致，下面重写一遍。
            }
        }

        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        // 先写临时文件再改名：桌面可能正好在读这个条目，半截文件会被当成坏条目。
        var temp = path + ".izumi-tmp";
        File.WriteAllBytes(temp, bytes);
        File.Move(temp, path, overwrite: true);
    }
}
