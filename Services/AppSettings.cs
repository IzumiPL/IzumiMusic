using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using Avalonia.Controls;
using Avalonia.Layout;
using Lunote.Models;
using Lunote.Services.QQMusic;
using Lunote.Views;

namespace Lunote.Services;

/// <summary>
/// 本地偏好设置：默认音质、主题、音量。
///
/// 和凭证分开存（<c>settings.json</c>），因为它不敏感，也没必要 0600。
/// 读失败一律回默认值——配置文件写坏了不该让程序起不来。
/// </summary>
public sealed class AppSettings
{
    private const string FileName = "settings.json";

    /// <summary>全局唯一实例。启动时 <see cref="Load"/> 一次，之后界面上改就改它。</summary>
    public static AppSettings Current { get; private set; } = new();
    /// <summary>默认音质：Lossless / High / Standard。</summary>
    public string Quality { get; set; } = "Lossless";

    /// <summary>主题：System / Light / Dark。</summary>
    public string Theme { get; set; } = "System";

    /// <summary>
    /// 默认强调色：紫罗兰。设置页预设色卡的第一格也用这个常量，
    /// 改默认色时不会出现「配置已经是新的、色卡还标着旧的」。
    /// </summary>
    public const string DefaultAccentColor = "#8952EE";

    public bool FullScreenButtonIsVisible { get; set; }

    /// <summary>
    /// 主题色（强调色）。存十六进制字符串而不是 Avalonia 的 Color：
    /// 配置是纯 JSON，读坏了也要能回落到默认值，解析放在应用侧做。
    /// </summary>
    public string AccentColor { get; set; } = DefaultAccentColor;

    /// <summary>
    /// 音量 0–100（整数），与界面 Slider、VM 同一套单位，配置文件里也直接存整数。
    /// 只有往下传给设备 API（<c>AudioPlayer.Volume</c>，0..1）时才除以 100。
    /// 从旧版 0..1 小数格式迁过来必须删掉旧 settings.json，否则整包反序列化失败。
    /// </summary>
    public int Volume { get; set; } = 80;

    public DesktopLyricsPosition DesktopLyricsPosition { get; set; } = DesktopLyricsPosition.TopRight;

    public HorizontalAlignment LyricsHorizontalAlignment { get; set; } = HorizontalAlignment.Stretch;

    public bool DesktopLyricsIsLock { get; set; } = false;

    public bool PlayIslandWindowIsShow { get; set; } = false;

    public string PlayIslandWindowBackgroundStyle { get; set; } = OperatingSystem.IsLinux() ? "无(None)" : "亚力克(Acrylic)";

    public double LyricsFontSize { get; set; } = 16;

    /// <summary>
    /// 歌词译文开关 (播放条上的 '译'). 开着时: 歌词页在原文行下方显示译文,
    /// 桌面歌词双行模式的第二行显示当前句译文; 单行桌面歌词与播放岛不显示译文.
    /// 默认开着, 有译文的歌不用先手动打开开关.
    /// </summary>
    public bool ShowLyricTranslation { get; set; } = true;

    /// <summary>
    /// 桌面歌词显示几行：1 只显示当前句，2 再带一句下一句。
    /// 用整数而不是 bool，以后想加「三行」不用再迁配置。
    /// </summary>
    public int DesktopLyricsLines { get; set; } = 2;

    /// <summary>桌面歌词主行字号（逻辑像素）。附行按 0.55 比例缩小。</summary>
    public double DesktopLyricsFontSize { get; set; } = 29;

    /// <summary>桌面歌词字体。空串表示跟随系统默认。</summary>
    public string DesktopLyricsFont { get; set; } = "";

    public bool DesktopLyricsIsVisible { get; set; }

    /// <summary>
    /// 桌面歌词窗口最后一次显示所在的屏幕坐标（物理像素）。
    ///
    /// null 表示还没摆过：首次显示时按工作区底部居中；之后每次关窗把落点写回来，
    /// 下次再开就回到原处。存两个可空 int 而不是 Avalonia 的 PixelPoint：
    /// 配置是纯 JSON，别把 UI 类型塞进来（源生成的 JSON 上下文也会一起写 null 时跳过）。
    /// </summary>
    public int? DesktopLyricsX { get; set; }

    public int? DesktopLyricsY { get; set; }

    public string? DesktopLyricsPlayForeground { get; set; } = null;
    public string? DesktopLyricsNotPlayForeground { get; set; } = null;

    /// <summary>
    /// 本地音乐目录列表。每个目录有独立的 Id 和名字，侧栏「本地」下面一项对应一条。
    /// 存绝对路径：用户可能把歌放在任何盘上，不放进应用自己的目录。
    /// </summary>
    public List<LocalFolder> LocalFolders { get; set; } = [];

    /// <summary>
    /// 被用户从本地列表里移除的曲目（完整路径）。
    ///
    /// 移除只影响这一份列表, 不删磁盘上的文件; 但重新扫描时也要跳过它们,
    /// 否则「移除了又出现」会让人以为功能没生效。设置页可以一键恢复。
    /// </summary>
    public List<string> HiddenLocalTracks { get; set; } = [];

