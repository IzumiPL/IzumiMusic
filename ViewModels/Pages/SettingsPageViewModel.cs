using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using IzumiUI.Styling;
using Lunote.Messaging;
using Lunote.Models;
using Lunote.Services;
using Lunote.Services.QQMusic;
using Lunote.Services.Runtime;
using Lunote.Views;

namespace Lunote.ViewModels.Pages;

/// <summary>
/// 设置页。
///
/// 界面上是几张 <c>SettingCard</c> / <c>GroupHeaderCard</c>：两三个互斥选项用胶囊单选，
/// 候选多的（音质、系统字体）用下拉。
/// 所以这里存的是「第几项」而不是几个互斥的 bool，选中项由索引映射回实际值；
/// 胶囊那几组反过来，从 bool 写回索引。
/// </summary>
public sealed partial class SettingsPageViewModel : PageViewModel
{
    // 落盘取值表放在 AppSettings 那边：配置的规范写法只该有一个人知道，
    // 设置页和消费方都从这里取，免得一边写 "Dark"、另一边比 "dark"。
    private static readonly string[] QualityValues = AppSettings.QualityValues;

    private static readonly string[] ThemeValues = AppSettings.ThemeValues;

    /// <summary>
    /// 构造期间为 true：这时只是把当前值摆到界面上，不能触发「改了就存盘」的那套逻辑。
    /// 构造时写盘会把「读到的配置」原样再存一遍，看似无害，
    /// 但只要有人在外面临时改过内存里的值（截图 / 自检），就会被固化成用户设置。
    /// </summary>
    private bool _initializing = true;

    public SettingsPageViewModel()
    {
        InitializeDefaultConfig();

        // 系统字体列表只在构造时枚举一次：枚举本身要读注册表、解析字体族名，
        // 每进一次设置页做一遍没必要，而且字体装了新的重启就刷新了。
        _desktopLyricsFontOptions = BuildFontOptions();
        var savedFont = AppSettings.Current.DesktopLyricsFont ?? "";
        _selectedDesktopLyricsFont = _desktopLyricsFontOptions.FirstOrDefault(option => string.Equals(option.Key, savedFont,StringComparison.OrdinalIgnoreCase)) ?? _desktopLyricsFontOptions[0];

        AccentOptions =
        [
            // 第一格就是默认色，和 AppSettings 共用常量；选中态由 SyncAccentSelection
            // 按实际主题色刷，所以默认值换了这里不用另写一遍「谁高亮」。
            new AccentOption("紫罗兰", AppSettings.DefaultAccentColor),
            new AccentOption("蓝", "#0F6CBD"),
            new AccentOption("樱花粉", "#E3769B"),
            new AccentOption("湖绿", "#12A594"),
            new AccentOption("落日橙", "#E8710A"),
            new AccentOption("茜红", "#C42B1C"),
        ];

        SyncAccentSelection();
        InitializingDesktopLyricsForeground();
        _initializing = false;

        // 目录可能在侧栏或本页随时增删，行跟着走；每行的「恢复 N 首」从这里算。
        // 直接改集合（不经过 Add / Remove）时也要让状态行回落，所以清空这条路一并处理。
        LocalCatalog.Current.Items.CollectionChanged += (_, _) =>
        {
            SyncLocalFolderRows();

            if (!LocalCatalog.Current.HasFolders)
                _localFileStatus = "";

            NotifyLocalChanged();
        };

        // 文件数只在清单真的变了时才重数。设置页是在 LocalCatalog.Load() 之前构造的
        // （页面先注册、再读配置），所以这一句才是启动后那第一次统计的落脚点——
        // 少了它，状态行会永远停在「正在统计目录里的文件…」。
        LocalCatalog.Current.FoldersChanged += (_, _) =>
        {
            SyncLocalFolderRows();
            _ = RefreshLocalFileStatusAsync();
        };

        SyncLocalFolderRows();

        // 目录里的文件数要枚举磁盘，等设置页构造完再算，不拖慢打开速度。
        _ = RefreshLocalFileStatusAsync();

        IzumiTheme.Instance.ThemeChanged += OnThemeChanged;
        IzumiTheme.Instance.PrimaryColorChanged += OnPrimaryColorChanged;

        // 视图那边只有 TopLevel 能开文件选择器和确认框，选完之后把结果发回来。
        AppMessage.Handle<AddLocalFolderRequestMessage>(this, message => { _ = AddLocalFolderFromViewAsync(message.Path, message.Name); });
        AppMessage.Handle<RemoveLocalFolderRequestMessage>(this, message => RemoveLocalFolder(message.Folder));
        AppMessage.Handle<RestoreHiddenLocalRequestMessage>(this, message => { _ = RestoreHiddenLocalAsync(message.Folder); });
        AppMessage.Handle<RescanLocalFoldersRequestMessage>(this, m => { _ = RescanLocalAsync(); });
        AppMessage.Handle<CacheLimitChangeMessage>(this, message => SetCacheLimit(message.Index));
        AppMessage.Handle<CacheDirectoryChangeMessage>(this, m => { _ = ChangeCacheDirectoryAsync(m.Path); });
        AppMessage.Handle<ClearCacheRequestMessage>(this, m => { _ = ClearCacheAsync(); });
    }

