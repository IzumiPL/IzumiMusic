using System;
using System.IO;
using System.Text.Json;
using IzumiMusic.Services;

namespace IzumiMusic.Services.QQMusic;

/// <summary>
/// 凭证落盘。
///
/// 存的是 <c>qm_keyst</c>，等价于账号密码，所以文件权限收到 0600（只有本人可读写）。
/// 位置跟随平台惯例：Linux 在 <c>~/.config/IzumiMusic/session.json</c>，
/// Windows 在 <c>%APPDATA%\IzumiMusic\session.json</c>。
///
/// 这里故意不用系统密钥环：跨平台实现差异大，而本项目的定位是本地单机工具，
/// 0600 的文件权限已经足够，而且用户可以直接删文件退出登录。
/// </summary>
public static class CredentialStore
{
    private const string AppDir = "IzumiMusic";
    private const string FileName = "session.json";

    /// <summary>
    /// 中文昵称、头像 URL 里的 <c>/</c> 都按原样写，别转成 <c>\uXXXX</c>：
    /// 这份文件偶尔要人工看一眼，可读性比省那几个字节重要。
    /// 元数据由 <see cref="SessionJsonContext"/> 在编译期生成，这里不经过反射。
    /// </summary>
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        TypeInfoResolver = SessionJsonContext.Default,
    };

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

    public static AccountSession? Load()
    {
        try
        {
            var path = Path;
            if (!File.Exists(path))
                return null;

            var json = File.ReadAllText(path);
            var session = JsonSerializer.Deserialize(json, SessionJsonContext.Default.AccountSession);
            return session is { IsValid: true } ? session : null;
        }
        catch (Exception)
        {
            // 文件损坏就当没登录，不让它阻塞启动。
            return null;
        }
    }

    public static void Save(AccountSession session)
    {
        try
        {
            var path = Path;
            var dir = System.IO.Path.GetDirectoryName(path)!;
            Directory.CreateDirectory(dir);

            File.WriteAllText(path, JsonSerializer.Serialize(session, JsonOptions));

            if (!OperatingSystem.IsWindows())
            {
                // 先写文件再收紧权限：chmod 失败不影响可用性，只是安全性下降。
                try
                {
                    File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                }
                catch (Exception)
                {
                    // 某些文件系统（FAT、部分挂载点）不支持 chmod，忽略。
                }
            }
        }
        catch (Exception)
        {
            // 存不下也不该让调用方崩，下次启动重新登录即可。
        }
    }

    public static void Clear()
    {
        try
        {
            var path = Path;
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception)
        {
            // 同 Save：失败只是留下一个无用文件。
        }
    }
}
