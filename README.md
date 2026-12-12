# IzumiMusic

一个用 Avalonia + IzumiUI 写的桌面音乐客户端：在线曲库接 QQ 音乐，本地曲库直接读自己硬盘上的文件，两边共用同一套列表、播放器和歌词。

界面是「左导航 + 右内容 + 底部播放条」：左边是首页 / 每日推荐 / 电台 / 排行榜 / 已购 / 我的歌单 / 本地 / 设置，右边是当前页，播放条固定在底部，退出时把播放现场存下来，下次打开接着听。

架构上用**消息 + 共享状态**代替 View 与 ViewModel 互相持有引用（见 [架构](#架构)），页面之间、页面与外壳之间没有任何直接引用。

---

## 目录

- [功能](#功能)
- [架构](#架构)
- [技术栈](#技术栈)
- [目录结构](#目录结构)
- [构建与运行](#构建与运行)
- [数据与配置](#数据与配置)
- [快捷键](#快捷键)
- [命令行自检](#命令行自检)
- [已知限制](#已知限制)

---

## 功能

### 在线（需要扫码登录 QQ 音乐）

| 页面 | 说明 |
| --- | --- |
| 首页 | 问候抬头 + 每日推荐大卡（右侧是今天第一首的封面）+ 今日为你推荐（推荐流歌单）+ 精选歌单 + 排行榜卡片 + 我的歌单 |
| 每日推荐 | 每天一份的 30 首推荐流 + 大封面抬头 |
| 电台 | 一张「正在放」的大卡（封面 / 曲名 / 歌手 / 播放暂停 / 下一首 / 换一批），开台只取 10 首，听完自动接着补；队列只在右侧播放列表抽屉里 |
| 排行榜 | 官方榜单目录，选中即时切换，滚动到底自动翻页 |
| 已购音乐 | 已购专辑墙 + 曲目表 |
| 我的歌单 | 自己的歌单 + 「我喜欢」；支持新建、改名、换封面（同步到账号）、删除（二次确认）、移除曲目 |
| 搜索 | 关键词搜索，滚动到底自动翻页 |

- 扫码登录（QQ / 微信），凭证本地保存，登录后可读会员曲、无损音质。
- 「我喜欢」在全局建一张 mid 索引，任何页面上的心形（含播放条那颗）都同步——索引一变，外壳统一通知播放条重画，不管这次是从心形按钮、右键菜单，还是播放条「更多 → 添加到」改的。
- 「添加到」先判重：这首已经在那张歌单（或「我喜欢」）里就只提示一句，不再发写请求——`AddSonglist` 对重复项是幂等的（实测照样返回成功、首数不变），闷头加只会得到「已加进 XX」而歌单里什么都没变。
- 未登录时首页/歌单页显示登录引导，目录、榜单这些不登录也能翻。

### 本地音乐

- 可以添加多个本地目录，每个目录在侧栏「本地」下单独占一项；父子目录重复扫描会按完整路径去重。
- 换目录 = 先让本地页作废、再导航，所以点侧栏另一个目录时右侧曲目表一定重扫（不是等下次切页）。
- 右键「从列表中移除」只把记录藏起来（写进配置），磁盘上的文件不动；设置 →「本地音乐目录」里每个目录行右边有「恢复 N 首」，只放回这个目录里被移除的歌，不会牵动别的目录。
- 本地文件不走网络：直接开解码器，标签时长不可靠时以解码器算出来的为准。

### 播放与队列

- 边下边播：先缓冲一段再开声，拖动进度条会重新起流并定位；flac 这类需要精确 seek 的整首留在内存里（`StreamBuffer`），seek 前先暂停。
- 播放队列是「开播那一刻的快照」，切页、搜索都不会打断正在听的那一串。
- 播放列表抽屉（`PopupDrawer`，从右侧滑出）：
  - 打开时自动滚到正在播放的那一首，抬头显示「第 3 / 42 首」；
  - 行首悬停浮出播放键，正在播的那一行换成三根跳动的小条（暂停时冻住）；页面曲目表用的是同一个控件（`NowPlayingBars`）；
  - 行上右键可以「立即播放」或「从播放列表移除」，移掉正在播的那首不会打断播放。
- 曲目表右键菜单按用途分组（分隔线隔开）：复制歌名 → 查看歌手 / 专辑 → 加入队列 / 歌单 →（歌单页、本地页才有的）移除。
  - 「**添加到**」只是**一级菜单里的一个入口**，账号里的歌单（含「我喜欢」）全在它的**二级菜单**里——歌单再多也不会把菜单撑长、也不会让人看花眼；没登录时里面是一条灰的「登录后可加到歌单」。
  - 菜单宽度有上限：长专辑名只会被省略号裁掉（完整文字在 ToolTip 里），不会把菜单撑成一条横贯屏幕的宽条。
- 播放失败自动接下一首：取不到播放地址、解码异常、流中途断掉都会自动往后跳一首；连续 4 首都失败就停下来报错（`MaxFailureStreak`），不会把整张列表刷过去。
- 循环三态（关 / 列表循环 / 单曲循环）、随机播放；电台在队列快放完时自动补货。
- **下次启动接着听**：退出时把队列（最多 500 首）、播到第几首、播到几分几秒存进 `playback.json`（7 天内有效）；启动时只把播放条摆成上次的样子、**不自动出声**，按播放键才从存下的位置接着放。

### 缓存

- 默认**不缓存**（设置 →「缓存上限」第一格）。选了上限之后，封面和听过的歌才落盘（`CacheStore`）：封面按 URL 存原始字节，同一张图不同尺寸共用一份；音频按「mid + 音质」存，所以同一首歌第二次听直接读本地文件，不走网络（流地址里的 vkey 每次都变，按 URL 存永远不会命中）。
- 设置 →「缓存」里可以选不缓存 / 上限（256 MB / 512 MB / 1 GB / 2 GB / 4 GB / 8 GB / 10 GB）、换目录（会把已有缓存搬过去）、看已用空间、一键清空。超出上限按「最久没用」先删，删到上限的九成——留点余量，免得每存一张封面就全盘扫一遍。
- 关掉缓存只是不再读写：盘上已有的文件留着（换成上限时还能直接用），想释放就点「清除缓存」。这个开关是独立的 `CacheEnabled`，**不是**「把上限填成 0」——这样关掉再打开还记得上次挑的档位。
- 只缓存收全的音频：断流、被服务器掐断的半截文件不存，下次重下；读到的缓存文件解不开就删掉重下，不会一直撞同一个坏文件。

### 内存

- 封面在内存里有一份 LRU 缓存（`RemoteImage`）：按解码宽度分开存（一行 72px 的小图不会留一张 500×500），总量守在 64 MB / 800 条以内；超了就按「最久没用」摘引用。
- 光有预算不够：预算没满时，一小时前瞥过一眼的封面也照样躺着。所以每条还记「最后一次被取用」的时间，**闲置超过 5 分钟就从缓存里摘掉**（`IdleRelease`），下次要它再从磁盘缓存 / 网络重新解一份。
- 页面数据也按同一个时长释放：切走超过 5 分钟的页面，曲目行（连同封面）、首页的两段歌单卡片、已购的专辑卡片全部放掉，并把「已加载」作废；**再切回来走正常加载路径重新取**。当前页永远不碰——当着用户的面清空列表是另一回事。
- 5 分钟写死在 `IdleRelease.IdleMinutes`，不开放设置：它只影响内存，和磁盘缓存无关——放掉之后再要，磁盘命中时连网络都不用走。
- 维护计时器 30 秒一轮：扫描很便宜（遍历两个字典），真放掉了东西才顺手做一次完整回收；另外每 2 分钟兜底回收一次。Windows 下工作集超过 250 MB 时才会缩一次工作集（`MemoryTrim`），避免安静时也抖。
- 播放队列和播放条上的封面跟着「正在播的那首」，不参与闲置释放：它们随时可能被看见。

### 歌词

- 歌词页：整窗覆盖层，左侧大封面，右侧逐行滚动；用户滚动后暂停跟随，几秒后回到当前行。
- 桌面歌词：独立窗口（不属于主窗口，最小化主窗口不会被带走），歌词逐句高亮；字号、字体、行数（1 / 2 行）、两种颜色、对齐方式都可调。
- 桌面歌词的位置会被记住（关窗时落盘，下次显示回到原处）；旧坐标跑到屏幕外时兜底回到底部居中，不会把窗口丢在看不见的地方。

### 设置与外观

设置页每一项都遵守同一个约定：**显示值 = 落盘字符串 = 生效值**，且程序启动时会真的把配置读回来（`--settingscheck` 专门钉这一段）。

- 播放音质：无损 / 高品质 / 标准（取值表 `AppSettings.QualityValues`，老配置里的小写写法由 `Migrate()` 归一）。
- 外观：主题（跟随系统 / 浅色 / 深色，`ThemeValues`）、强调色预设 + 自定义取色，整条 `Primary*` 色阶和首页渐变一起变。
- 歌词：页面歌词对齐方式、字号；桌面歌词的行数、字体、字号、两种颜色、对齐方式。
- 窗口与托盘：关闭按钮行为可选「收进托盘」（默认）或「退出程序」；标题栏是否显示全屏按钮。
- 本地音乐目录：增删目录、按目录恢复被移除的曲目、看每个目录的文件数。
- 缓存：上限、目录、已用空间、清空。
- 内存：闲置释放的 5 分钟是写死的兜底，不进设置页——省内存不需要用户调参。
- 账号：当前账号、登录凭证、退出登录。
- 提示条走库里的 `InfoBarHost`：`title` 是等级标签（提示 / 成功 / 警告 / 错误），`content` 是具体消息；播放过程中的正常状态不弹条，只有失败 / 无权限 / 中断才弹。
- 弹条只有一条路：`InfoBarService.Info / Success / Warn / Error`，调用处直接写，页面、外壳、接口回调都一样。它替调用方处理「宿主还没注册」和「不在 UI 线程」两件事，所以哪里都能直接调，不必再发消息给外壳转一手。

### 系统媒体卡（Linux / MPRIS）

- 播放时在桌面上挂一块系统媒体卡：GNOME 43+ 的通知中心 / 快速设置、KDE 的「媒体控制器」、锁屏上的播放控件，都能看到封面、标题、歌手、进度条。
- 卡上的播放 / 暂停 / 上一首 / 下一首 / 拖进度 / 音量，反过来直接控制播放器；循环与随机也双向同步。
- `CanGoNext` / `CanGoPrevious` 会随「有没有曲目」一起广播。这俩不主动推的话，桌面只拿着启动时读到的 `false`，把切歌按钮一直置灰——表现就是「点了没反应」。
- 实现是自己当一台 MPRIS 播放器（`Services/MediaSession/`）：`org.mpris.MediaPlayer2.IzumiMusic`，对象路径 `/org/mpris/MediaPlayer2`。
  - 用 `Tmds.DBus.Protocol`（低层、无反射）而不是高层封装，`PublishAot` 下才不会被裁剪掉；
  - 位置**不主动广播**：协议里 `Position` 是客户端读的，桌面按 `PlaybackStatus` 自己插值，只在切歌 / seek 时校准；
  - 封面走 `file://`，写到临时目录（`izumi-media-art`），跟「缓存开关」无关——关掉缓存也不该让媒体卡变成灰块；
  - 窗口收进托盘时媒体卡留着（歌还在放），真退出才释放总线名。
- 桌面环境靠 `DesktopEntry=izumimusic` 找 `.desktop` 里的图标和名字。这份文件不用手动装：程序启动时会把它和图标写进 `~/.local/share`（模板是 `Assets/izumimusic.desktop`，`Exec` 换成本机真实路径），内容已经是最新就一个字节都不写，免得每次启动都让桌面重扫一遍。
- **单实例**：点桌面图标、点媒体卡上的应用名，都不会再起一个进程，而是把已经在跑的那个窗口抬出来（`Services/SingleInstance.cs`，Unix socket 抢占 + 一行激活消息）。没有这道闸门时，第二次启动的进程抢不到 MPRIS 名字，会退成 `instance<pid>` 另挂一张空媒体卡——那张卡上的上一首/下一首对着一个没有队列的播放器，按了没反应。

---

## 架构

一句话：**View 与 ViewModel 之间、页面与页面之间不互相持有引用**，只通过消息与共享状态协作。

### 三条通道

1. **View 发消息请求「做事」**：`Messaging/AppBus.cs` 是唯一门面（底层 `WeakReferenceMessenger`，弹窗、桌面歌词这类反复开关的接收者关掉后能被回收，不必逐个反注册）。
2. **View 绑定自己 `DataContext` 上的属性**：这是数据绑定，不构成「持有另一个 ViewModel」，可以直接用。
3. **要读全局状态就读 `Services/Runtime/*` 里的单例**：`AccountState`、`LikedCatalog`、`PlaylistCatalog`、`LocalCatalog`、`SearchState`、`DailyHighlight`、`PlaybackSnapshot`、`PageCatalog`。

View 里一条 `DataContext as XxxViewModel` 都没有。比如曲目表 `TrackList`：

- 列表内容取自自己那个 `ItemsControl` 的 `ItemsSource`（绑定给的），不看 ViewModel；
- 「正在播哪一行」读 `PlaybackSnapshot`；
- 要翻页就发 `LoadMoreTracksMessage`，列表的主人自己认领；
- 右键菜单先发 `TrackMenuRequestMessage` 收一份「能做什么」的清单，点下去再发 `TrackMenuInvokedMessage`——它不认识任何 ViewModel 类型。

### 组合根

- `PageCatalog`：页面注册表。切页只做两件事——把页面对象交给内容区做转场、发 `PageActivatedMessage` 让页面自己加载。页面之间拿不到引用，也就不可能去调别人的方法。
- `MainViewModel.Messages.cs`：外壳收的全部消息集中注册在这一张表里（导航 / 播放 / 收藏 / 账号 / 提示 / 弹窗 / 窗口 / 右键菜单），哪条消息归谁处理一眼能看全。

### 消息契约

- 只要通知：`record`（不可变，发出去就完事）。
- 需要回包 / 回填：`class` + `Completion`（`Task`）或由处理方填字段，例如 `PageActivatedMessage`、`SubmitCreatePlaylistMessage`、`TrackMenuRequestMessage`。
- 契约必须能自证：一条消息要有人 `new`、也要有人 `Handle<T>`，任一方为 0 就是空转（改完顺手搜一遍两边的出现次数）。
- 运行期数据要单独一栏，不要挤进「动作清单」：右键菜单里动作走 `Commands`，歌单走 `PlaylistTargets`，View 才知道该把哪一栏做成二级菜单。
- **提示条不算消息**：它只有一个出口（主窗口那台 `InfoBarManager`），调用处直接写 `InfoBarService.Info / Success / Warn / Error`，中间不再有 `AppMessage.Say*` 之类的别名，也不再「发消息 → 外壳收 → 再调服务」——哪句话会弹条，看代码就能看出来。`SetStatus` 那种「只写状态」的通道也已经删掉：页面状态（`Status`）只由页面自己写，喂加载遮罩与自检；想让人看见就直接弹条。

### 页面生命周期

- 页面是单例、可复用：`Loaded` 缓存让切页回来不重复拉数据。
- 要强制刷新（换本地目录、换歌单）必须先 `Invalidate()` 再导航——只改筛选条件不会让 `Loaded` 缓存的页面重扫。
- 登录、退出这类「整份数据换人」的场合，外壳调用 `PageCatalog.InvalidateAll()`，所有页面一起作废。
- 闲置太久（超过 5 分钟没再切到）的页面会被 `IdleRelease` 主动放掉数据并 `Invalidate()`：**当前页永远跳过**，其余页面下次切回来照常重新加载。

### 新增一个页面要改五处

`MusicPage` 枚举 → `ViewLocator` 映射 → `PageCatalog.Register(new XxxPageViewModel())` → 侧栏 `SidebarItem` → `MainWindow.OnSidebarItemInvoked` 里的 `NavKey` 翻译。

### 几条容易踩的约定

- 外壳只发 `PageActivatedMessage`，不调页面业务方法；`MainViewModel.PageOf<T>()` 只给 `Cli/*` 自检用，不进生产路径。
- 窗口的订阅晚于 catalog 的 `Load()` 是「首帧空」的通病（`MainWindow` 构造末尾才订阅，事件早发完了），新加共享状态时要么在 `OnLoaded` 补一次初始对齐，要么让服务提供「当前快照」让 View 主动拉一遍。
- 只有图标的按钮用 `ui:ToolButton`（颜色设在按钮自身的 `Foreground`）；列表悬停显隐只能用伪类样式（虚拟化会复用行，`PointerEntered/Exited` 会漏）。
- **共享索引改了，通知要收口**：`LikedCatalog` 有三个写入口（心形按钮、曲目行右键、播放条「更多 → 添加到」），每处各发一遍 `OnPropertyChanged` 迟早分叉（曾经就是菜单加进去、播放条的心不变红）。现在外壳订阅 `Changed`，只对「正在播的那首」发 `IsCurrentLiked` / `LikedData` / `LikedToolTip`，别的歌变了不重画。

---

## 技术栈

| 组件 | 用途 |
| --- | --- |
| .NET 10 / C# | 目标框架 `net10.0`，开启 nullable |
| [Avalonia](https://avaloniaui.net/) 12.1.4 | 跨平台 UI 框架 |
| [IzumiUI](../IzumiUI) | 控件与主题库（`IzumiWindow`、`Sidebar`、`PopupDrawer`、`ActionDialog`、`InfoBarHost`、`ToolButton`、`ContextMenu` 等） |
| CommunityToolkit.Mvvm 8.4.2 | `ObservableProperty` / `RelayCommand` 源生成器，以及 `WeakReferenceMessenger` |
| Hexa.NET.MiniAudio | 音频解码与输出 |
| InputSharpHook | 全局快捷键钩子 |
| Tmds.DBus.Protocol | Linux 的 MPRIS 媒体卡（D-Bus 服务端，无反射、AOT 友好） |
| System.Text.Json（源生成） | 配置 / 凭证 / 播放现场序列化，不走反射 |

---

## 目录结构

```
IzumiMusic/
├─ Messaging/
│  ├─ AppBus.cs            消息门面：Send / Handle / UnregisterAll + 导航、播放、提示的快捷方法
│  └─ Messages.cs          全部消息契约（导航、播放、收藏、账号、提示、弹窗、右键菜单…）
├─ Models/                 数据模型（Track、TrackRow、PlaylistRow、LocalFolder、Lyrics…）
├─ Services/
│  ├─ Audio/               播放器：解码、流缓冲、播放会话
│  ├─ MediaSession/        系统媒体卡：IMediaSession + MPRIS（Linux）+ 状态桥
│  ├─ QQMusic/             接口客户端、扫码登录、凭证存储
│  ├─ Runtime/             共享状态：AppState（账号 / 收藏 / 歌单 / 本地 / 搜索 / 现场）+ PageCatalog
│  ├─ AppSettings.cs       本地配置（音质、主题、音量、目录、封面映射、隐藏曲目…）
│  ├─ PlaybackMemory.cs    播放现场：存 / 读 playback.json，下次启动接着听
│  ├─ CacheStore.cs        磁盘缓存：封面 / 音频、上限淘汰、换目录、清空
│  ├─ SingleInstance.cs    单实例闸门：第二次启动转发激活请求并退出
│  ├─ DesktopEntryInstaller.cs  .desktop + 图标自动写进 XDG 目录
│  ├─ GlobalShortcutKeyService.cs  全局快捷键的钩子线程
│  ├─ InfoBarService.cs    提示条管理器（外壳 Loaded 后注册）+ `Info / Success / Warn / Error` 快捷方法
│  ├─ IdleRelease.cs       闲置释放：定期摘掉没用的封面、放掉切走的页面数据
│  └─ RemoteImage.cs       封面下载 + 按宽度解码 + LRU / 闲置双重淘汰
├─ ViewModels/
│  ├─ MainViewModel.*.cs   外壳：播放 / 队列 / 歌单 / 本地 / 歌词 / 电台 / 账号 / 消息注册
│  └─ Pages/               各页面的 ViewModel
├─ Views/
│  ├─ Controls/            TrackList、PlayerBar、LyricsView、SeekBar、NowPlayingBars、PageHeader、RowMenu
│  ├─ Dialogs/             登录 / 新建歌单 / 改名 的弹窗内容 + 统一弹窗服务
│  └─ Pages/               各页面视图
├─ Styles/                 颜色、控件样式
├─ Cli/                    命令行自检（只在 Debug 编译，Release / 发布包不带；见下）
├─ Packaging/              Linux 桌面集成：装到系统目录 / 打包用的脚本（模板在 Assets/）
├─ Utils/MemoryTrim.cs     空闲时归还内存
└─ docs/                   截图与设计笔记
```

---

## 构建与运行

需要 .NET 10 SDK，并且同级目录下要有 `IzumiUI` 源码：

```
<父目录>/
├─ IzumiMusic/   ← 本仓库
└─ IzumiUI/      ← 控件库（项目引用 ../IzumiUI/src/IzumiUI/IzumiUI.csproj）
```

```bash
# 调试构建
dotnet build

# 运行
dotnet run

# 发布（csproj 已开 PublishAot / TrimMode=partial）
dotnet publish -c Release -r win-x64
```

Linux 的桌面条目（媒体卡上显示的名字和图标）**不用手动装**：程序启动时会把 `Assets/izumimusic.desktop` 和图标写进 `~/.local/share`，`Exec` 换成本机真实路径。

要装到系统目录、或者打包时不想先启动一次，再用脚本（读的是同一份模板）：

```bash
./Packaging/install-desktop.sh /usr/local/share   # → 系统级（要写权限）
desktop-file-validate ~/.local/share/applications/izumimusic.desktop
```

> 窗口在任务栏里跟桌面条目对不上、出现两个图标的话，改 `Assets/izumimusic.desktop` 里的 `StartupWMClass`（默认 `IzumiMusic`，取的是进程名）。

> 首次运行会自动创建配置目录；没有登录也能用本地音乐和排行榜，其余页面会显示登录引导。

---

## 数据与配置

| 文件 | 位置（Windows） | 内容 |
| --- | --- | --- |
| `settings.json` | `%APPDATA%\IzumiMusic\settings.json` | 音质、主题与强调色、音量、全屏按钮、桌面歌词（位置 / 字号 / 字体 / 行数 / 颜色）、关闭行为、本地目录、隐藏的本地曲目、歌单封面映射、缓存开关与上限 |
| `session.json` | `%APPDATA%\IzumiMusic\session.json` | 登录凭证（等价于密码，文件权限 0600） |
| `playback.json` | `%APPDATA%\IzumiMusic\playback.json` | 上次的播放现场：队列（最多 500 首）、第几首、毫秒位置、保存时间（7 天内才恢复） |
| `login.log` | `%APPDATA%\IzumiMusic\login.log` | 扫码登录的排查日志 |
| `Cache/` | `%LOCALAPPDATA%\IzumiMusic\Cache\` | 封面（`image/`）与听过的音频（`audio/`），默认不缓存；开启后默认上限 1 GB，可在设置里改目录 / 上限 / 清空 |

Linux / macOS 走平台惯例（如 `~/.config/IzumiMusic/`）。

- 配置读坏了一律回默认值，不会阻塞启动；删掉 `session.json` 等于退出登录。
- 音量在配置文件里是 `0–100` 的整数，只在传给音频设备时除以 100。
- 配置里的字符串比较一律忽略大小写（音质存 `Lossless/High/Standard`，主题存 `System/Light/Dark`，取值表在 `AppSettings.QualityValues/ThemeValues`）。
- 播放现场是单独一份文件，删掉它等于「这次不接着听」，不会影响其它设置。

---

## 快捷键

| 快捷键 | 作用 |
| --- | --- |
| `Ctrl+Shift+Left` / `Ctrl+Shift+Right`（Linux）· `Ctrl+Alt+Left` / `Ctrl+Alt+Right`（Windows） | 上一首 / 下一首 |
| `Ctrl+Alt+Space` | 播放 / 暂停 |
| `Ctrl+Alt+L` | 收藏 / 取消收藏当前曲目 |
| `Ctrl+Alt+Shift+L` | 开关桌面歌词 |
| `Ctrl+Alt+Shift+小键盘 +` / `-` | 音量 ±5 |
| `Esc` | 关闭播放列表抽屉 / 弹窗 |

---

## 命令行自检

界面行为大多「只能在运行时看清」，所以项目把这些回归都做成了命令。

**这些开关只在 Debug 版存在。** `Cli/` 整个目录在 `Configuration != Debug` 时不参与编译（`IzumiMusic.csproj` 里 `<Compile Remove="Cli/**/*.cs" />`），`Program.cs` 的开关与参数解析、`App.axaml.cs` 的挂载分支也都包在 `#if DEBUG` 里。所以 Release 与发布包里既没有这些开关，也没有任何能绕过单实例闸门、改本机配置、往账号里写歌单的隐藏入口——只有 Debug 版会解析它们：

```bash
./bin/Debug/net10.0/IzumiMusic.exe --homecheck
```

| 参数 | 验证内容 |
| --- | --- |
| `--rowmenu` | 曲目表右键菜单的结构（歌单只能出现在「添加到」二级菜单里，不许平铺到一级），并实测菜单宽度（长专辑名不得把菜单撑宽，子菜单不窄于 180px，有子菜单的那行要露出箭头且不被右边裁掉） |
| `--queuecheck` | 添加到播放列表 / 从播放列表移除 / 抽屉打开时滚到当前项 / 律动条随播放暂停跳动与冻住 |
| `--settingscheck` | 设置页的「显示值 = 落盘字符串 = 生效值」：主题切换真的换了变体、音质每一档都落到对应档位、全屏按钮等开关启动时被读回；顺带确认闲置释放仍是固定的 5 分钟（不进设置页） |
| `--playbackcheck` | 播放现场的存读往返、队列超限截断、启动只摆样子不出声、按播放键从存下的位置接着听、退出时写盘；顺带把播放条「更多」菜单真开一次 |
| `--likecheck` | 播放条那颗心跟不跟共享索引（正在播的这首变了要发 `IsCurrentLiked` / `LikedData` / `LikedToolTip` 三条通知，别的歌变了不许发），以及「添加到」判重用的歌单索引（登记 / 加歌 / 删歌 / 没登记过不等于空） |
| `--skipcheck` | 一首放不出来时自动接上下一首 |
| `--autonext <关键词>` | 正常播完自动接下一首 |
| `--stress <关键词>` / `--steps` | 连续播放 / 连点的稳定性；上一首、下一首之后列表高亮有没有跟过来 |
| `--seekcheck <歌名>` | 进度条跳转与重新起流 |
| `--scrollcheck` | 切页回来有没有滚到正在播的那一行，以及列表虚拟化是否真的生效 |
| `--morecheck [关键词]` | 搜索页 / 排行榜页的滚动分页：行数真的长上来、没有重复 |
| `--localcheck` | 本地多目录：侧栏子项、全部 / 单目录行数、页内换目录真的重扫、去重与高亮 |
| `--editcheck` | 本地歌从列表移除（含落盘与还原），以及设置页里按目录恢复（只动那一个目录） |
| `--cachecheck` | 磁盘缓存：选「不缓存」时什么都不写、写入能读回、超上限按最旧淘汰、换目录会搬家、清空清得干净（全程在临时目录里跑） |
| `--homecheck` | 首页登录引导显隐、电台页只有一张卡（无曲目表）、耳机 / 封面按开台状态切换 |
| `--radiocheck` | 电台无限续播 + 分批：开台只取 10 首、起播就是队列第一首，之后每轮推到队尾都能按批（≤10）补到新歌且电台模式不掉 |
| `--infobarcheck` | 提示条行为（播放不打扰、换内容建新条、title + content、`InfoBarService` 四种等级都落到同一台 manager、从后台线程调用也会切回 UI 线程） |
| `--volumecheck` | 音量整数 0–100 全链路（VM / 滑块 / 配置 / 夹取） |
| `--gradientcheck` | 换主题色后首页 / 日推渐变同步 |
| `--closecheck` | 关闭行为：默认收托盘、两个方向判定、下拉初值 |
| `--exitcheck` | 选「退出程序」后点 ✕ 能真正结束进程 |
| `--traycheck` | 托盘菜单的文案与勾选状态（原生菜单截不了图，只能打印） |
| `--lyricsposcheck` | 桌面歌词：拖动 → 关窗落盘 → 再开回到原处；旧坐标越界时兜底到屏内 |
| `--memcheck` | 反复切页后的封面缓存预算与页面行数；另外用极短闲置跑一次扫描，验证「切走的页面真的放掉、当前页不动、切回来重新加载」 |
| `--covercheck` | 歌单封面同步：临时歌单上跑一遍上传 + 写歌单 + 读回确认，跑完删掉 |
| `--delcheck` | 删除歌单：临时歌单上跑一遍删除，确认账号、列表、选中项、本地封面映射都跟着更新 |
| `--notifycheck` | 系统媒体卡：总线名与自省、属性往返、Metadata 与 PlaybackStatus、`CanGoNext` 变 true 且**真的广播了** `PropertiesChanged`（后台跑 `busctl monitor` 抓信号）、系统的 `Next` / `Previous` / `PlayPause` 能真的控制播放器（先比 PID，防止被另一个实例占着名字蒙混过关） |
| `--singlecheck` | 单实例闸门（第二份被挡下并转发激活请求）与桌面条目自动安装（Exec 指向当前二进制、图标落盘、内容没变不重写）；桌面条目写进临时目录，不碰真实的 `~/.local/share` |
| `--shot <png> [--page <页>] [--queue] [--radio] [--lyrics] [--desktop-lyrics] [--loading] [--album] [--hover <行号>] [--play]` | 截图（隐藏的重绘入口，用于回归比对）；`IZUMI_SHOT_SWITCH=<页>` 播完再切页、`IZUMI_SHOT_FOCUS=<分组标题>` 把某张卡（或组内某一行）滚到眼前 |

这些自检都不写用户的真实数据：会改配置的那几个（`--editcheck`、`--covercheck`、`--closecheck`、`--lyricsposcheck`、`--settingscheck`、`--localcheck`）跑完会把 `settings.json` 按字节还原，`--playbackcheck` 同样还原 `playback.json`；`--covercheck`、`--delcheck` 还会自建临时歌单，结束时删掉。

> 注意：靠「备份字节再还原」的检查**别在配置文件本身就是空的时候跑**——原文件不存在，还原就等于把自检写出来的内容留下。

另外还有几个不启界面、直接打接口的命令，用来排查问题：

| 参数 | 用途 |
| --- | --- |
| `--selftest <关键词>` | 搜索 → 取地址 → 空后端解码 2 秒，验证网络与解码链路 |
| `--lib` / `--newlist` / `--favprobe` / `--dellist <编号>` | 列歌单 / 建歌单 / 收藏与加歌往返 / 删歌单 |
| `--addprobe` | 重复加歌的服务端反应：拿「我喜欢」里的一首对自己再 add 一次，确认它返回成功且不产生重复条目（所以判重只能在客户端做） |
| `--vip` / `--account` / `--qr [qq\|wechat]` / `--code <授权码>` | 会员信息、账号信息、扫码登录、换票接口 |

---

## 已知限制

- **私有接口**：在线部分依赖 QQ 音乐的非公开接口，接口变动时可能失效；这类问题通常表现为列表空、取不到播放地址。`music.social.*` 一组已经下线（返回 500003）。
- **歌单封面会同步到账号**：本地选图后先走 `FileSystem/PutImage` 传成图片，再用 `PlaylistBaseWrite/EditPlaylist` 写进歌单，所以换台设备登录也能看到；本机另外存一份映射，重开不用重新下载。
- **换封面走的是网页端那套接口**：`EditPlaylist` 的 `mask` 是字段位图，改一项要整组字段回写，代码里先读一次歌单现状再覆盖，避免把名字 / 简介 / 公开性清空。
- **侧栏「本地」组只有目录行，没有「全部」入口**：切到某个目录之后，本进程内回不到「全部本地音乐」（重启会回到全部，因为当前筛选不落盘）。想补的话，在组首加一行「全部本地音乐」，键用 `lf:` 加上空 id，并在 `OnSidebarItemInvoked` 里把空 id 翻成 `null` —— `SelectFolder(null)` 才是全部，`""` 会被当成一个不存在的目录 id。
- **桌面歌词窗口暂时不能拖动**（`OnFramePointerPressed` 里有一处刻意的 `return`）：位置记忆本身是好的——程序摆的位置、跨会话恢复、越界兜底都在；只是用户手动拖不动。想打开把那段 `return` 去掉。
- **桌面歌词窗口不适合多显示器频繁切换**：旧坐标落在屏幕外时会退回居中，不会把窗口丢在看不见的地方。
- **「添加到」的判重只覆盖已知的那部分曲目**：「我喜欢」取的是登录时那一次 mid 索引（接口单次 300 首），普通歌单靠「打开过就登记」的会话缓存（同样 300 首上限）。更大的歌单 / 收藏夹里没被索引到的那截，判重会漏，表现为「再加一次也提示成功」——不误拦，只是多一次幂等写入。要覆盖全量得按 `song_begin` 翻页拉完，代价是点一次「添加到」要等好几轮请求。
- **本机实测 `.ogg` 播放不起来**（疑似音频后端对 vorbis 的支持问题，未深入排查）；`--playbackcheck` 因此改用 flac 做素材。MP3 / FLAC / AAC 正常。
- **闲置释放之后切回来要重新拉一次**：列表内容、首页卡片、已购专辑都会重取，离线时会看到加载失败而不是旧列表；列表的滚动位置也不保留（回到顶部）。5 分钟是写死的，没有「不释放」这一档。
- **内存里的封面缓存上限是固定的 64 MB**：改解码宽度或加大量卡片（比如一屏放几百张）时，要么调 `RemoteImage.BudgetBytes`，要么接受更频繁的重新解码——淘汰只影响内存，磁盘缓存还在。
- **系统媒体卡目前只有 Linux**：走的是 MPRIS，Windows（SMTC）和 macOS（Now Playing）还没接；`NowPlayingBridge` 那层已经按平台无关写了，补后端就行。另外 Linux 上要有会话总线（纯 SSH 里没有），没有时安静地不显示，不影响播放。

---

## 致谢

- UI 框架：[Avalonia](https://avaloniaui.net/)
- 控件与主题：[IzumiUI](../IzumiUI)
- 音频解码：[MiniAudio](https://github.com/mackron/miniaudio)（Hexa.NET 绑定）
