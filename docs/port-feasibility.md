# Lilt（mygo-qyin）→ C# / Avalonia 移植可行性评估

> 评估对象：`Amamiya23/mygo-qyin`（Lilt，Go + MyGo，AGPL-3.0，v0.4.1）
> 目标工程：`IzumiMusic`（.NET 10 / Avalonia / AvaloniaFluentUI / CommunityToolkit.Mvvm，当前为空模板）
> 结论摘要：**可行，但不是「移植」，是「照着它重写」**。可搬的是协议知识与交互规范，不能搬的是 UI 代码。

---

## 1. 一句话判断

| 维度 | 判断 |
| --- | --- |
| 协议层（QQ 音乐 API） | ✅ 逐函数对译即可，工作量最大但风险最低 |
| 音频层（边下边播 + 多后端输出） | ⚠️ 需按 C# 的零分配约束重设计，不能照抄 |
| UI 层（29.2k 行 / 154 文件） | ❌ 范式冲突，必须重写为 XAML + MVVM |
| 平台特化（任务栏/刘海/桌面歌词） | ⚠️ 部分可做，Wayland layer-shell 是硬缺口 |
| 法律 | ❌ AGPL 传染 + 上游无 LICENSE，先解决再动手 |

单人全职粗估：**核心可用版 8–10 周，功能对等 5–7 个月**。

---

## 2. 逐模块映射

| Lilt 模块 | 规模 | C# 对应 | 工作方式 | 粗估 |
| --- | --- | --- | --- | --- |
| `internal/qqmusic` | 9.8k 行 / 53 文件 | `HttpClient` + `System.Text.Json`（source-gen） | 逐个 method 对译，`musicu.fcg` 的 `comm`/`req_0` 结构照搬 | 3–4 周 |
| `internal/lyrics` | 571 行 | `System.Security.Cryptography` + 自写 DES 轮 | 改良 DES-EDE 的表与字节交换逻辑可逐行搬 | 2–3 天 |
| `internal/player` | 4.0k 行 | `Hexa.NET.MiniAudio` 或 `NAudio`(Win only) | 重写播放队列/缓存/淡入淡出，编解码交给 miniaudio 内置 dr_mp3/dr_flac | 2–3 周 |
| `internal/speech` | 1.4k 行 | `org.k2fsa.sherpa.onnx` | **官方包直接替代 purego 手写绑定，比 Go 版更简单** | 3–5 天 |
| `internal/app` | 29.2k 行 / 154 文件 | Avalonia XAML + MVVM | 无法翻译，按页面重新实现 | 8–14 周 |
| 框架能力（窗口/托盘/打包/更新） | — | Avalonia + `Velopack` | 更新器、签名、增量更新用 Velopack 替代 mygo 内建 | 1–2 周 |
| 8 个 mygo 补丁 | 3.9k 行 | 无对应 | 思路可借鉴，代码作废 | — |

---

## 3. 五个真正会卡住的地方

### 3.1 UI 范式根本不同（最大成本项）

Lilt 的 UI 是 MyGo 的**每帧重建 + 稳定 identity**模型：一个 190 字段的 `app` 结构体存在主线程，`ui.View(a.view)` 每次重建整棵树，靠 `c.Key()` / `.Bind(&handle)` 保身份，交互状态用浮点字段手工插值（`npT`、`npShift`、`npFrom` + `ui.SpringOptions`）。

Avalonia 是**保留模式 + MVVM**。这意味着：

- 播放页每个 pane（歌词 / 队列 / 律动 / 评论 / 播客 / 字幕）、每个页面的滚动位置恢复、封面生长动画，都要重写成 `Control` + `Transitions`/`Animation` + `Dispatcher`。
- Lilt 里那些「一次 build 里算一次状态」的写法在 Avalonia 没有对应物，要转成 `ObservableProperty` + 显式的状态机类。
- 好处是 Av 的控件、输入法、无障碍、字体渲染能力远强于 MyGo 自绘；坏处是动画密集场景（歌词逐字高亮 + 背景雾 + 封面模糊三者叠加）性能需要实测。

### 3.2 音频线程与 GC

Lilt 用 Go 写也要面对 STW，但它把输出放在独立线程、且对象是预分配的。C# 侧更严格：

- `ma_device` 的 data callback 里**不能有任何分配**（禁用 LINQ、闭包、`string` 拼接、装箱），缓冲区用 `ArrayPool<byte>` 或 `NativeMemory` + `Span`。
- 解码器 → 环形缓冲 → 输出回调，这条链要手写；`NAudio` 的 `WaveOut`/`WasapiOut` 是事件驱动的托管实现，在低延迟场景下不如直接调 miniaudio 稳。
- Lilt 的桌面音频补丁（跟随源采样率、切频重连、200ms 预热、ALSA 降级到 `plug:default`）在 miniaudio 里要重新表达：`sampleRate` 直接给源速率、`ma_device` 停止/重启、`ma_device_config` 的 `periodSizeInFrames` 控制预热。这些**行为规格可以照搬，代码不行**。

### 3.3 平台特化的缺口

| 功能 | Windows | macOS | Linux |
| --- | --- | --- | --- |
| 任务栏歌词（贴 `Shell_TrayWnd`） | ✅ CsWin32 + `SetParent`，可行 | — | — |
| 刘海播放器（菜单栏下方浮层） | — | ✅ `NSWindow` level + 触发区判定，可行 | — |
| 桌面歌词（置顶穿透） | ✅ `WS_EX_LAYERED \| WS_EX_TRANSPARENT` | ✅ `NSWindow` 忽略鼠标 | ⚠️ X11 可行；**Wayland 无 layer-shell，Avalonia 不支持，基本做不了** |
| 系统媒体控制（SMTC / MPRIS） | ✅ | ✅ | ✅ |