    private void InitializeDefaultConfig()
    {
        // Audio
        QualityIndex = Pick(QualityValues, AppSettings.Current.Quality);

        // Theme
        CurrentThemeIndex = Pick(ThemeValues, AppSettings.Current.Theme);

        // Desktop Lyrices
        CurrentLyricsLineIndex = AppSettings.Current.DesktopLyricsLines > 1 ? 1 : 0;
        DesktopLyricsFontSize = AppSettings.Current.DesktopLyricsFontSize;

        // Window
        CloseChoiceIndex = AppSettings.Current.CloseToTray ? 1 : 0;

        // TitleBar
        IsFullScreenButtonVisible = AppSettings.Current.FullScreenButtonIsVisible;

        // Lyrics View
        CurrentLyricsFontSize = AppSettings.Current.LyricsFontSize;
        CurrentLyricsHorizontalAlignment = AppSettings.Current.LyricsHorizontalAlignment switch
        {
            HorizontalAlignment.Left => "左侧",
            HorizontalAlignment.Right => "右侧",
            HorizontalAlignment.Center => "居中",
            _ => "拉伸"
        };
        CurrentDesktopLyricsPosition = AppSettings.Current.DesktopLyricsPosition switch
        {
            DesktopLyricsPosition.Top => "顶部",
            DesktopLyricsPosition.TopLeft => "顶部左侧",
            DesktopLyricsPosition.Bottom => "底部",
            DesktopLyricsPosition.BottomLeft => "底部左侧",
            DesktopLyricsPosition.BottomRight => "底部右侧",
            _ => "顶部右侧"
        };

        CurrentPlayIslandBackgroundStyle = AppSettings.Current.PlayIslandWindowBackgroundStyle switch
        {
            "Acrylic" => "亚克力(Acrylic)",
            "Mica" => "云母(Mica)",
            "Opacity" => "半透明(Opacity)",
            _ => "无(None)"
        };

        // 配置里存的是「开 / 关 + MB 数」，下拉里是几档预设：关掉就摆第一格，
        // 开着就取最接近的一档。
        _cacheLimitIndex = AppSettings.Current.CacheEnabled
            ? NearestCacheLimit(AppSettings.Current.CacheLimitMb)
            : CacheDisabledIndex;
    }

    /// <summary>下拉里「不缓存」那一格。放在 0 位：默认就是它，用户想开才往下挑。</summary>
    public const int CacheDisabledIndex = 0;

    /// <summary>
    /// 把配置里的 MB 数对上预设档位。第 0 格是「不缓存」，不参与比较；
    /// 配置里是 0 / 越界值时退回 1 GB。
    /// </summary>
    private static int NearestCacheLimit(int mb)
    {
        var best = Array.IndexOf(CacheLimitValues, DefaultCacheLimitMb);
        var gap = int.MaxValue;

        for (var i = CacheDisabledIndex + 1; i < CacheLimitValues.Length; i++)
        {
            var distance = Math.Abs(CacheLimitValues[i] - mb);
            if (distance < gap)
            {
                gap = distance;
                best = i;
            }
        }

        return best;
    }

    private void InitializingDesktopLyricsForeground()
    {
        var pf = AppSettings.Current.DesktopLyricsPlayForeground;
        var npf = AppSettings.Current.DesktopLyricsNotPlayForeground;
        if (pf != null && Color.TryParse(pf, out var pfc))
        {
            DesktopLyricsPlayForeground = pfc;
            Console.WriteLine("Init 1");
        }

        if (npf != null && Color.TryParse(npf, out var npfc))
        {
            DesktopLyricsNotPlayForeground = npfc;
            Console.WriteLine("Init 2");
        }
    }

    private void OnThemeChanged(object? sender, ThemeVariant e)
    {
        UpdateDefaultDesktopLyricsColor();
    }

    private void OnPrimaryColorChanged(object? sender, Color e)
    {
        UpdateDefaultDesktopLyricsColor();
    }

    public override MusicPage Kind => MusicPage.Settings;

    public override string Title => "设置";

    public override string Subtitle => "音质、主题、本地音乐与账号";

    public override bool CanRefresh => false;

    public override Task LoadAsync(bool force = false)
    {
        // 本地歌曲随时可能在别的页面被移除 / 恢复，每次进设置页把每行的小字刷一遍。
        SyncLocalFolderRows();

        // 起点上没数出结果（比如构造时目录还没读进来）就补一次，别让状态行一直卡在「正在统计」。
        if (_localFileStatus.Length == 0 && LocalCatalog.Current.HasFolders)
            _ = RefreshLocalFileStatusAsync();

        // 缓存占用要扫磁盘，同样放后台：设置页先出来，数字后到。
        _ = RefreshCacheUsageAsync();
        return Task.CompletedTask;
    }

