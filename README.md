<p align="center">
  <img width="18%" align="center" src="Assets/app.png" alt="logo">
</p >

<h1 align="center">Lunote</h1>

<div align="center">

[![MIT](https://img.shields.io/badge/License-GPL-blue?color=#4ec820)](LICENSE)
[![Avalonia](https://img.shields.io/badge/Avalonia-(12.1.4)-blue?color=%238b44ac)](https://avaloniaui.net/)
[![Platform](https://img.shields.io/badge/Platform-Win32%20%7C%20Linux%20%7C%20macOS-00aff1)](https://github.com/IzumiPL/Lunote)

</div>

![gallery](/LyricsView.png)

## 功能一览

### QQ 音乐在线功能

- QQ / 微信扫码登录,保存并恢复登录状态
- 首页推荐、每日推荐
- 首页「听「xxx」的也在听」：登录后按当前账号画像推荐单曲，3 × 3 排列，悬停在推荐区域上显示左右翻页按钮；单曲行支持右键菜单（添加到我喜欢 / 添加到歌单 / 下一首播放 / 添加到播放列表 / 复制歌名 / 查看歌手与专辑）
- 按关键词搜索歌曲、专辑、歌单、歌手,顶部用 SegmentedBar 分段切换,各分段都支持滚动分页加载；点击专辑 / 歌手 / 歌单卡片切换页面查看曲目列表,统一通过标题栏返回按钮返回
- 排行榜采用 QQ 音乐式布局：顶部四张巅峰榜精选卡 + 「全部榜单」海报墙（两种封面、播放量、日期与前三首预览），悬停封面显示居中播放键，点击卡片查看该榜曲目列表
- 浏览电台推荐,支持电台歌曲自动续播
- 查看个人歌单、我喜欢的歌曲及已购数字专辑
- 创建、删除、重命名歌单,编辑歌单简介和封面
- 收藏 / 取消收藏歌曲,将歌曲添加到歌单
- 根据账号权限获取标准、高品质或无损音质的播放资源

在线歌曲、歌单和音质的可用范围由 QQ 音乐账号权限、地区及服务端策略决定

### 本地音乐库

- 添加多个音乐目录,递归扫描目录中的音频文件
- 读取标题、歌手、专辑、时长等标签；标签不完整时尝试根据文件名识别信息
- 支持扫描的扩展名包括 `.mp3`、`.flac`、`.m4a`、`.aac`、`.wav`、`.ogg`、`.wma`、`.ape`
- 隐藏不需要显示的本地歌曲,并可按目录恢复
- 本地文件直接从磁盘读取,不会上传到网络

扫描器识别扩展名不代表所有编码都已在每个平台验证可播放,实际解码能力取决于 MiniAudio 和运行环境

### 播放与队列

- 播放、暂停、上一首、下一首、音量调节和进度定位
- 随机播放、关闭循环、列表循环、单曲循环
- 在线音频流式缓冲；本地文件与在线歌曲使用统一播放链路
- 播放队列支持查看、定位当前歌曲及管理队列项目
- 曲目列表右键菜单：添加到（二级菜单里是「我喜欢」与账号歌单）/ 下一首播放 / 添加到播放列表 / 复制歌名 / 查看歌手与专辑
- 切换页面或搜索歌曲不会意外替换当前播放队列
- 电台队列接近末尾时自动获取后续歌曲
- 播放失败时尝试跳过当前歌曲；连续失败达到阈值后停止播放并提示
- 保存最近一次播放队列和进度；重新启动后恢复播放现场,但不会自动开始播放
- 桌面顶部有一条**播放岛**：无边框置顶的小胶囊，中间那行显示**当前歌词**（单行收尾，没唱到 / 没歌词时回落成歌名，歌名挂在悬停提示上）和一条律动条（`Controls/Equalizer`，条数 / 高度 / 节奏都是属性），点右侧列表图标向下展开当前队列、再点收起，左侧图标回到主窗口；展开时会自动滚到正在播的那一首
- 播放岛跟着主窗口的生死走：主窗口显示时它浮上来，关闭时一起收掉（收进托盘 / 点托盘图标隐藏时也一起藏），所以点 ✕ 是真的退出，进程不会赖在后台
- 播放岛的队列行支持右键：**添加到我喜欢**（已收藏时变成「从「我喜欢」移除」）、**添加到**（二级菜单里是账号里的歌单）、**从播放列表移除**

### 歌词与桌面歌词

- 歌词页面显示专辑封面和逐行歌词
- 非中文歌曲自动获取中文翻译歌词,播放条上的「译」按钮统一控制是否显示译文
- 歌词页开启译文时,每句原文下方显示对应译文
- 歌词根据播放进度自动滚动；手动滚动后暂时停止自动跟随
- 提供独立桌面歌词窗口；双行模式下第二行显示当前句译文（当前句没有译文时退回下一句原文）,单行模式与播放岛不显示译文
- 可设置桌面歌词字体、字号、行数、对齐方式和播放状态颜色
- 保存桌面歌词窗口位置,并在原位置不可用时回退到可见屏幕区域
- Windows 支持桌面歌词窗口鼠标穿透 / 锁定相关操作

### 外观、缓存与系统集成

- 跟随系统、浅色和深色主题
- 预设及自定义强调色
- 设置默认音质、音量、歌词样式、窗口关闭行为
- 管理本地音乐目录
- 可启用封面和音频磁盘缓存,设置容量上限、迁移缓存目录及清理缓存
- Linux 通过 MPRIS 接入 GNOME、KDE 等桌面环境的系统媒体控制
- 系统媒体控制支持曲目信息、播放 / 暂停、上一首 / 下一首、定位、音量和播放模式
- 全局快捷键控制播放和桌面歌词

## 使用方法

### 1. 启动与首次使用

1. 启动 Lunote
2. 如果只想播放本地音乐,可以先进入设置,添加一个或多个音乐目录
3. 如果需要使用 QQ 音乐在线曲库,进入登录页面,使用 QQ 或微信扫码登录
4. 登录成功后返回首页,即可浏览推荐、搜索歌曲或打开个人歌单
5. 点击歌曲开始播放；播放栏可以控制播放状态、音量和进度

在线功能需要网络连接未登录时可以使用部分公开内容,但个人歌单、收藏及账号权限相关音质需要登录

### 2. 搜索与播放在线歌曲

1. 在标题栏搜索框输入歌曲名、专辑名、歌单名、歌手名或相关关键词
2. 搜索页顶部通过「歌曲 / 专辑 / 歌单 / 歌手」分段切换结果类型,各分段滚到底自动加载下一页
3. 歌曲分段点击歌曲即可播放,歌曲会进入当前播放队列;专辑 / 歌单 / 歌手分段点击卡片会切换到对应详情页并显示曲目列表(专辑显示整张专辑曲目,歌手显示热门歌曲并支持滚动加载更多),可点单曲播放或「播放全部」「随机播放」;点标题栏左上角返回按钮回到搜索结果,各分段结果和滚动位置保持不变
4. 打开播放队列可以查看当前队列,并对队列中的歌曲进行管理
5. 在设置中选择播放音质若账号无对应权限,服务端可能无法提供所选音质

### 3. 使用歌单

登录 QQ 音乐后,可以进入个人歌单页面：

- 打开歌单查看歌曲
- 将歌曲添加到已有歌单或从歌单中移除
- 创建、重命名或删除歌单
- 修改歌单简介和封面
- 对歌曲执行收藏或取消收藏操作

歌单编辑属于账号写入操作,会修改 QQ 音乐账户中的数据请确认当前登录账号后再执行

### 4. 添加本地音乐

1. 打开设置中的本地音乐目录管理
2. 添加存放音乐的文件夹
3. 等待扫描完成,在本地音乐页面查看识别结果
4. 点击歌曲即可播放

本地歌曲的隐藏操作只会影响应用内的音乐列表,不会删除硬盘上的原始文件

### 5. 桌面歌词

在播放歌曲并获取到歌词后,可以通过播放界面或全局快捷键显示 / 隐藏桌面歌词桌面歌词的字体、字号、颜色、行数和对齐方式可在设置中调整

播放条右侧的「译」按钮控制是否显示中文译文（开关状态保存在 `settings.json` 的 `ShowLyricTranslation`,默认开启）：开启后歌词页在每句原文下方显示译文；桌面歌词双行模式的第二行显示当前句译文（当前句没有译文时退回下一句原文）,单行模式不显示译文；播放岛始终只显示原文

### 6. 缓存设置

磁盘缓存默认关闭启用后,应用可以缓存封面和完整音频资源,以减少重复请求

- 可以设置缓存容量上限
- 缓存达到容量上限后,会按最近使用情况淘汰旧内容
- 可以迁移缓存目录或主动清理缓存
- 关闭缓存不会自动删除已经生成的缓存文件

### 7. Linux 系统媒体控制

Linux 桌面环境需要可用的 D-Bus 会话总线启动应用后,兼容 MPRIS 的桌面媒体控件可以显示当前曲目信息,并控制播放状态

如果使用纯 SSH、没有 D-Bus 会话总线的环境,MPRIS 会跳过初始化,不影响应用内的播放功能

## 快捷键

| 快捷键 | 功能 |
| --- | --- |
| `Ctrl + Alt + Space` | 播放 / 暂停 |
| `Ctrl + Alt + L` | 收藏 / 取消收藏当前曲目 |
| `Ctrl + Alt + Shift + L` | 显示 / 隐藏桌面歌词 |
| `Ctrl + Alt + Shift + 小键盘 +` | 增加音量 |
| `Ctrl + Alt + Shift + 小键盘 -` | 减小音量 |
| Linux：`Ctrl + Shift + ← / →` | 上一首 / 下一首 |
| Windows：`Ctrl + Alt + ← / →` | 上一首 / 下一首 |
| `Esc` | 关闭播放列表抽屉或弹窗 |

全局快捷键可能与桌面环境或其他软件冲突如果快捷键无响应,请检查系统快捷键占用情况, 且暂时不支持自定义快捷键

## API 与服务说明

当前主要通过 `QQMusicClient` 封装 QQ 音乐接口，主要实现位于 `Services/QQMusic/`。

#### 1.1 接口与方法对照

| 接口功能 | 实际实现方法 | 参数 | 返回类型 | 调用示例 |
| --- | --- | --- | --- | --- |
| QQ 扫码登录 | `QqQrLogin.StartAsync()` | `CancellationToken` | `Task<QqQrLogin>` | `var login = await QqQrLogin.StartAsync();` |
| QQ 扫码状态 | `PollOnceAsync()` | `CancellationToken` | `Task<QrStatus>` | `var status = await login.PollOnceAsync();` |
| QQ 登录换取凭证 | `LoginByQqCodeAsync()` | `code` | `Task<AccountSession>` | `var account = await QQMusicClient.LoginByQqCodeAsync(code);` |
| 微信登录换取凭证 | `LoginByWeChatCodeAsync()` | `code` | `Task<AccountSession>` | `var account = await QQMusicClient.LoginByWeChatCodeAsync(code);` |
| 恢复登录状态 | `RestoreAccount()` | 无 | `void` | `QQMusicClient.RestoreAccount();` |
| 保存登录状态 | `SetAccount()` | `AccountSession` | `void` | `QQMusicClient.SetAccount(account);` |
| 刷新登录凭证 | `RefreshAccountAsync()` | `CancellationToken` | `Task<bool>` | `await QQMusicClient.RefreshAccountAsync();` |
| 获取用户信息 | `QueryProfileAsync()` | `CancellationToken` | `Task<(string, string)?>` | `var profile = await QQMusicClient.QueryProfileAsync();` |
| 获取会员信息 | `QueryAccountAsync()` | `CancellationToken` | `Task<AccountInfo?>` | `var info = await QQMusicClient.QueryAccountAsync();` |
| 首页推荐 | `GetRecommendSectionsAsync()` | `page`、`size` | `Task<IReadOnlyList<RecommendSection>>` | `await QQMusicClient.GetRecommendSectionsAsync();` |
| 推荐歌单 | `GetRecommendedPlaylistsAsync()` | `page` | `Task<IReadOnlyList<DiscoverPlaylist>>` | `await QQMusicClient.GetRecommendedPlaylistsAsync();` |
| 听「xxx」的也在听 | `GetAlsoListeningAsync()` | `CancellationToken` | `Task<AlsoListeningResult?>` | `await QQMusicClient.GetAlsoListeningAsync();` |
| 歌单广场 | `GetDiscoverPlaylistsAsync()` | `count`、`ct`、`start` | `Task<IReadOnlyList<DiscoverPlaylist>>` | `await QQMusicClient.GetDiscoverPlaylistsAsync(20);` |
| 每日推荐 | `GetDailyAsync()` | `CancellationToken` | `Task<IReadOnlyList<Track>>` | `await QQMusicClient.GetDailyAsync();` |
| 为你推荐歌曲 | `GetForYouAsync()` | `CancellationToken` | `Task<IReadOnlyList<Track>>` | `await QQMusicClient.GetForYouAsync();` |
| 搜索歌曲 | `SearchSongsAsync()` | `query`、`limit`、`page` | `Task<IReadOnlyList<Track>>` | `await QQMusicClient.SearchSongsAsync("周杰伦", 20, 1);` |
| 搜索专辑 | `SearchAlbumsAsync()` | `query`、`limit`、`page` | `Task<IReadOnlyList<AlbumSearchResult>>` | `await QQMusicClient.SearchAlbumsAsync("周杰伦", 20, 1);` |
| 搜索歌单 | `SearchPlaylistsAsync()` | `query`、`limit`、`page` | `Task<IReadOnlyList<DiscoverPlaylist>>` | `await QQMusicClient.SearchPlaylistsAsync("周杰伦", 20, 1);` |
| 搜索歌手 | `SearchSingersAsync()` | `query`、`limit`、`page` | `Task<IReadOnlyList<SingerSearchResult>>` | `await QQMusicClient.SearchSingersAsync("周杰伦", 20, 1);` |
| 获取歌曲详情 | `SongDetailAsync()` | `Track` | `Task<Track?>` | `await QQMusicClient.SongDetailAsync(track);` |
| 获取播放地址 | `GetStreamAsync()` | `Track`、`Quality` | `Task<StreamInfo?>` | `await QQMusicClient.GetStreamAsync(track);` |
| 获取歌词 | `GetLyricAsync()` | `Track` | `Task<string?>` | `await QQMusicClient.GetLyricAsync(track);` |
| 获取歌词与中文译文 | `GetLyricsAsync()` | `Track` | `Task<SongLyrics?>` | `await QQMusicClient.GetLyricsAsync(track);` |
| 获取排行榜歌曲 | `GetToplistSongsAsync()` | `topid`、`limit`、`begin` | `Task<IReadOnlyList<Track>>` | `await QQMusicClient.GetToplistSongsAsync(26);` |
| 获取全部榜单目录 | `GetToplistDirectoryAsync()` | — | `Task<IReadOnlyList<ToplistDirectoryGroup>>` | `await QQMusicClient.GetToplistDirectoryAsync();` |
| 获取个人歌单 | `GetMyPlaylistsAsync()` | `CancellationToken` | `Task<IReadOnlyList<PlaylistBrief>>` | `await QQMusicClient.GetMyPlaylistsAsync();` |
| 获取歌单歌曲 | `GetPlaylistSongsAsync()` | `dissId`、`limit` | `Task<IReadOnlyList<Track>>` | `await QQMusicClient.GetPlaylistSongsAsync(dissId);` |
| 获取我喜欢的歌曲 | `GetLikedAsync()` | `limit` | `Task<IReadOnlyList<Track>>` | `await QQMusicClient.GetLikedAsync();` |
| 获取已购歌曲 | `GetPurchasedAsync()` | `CancellationToken` | `Task<IReadOnlyList<Track>>` | `await QQMusicClient.GetPurchasedAsync();` |
| 获取已购专辑 | `GetPurchasedAlbumsAsync()` | `CancellationToken` | `Task<IReadOnlyList<PurchasedAlbum>>` | `await QQMusicClient.GetPurchasedAlbumsAsync();` |
| 获取专辑歌曲 | `GetAlbumSongsAsync()` | `albumMid` | `Task<IReadOnlyList<Track>>` | `await QQMusicClient.GetAlbumSongsAsync(albumMid);` |
| 获取歌手歌曲 | `GetSingerSongsAsync()` | `singerMid`、`begin`、`num` | `Task<SingerSongsPage>` | `await QQMusicClient.GetSingerSongsAsync(singerMid, 0, 50);` |
| 创建歌单 | `CreatePlaylistAsync()` | `name` | `Task<long>` | `await QQMusicClient.CreatePlaylistAsync("我的歌单");` |
| 删除歌单 | `DeletePlaylistAsync()` | `tid` | `Task` | `await QQMusicClient.DeletePlaylistAsync(tid);` |
| 重命名歌单 | `RenamePlaylistAsync()` | `tid`、`name` | `Task` | `await QQMusicClient.RenamePlaylistAsync(tid, "新名称");` |
| 获取歌单详情 | `GetPlaylistMetaAsync()` | `dirId` | `Task<PlaylistMeta?>` | `await QQMusicClient.GetPlaylistMetaAsync(dirId);` |
| 编辑歌单 | `EditPlaylistAsync()` | `dirId`、`name`、`desc`、`coverUrl`、`isPublic` | `Task` | `await QQMusicClient.EditPlaylistAsync(dirId, desc: "简介");` |
| 上传歌单封面 | `UploadPlaylistCoverAsync()` | 图片路径 | `Task<string>` | `await QQMusicClient.UploadPlaylistCoverAsync(path);` |
| 设置歌单封面 | `SetPlaylistCoverAsync()` | `dirId`、图片路径 | `Task<string>` | `await QQMusicClient.SetPlaylistCoverAsync(dirId, path);` |
| 添加 / 移除歌曲 | `SetSongInPlaylistAsync()` | `dirId`、`Track`、`add` | `Task` | `await QQMusicClient.SetSongInPlaylistAsync(dirId, track, true);` |
| 收藏 / 取消收藏 | `SetLikedAsync()` | `Track`、`liked` | `Task` | `await QQMusicClient.SetLikedAsync(track, true);` |

#### 1.2 登录使用示例

**QQ 扫码登录**

```csharp
using Lunote.Services.QQMusic;

// 1. 创建扫码登录会话
using var login = await QqQrLogin.StartAsync();

// 2. 获取二维码 PNG 图片
byte[] qrImage = login.Image;

// 3. 轮询扫码状态
QrStatus status = await login.PollOnceAsync();

// 4. 用户授权成功后，使用登录流程取得授权 code，
//    再调用 LoginByQqCodeAsync 换取账号凭证。
AccountSession account =
    await QQMusicClient.LoginByQqCodeAsync(code);

// 5. 保存登录状态
QQMusicClient.SetAccount(account);
```

**微信扫码登录**

```csharp
AccountSession account =
    await QQMusicClient.LoginByWeChatCodeAsync(code);

QQMusicClient.SetAccount(account);
```

**恢复登录状态**

```csharp
// 应用启动时调用
QQMusicClient.RestoreAccount();

// 判断是否已经登录
if (QQMusicClient.IsLoggedIn)
{
    var account = await QQMusicClient.QueryAccountAsync();
}
```

#### 1.3 搜索歌曲

```csharp
using Lunote.Services.QQMusic;
using Lunote.Models;

// 搜索歌曲
IReadOnlyList<Track> tracks =
    await QQMusicClient.SearchSongsAsync(
        query: "周杰伦",
        limit: 20,
        page: 1
    );

// 遍历搜索结果
foreach (Track track in tracks)
{
    Console.WriteLine($"{track.Name} - {track.ArtistName}");
}
```

分页搜索：

```csharp
// 第一页
var page1 = await QQMusicClient.SearchSongsAsync("周杰伦", 20, 1);

// 第二页
var page2 = await QQMusicClient.SearchSongsAsync("周杰伦", 20, 2);

// 专辑 / 歌单 / 歌手搜索（分页参数与歌曲一致）
IReadOnlyList<AlbumSearchResult> albums =
    await QQMusicClient.SearchAlbumsAsync("周杰伦", 20, 1);

IReadOnlyList<DiscoverPlaylist> playlists =
    await QQMusicClient.SearchPlaylistsAsync("周杰伦", 20, 1);

IReadOnlyList<SingerSearchResult> singers =
    await QQMusicClient.SearchSingersAsync("周杰伦", 20, 1);
```

搜索类型说明：

- 四类搜索共用 `DoSearchForQQMusicDesktop` 接口，通过 `search_type` 区分：`0` 歌曲、`1` 歌手、`2` 专辑、`3` 歌单；共用同一条请求限流闸门（间隔至少 1 秒）
- 回包结构统一为 `body.{key}.list`，四类分别对应 `song` / `singer` / `album` / `songlist`
- 登录态搜索为空时会自动退回匿名搜索再确认一次；歌曲搜索在 desktop 入口失败时还会退回 `client_search_cp`，其余三类失败由调用方处理异常
- 三类结果模型：`AlbumSearchResult`、`DiscoverPlaylist`（与首页歌单卡共用）、`SingerSearchResult`，均定义在 `Services/QQMusic/QQMusicClient.Search.cs`（`DiscoverPlaylist` 在 `QQMusicClient.Recommend.cs`）

详情页数据（点击专辑 / 歌手卡片后加载）：

```csharp
// 专辑详情：整张专辑的曲目
IReadOnlyList<Track> albumSongs =
    await QQMusicClient.GetAlbumSongsAsync(albums[0].Mid);

// 歌手详情：热门歌曲（按热度排序，可分页）
SingerSongsPage page = await QQMusicClient.GetSingerSongsAsync(
    singerMid: singers[0].Mid,
    begin: 0,
    num: 50
);

Console.WriteLine($"共 {page.Total} 首，本页 {page.Tracks.Count} 首");

// 滚动到底加载下一页：begin 传已加载数量
SingerSongsPage next = await QQMusicClient.GetSingerSongsAsync(singers[0].Mid, 50, 50);
```

- 专辑详情与歌手详情都使用独立页面 `DetailPageViewModel`（`MusicPage.Detail`），由搜索页发送 `OpenAlbumDetailMessage` / `OpenSingerDetailMessage` 切换过去
- `GetSingerSongsAsync()` 走 `musichall.song_list_server/GetSingerSongList`：`singermid` 必填，`begin` 从 0 开始，`num` 上限 100；回包 `songList[].songInfo` 交给统一的 `ParseTrack` 解析，返回 `SingerSongsPage(Tracks, Total)`
- 返回统一走标题栏返回按钮（外壳历史栈），搜索页的当前分段、关键词结果和分页状态都会保留

#### 1.4 获取歌曲播放地址

```csharp
using Lunote.Services.QQMusic;

// 获取歌曲信息
Track? detail = await QQMusicClient.SongDetailAsync(track);

if (detail is not null)
{
    // 获取无损音质，接口会根据账号权限自动降级
    QQMusicClient.StreamInfo? stream =
        await QQMusicClient.GetStreamAsync(
            detail,
            QQMusicClient.Quality.Lossless
        );

    if (stream is not null)
    {
        Console.WriteLine($"播放地址：{stream.Url}");
        Console.WriteLine($"音频格式：{stream.Format}");
        Console.WriteLine($"预期大小：{stream.ExpectedBytes}");
        Console.WriteLine($"音质：{stream.QualityText}");
    }
}
```

支持的音质：

| 枚举 | 音质 |
| --- | --- |
| `Quality.Standard` | 128K MP3 |
| `Quality.High` | 320K MP3 |
| `Quality.Lossless` | FLAC 无损 |

#### 1.5 获取歌词

```csharp
using System.Collections.Generic;
using Lunote.Models;
using Lunote.Services;
using Lunote.Services.QQMusic;

// 一次取回原文与中文译文（非中文歌曲才有译文）
SongLyrics? lyrics = await QQMusicClient.GetLyricsAsync(track);

if (lyrics is not null)
{
    // 标准 LRC 原文
    string lrc = lyrics.Lyric;
    // 中文译文；中文歌曲 / 纯音乐 / 无译文时为 null
    string? translation = lyrics.Translation;
}

// 只需要原文时也可以单取
string? lyric = await QQMusicClient.GetLyricAsync(track);
```

解析时传入译文，会按时间戳把译文挂到对应的 `LyricLine.Translation` 上；中文歌词即使带了译文也会被忽略：

```csharp
IReadOnlyList<LyricLine> lines = LyricsParser.Parse(lyrics?.Lyric, lyrics?.Translation);

foreach (LyricLine line in lines)
{
    // line.Translation 为空串表示这句没有译文
    Console.WriteLine($"{line.Text} -> {line.Translation}");
}
```

接口说明：

- `GetLyricsAsync()` 优先调用 `music.musichallSong.PlayLyricInfo` 的 `GetPlayLyricInfo`，参数带 `format=1`、`trans=1`；此时 `songID` 必须是 JSON 数字，回包里的 `lyric` 与 `trans` 都是 Base64，解码后是两份时间戳一致的 LRC
- RPC 失败时退回 `fcg_query_lyric_new.fcg`，但该入口目前只返回原文（`trans` 恒为空），此时 `Translation` 为 `null`
- 译文中的 `//` 占位行和版权说明行会被丢弃；`SongLyrics` 定义在 `Services/QQMusic/QQMusicClient.Lyrics.cs`

#### 1.6 获取推荐与排行榜

```csharp
// 首页推荐模块
var sections = await QQMusicClient.GetRecommendSectionsAsync(
    page: 0,
    size: 20
);

// 每日推荐
var daily = await QQMusicClient.GetDailyAsync();

// 为你推荐歌曲
var forYou = await QQMusicClient.GetForYouAsync();

// 首页推荐歌单
var recommendedPlaylists =
    await QQMusicClient.GetRecommendedPlaylistsAsync(page: 1);

// 首页「听「xxx」的也在听」（需要登录，按当前账号画像推荐）
AlsoListeningResult? alsoListening = await QQMusicClient.GetAlsoListeningAsync();

if (alsoListening is not null)
{
    // 种子名字（账号最近常听的歌曲 / 歌手）；为空表示没抽中带种子的模块
    Console.WriteLine($"种子：{alsoListening.Seed}");
    foreach (Track track in alsoListening.Tracks)
    {
        Console.WriteLine($"{track.Name} - {track.ArtistName}");
    }
}

// 歌单广场
var discoverPlaylists =
    await QQMusicClient.GetDiscoverPlaylistsAsync(
        count: 20,
        start: 0
    );

// 排行榜歌曲
var toplist = await QQMusicClient.GetToplistSongsAsync(
    topid: 26,
    limit: 60,
    begin: 0
);
```

`GetAlsoListeningAsync()` 说明：

- 走推荐流 `music.recommend.RecommendFeed/get_recommend_feed`（带当前账号身份）；未登录时直接返回 `null`
- 推荐流每次从若干单曲模块里随机返回一款，方法会两路并发重试最多 4 轮，优先挑标题模板带「听「」的模块，用它的 `title_content` 作为 `Seed`
- 都没抽中时退回任意一个单曲模块（`Seed` 为空字符串），界面用当前播放歌曲名兜底标题或显示「你可能也在听」
- 返回的歌曲通过 `fcg_play_single_song.fcg` 补全 `Track`（含 `Mid`），首页按 9 首一页分页显示

获取排行榜列表：

```csharp
foreach (var item in QQMusicClient.Toplists)
{
    Console.WriteLine($"{item.Id} - {item.Name}");
}
```

#### 1.7 获取个人歌单及歌曲

```csharp
// 获取当前账号的歌单
var playlists = await QQMusicClient.GetMyPlaylistsAsync();

foreach (var playlist in playlists)
{
    Console.WriteLine(
        $"{playlist.Name} - {playlist.SongCount} 首"
    );
}

// 获取指定歌单歌曲
var songs = await QQMusicClient.GetPlaylistSongsAsync(
    dissId: playlists[0].DissId,
    limit: 300
);

// 获取我喜欢的歌曲
var liked = await QQMusicClient.GetLikedAsync();
```

#### 1.8 歌单创建、修改和删除

```csharp
// 创建歌单，返回新歌单 tid
long tid = await QQMusicClient.CreatePlaylistAsync("我的收藏");

// 重命名歌单
await QQMusicClient.RenamePlaylistAsync(
    tid,
    "新的歌单名称"
);

// 获取歌单元数据
var meta = await QQMusicClient.GetPlaylistMetaAsync(dirId);

// 修改简介
await QQMusicClient.EditPlaylistAsync(
    dirId,
    desc: "这是我的音乐收藏"
);

// 添加歌曲
await QQMusicClient.SetSongInPlaylistAsync(
    dirId,
    track,
    add: true
);

// 移除歌曲
await QQMusicClient.SetSongInPlaylistAsync(
    dirId,
    track,
    add: false
);

// 删除歌单
await QQMusicClient.DeletePlaylistAsync(tid);
```

修改封面：

```csharp
// 上传本地图片并设置为歌单封面
string coverUrl = await QQMusicClient.SetPlaylistCoverAsync(
    dirId,
    @"C:\Images\cover.jpg"
);
```

#### 1.9 收藏歌曲

```csharp
// 收藏歌曲
await QQMusicClient.SetLikedAsync(track, liked: true);

// 取消收藏
await QQMusicClient.SetLikedAsync(track, liked: false);
```

#### 1.10 已购专辑

```csharp
// 获取已购数字专辑
var albums = await QQMusicClient.GetPurchasedAlbumsAsync();

foreach (var album in albums)
{
    Console.WriteLine($"{album.Name} - {album.Artist}");
}

// 获取指定专辑的歌曲
if (albums.Count > 0)
{
    var songs = await QQMusicClient.GetAlbumSongsAsync(
        albums[0].AlbumMid
    );
}
```

#### 1.11 电台播放

电台页面通过应用消息系统向播放逻辑发送命令，而不是直接调用独立的电台 API。

```csharp
// 开始电台
AppMessage.Command(PlaybackCommandKind.StartRadio);

// 下一首
AppMessage.Command(PlaybackCommandKind.Next);

// 暂停 / 继续
AppMessage.Command(PlaybackCommandKind.Toggle);
```

电台歌曲获取、队列初始化和后续补充由应用播放逻辑处理。

#### 1.12 接口使用说明

- `QQMusicClient` 是静态客户端，不需要创建实例。
- `QQMusicClient.Account` 保存当前登录会话。
- `SetAccount()` 用于设置和持久化账号。
- `RestoreAccount()` 用于启动时恢复凭证。
- 部分方法支持传入 `CancellationToken`。
- 需要账号权限的方法在未登录时可能返回空集合或抛出异常。
- QQ 音乐接口属于非公开接口，服务端调整可能导致部分功能失效。
- 登录凭证属于敏感数据，不应公开分享。

### 播放器服务

播放器内部将在线流和本地文件统一接入音频播放链路在线资源通过流式缓冲读取,本地资源从文件读取,之后交由 MiniAudio 解码并输出到音频设备

播放控制包括：

- 播放 / 暂停、停止及切换曲目
- 进度查询与定位
- 音量设置
- 随机播放和循环模式
- 播放队列状态管理
- 当前曲目、歌词及系统媒体信息同步

### 系统媒体 API

应用通过媒体会话抽象对接操作系统媒体控制目前已实现 Linux MPRIS / D-Bus 后端Windows SMTC 和 macOS Now Playing 尚未实现

### 配置与本地数据

配置和播放现场保存在应用数据目录中,具体位置由 .NET 的 `Environment.SpecialFolder` 按操作系统决定

| 数据 | 用途 |
| --- | --- |
| `settings.json` | 主题、音质、音量、歌词、窗口行为、本地目录和缓存设置 |
| `session.json` | QQ 音乐登录凭证 |
| `playback.json` | 最近一次播放队列及播放进度 |
| `login.log` | 扫码登录排查日志 |
| `Cache/` | 封面和音频磁盘缓存 |

常见路径：

| 平台 | 配置目录 | 缓存目录 |
| --- | --- | --- |
| Windows | `%APPDATA%\\Lunote\\` | `%LOCALAPPDATA%\\Lunote\\Cache\\` |
| Linux | 通常为 `~/.config/Lunote/` | 通常为 `~/.local/share/Lunote/Cache/` |

请勿公开分享登录凭证或包含敏感请求信息的日志

## 开发与 Debug

### 环境要求

- .NET 10 SDK
- Git
- IzumiUI 源码仓库
- 在线功能自检需要可访问 QQ 音乐的网络环境；涉及账号功能时还需要有效登录状态

当前项目通过相对路径引用 IzumiUI：

```text
../IzumiUI/src/IzumiUI/IzumiUI.csproj
../IzumiUI/src/IzumiUI.Fonts/IzumiUI.Fonts.csproj
```

建议将两个仓库放在同一个父目录下：

```text
Projects/
├── Lunote/
└── IzumiUI/
```

### 获取源码与启动 Debug 版本

```bash
git clone --branch dev https://github.com/IzumiPL/Lunote.git
git clone https://github.com/IzumiPL/IzumiUI.git

cd Lunote

dotnet restore
dotnet build -c Debug
dotnet run
```

如果使用 Rider 或 Visual Studio,选择 Debug 配置启动即可Debug 专用命令行参数通过应用启动参数传入

### Debug 命令行参数

以下工具用于接口验证、播放回归、页面截图及运行状态检查命令需要在仓库根目录执行：

```bash
# 搜索指定关键词并验证歌曲播放链路
dotnet run -c Debug -- --selftest "歌曲关键词"

# 截取首页
dotnet run -c Debug -- --shot ./shot.png --page home

# 执行播放现场检查
dotnet run -c Debug -- --playbackcheck
```

参数说明：

| 参数 | 用途 |
| --- | --- |
| `--selftest <关键词>` | 搜索歌曲、获取播放地址并验证音频解码链路 |
| `--shot <png>` | 输出界面截图 |
| `--page <页面>` | 指定截图页面 |
| `--queue` | 截图时展开播放队列 |
| `--radio` | 截图前启动电台 |
| `--lyrics` | 截取歌词页面 |
| `--desktop-lyrics` | 同时渲染桌面歌词窗口 |
| `--island` | 截图改成渲染播放岛：先播一首把队列填上，等歌词唱到第一句，再点列表键展开并真弹一次行右键菜单（另存一张 `<png>.collapsed.png` 收起态） |
| `--rowmenu` | 检查曲目右键菜单（含播放岛队列行的三项：添加到我喜欢 / 添加到 / 从播放列表移除） |
| `--queuecheck` | 检查播放队列行为 |
| `--settingscheck` | 检查设置保存与恢复 |
| `--lyriccheck` | 离线检查译文歌词解析、译文开关落盘与桌面歌词第二行规则 |
| `--playbackcheck` | 检查播放现场持久化 |
| `--cachecheck` | 检查磁盘缓存读写、淘汰和迁移 |
| `--localcheck` | 检查多目录本地音乐 |
| `--memcheck` | 检查缓存预算与闲置释放 |
| `--seekcheck <关键词>` | 检查播放定位 |
| `--autonext <关键词>` | 检查播放结束后的自动下一首 |
| `--stress <关键词>` | 播放稳定性压力检查 |
| `--notifycheck` | 检查 Linux MPRIS 媒体会话 |
| `--singlecheck` | 检查单实例与桌面条目安装 |

页面截图时,`--page` 用于指定目标页面；其他参数可以组合使用,以便复现播放队列、歌词或菜单等界面状态具体可用页面名称及参数组合以当前 `dev` 分支的 Debug 实现为准

**注意：** 自检参数并不全部是只读操作部分测试可能访问 QQ 音乐账号、获取播放资源或执行歌单写入验证运行前请检查对应测试逻辑；不要直接在重要账号或真实歌单上执行可能修改数据的测试

### 发布构建

```bash
# Windows x64
dotnet publish -c Release -r win-x64

# Linux x64
dotnet publish -c Release -r linux-x64
```

Release 配置启用了裁剪及 Native AOT 相关选项Native AOT 发布需要目标平台对应的原生编译工具链,建议在目标操作系统或匹配的构建环境中执行

### Linux 桌面集成

项目提供桌面条目安装脚本：

```bash
# 安装到当前用户
./Packaging/install-desktop.sh

# 指定 XDG 数据目录
./Packaging/install-desktop.sh ~/.local/share

# 系统级安装
sudo ./Packaging/install-desktop.sh /usr/local/share

# 指定应用可执行文件路径
./Packaging/install-desktop.sh ~/.local/share /absolute/path/to/Lunote
```

脚本用于安装 `.desktop` 文件和应用图标桌面环境可能需要刷新应用索引或重新登录后显示更新内容

## 常见问题

### 搜索或在线歌曲无法播放

- 检查网络是否能够访问 QQ 音乐服务
- 确认账号登录状态是否有效
- 尝试切换到账号有权限使用的音质
- 播放地址可能过期,重新选择歌曲获取新的播放资源
- 如果近期 QQ 音乐接口发生变化,在线功能可能暂时不可用

### 扫描到本地歌曲但无法播放

扫描扩展名只代表文件会进入扫描流程,不保证所有编码都可解码请确认文件编码格式及当前平台音频输出环境

### Linux 没有系统媒体控制

确认当前桌面会话存在 D-Bus session bus,并检查桌面环境是否支持 MPRIS没有会话总线时应用会跳过 MPRIS 初始化

### 全局快捷键没有响应

检查快捷键是否被桌面环境或其他应用占用,并确认当前系统允许应用注册全局快捷键

### 桌面歌词位置或拖动异常

桌面歌词位置会在启动时恢复；如果保存的位置不在当前屏幕可见范围内,会尝试回退到可见区域当前分支的拖动交互尚未完整启用

## 平台支持说明

| 平台 | 播放与界面 | 平台功能 |
| --- | --- | --- |
| Windows | Avalonia 桌面界面及 MiniAudio 播放 | 系统托盘、全局快捷键、桌面歌词窗口、鼠标穿透 / 锁定 |
| Linux | Avalonia 桌面界面及 MiniAudio 播放 | MPRIS / D-Bus、XDG 桌面条目 |
| macOS | 尚未作为当前分支的已验证目标 | 未实现 macOS Now Playing |

## 许可证

本项目使用 [GNU General Public License v3.0](LICENSE)
