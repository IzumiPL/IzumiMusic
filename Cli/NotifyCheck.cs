using System;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using IzumiMusic.ViewModels;

namespace IzumiMusic.Cli;

/// <summary>
/// --notifycheck：验证系统媒体卡（Linux 的 MPRIS）这一层。
///
/// 验四件事：
/// 1) 进程真的在会话总线上挂了 <c>org.mpris.MediaPlayer2.IzumiMusic</c>，接口能自省；
/// 2) 系统改属性（音量）能走到播放器，并且改完再读回来是新值——只写不读回来可能是自说自话；
/// 3) 播一首歌之后 Metadata / PlaybackStatus 对得上；
/// 4) 系统发 PlayPause 能真的把播放器暂停/恢复（反向链路）。
///
/// 外面用 <c>busctl</c> 当「另一个客户端」，比自己再连一条 D-Bus 更接近真实情况：
/// 桌面环境也是这么读属性、这么发指令的。
/// </summary>
public static class NotifyCheck
{
    private const string BusName = "org.mpris.MediaPlayer2.IzumiMusic";
    private const string ObjectPath = "/org/mpris/MediaPlayer2";
    private const string Player = "org.mpris.MediaPlayer2.Player";

    public static async Task<int> RunAsync(MainViewModel vm)
    {
        var bus = BusArgument();

        await WaitForNameAsync(bus, 40);
        if (!await HasNameAsync(bus))
        {
            Console.WriteLine("会话总线上没有 MPRIS 名字，媒体卡没挂上（纯 SSH / 没有 D-Bus 时这是正常的）。");
            return 1;
        }

        Console.WriteLine($"总线名已就位：{BusName}");

        // 名字可能被「另一个还开着的 IzumiMusic」占着（用户自己开了一个、或上次自检没退干净）。
        // 那种情况下后面读到的属性全是别人的，断言看着通过其实什么都没验，所以先比 PID。
        var owner = await Busctl(bus, $"status {BusName}");
        var ownerPid = OwnerPid(owner);
        if (ownerPid is { } pid && pid != Environment.ProcessId)
        {
            Console.WriteLine($"总线名被另一个 IzumiMusic 实例（PID {pid}）占着，先把它关掉再跑自检。");
            return 11;
        }

        var introspect = await Busctl(bus, $"introspect {BusName} {ObjectPath}");
        if (!introspect.Contains(Player, StringComparison.Ordinal) || !introspect.Contains("PlaybackStatus"))
        {
            Console.WriteLine("自省里没有 Player 接口 / PlaybackStatus：\n" + introspect);
            return 2;
        }

        Console.WriteLine("自省通过：Player 接口与属性都导出成功");

        var status = await GetProperty(bus, "PlaybackStatus");
        if (status.Length == 0)
        {
            Console.WriteLine("读不到 PlaybackStatus");
            return 3;
        }

        Console.WriteLine($"初始 PlaybackStatus = {status}");
        if (!status.Contains("Stopped") && !status.Contains("Paused"))
        {
            Console.WriteLine("一开始就该是 Stopped / Paused——说明状态没推上去。");
            return 4;
        }

        // ---------------------------------------------------------------- 属性往返
        // 系统改音量 → 桥接层 → ViewModel → 再推回 MPRIS。
        // 读回来是新值才说明这条链真的通了，而不是「收到了但丢了」。
        await Busctl(bus, $"set-property {BusName} {ObjectPath} {Player} Volume d 0.63");
        await Task.Delay(300);

        var volume = await GetProperty(bus, "Volume");
        Console.WriteLine($"音量往返：MPRIS 写了 0.63，读回来 {volume}，播放器音量 {vm.Volume}");

        if (!volume.Contains("0.63") || vm.Volume != 63)
        {
            Console.WriteLine("音量没走通（系统设置 → ViewModel → 系统属性）。");
            return 5;
        }

        // ---------------------------------------------------------------- 播一首
        if (!vm.IsLoggedIn)
        {
            Console.WriteLine("未登录：跳过播放相关的检查（Metadata / PlayPause）。");
            Console.WriteLine("检查通过：媒体卡已挂上，属性读写链路正常。");
            return 0;
        }

        if (vm.Tracks.Count == 0)
            await vm.SwitchToAsync(vm.DailyPage);

        for (var i = 0; i < 120 && vm.Tracks.Count == 0; i++)
            await Task.Delay(120);

        var start = vm.Tracks.FirstOrDefault(row => !row.NeedsVip);
        if (start is null)
        {
            Console.WriteLine("没有能播的免费曲，跳过播放检查。");
            return 0;
        }

        Console.WriteLine($"开播「{start.Title}」…");

        // 一边播一边抓 PropertiesChanged：桌面环境读一次 GetAll 之后就只认这个信号了。
        // 没有信号，属性值再对，媒体卡上的按钮也是灰的。
        using var tap = SignalTap.Start(bus);

        await vm.PlayCommand.ExecuteAsync(start);

        for (var i = 0; i < 150 && vm.IsPlaying == false; i++)
            await Task.Delay(120);

        // 封面是后到的（先出列表再下大图），等它落盘再读 Metadata，否则 artUrl 会少一截。
        await Task.Delay(1500);

        Console.WriteLine($"播放器状态：CurrentTrack={vm.CurrentTrack?.Title ?? "(空)"}，" +
                          $"IsPlaying={vm.IsPlaying}，Status={vm.Status}");

        var metadata = await GetProperty(bus, "Metadata");
        if (!metadata.Contains(start.Title, StringComparison.Ordinal))
        {
            Console.WriteLine("Metadata 里没有当前歌名：\n" + metadata);
            return 6;
        }

        if (!metadata.Contains("mpris:artUrl"))
        {
            Console.WriteLine("Metadata 里没有 mpris:artUrl（系统那边会是灰块封面）：\n" + metadata);
            return 7;
        }

        Console.WriteLine("Metadata 通过：标题 + 封面地址都有");

        // ---------------------------------------------------------------- 按钮可用性
        // 上一首 / 下一首「点了没反应」最常见的两种原因：
        //   1) CanGoNext / CanGoPrevious 一直是 false —— 桌面把按钮置灰了；
        //   2) 属性值变了但没广播 —— 桌面还拿着启动时读到的那份缓存。
        // 前者读属性就能看出来，后者必须抓真的 PropertiesChanged 信号。
        var canNext = await GetProperty(bus, "CanGoNext");
        if (!canNext.Contains("true", StringComparison.OrdinalIgnoreCase))
        {
            Console.WriteLine($"播放中 CanGoNext 还是 {canNext}，桌面会把下一首按钮置灰。");
            return 14;
        }

        var tapped = tap.Text;
        var signalLines = tapped.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length;
        if (tapped.Length > 0 && !tapped.Contains("CanGoNext", StringComparison.Ordinal))
        {
            Console.WriteLine("播放后没有广播 CanGoNext 的变化——桌面不会重新点亮切歌按钮：\n" + tapped);
            return 15;
        }

        Console.WriteLine(signalLines > 0
            ? $"按钮状态通过：CanGoNext=true，PropertiesChanged 抓到 {signalLines} 行"
            : "按钮状态通过：CanGoNext=true（抓不到总线信号，只验了属性值）");

        var playingStatus = await GetProperty(bus, "PlaybackStatus");
        if (!playingStatus.Contains("Playing"))
        {
            Console.WriteLine($"播着的时候 PlaybackStatus 是 {playingStatus}，应该是 Playing。");
            return 8;
        }

        var position = await GetProperty(bus, "Position");
        Console.WriteLine($"播放中：PlaybackStatus = {playingStatus.Trim()}，Position = {position.Trim()}");

        // ---------------------------------------------------------------- 上一首 / 下一首
        // 这两颗键是「点了没反应」的高发区：卡挂在另一个进程上、队列是空的、
        // 或者命令根本没接。至少先确认「系统按下 → 播放器真的换歌」这一段通。
        var beforeKey = vm.CurrentTrack?.Track.Key ?? "";
        Console.WriteLine($"按下一首（当前「{vm.CurrentTrack?.Title ?? "空"}」）…");

        await Busctl(bus, $"call {BusName} {ObjectPath} {Player} Next");
        if (!await WaitForTrackChangeAsync(vm, beforeKey, TimeSpan.FromSeconds(8)))
        {
            Console.WriteLine("系统发 Next 之后播放器没换歌——媒体卡上的下一首是死的。");
            return 12;
        }

        Console.WriteLine($"下一首生效：「{vm.CurrentTrack?.Title}」");

        // 再按回来：只验 Next 会漏掉「Previous 没接」这种情况。
        var nextKey = vm.CurrentTrack?.Track.Key ?? "";
        await Busctl(bus, $"call {BusName} {ObjectPath} {Player} Previous");
        if (!await WaitForTrackChangeAsync(vm, nextKey, TimeSpan.FromSeconds(8)))
        {
            Console.WriteLine("系统发 Previous 之后播放器没换歌——媒体卡上的上一首是死的。");
            return 13;
        }

        Console.WriteLine($"上一首生效：「{vm.CurrentTrack?.Title}」");

        // 刚换完歌可能还在取地址，等它真正播起来再做播放状态断言。
        for (var i = 0; i < 150 && !vm.IsPlaying; i++)
            await Task.Delay(120);

        // ---------------------------------------------------------------- 反向控制
        await Busctl(bus, $"call {BusName} {ObjectPath} {Player} PlayPause");
        await Task.Delay(600);

        if (vm.IsPlaying)
        {
            Console.WriteLine("系统发 PlayPause 之后播放器还在播：反向链路没接上。");
            return 9;
        }

        var pausedStatus = await GetProperty(bus, "PlaybackStatus");
        if (!pausedStatus.Contains("Paused"))
        {
            Console.WriteLine($"暂停之后 PlaybackStatus 是 {pausedStatus}，应该是 Paused。");
            return 10;
        }

        Console.WriteLine("反向控制通过：系统 PlayPause → 播放器暂停 → 状态又同步回媒体卡");

        // 把人家的暂停还原回去，免得自检完还要手动点一下。
        await Busctl(bus, $"call {BusName} {ObjectPath} {Player} PlayPause");

        Console.WriteLine("检查通过：媒体卡挂载、属性读写、曲目信息、系统控制都正常。");
        return 0;
    }