    public IReadOnlyList<string> QualityOptions { get; } = ["无损 flac", "320k mp3", "128k mp3"];

    [ObservableProperty] public partial int QualityIndex { get; set; }

    partial void OnQualityIndexChanged(int value)
    {
        if (_initializing || value < 0 || value >= QualityValues.Length)
            return;

        AppSettings.Current.Quality = QualityValues[value];
        AppSettings.Current.Save();
    }

    // ---------------------------------------------------------------- 外观

    [ObservableProperty]
    public partial int CurrentThemeIndex { get; set; }
    
    partial void OnCurrentThemeIndexChanged(int value) 
    {
        if (_initializing || value < 0 || value >= ThemeValues.Length)
            return;

        var theme = ThemeValues[value];
        AppSettings.Current.Theme = theme;
        AppSettings.Current.Save();

        if (Application.Current is { } app)
        {
            app.RequestedThemeVariant = theme switch
            {
                "Light" => ThemeVariant.Light,
                "Dark" => ThemeVariant.Dark,
                _ => ThemeVariant.Default,
            };
        }
    }

    // ---------------------------------------------------------------- 主题色

    /// <summary>预设色卡。选中的那一个由 <see cref="AccentOption.IsSelected"/> 标记。</summary>
    public IReadOnlyList<AccentOption> AccentOptions { get; }

    [RelayCommand]
    private void SelectAccent(AccentOption? option)
    {
        if (option is null)
            return;

        ApplyAccent(option.Color, option.Hex, option.Name);
    }

    /// <summary>
    /// 自定义色板按钮上的那块颜色。绑的是 <c>ColorPickerButton.Color</c>（默认双向绑定），
    /// 用户在库自带的选色对话框里确定后由控件推过来，这边只负责套用 + 落盘。
    /// </summary>
    [ObservableProperty]
    public partial Color CustomAccentColor { get; set; }

    partial void OnCustomAccentColorChanged(Color value)
    {
        if (_initializing)
            return;

        // 选预设色卡时这一格也会跟着变，那不是用户挑的色：颜色没变就直接返回，
        // 否则每点一次预设都会再走一遍换色 + 写盘。
        if (value == IzumiTheme.Instance.ActualPrimaryColor)
            return;

        // 用户自己调出来的颜色没有「樱花粉」这种现成叫法，名字就用色值本身。
        var hex = $"#{value.R:X2}{value.G:X2}{value.B:X2}";
        ApplyAccent(value, hex, hex);
    }

    /// <summary>
    /// 换强调色。只改 <c>PrimaryColor</c>：库里会据此重算 hover / pressed / subtle 整条色阶，
    /// 所以界面上所有 Primary* 资源会一起刷新，不需要逐控件改。
    /// </summary>
    private void ApplyAccent(Color color, string hex, string name)
    {
        IzumiTheme.Instance.PreferSystemPrimaryColor = false;
        IzumiTheme.Instance.PrimaryColor = color;

        AppSettings.Current.AccentColor = hex;
        AppSettings.Current.Save();

        SyncAccentSelection();
    }

    /// <summary>
    /// 把当前主题色刷到色卡上。主题色也可能被外部改（未来接系统强调色），
    /// 所以点击后重新按实际值比一遍，而不是只信刚点的那一项。
    /// </summary>
    private void SyncAccentSelection()
    {
        var current = IzumiTheme.Instance.ActualPrimaryColor;

        foreach (var option in AccentOptions)
            option.IsSelected = option.Color == current;

        // 色板按钮始终显示当前主题色，下次点开时对话框的初始颜色就是现在这个。
        // 走属性赋值没关系：这里推下去的值等于 ActualPrimaryColor，
        // OnCustomAccentColorChanged 第一件事就是比对，相同就直接返回，不会绕回去。
        if (CustomAccentColor != current)
            CustomAccentColor = current;
    }
    
    // ---------------------------------------------------------------- 歌词

    public string[] LyricsHorizontalAlignments => ["左侧", "右侧", "拉伸", "居中"];

    [ObservableProperty]
    public partial string CurrentLyricsHorizontalAlignment { get; set; }

    partial void OnCurrentLyricsHorizontalAlignmentChanged(string value)
    {
        var align = value switch
        {
            "左侧" => HorizontalAlignment.Left,
            "右侧" => HorizontalAlignment.Right,
            "居中" => HorizontalAlignment.Center,
            _ => HorizontalAlignment.Stretch
        };
        
        Application.Current?.Resources["LyricsHorizontalAlignment"] = align;
        AppSettings.Current.LyricsHorizontalAlignment = align;
        AppSettings.Current.Save();
    }