    /// <summary>
    /// 歌单自定义封面: dissId(十进制字符串) -> 本地图片绝对路径。
    ///
    /// QQ 音乐的开放接口没有「改歌单封面」这一项, 所以封面只在本地生效,
    /// 不会同步到账号; 换台机器、换账号都读不到这张图, 界面会退回接口给的封面。
    /// </summary>
    public Dictionary<string, string> PlaylistCovers { get; set; } = [];

    /// <summary>
    /// 旧版的「单目录」字段，只为了把老配置读进来。
    ///
    /// 不能再写回去（迁移完就置空，序列化时按 null 跳过），
    /// 否则配置里会同时存在「一份列表」和「一个列表之外的单值」，迟早有人去读错的那份。
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LocalMusicFolder { get; set; }

    /// <summary>
    /// 点窗口的关闭按钮时，是退出程序还是只收进系统托盘。
    ///
    /// 默认收进托盘：这是个听歌时当背景播放器的应用，点关闭多半只是想把窗口收起来、
    /// 歌继续放；真要退出走托盘菜单里的「退出」。想一关就退的人到设置里改。
    /// 老配置里没写这个字段时，System.Text.Json 会保留这里初始化器给的值，
    /// 所以「默认值」就靠这个 <c>= true</c> 生效，别再靠 bool 的隐式 false。
    /// </summary>
    public bool CloseToTray { get; set; } = true;

    /// <summary>
    /// 要不要用磁盘缓存（封面 + 音频）。默认关：这是个流播应用，
    /// 不是每个人都愿意让它在盘上悄悄长出几个 G。
    ///
    /// 用 bool 而不是「上限填 0」来记这个状态，是为了把「关掉」和「上次挑的档位」分开：
    /// 关掉再打开时还是回到用户原来选的那一档，不用重新挑。
    /// 顺带解决了老配置的迁就：老配置里只有 <see cref="CacheLimitMb"/>、没有这个字段，
    /// 反序列化后保留这里的 <c>false</c>，于是升级上来的用户默认就是「不缓存」。
    /// </summary>
    public bool CacheEnabled { get; set; }

    /// <summary>
    /// 磁盘缓存上限（MB）。封面和听过的音频都算在里面，超了按最久没用的先删。
    /// 只在 <see cref="CacheEnabled"/> 为 true 时有意义；这里存的是「关掉前的档位」。
    /// </summary>
    public int CacheLimitMb { get; set; } = 1024;

    /// <summary>
    /// 缓存目录。空串表示用默认位置（本地应用数据目录下的 Lunote/Cache）。
    ///
    /// 存绝对路径：用户可能把缓存挪到另一块盘上。路径不可用（盘没挂上）时
    /// <see cref="CacheStore.Root"/> 会退回默认位置，不会因为配置里写错就播不了歌。
    /// </summary>
    public string CacheDirectory { get; set; } = "";

    public static string Path
    {
        get
        {
            var root = Environment.GetFolderPath(
                Environment.SpecialFolder.ApplicationData,
                Environment.SpecialFolderOption.Create);
            return System.IO.Path.Combine(root, "Lunote", FileName);
        }
    }

    public static void Load()
    {
        try
        {
            var path = Path;
            if (!File.Exists(path))
                return;

            var loaded = JsonSerializer.Deserialize(File.ReadAllText(path), SettingsJsonContext.Default.AppSettings);
            if (loaded is not null)
                Current = loaded.Migrate();
        }
        catch (Exception)
        {
            // 坏了就用默认值，不弹窗。
        }
    }

    /// <summary>
    /// 把旧配置搬成新形状。只有一次（旧字段读完即置空），
    /// 所以这里不需要处理「列表已存在但仍有多余单值」这种中间状态。
    /// </summary>
    private AppSettings Migrate()
    {
        if (LocalFolders.Count == 0 && !string.IsNullOrWhiteSpace(LocalMusicFolder))
            LocalFolders.Add(LocalFolder.Create(LocalMusicFolder, LocalLibrary.FolderName(LocalMusicFolder)));

        LocalMusicFolder = null;
        LocalFolders.RemoveAll(folder => string.IsNullOrWhiteSpace(folder.Path));
        HiddenLocalTracks.RemoveAll(string.IsNullOrWhiteSpace);

        // 音质 / 主题这两项存的是下拉取值。老配置里写的是小写（"lossless" / "dark"），
        // 而现在的取值表是首字母大写——不统一成一种写法，下拉会「认不出」配置里的值
        // （显示回默认那一格），消费方的比较也得跟着放宽。这里一次性归一。
        Quality = Canonical(Quality, QualityValues, "Lossless");
        Theme = Canonical(Theme, ThemeValues, "System");

        return this;
    }

    /// <summary>把配置里的取值对上取值表里的那一项（忽略大小写），对不上就用默认值。</summary>
    private static string Canonical(string? value, string[] table, string fallback)
    {
        foreach (var item in table)
        {
            if (string.Equals(item, value?.Trim(), StringComparison.OrdinalIgnoreCase))
                return item;
        }

        return fallback;
    }

