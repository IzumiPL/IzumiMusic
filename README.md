# IzumiMusic

一个用 Avalonia + IzumiUI 写的桌面音乐客户端：在线曲库接 QQ 音乐，本地曲库直接读自己硬盘上的文件，两边共用同一套列表、播放器和歌词。

界面走 Material Design 3 的风格（圆角卡片、语义色、强调色可换），播放器部分自己实现（MiniAudio 解码 + 流式缓冲），所以不依赖系统媒体框架，Windows / Linux / macOS 都能跑。

![首页](docs/shot_home.png)

---

## 目录

- [功能](#功能)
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
| 首页 | 今日为你推荐（推荐流歌单）、每日推荐大卡（右侧是今天第一首的封面）、精选歌单、榜单卡片、我的歌单 |
| 每日推荐 | 每天一份的推荐流 + 大封面抬头 |
| 电台 | 一张「正在放」的大卡（封面 / 曲名 / 歌手 / 播放暂停 / 下一首 / 换一批），开台只取 10 首，听完自动接着补；队列只在右侧播放列表抽屉里（翻页 → 回第一页重筛 → 热歌兜底） |
| 排行榜 | 官方榜单目录，选中即时切换 |
| 已购音乐 | 已购专辑墙 + 曲目表 |
| 我的歌单 | 自己的歌单 + 「我喜欢」；支持新建、改名、换封面（同步到账号）、删除（二次确认）、移除曲目 |
| 搜索 | 关键词搜索，滚动到底自动翻页 |

- 扫码登录（QQ / 微信），凭证本地保存，登录后可读会员曲、无损音质。
- 「我喜欢」在全局建一张 mid 索引，任何页面上的心形都同步。

![每日推荐](docs/shot_daily.png)

![电台](docs/shot_radio.png)

![播放列表](docs/shot_queue.png)

### 本地音乐

- 可以添加多个本地目录，每个目录在侧栏「本地」下单独占一项；父子目录重复扫描会按完整路径去重。
- 右键「从列表中移除」只把记录藏起来（写进配置），磁盘上的文件不动；设置 →「本地音乐目录」里每个目录行右边有「恢复 N 首」，只放回这个目录里被移除的歌，不会牵动别的目录。
- 本地文件不走网络：直接开解码器，标签时长不可靠时以解码器算出来的为准。

### 播放与队列

- 边下边播：先缓冲一段再开声，拖动进度条会重新起流并定位。
- 播放队列是「开播那一刻的快照」，切页、搜索都不会打断正在听的那一串。
- 播放列表抽屉（`PopupDrawer`，从右侧滑出）：
  - 打开时自动滚到正在播放的那一首，抬头显示「第 3 / 42 首」；
  - 行首悬停浮出播放键，正在播的那一行换成三根跳动的小条（暂停时冻住）；曲目表用的是同一套（`NowPlayingBars`）；
  - 行上右键可以「立即播放」或「从播放列表移除」，移掉正在播的那首不会打断播放；
  - 曲目表右键「添加到播放列表」把歌补到队尾（重复添加会被挡下）。
- 播放失败自动接下一首：取不到播放地址、解码异常、流中途断掉都会自动往后跳一首，连续失败到上限才停手并报错。
- 循环三态（关 / 列表循环 / 单曲循环）、随机播放；电台在队列快放完时自动补货。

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
- 多个实例同时开时，后启动的会退到 `org.mpris.MediaPlayer2.IzumiMusic.instance<pid>`，不会被前一个挡住。

### 缓存

- 默认**不缓存**（设置 →「缓存上限」第一格）。选了上限之后，封面和听过的歌才落盘（`CacheStore`）：封面按 URL 存原始字节，同一张图不同尺寸共用一份；音频按「mid + 音质」存，所以同一首歌第二次听直接读本地文件，不走网络（流地址里的 vkey 每次都变，按 URL 存永远不会命中）。
- 设置 →「缓存」里可以选不缓存 / 上限（256 MB / 512 MB / 1 GB / 2 GB / 4 GB / 8 GB / 10 GB）、换目录（会把已有缓存搬过去）、看已用空间、一键清空。超出上限按「最久没用」先删，删到上限的九成——留点余量，免得每存一张封面就全盘扫一遍。关掉缓存只是不再读写，盘上已有的文件留着（换成上限时还能直接用），想释放就点「清除缓存」。
- 只缓存收全的音频：断流、被服务器掐断的半截文件不存，下次重下；读到的缓存文件解不开就删掉重下，不会一直撞同一个坏文件。

![缓存设置](docs/shot_cache.png)

### 歌词

- 歌词页：整窗覆盖层，左侧大封面，右侧逐行滚动。
- 桌面歌词：独立窗口（不属于主窗口，最小化主窗口不会被带走），歌词逐句高亮；字号、字体、行数（1 / 2 行）、两种颜色都可调。

### 外观与系统

- 主题：跟随系统 / 浅色 / 深色；强调色预设 + 自定义取色，整条 `Primary*` 色阶和首页渐变一起变。
- 提示条走库里的 `InfoBarHost`：`title` 是等级标签（提示 / 成功 / 警告 / 错误），`content` 是具体消息；播放过程中的正常状态不弹条。
- 托盘图标常驻；关闭按钮行为可选「收进托盘」（默认）或「退出程序」。
- 全局快捷键（见下表），即使窗口在托盘里也生效。

![设置](docs/shot_settings.png)

---

## 技术栈

| 组件 | 用途 |
| --- | --- |
| .NET 10 / C# | 目标框架 `net10.0`，开启 nullable |
| [Avalonia](https://avaloniaui.net/) 12.1.4 | 跨平台 UI 框架 |
| [IzumiUI](../IzumiUI) | 控件与主题库（`IzumiWindow`、`Sidebar`、`PopupDrawer`、`ActionDialog`、`InfoBarHost`、`ToolButton` 等） |
| CommunityToolkit.Mvvm 8.4.2 | `ObservableProperty` / `RelayCommand` 源生成器 |
| Hexa.NET.MiniAudio | 音频解码与输出 |
| InputSharpHook | 全局快捷键钩子 |
| Tmds.DBus.Protocol | Linux 的 MPRIS 媒体卡（D-Bus 服务端，无反射、AOT 友好） |
| System.Text.Json（源生成） | 配置与凭证序列化，不走反射 |

架构上是一个外壳 + 多个页面：

- `MainViewModel`（按功能拆成 `MainViewModel.Playback.cs`、`.TrackActions.cs`、`.Playlists.cs`、`.Local.cs`、`.Lyrics.cs`、`.Radio.cs`、`.Account.cs`）持有跨页面的状态：播放、队列、账号、歌单、本地目录。
- `PageViewModel` 的派生类各自持有本页的曲目列表与加载状态，切页不互相干扰。
- 视图层只做「视图才有资格做」的事：文件选择器、弹窗、拖动、滚动定位。

---

## 目录结构

```
IzumiMusic/
├─ Models/                 数据模型（Track、TrackRow、PlaylistRow、LocalFolder、Lyrics…）
├─ Services/
│  ├─ Audio/               播放器：解码、流缓冲、播放会话
│  ├─ MediaSession/        系统媒体卡：IMediaSession + MPRIS（Linux）+ 状态桥
│  ├─ QQMusic/             接口客户端、扫码登录、凭证存储
│  ├─ AppSettings.cs       本地配置（音量、主题、目录、封面映射、隐藏曲目…）
│  ├─ CacheStore.cs        磁盘缓存：封面 / 音频、上限淘汰、换目录、清空
│  ├─ SingleInstance.cs    单实例闸门：第二次启动转发激活请求并退出
│  ├─ DesktopEntryInstaller.cs  .desktop + 图标自动写进 XDG 目录
│  └─ RemoteImage.cs       封面下载 + 按宽度解码 + LRU 缓存
├─ ViewModels/
│  ├─ MainViewModel.*.cs   外壳：播放 / 队列 / 歌单 / 本地 / 歌词 / 电台 / 账号
│  └─ Pages/               各页面的 ViewModel
├─ Views/
│  ├─ Controls/            TrackList、PlayerBar、LyricsView、SeekBar、右键菜单零件
│  ├─ Dialogs/             ActionDialog 内容 + 统一弹窗服务
│  └─ Pages/               各页面视图
├─ Styles/                 颜色、控件样式
├─ Cli/                    命令行自检（见下）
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
| `settings.json` | `%APPDATA%\IzumiMusic\settings.json` | 音质、主题与强调色、音量、桌面歌词设置、关闭行为、本地目录、隐藏的本地曲目、歌单封面映射 |
| `session.json` | `%APPDATA%\IzumiMusic\session.json` | 登录凭证（等价于密码，文件权限 0600） |
| `login.log` | `%APPDATA%\IzumiMusic\login.log` | 扫码登录的排查日志 |
| `Cache/` | `%LOCALAPPDATA%\IzumiMusic\Cache\` | 封面（`image/`）与听过的音频（`audio/`），默认上限 1 GB，可在设置里改目录 / 上限 / 清空 |

Linux / macOS 走平台惯例（如 `~/.config/IzumiMusic/`）。

- 配置读坏了一律回默认值，不会阻塞启动；删掉 `session.json` 等于退出登录。
- 音量在配置文件里是 `0–100` 的整数，只在传给音频设备时除以 100。

---

## 快捷键

| 快捷键 | 作用 |
| --- | --- |
| `Ctrl+Shift+Left` / `Ctrl+Shift+Right`（Linux）· `Ctrl+Alt+Left` / `Ctrl+Alt+Right`（Windows） | 上一首 / 下一首 |
| `Ctrl+Alt+Space` | 播放 / 暂停 |
| `Ctrl+Alt+L` | 收藏 / 取消收藏当前曲目 |
| `Ctrl+Alt+Shift+L` | 开关桌面歌词 |
| `Ctrl+Alt+Shift++` / `Ctrl+Alt+Shift+-` | 音量 ±5 |
| `Esc` | 关闭播放列表抽屉 / 弹窗 |

---

## 命令行自检

界面行为大多「只能在运行时看清」，所以项目把这些回归都做成了命令：

```bash
./bin/Debug/net10.0/IzumiMusic.exe --homecheck
```

| 参数 | 验证内容 |
| --- | --- |
| `--rowmenu` | 曲目表右键菜单的结构，并实测菜单宽度（长专辑名不得把菜单撑宽） |
| `--queuecheck` | 添加到播放列表 / 从播放列表移除 / 抽屉打开时滚到当前项 / 律动条随播放暂停跳动与冻住 |
| `--skipcheck` | 一首放不出来时自动接上下一首 |
| `--autonext <关键词>` | 正常播完自动接下一首 |
| `--editcheck` | 本地歌从列表移除（含落盘与还原），以及设置页里按目录恢复（只动那一个目录） |
| `--covercheck` | 歌单封面同步：临时歌单上跑一遍上传 + 写歌单 + 读回确认，跑完删掉 |
| `--delcheck` | 删除歌单：临时歌单上跑一遍删除，确认账号、列表、选中项、本地封面映射都跟着更新 |
| `--memcheck` | 反复切页后的封面缓存预算与页面行数 |
| `--localcheck` | 本地目录切换、去重、侧栏高亮 |
| `--homecheck` | 首页登录引导显隐、电台页只有一张卡（无曲目表）、耳机 / 封面按开台状态切换 |
| `--radiocheck` | 电台无限续播 + 分批：开台只取 10 首、起播就是队列第一首，之后每轮推到队尾都能按批（≤10）补到新歌且电台模式不掉 |
| `--infobarcheck` | 提示条行为（播放不打扰、换内容建新条、title + content） |
| `--cachecheck` | 磁盘缓存：选「不缓存」时什么都不写、写入能读回、超上限按最旧淘汰、换目录会搬家、清空清得干净（全程在临时目录里跑） |
| `--notifycheck` | 系统媒体卡：总线名与自省、音量属性往返、播放后 Metadata（标题 / artUrl）与 PlaybackStatus、`CanGoNext` 变 true 且**真的广播了** `PropertiesChanged`（后台跑 `busctl monitor` 抓信号，只读属性抓不到这个坑）、系统 `Next` / `Previous` 能真的换歌、`PlayPause` 能暂停播放器（外部用 `busctl` 当另一个客户端；先比 PID，防止被另一个实例占着名字蒙混过关） |
| `--singlecheck` | 单实例闸门（第二份被挡下并转发激活请求）与桌面条目自动安装（Exec 指向当前二进制、图标落盘、内容没变不重写）；桌面条目写进临时目录，不碰真实的 `~/.local/share` |
| `--volumecheck` | 音量整数 0–100 全链路（VM / 滑块 / 配置 / 夹取） |
| `--gradientcheck` | 换主题色后首页 / 日推渐变同步 |
| `--closecheck` | 关闭行为：默认收托盘、两个方向判定、下拉初值 |
| `--exitcheck` | 选「退出程序」后点 ✕ 能真正结束进程 |
| `--lyricsposcheck` | 桌面歌词关窗记住位置（当前与代码里的临时短路不一致，见下） |
| `--seekcheck <歌名>` / `--stress` / `--steps` | 定位、连续切歌、上一首 / 下一首高亮 |
| `--shot <png> [--page <页>] [--queue]` | 截图（隐藏的重绘入口，用于回归比对）；`IZUMI_SHOT_SWITCH=<页>` 播完再切页、`IZUMI_SHOT_FOCUS=<分组>` 把某张卡滚到眼前 |

这些自检都不写用户的真实数据：会改配置的那几个（`--editcheck`、`--covercheck`、`--closecheck`、`--lyricsposcheck` 等）跑完会把 `settings.json` 按字节还原；`--covercheck` 还会自建一个临时歌单，结束时删掉。

---

## 已知限制

- **歌单封面会同步到账号**：本地选图后先走 `FileSystem/PutImage` 传成图片，再用 `PlaylistBaseWrite/EditPlaylist` 写进歌单，所以换台设备登录也能看到；本机另外存一份映射，重开不用重新下载。
- **换封面走的是网页端那套接口**：`EditPlaylist` 的 `mask` 是字段位图，改一项要整组字段回写，代码里先读一次歌单现状再覆盖，避免把名字/简介/公开性清空。
- **私有接口**：在线部分依赖 QQ 音乐的非公开接口，接口变动时可能失效；这类问题通常表现为列表空、取不到播放地址。
- **桌面歌词位置记忆暂时关闭**：`DesktopLyricsWindow.RestorePosition()` 目前直接落到「顶部居中」，拖动也在 `OnFramePointerPressed` 里用 TODO 关掉了——代码里是刻意短路，不是忘了接线；想恢复「记住最后位置 + 可拖动」把那段 `return` 去掉即可。
- **桌面歌词窗口不适合多显示器频繁切换**：旧坐标落在屏幕外时会退回居中，不会把窗口丢在看不见的地方。
- **系统媒体卡目前只有 Linux**：走的是 MPRIS，Windows（SMTC）和 macOS（Now Playing）还没接；`NowPlayingBridge` 那层已经按平台无关写了，补后端就行。另外 Linux 上要有会话总线（纯 SSH 里没有），没有时安静地不显示，不影响播放。媒体卡上的应用名和图标来自 `.desktop` 条目，程序启动时会自动写一份，不用手动处理。

---

## 致谢

- UI 框架：[Avalonia](https://avaloniaui.net/)
- 控件与主题：[IzumiUI](../IzumiUI)
- 音频解码：[MiniAudio](https://github.com/mackron/miniaudio)（Hexa.NET 绑定）
