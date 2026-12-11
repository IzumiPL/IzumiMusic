using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace IzumiMusic.Services.QQMusic;

/// <summary>
/// 扫码登录的现场记录。
///
/// 扫码换票失败几乎全发生在 302 之间：浏览器里点两下就过去的东西，在代码里是三四个
/// 主机之间的跳转，加上十几条 <c>Set-Cookie</c>。界面上只能显示一句话，靠用户复述
/// 排查效率极低——所以这里把整条链路写进文件：每一跳落点、每条 Cookie 的名字和域、
/// 响应体里的关键标记。
///
/// 只记**名字**不记**值**：票据本身就是凭证，日志落在明文文件里没有意义地扩大暴露面。
/// </summary>
internal static class QrLog
{
    private const string AppDir = "IzumiMusic";
    private const string FileName = "login.log";

    /// <summary>界面里那一句话最多带几跳，多了会盖住重点。</summary>
    private const int TrailLimit = 6;

    private static readonly object Gate = new();
    private static readonly List<string> Trail = new();
    private static bool _broken;

    public static string Path
    {
        get
        {
            var root = Environment.GetFolderPath(
                Environment.SpecialFolder.ApplicationData,
                Environment.SpecialFolderOption.Create);
            return System.IO.Path.Combine(root, AppDir, FileName);
        }
    }

    /// <summary>开始一次新的登录，清空上一轮。</summary>
    public static void Begin(string title)
    {
        lock (Gate)
        {
            Trail.Clear();
            _broken = false;

            try
            {
                var path = Path;
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
                File.WriteAllText(
                    path,
                    $"===== {title} @ {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss} ====={Environment.NewLine}",
                    new UTF8Encoding(false));
            }
            catch (Exception)
            {
                // 写不了日志不该影响登录本身。
                _broken = true;
            }
        }
    }

    /// <summary>记一条。带 <c>trail: true</c> 的会同时进「界面摘要」。</summary>
    public static void Write(string line, bool trail = false)
    {
        lock (Gate)
        {
            if (trail)
            {
                Trail.Add(line);
                if (Trail.Count > TrailLimit)
                    Trail.RemoveAt(0);
            }

            if (_broken)
                return;

            try
            {
                File.AppendAllText(
                    Path,
                    $"{DateTimeOffset.Now:HH:mm:ss.fff}  {line}{Environment.NewLine}",
                    new UTF8Encoding(false));
            }
            catch (Exception)
            {
                _broken = true;
            }
        }
    }

    /// <summary>最近几跳的摘要，拼在失败信息里。</summary>
    public static string Summary()
    {
        lock (Gate)
        {
            return Trail.Count == 0 ? "" : string.Join(" → ", Trail);
        }
    }

    /// <summary>页面原文的落盘位置，给人看的。</summary>
    public static string PagePath
    {
        get
        {
            var dir = System.IO.Path.GetDirectoryName(Path)!;
            return System.IO.Path.Combine(dir, "login-page.html");
        }
    }

    /// <summary>
    /// 把换票失败时落到的页面原样存下来。
    ///
    /// 授权页长什么样只能从真实响应里看：它按登录态渲染不同的块，而两个块的体积可能一样，
    /// 光看字节数和关键词判断不出来。留着原文，下次能直接照着写提交逻辑。
    /// </summary>
    public static void DumpPage(string tag, string url, string html)
    {
        if (html.Length == 0)
            return;

        lock (Gate)
        {
            try
            {
                File.WriteAllText(
                    PagePath,
                    $"<!-- {tag} @ {DateTimeOffset.Now:HH:mm:ss} {url} -->{Environment.NewLine}{html}",
                    new UTF8Encoding(false));
            }
            catch (Exception)
            {
                // 同上，失败不影响登录。
            }
        }
    }
}