    // ---------------------------------------------------------------- busctl

    /// <summary>等当前曲目换成别的。换歌要重取播放地址，给足几秒。</summary>
    private static async Task<bool> WaitForTrackChangeAsync(MainViewModel vm, string previousKey, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;

        while (DateTime.UtcNow < deadline)
        {
            var current = vm.CurrentTrack?.Track.Key ?? "";
            if (current.Length > 0 && !string.Equals(current, previousKey, StringComparison.Ordinal))
                return true;

            await Task.Delay(120);
        }

        return false;
    }

    /// <summary>
    /// 用哪条总线。默认跟当前会话走（<c>--user</c>）；
    /// 自检如果跑在私有总线上（隔离环境里 <c>DBUS_SESSION_BUS_ADDRESS</c> 不是默认值），就照着它来。
    /// </summary>
    private static string BusArgument()
    {
        var address = Environment.GetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS");
        return string.IsNullOrEmpty(address) ? "--user" : $"--address={address}";
    }

    private static async Task<string> Busctl(string bus, string arguments)
    {
        try
        {
            var info = new ProcessStartInfo("busctl", $"{bus} {arguments}")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };

            using var process = Process.Start(info);
            if (process is null)
                return "";

            var output = await process.StandardOutput.ReadToEndAsync();
            var error = await process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();

            return process.ExitCode == 0 ? output : output + error;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"跑 busctl 失败：{ex.Message}");
            return "";
        }
    }

    private static async Task<string> GetProperty(string bus, string name)
    {
        var output = await Busctl(bus, $"get-property {BusName} {ObjectPath} {Player} {name}");
        return output.Replace("v ", "").Trim();
    }

    /// <summary>从 <c>busctl status</c> 的输出里抠出占用者的 PID。</summary>
    private static int? OwnerPid(string status)
    {
        var index = status.IndexOf("PID=", StringComparison.Ordinal);
        if (index < 0)
            return null;

        var start = index + 4;
        var end = start;
        while (end < status.Length && char.IsDigit(status[end]))
            end++;

        return end > start && int.TryParse(status[start..end], out var pid) ? pid : null;
    }

    private static async Task<bool> HasNameAsync(string bus)
    {
        var names = await Busctl(bus, "list --no-pager --no-legend");
        return names.Contains(BusName, StringComparison.Ordinal);
    }

    private static async Task WaitForNameAsync(string bus, int attempts)
    {
        // 桥接层是在窗口 DataContext 挂上之后才连总线的，启动那一两百毫秒里名字还不在。
        for (var i = 0; i < attempts; i++)
        {
            if (await HasNameAsync(bus))
                return;

            await Task.Delay(250);
        }
    }

    /// <summary>
    /// 后台跑一个 <c>busctl monitor</c>，把 PropertiesChanged 信号攒成文本。
    ///
    /// 为什么要抓信号而不是只读属性：属性是「问一次算一次」，哪怕一条信号都没发过，
    /// 读出来也永远是对的。真正的桌面环境只在第一次 <c>GetAll</c> 之后靠信号更新，
    /// 所以「读得到」和「系统知道」是两件事。
    /// </summary>
    private sealed class SignalTap : IDisposable
    {
        private readonly Process _process;
        private readonly StringBuilder _buffer = new();
        private readonly Task _pump;

        private SignalTap(Process process)
        {
            _process = process;

            _pump = Task.Run(async () =>
            {
                try
                {
                    while (await process.StandardOutput.ReadLineAsync() is { } line)
                    {
                        lock (_buffer)
                            _buffer.AppendLine(line);
                    }
                }
                catch (Exception)
                {
                    // 进程被 kill 掉的时候读流会抛，收尾而已。
                }
            });
        }

        public string Text
        {
            get
            {
                lock (_buffer)
                    return _buffer.ToString();
            }
        }

        /// <summary>抓不到（没有 busctl、连不上总线）就返回 null，调用方跳过这条断言。</summary>
        public static SignalTap? Start(string bus)
        {
            try
            {
                var info = new ProcessStartInfo("busctl")
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                };

                info.ArgumentList.Add(bus);
                info.ArgumentList.Add("monitor");
                info.ArgumentList.Add("--match");
                info.ArgumentList.Add("type='signal',interface='org.freedesktop.DBus.Properties',member='PropertiesChanged'");

                var process = Process.Start(info);
                return process is null ? null : new SignalTap(process);
            }
            catch (Exception)
            {
                return null;
            }
        }

        public void Dispose()
        {
            try
            {
                if (!_process.HasExited)
                    _process.Kill();
            }
            catch (Exception)
            {
            }

            try
            {
                _process.WaitForExit(2000);
                _pump.Wait(1000);
            }
            catch (Exception)
            {
            }

            _process.Dispose();
        }
    }
}