    public void Save()
    {
        try
        {
            var path = Path;
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
            File.WriteAllText(path, JsonSerializer.Serialize(this, SettingsJsonContext.Default.AppSettings));
        }
        catch (Exception)
        {
            // 设置存不下去不影响本次使用。
        }
    }

    /// <summary>
    /// 音质在配置里允许的取值（也是设置页下拉的落盘值）。
    /// 下拉里显示的是「无损 flac」这种中文，落盘只存这几种英文档位。
    /// </summary>
    public static readonly string[] QualityValues = ["Lossless", "High", "Standard"];

    /// <summary>主题在配置里允许的取值（"System" / "Light" / "Dark"）。</summary>
    public static readonly string[] ThemeValues = ["System", "Light", "Dark"];

    /// <summary>
    /// 界面上的音质选项映射到取流时用的档位。
    ///
    /// <see cref="Quality"/> 存的是下拉的取值（"Lossless" / "High" / "Standard"，首字母大写），
    /// 所以比较必须忽略大小写——写死小写字面量会让「选了 320k」照样按无损去取。
    /// </summary>
    [JsonIgnore]
    public QQMusicClient.Quality PreferredQuality => (Quality ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "standard" => QQMusicClient.Quality.Standard,
        "high" => QQMusicClient.Quality.High,
        _ => QQMusicClient.Quality.Lossless,
    };

    // ---------------------------------------------------------------- 本地列表移除

    /// <summary>移除一首本地歌: 记进配置并落盘, 之后重新扫描也会跳过它。</summary>
    public void HideLocalTrack(string path)
    {
        if (!HiddenLocalTracks.Contains(path, StringComparer.OrdinalIgnoreCase))
            HiddenLocalTracks.Add(path);

        Save();
    }

    /// <summary>
    /// 某个目录里被移除的本地歌有几首。
    ///
    /// 按目录边界比, 不是按字符串前缀: 「D:\Music」不能把「D:\Music2」里的歌算进来。
    /// 父子目录都配进列表时, 子目录里的歌会同时被两边数到——这是对的, 从哪一边恢复都该放回来。
    /// </summary>
    public int CountHiddenLocalTracksIn(string folderPath) =>
        HiddenLocalTracks.Count(path => IsUnderFolder(path, folderPath));

    /// <summary>
    /// 只把某个目录里被移除的本地歌放回来, 返回放回的数量。
    /// 别的目录那几条原样留着——设置页是一行一个目录、各恢复各的。
    /// </summary>
    public int RestoreHiddenLocalTracksIn(string folderPath)
    {
        var restored = HiddenLocalTracks.RemoveAll(path => IsUnderFolder(path, folderPath));
        if (restored > 0)
            Save();

        return restored;
    }

    /// <summary>
    /// <paramref name="path"/> 是不是在这个目录里面。
    /// Windows 上大小写不敏感, 所以统一按 OrdinalIgnoreCase; 先归一成完整路径,
    /// 免得配置里存的是相对路径、和目录前缀对不上。
    /// </summary>
    private static bool IsUnderFolder(string path, string folderPath)
    {
        var root = NormalizePath(folderPath);
        var full = NormalizePath(path);
        if (root.Length == 0 || full.Length == 0)
            return false;

        // 盘根（D:\）本身已经带分隔符，其它目录补一个再比，
        // 这样「D:\Music\a.mp3」算在「D:\Music」里，「D:\Music2\a.mp3」不算。
        var prefix = root.EndsWith(System.IO.Path.DirectorySeparatorChar)
            ? root
            : root + System.IO.Path.DirectorySeparatorChar;

        return full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return "";

        try
        {
            var full = System.IO.Path.GetFullPath(path);
            var trimmed = full.TrimEnd(System.IO.Path.DirectorySeparatorChar,
                System.IO.Path.AltDirectorySeparatorChar);

            // 「D:\」裁完只剩「D:」，拼前缀时会变成「D:a.mp3」，得把分隔符补回来。
            return trimmed.EndsWith(':') ? trimmed + System.IO.Path.DirectorySeparatorChar : trimmed;
        }
        catch (Exception)
        {
            // 非法路径（含通配符之类）就当它不在任何目录里，别把整页设置弄崩。
            return "";
        }
    }

    // ---------------------------------------------------------------- 歌单封面

    /// <summary>
    /// 取某张歌单的自定义封面。文件被删掉或磁盘没接上时返回 null,
    /// 界面退回接口给的那张, 而不是留一块空白。
    /// </summary>
    public string? GetPlaylistCover(long dissId)
    {
        if (!PlaylistCovers.TryGetValue(dissId.ToString(), out var path) || path.Length == 0)
            return null;

        return File.Exists(path) ? path : null;
    }

    /// <summary>记下一张歌单的封面; 传 null 表示恢复成接口封面。</summary>
    public void SetPlaylistCover(long dissId, string? path)
    {
        var key = dissId.ToString();
        if (string.IsNullOrEmpty(path))
            PlaylistCovers.Remove(key);
        else
            PlaylistCovers[key] = path;

        Save();
    }
}