    public double[] LyricsFontSizes => [10, 11, 12, 13, 14, 15, 16, 18, 20, 22, 24, 32];

    [ObservableProperty]
    public partial double CurrentLyricsFontSize { get; set; }

    partial void OnCurrentLyricsFontSizeChanged(double value)
    {
        Application.Current?.Resources["LyricsFontSize"] = value;
        Application.Current?.Resources["CurrentLyricsFontSize"] = value + 4.5;
        Application.Current?.Resources["LyricsTranslationFontSize"] = value;

        AppSettings.Current.LyricsFontSize = value;
        AppSettings.Current.Save();
    }

    // ---------------------------------------------------------------- 桌面歌词

   [ObservableProperty] 
    public partial int CurrentLyricsLineIndex { get; set; }

    partial void OnCurrentLyricsLineIndexChanged(int value)
    {
        if (_initializing || value < 0 || value >= 2)
            return;
        
        AppSettings.Current.DesktopLyricsLines = value == 1 ? 2 : 1;
        AppSettings.Current.Save();
        AppMessage.Send(new DesktopLyricsStyleChangedMessage());
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DesktopLyricsFontSizeText))]
    public partial double DesktopLyricsFontSize { get; set; }

    partial void OnDesktopLyricsFontSizeChanged(double value)
    {
        AppSettings.Current.DesktopLyricsFontSize = Math.Clamp(value, 16, 64);
        AppSettings.Current.Save();
        AppMessage.Send(new DesktopLyricsStyleChangedMessage());
    }

    public string DesktopLyricsFontSizeText => $"{DesktopLyricsFontSize:F0} px";

    private readonly IReadOnlyList<FontOption> _desktopLyricsFontOptions;

    /// <summary>本机所有字体 + 第一项「系统默认」。</summary>
    public IReadOnlyList<FontOption> DesktopLyricsFontOptions => _desktopLyricsFontOptions;

    private FontOption? _selectedDesktopLyricsFont;

    public FontOption? SelectedDesktopLyricsFont
    {
        get => _selectedDesktopLyricsFont;
        set
        {
            if (!SetProperty(ref _selectedDesktopLyricsFont, value))
                return;

            if (_initializing || value is null)
                return;

            // 绑定在初始化时会先把已经选中的那一项推回来，那不是用户操作。
            if (string.Equals(AppSettings.Current.DesktopLyricsFont, value.Key, StringComparison.Ordinal))
                return;

            AppSettings.Current.DesktopLyricsFont = value.Key ?? "";
            AppSettings.Current.Save();
            AppMessage.Send(new DesktopLyricsStyleChangedMessage());
        }
    }

    public string[] DesktopLyricsPositions => ["顶部", "顶部左侧", "顶部右侧", "底部", "底部左侧", "底部右侧"];

    [ObservableProperty]
    public partial string CurrentDesktopLyricsPosition { get; set; }

    partial void OnCurrentDesktopLyricsPositionChanged(string value)
    {
        UpdateDesktopLyricsPosition(value);
    }

    private void UpdateDesktopLyricsPosition(string value)
    {
        var position = value switch
        {
            "顶部" => DesktopLyricsPosition.Top,
            "顶部左侧" => DesktopLyricsPosition.TopLeft,
            "底部" => DesktopLyricsPosition.Bottom,
            "底部左侧" => DesktopLyricsPosition.BottomLeft,
            "底部右侧" => DesktopLyricsPosition.BottomRight,
            _ => DesktopLyricsPosition.TopRight
        };
        AppSettings.Current.DesktopLyricsPosition = position;
        AppSettings.Current.Save();
        Console.WriteLine($"Send Desktop Lyrics Position Changed: {position}");
        AppMessage.Send(new DesktopLyricsPositionRequestMessage(position));
    }

    private bool _desktopLyricsPlayForegroundIsChanged;
    private bool _isDefaultDesktopLyricsColorUpdate;

    [ObservableProperty]
    public partial Color DesktopLyricsPlayForeground { get; set; } = IzumiTheme.Instance.PrimaryColor;


    [ObservableProperty] public partial Color DesktopLyricsNotPlayForeground { get; set; } = Colors.White;

    partial void OnDesktopLyricsPlayForegroundChanged(Color value)
    {
        UpdateResource("DesktopLyricsHaveBeenPlayedBrush", value);
        if (_isDefaultDesktopLyricsColorUpdate)
            return;
        _desktopLyricsPlayForegroundIsChanged = true;
        AppSettings.Current.DesktopLyricsPlayForeground = value.ToString();
        AppSettings.Current.Save();
    }

    partial void OnDesktopLyricsNotPlayForegroundChanged(Color value)
    {
        UpdateResource("DesktopLyricsCreNotPlayingBrush", value);
        AppSettings.Current.DesktopLyricsNotPlayForeground = value.ToString();
        AppSettings.Current.Save();
    }

    private void UpdateDefaultDesktopLyricsColor()
    {
        if (_desktopLyricsPlayForegroundIsChanged)
            return;

        try
        {
            _isDefaultDesktopLyricsColorUpdate = true;
            DesktopLyricsPlayForeground = IzumiTheme.Instance.PrimaryColor;
        }
        finally
        {
            _isDefaultDesktopLyricsColorUpdate = false;
        }
    }

    private void UpdateResource(string key, object value)
    {
        Application.Current?.Resources[key] = value;
    }

    /// <summary>
    /// 枚举系统字体。字体名可能重复（同一族注册了多个本地化名），按主名去重；
    /// 排序用当前文化，中文系统上中文名会排在一起，比按字母顺序好找。
    /// </summary>
    private static IReadOnlyList<FontOption> BuildFontOptions()
    {
        var options = new List<FontOption>
        {
            new("", "系统默认", FontFamily.Default),
        };

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "" };

        try
        {
            foreach (var family in FontManager.Current.SystemFonts)
            {
                var key = family.Name;
                if (string.IsNullOrWhiteSpace(key) || !seen.Add(key))
                    continue;

                var display = family.FamilyNames.Count > 0 && !string.IsNullOrWhiteSpace(family.FamilyNames[0])
                    ? family.FamilyNames[0]
                    : key;

                options.Add(new FontOption(key, display, family));
            }
        }
        catch (Exception)
        {
            // 拿不到字体列表时至少还有一个「系统默认」，设置页不该因此崩掉。
        }

        var head = options[0];
        var rest = options.Skip(1)
            .OrderBy(option => option.Display, StringComparer.CurrentCulture)
            .ToList();

        rest.Insert(0, head);
        return rest;
    }
    
    //
    public string PrevShortcutKeys => OperatingSystem.IsLinux() ? "Ctrl+Shift+Left" : "Ctrl+Alt+Left";

    public string NextShortcutKeys => OperatingSystem.IsLinux() ? "Ctrl+Shift+Right" : "Ctrl+Alt+Right";

    // ---------------------------------------------------------------- 窗口与托盘

    /// <summary>关闭按钮的两个选项，索引与 <see cref="AppSettings.CloseToTray"/> 的对应关系见下。</summary>
    public IReadOnlyList<string> CloseOptions { get; } = ["退出程序", "最小化到托盘"];

    [ObservableProperty]
    public partial int CloseChoiceIndex { get; set; }

    partial void OnCloseChoiceIndexChanged(int value)
    {
        var ct = value == 1;
        if (AppSettings.Current.CloseToTray == ct)
            return;

        AppSettings.Current.CloseToTray = ct;
        AppSettings.Current.Save();
    }

    // ---------------------------------------------------------------- 本地音乐

    private string _localFileStatus = "";

    /// <summary>文件统计的轮次号，只让最后开的那一轮写结果。</summary>
    private int _localStatusVersion;

    /// <summary>
    /// 卡片标题下那行小字。没目录时说怎么开始；有目录时说几条、一共多少文件。
    /// 文件数在后台数，数完才写进来——目录放在机械盘上时同步枚举会卡住设置页。
    /// </summary>
    public string LocalMusicStatus => !LocalCatalog.Current.HasFolders
        ? "添加一个目录，歌就会出现在侧栏「本地」里"
        : _localFileStatus.Length > 0
            ? _localFileStatus
            : "正在统计目录里的文件…";

    /// <summary>目录列表直接绑外壳那一份，设置页不复制——侧栏和这里是同一秒的同一份数据。</summary>
    public ObservableCollection<LocalFolder> LocalFolders => LocalCatalog.Current.Items;

    public bool HasLocalFolders => LocalCatalog.Current.HasFolders;

    // ---------------------------------------------------------------- 已移除的本地歌曲

    /// <summary>
    /// 目录行。恢复按钮挂在每一行上，所以行得自己记「这个目录被移除了几首」——
    /// <see cref="LocalFolder"/> 是存进配置的模型，不该掺界面状态。
    /// </summary>
    public ObservableCollection<LocalFolderRow> LocalFolderRows { get; } = [];

    /// <summary>按当前目录清单对齐行。目录没变就不重建，只把首数刷一遍。</summary>
    private void SyncLocalFolderRows()
    {
        var same = LocalFolderRows.Count == LocalCatalog.Current.Items.Count
                   && LocalFolderRows.Select(row => row.Folder.Id)
                       .SequenceEqual(LocalCatalog.Current.Items.Select(folder => folder.Id));

        if (!same)
        {
            LocalFolderRows.Clear();
            foreach (var folder in LocalCatalog.Current.Items)
                LocalFolderRows.Add(new LocalFolderRow(folder));
        }

        RefreshHiddenCounts();
    }

    /// <summary>每个目录各算各的：被移除的歌按路径归到所属目录，跨目录不串。</summary>
    private void RefreshHiddenCounts()
    {
        foreach (var row in LocalFolderRows)
            row.HiddenCount = AppSettings.Current.CountHiddenLocalTracksIn(row.Folder.Path);
    }

    /// <summary>
    /// 只恢复这一行目录里被移除的歌。
    ///
    /// 目录行上的按钮就是它的唯一入口，所以「恢复」的范围和用户点的那一行完全一致：
    /// 改配置里的隐藏名单 → 重扫 → 那一行上的数字回到 0，别的目录不受影响。
    /// 磁盘上的文件从头到尾没动过。
    /// </summary>
    public async Task RestoreHiddenLocalAsync(LocalFolder folder)
    {
        var count = AppSettings.Current.RestoreHiddenLocalTracksIn(folder.Path);
        RefreshHiddenCounts();

        if (count == 0)
            return;

        await RescanLocalAsync();
        InfoBarService.Success($"已恢复「{folder.Name}」里被移除的 {count} 首");
    }

    public bool HasLocalFolder(string path) => LocalCatalog.Current.Has(path);

    public async Task AddLocalFolderAsync(string path, string name)
    {
        var folder = LocalFolder.Create(path, name);
        LocalCatalog.Current.Add(folder);

        NotifyLocalChanged();
        await RefreshLocalFileStatusAsync();
    }

    /// <summary>
    /// 视图那边选好目录 / 起好名字之后进来。判重也在这里做，
    /// 免得视图为了问一句「加过没有」又要去读 ViewModel 的属性。
    /// </summary>
    private async Task AddLocalFolderFromViewAsync(string path, string name)
    {
        if (LocalCatalog.Current.Has(path))
        {
            InfoBarService.Warn("这个目录已经在列表里了，同一份歌不会重复加");
            return;
        }

        await AddLocalFolderAsync(path, name);
    }

    public void RemoveLocalFolder(LocalFolder folder)
    {
        LocalCatalog.Current.Remove(folder);

        NotifyLocalChanged();
        _ = RefreshLocalFileStatusAsync();
    }

    /// <summary>重新扫一遍（用户往目录里加了歌之后）。</summary>
    public async Task RescanLocalAsync()
    {
        if (!LocalCatalog.Current.HasFolders)
        {
            return;
        }

        var rescan = new LocalRescanRequestMessage();
        AppMessage.Send(rescan);
        await rescan.Completion;
        await RefreshLocalFileStatusAsync();
    }

    private void NotifyLocalChanged()
    {
        OnPropertyChanged(nameof(LocalFolders));
        OnPropertyChanged(nameof(HasLocalFolders));
        OnPropertyChanged(nameof(LocalMusicStatus));
    }

    /// <summary>数所有目录里的音频文件。目录可能很大，逐个放后台线程数，数完只改一行说明。</summary>
    private async Task RefreshLocalFileStatusAsync()
    {
        // 每次开数给个新版本号：连加几个目录时会同时跑几轮，只让最后开的那一轮写结果，
        // 否则先数完的旧数字会把新数字盖回去。
        var version = ++_localStatusVersion;

        var folders = LocalCatalog.Current.Items.ToList();
        if (folders.Count == 0)
        {
            _localFileStatus = "";
            OnPropertyChanged(nameof(LocalMusicStatus));
            return;
        }

        var count = 0;
        foreach (var folder in folders)
        {
            var path = folder.Path;
            count += await Task.Run(() => LocalLibrary.CountFiles(path));
        }

        // 数的过程中用户又加 / 删了目录，这一轮的数字已经对不上，交给下一轮。
        if (version != _localStatusVersion || folders.Count != LocalCatalog.Current.Items.Count)
            return;

        _localFileStatus = $"{folders.Count} 个目录 · 共 {count} 个音频文件";
        OnPropertyChanged(nameof(LocalMusicStatus));
    }

    // ---------------------------------------------------------------- 缓存

    /// <summary>
    /// 上限选项的显示文案，索引与 <see cref="CacheLimitValues"/> 一一对应。
    /// 第一格是「不缓存」（默认），后面的才是具体上限。
    /// </summary>
    public IReadOnlyList<string> CacheLimitOptions { get; } = ["不缓存", "256 MB", "512 MB", "1 GB", "2 GB", "4 GB", "8 GB", "10 GB"];

    /// <summary>第 0 格「不缓存」占位用 0；开启时的档位从第 1 格起。</summary>
    private static readonly int[] CacheLimitValues = [0, 256, 512, 1024, 2048, 4096, 8192, 10240];

    /// <summary>开启缓存但配置里的数字对不上任何一档时，按这一档显示。</summary>
    private const int DefaultCacheLimitMb = 1024;

    private int _cacheLimitIndex;

    /// <summary>
    /// 下拉选中的那一项。和本页其它下拉一样只单向推（OneWay），
    /// 用户改动由视图的 SelectionChanged 走 <see cref="SetCacheLimit"/> 回来。
    /// </summary>
    public int CacheLimitIndex
    {
        get => _cacheLimitIndex;
        private set => SetProperty(ref _cacheLimitIndex, value);
    }

    /// <summary>
    /// 改上限。索引 0 是「不缓存」：只关开关，不删已经躺在盘上的文件
    /// ——用户可能只是暂时不想让它再长，反过来重新开也还能用上旧缓存。
    /// </summary>
    public void SetCacheLimit(int index)
    {
        if (index < 0 || index >= CacheLimitValues.Length)
            return;

        var enabled = index != CacheDisabledIndex;

        // 关掉时不动 CacheLimitMb：那是「上次挑的档位」，下次打开直接回到那一档。
        var mb = enabled ? CacheLimitValues[index] : AppSettings.Current.CacheLimitMb;

        var changed = AppSettings.Current.CacheEnabled != enabled
                      || AppSettings.Current.CacheLimitMb != mb;

        if (changed)
        {
            AppSettings.Current.CacheEnabled = enabled;
            AppSettings.Current.CacheLimitMb = mb;
            AppSettings.Current.Save();
        }

        _cacheLimitIndex = index;
        OnPropertyChanged(nameof(CacheLimitIndex));

        // 下拉初次绑定也会走到这里，值没变就别白扫一遍磁盘
        // （LoadAsync 进来时已经统计过一次了）。
        if (changed)
            _ = TrimAndRefreshAsync(enabled);
    }

    private async Task TrimAndRefreshAsync(bool enabled)
    {
        // 上限调小之后要马上见效，所以强制淘汰一次，不等那 20 秒的节流。
        // 关掉缓存时不必淘汰——已经没有东西会往里写了。
        if (enabled)
            await CacheStore.TrimAsync(force: true);

        await RefreshCacheUsageAsync();
    }

    /// <summary>当前缓存根目录。配置里留空就是默认位置。</summary>
    public string CacheDirectory => CacheStore.Root;

    public bool IsDefaultCacheDirectory => string.IsNullOrWhiteSpace(AppSettings.Current.CacheDirectory);

    private string _cacheUsageText = "";

    /// <summary>「已用 / 上限 · N 个文件」，数字在后台数完才写进来。</summary>
    public string CacheUsageText => _cacheUsageText.Length > 0 ? _cacheUsageText : "正在统计…";

    private async Task RefreshCacheUsageAsync()
    {
        var stats = await CacheStore.StatsAsync();

        // 关掉缓存就不谈「上限」了：盘上可能还躺着上次留下的文件，
        // 它们不会被读也不会被写，说不清楚反而让人以为还在涨。
        if (!CacheStore.Enabled)
        {
            _cacheUsageText = stats.Files == 0
                ? "不缓存：封面和歌曲每次都重新下载"
                : $"不缓存 · 盘上还留着 {Size(stats.TotalBytes)}（{stats.Files} 个文件），可以清掉";

            OnPropertyChanged(nameof(CacheUsageText));
            return;
        }

        var limit = CacheStore.LimitBytes;

        var head = limit > 0
            ? $"{Size(stats.TotalBytes)} / {Size(limit)}"
            : $"{Size(stats.TotalBytes)}（不限上限）";

        _cacheUsageText = $"{head} · {stats.Files} 个文件（图片 {Size(stats.ImageBytes)} · 音频 {Size(stats.AudioBytes)}）";
        OnPropertyChanged(nameof(CacheUsageText));
    }

    /// <summary>换缓存目录。<paramref name="path"/> 传空表示恢复默认位置。</summary>
    public async Task ChangeCacheDirectoryAsync(string? path)
    {
        var oldRoot = CacheStore.Root;

        AppSettings.Current.CacheDirectory = path ?? "";
        AppSettings.Current.Save();

        // 把旧目录里的缓存搬过去：用户换目录多半是想挪到大盘上，
        // 顺手清空的话下次开首页又得重下一遍封面。
        var moved = await CacheStore.MigrateAsync(oldRoot, CacheStore.Root);

        OnPropertyChanged(nameof(CacheDirectory));
        OnPropertyChanged(nameof(IsDefaultCacheDirectory));

        await RefreshCacheUsageAsync();

        if (moved > 0)
            InfoBarService.Success($"缓存目录已换成「{CacheStore.Root}」，搬过去 {moved} 个文件");
    }

    /// <summary>清空缓存（只删 image / audio 两个分区，缓存目录里别的东西不碰）。</summary>
    public async Task ClearCacheAsync()
    {
        var result = await CacheStore.ClearAsync();
        await RefreshCacheUsageAsync();

        InfoBarService.Success(result.RemovedFiles > 0
            ? $"已清掉 {Size(result.FreedBytes)}，{result.RemovedFiles} 个文件"
            : "缓存本来就是空的");
    }

    private static string Size(long bytes)
    {
        if (bytes < 1024)
            return $"{bytes} B";

        // 每除一次 1024 就进一级，所以单位索引从 -1 起：
        // 第一次除完是 KB，不是 MB（写成 0 起会让 1.9 MB 显示成 1.9 GB）。
        double value = bytes;
        string[] units = ["KB", "MB", "GB", "TB"];

        var unit = -1;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return $"{value:F1} {units[unit]}";
    }

    // ---------------------------------------------------------------- 关于

    public string AppVersion =>
        typeof(SettingsPageViewModel).Assembly.GetName().Version?.ToString(3) ?? "1.0.0";

    public string ConfigPath => CredentialStore.Path;

    [RelayCommand]
    private void OnOpenConfigPath()
    {
        Process.Start(new ProcessStartInfo
        {
            FileName = Path.GetDirectoryName(ConfigPath),
            UseShellExecute = true
        });
    }

    /// <summary>账号卡片上的「退出登录」：发一条消息，由外壳去清凭证。</summary>
    [RelayCommand]
    private void Logout()
    {
        AppMessage.Send(new LogoutRequestMessage());
    }

    [ObservableProperty] 
    public partial bool IsFullScreenButtonVisible { get; set; } = false;

    [ObservableProperty]
    public partial Vector OffSet { get; set; }

    [ObservableProperty]
    public partial string CurrentPlayIslandBackgroundStyle { get; set; } = OperatingSystem.IsLinux() ? "无(None)" : "亚克力(Acrylic)";

    public string[] PlayIslandBackgroundStyles => OperatingSystem.IsLinux() ? ["无(None)", "半透明(Opacity)"] : ["无(None)", "亚克力(Acrylic)", "云母(Mica)", "半透明(Opacity)"];

    partial void OnCurrentPlayIslandBackgroundStyleChanged(string value)
    {
        var style = value switch
        {
            "亚克力(Acrylic)" => WindowTransparencyLevel.AcrylicBlur,
            "云母(Mica)" => WindowTransparencyLevel.Mica,
            "半透明(Opacity)" => WindowTransparencyLevel.Blur,
            _ => WindowTransparencyLevel.None
        };
        AppMessage.Send(new PlayIslandBackgroundStyleChangedMessage(style));
        AppSettings.Current.PlayIslandWindowBackgroundStyle = Regex.Match(value, @"\((.*?)\)").Groups[1].Value;
        AppSettings.Current.Save();
    }

    partial void OnIsFullScreenButtonVisibleChanged(bool value)
    {
        AppMessage.Send(new FullScreenButtonMessage(value));
        AppSettings.Current.FullScreenButtonIsVisible = value;
        AppSettings.Current.Save();
    }

    private static int Pick(string[] values, string current)
    {
        var index = Array.IndexOf(values, current);
        return index < 0 ? 0 : index;
    }
}