Linux 桌面歌词是 Lilt 唯一靠改框架才做到的（`linux-layer-drag.patch` 给 mygo 加了 layer-shell 支持）。Avalonia 没有对应层，这块要么放弃，要么等 Avalonia 上游支持，要么自己写 `wlr-layer-shell` 的 P/Invoke 挂一个独立窗口。

### 3.4 内存基线是别人的，不是你的

Lilt 花三个补丁把播放页从 245MiB 压到 98.8MiB，靠的是给 GPU 层做**解析裁剪 + 遮罩复用**。Avalonia/Skia 的裁剪与图层分配完全是另一套：`Clip` 是 Skia 的 path clip，`RenderTargetBitmap` 复用是应用自己的事。

移植时**不能假设** Av 版本天然更省内存。要按 Lilt 的方法论自己测：固定封面尺寸、固定歌词行数、暂停、关闭特效、连开十次，记录工作集与 PrivateBytes。这是它最值得抄的东西——**测量方法，不是代码**。

### 3.5 授权（先解决再写代码）

- Lilt 是 **AGPL-3.0**。你读过它的代码再写 C#，尤其是协议层几十个 method 的参数拼装、QRC 解密表、错误码处理，**构成衍生作品的风险很高**，你的项目就得 AGPL 开源。
- 更麻烦：它的上游 `egoist/mygo-cloudmusic` **没有 LICENSE 文件**（GitHub license API 返回 404），Lilt 自己挂 AGPL 这件事本身就站不住。
- 协议逆向层面（伪造 Android 设备指纹换登录票据、破加密歌词）在服务条款上属于灰区，公开发布有下架先例。

**可行的规避做法**：只借鉴「行为规格」——接口路径、参数名、错误码语义这些属于事实性信息，参考公开的协议文档/社区项目（`Rain120/qq-music-api`、`lx-music-desktop`）自己实现，不复制 Lilt 的代码结构。这样至少代码独立性站得住。

---

## 4. 建议路线

### 阶段一：打通链路（4–6 周）

1. `Services/QQMusic/`：`musicu.fcg` 的 RPC 客户端 + 匿名可播（先不做登录）。
2. 搜索 + 歌曲详情 + 播放 URL 三段打通。
3. `Services/Audio/`：miniaudio 单曲播放，先不做缓存、不做淡入淡出。
4. UI 只做一个列表 + 播放条。

**验收**：能匿名搜到歌并播放 30 秒以上不爆音、不卡顿。

### 阶段二：核心功能（6–10 周）

5. 扫码登录（QQ + 微信）、会话存 `Windows Credential Manager` / `libsecret` / Keychain。
6. 边下边播 + 磁盘缓存（三级策略照 Lilt 的设计：缓存文件 → 临时文件 → 内存）。
7. QRC 逐字歌词 + 同步翻译。
8. 歌单 / 每日推荐 / 排行榜 / 收藏。
9. 播放队列、随机、循环、音量平衡。

### 阶段三：打磨（4–8 周）

10. 播放页六 pane、封面生长动画、主题色背景。
11. 系统媒体控制 + 托盘 + 单实例。
12. 桌面歌词（先 Windows/macOS）。
13. Velopack 打包签名、更新。

### 不建议做的事

- 不要试图把 `app` 的 190 字段结构体照搬成 ViewModel。按页面拆 VM，共享服务放 `Services`。
- 不要一开始就做任务栏歌词 / 刘海 / 桌面歌词。这三块加起来的时间足够做完核心播放器。
- 不要为了「对等」去复刻 GPU 裁剪优化。先把功能跑通，内存问题等有真实数据再说。

---

## 5. 值不值得

**值得做的理由**：Avalonia 在 UI 开发效率、控件生态、输入法/无障碍、跨平台一致性上明显强于 MyGo 自绘；C# 的调试与诊断工具链（dotnet-trace、dotnet-counters、PerfView）比 Go 的 pprof 更适合排查 UI 卡顿；sherpa-onnx 官方 C# 包让语音字幕反而更简单。

**不值得的理由**：QQ 音乐协议有持续维护成本（签名、加密、接口变更），这跟语言无关，Go 版同样要跟；如果你只是想有一个能用的 QQ 音乐客户端，直接用 Lilt 的 release 比自研划算得多。

**折中方案**：只移植协议层 + 播放器做成独立 C# 库，UI 用 Avalonia 自己做。这样 60% 的重复劳动被省掉，且不受 AGPL 影响（前提是不复制代码）。

---

## 6. 附：C# 侧选型清单

| 需求 | 推荐 | 备注 |
| --- | --- | --- |
| 音频输出 | `Hexa.NET.MiniAudio` | MIT、预编译原生库、覆盖四大后端 + 内置解码 |
| 音频输出（备选，Win 专项） | `NAudio` | WASAPI 独占模式成熟，但不跨平台 |
| ASR / VAD | `org.k2fsa.sherpa.onnx` | 官方包，net10 可用 |
| 打包 / 更新 | `Velopack` | 增量更新、签名、跨三平台 |
| Win32 互操作 | `CsWin32` | 任务栏挂载、分层窗口，源生成不出错 |
| UI 无头测试 | `Avalonia.Headless.XUnit` | 对标 Lilt 的 `ui.NewTester` |
| JSON | `System.Text.Json` + source-gen | 避免反射开销，QQ 返回结构巨大 |
| 缓存加密/凭证 | `Windows Credential Manager` / `libsecret` / Keychain | 不要自己加解密存盘 |
| 诊断 | `dotnet-counters` + `dotnet-trace` | 对标 Lilt 的 pprof 工作流 |