/// <summary>
/// 设置页里的一行本地目录。
///
/// 只是把 <see cref="LocalFolder"/> 包一层，多带一个「这个目录被移除过几首」：
/// 恢复按钮在行上，数字要能单独通知，而目录本身是写进配置的模型，不适合塞界面状态。
/// </summary>
public sealed partial class LocalFolderRow(LocalFolder folder) : ObservableObject
{
    public LocalFolder Folder { get; } = folder;

    public string Name => Folder.Name;

    public string Path => Folder.Path;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasHidden))]
    [NotifyPropertyChangedFor(nameof(RestoreText))]
    public partial int HiddenCount { get; set; }

    /// <summary>没有移除过的目录不显示恢复按钮，行上只留「移除目录」。</summary>
    public bool HasHidden => HiddenCount > 0;

    public string RestoreText => $"恢复 {HiddenCount} 首";
}

/// <summary>
/// 下拉里的一个字体。存两份：<see cref="Key"/> 是写进配置的族名，
/// <see cref="Family"/> 是给界面预览用的对象（下拉里每行按自己的字体渲染）。
/// </summary>
public sealed class FontOption(string key, string display, FontFamily family)
{
    public string Key { get; } = key;

    public string Display { get; } = display;

    public FontFamily Family { get; } = family;
}

/// <summary>
/// 设置页上的一格色卡。颜色同时存字符串和解析好的 Color：
/// 前者写配置，后者给主题和界面用，省得来回解析。
/// </summary>
public sealed partial class AccentOption : ObservableObject
{
    public AccentOption(string name, string hex)
    {
        Name = name;
        Hex = hex;
        Color = Color.Parse(hex);
        Brush = new SolidColorBrush(Color);
    }

    public string Name { get; }

    public string Hex { get; }

    public Color Color { get; }

    public IBrush Brush { get; }

    [ObservableProperty] public partial bool IsSelected { get; set; }
}
