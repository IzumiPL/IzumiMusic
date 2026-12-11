using System;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace IzumiMusic.Services;

/// <summary>
/// 单实例闸门：保证点桌面图标、点系统媒体卡上的应用名，都不会再起第二个进程，
/// 而是把已经在跑的那个窗口抬出来。
///
/// 做法是抢一个 Unix domain socket：抢到的那份留在后台收连接；
/// 后来的进程 bind 失败，就往这条 socket 写一行 <c>activate</c>，然后自己退出。
/// 不用「文件锁 + 信号文件」是因为锁只能说明有人在跑，没法把请求送进去；
/// socket 一步到位，还顺带解决进程被 kill -9 之后残留锁文件的问题——
/// 连不上就当成陈旧文件删掉重来。
/// </summary>
public sealed class SingleInstance : IDisposable
{
    /// <summary>抢闸门的结果。注意 <see cref="Unavailable"/> 不是失败：该启动还是要启动。</summary>
    public enum AcquireResult
    {
        /// <summary>抢到了，这份是主实例。</summary>
        Primary,

        /// <summary>已经有一个实例在跑，请求已经发给它了，当前进程该退出。</summary>
        AlreadyRunning,

        /// <summary>这套机制在这台机器上用不了（非 Linux、没有可写目录……），照常启动，只是没有单实例保护。</summary>
        Unavailable,
    }

    private const string ActivateMessage = "activate";
    private const string AckMessage = "ok";

    private readonly Socket _listener;
    private readonly string _path;
    private readonly CancellationTokenSource _cts = new();

    private bool _disposed;

    private SingleInstance(Socket listener, string path)
    {
        _listener = listener;
        _path = path;
    }

    /// <summary>
    /// 试着成为主实例。<paramref name="onActivate"/> 会在**后台线程**被调用，
    /// 调用方自己负责 post 回 UI 线程（这里不引 Avalonia，方便自检单独跑）。
    /// </summary>
    /// <param name="name">
    /// socket 文件名。默认 <c>izumimusic.sock</c>；自检用另一个名字，
    /// 免得把用户正开着的实例当成「上一次自检」。
    /// </param>
    public static AcquireResult TryAcquire(Action onActivate, out SingleInstance? instance, string? name = null)
    {
        instance = null;

        // 现阶段只有 Linux 在用；其它平台没有「点桌面图标」这条路径，不做也不算缺功能。
        if (!OperatingSystem.IsLinux())
            return AcquireResult.Unavailable;

        string path;
        try
        {
            path = SocketPath(name);
        }
        catch (Exception)
        {
            return AcquireResult.Unavailable;
        }

        Socket socket;
        try
        {
            socket = Bind(path);
        }
        catch (SocketException ex) when (ex.SocketErrorCode == SocketError.AddressAlreadyInUse)
        {
            // 有人在监听 → 把「请把窗口抬出来」送进去，然后当前进程退出。
            if (NotifyExisting(path))
                return AcquireResult.AlreadyRunning;

            // 连得上却没回应，或者根本连不上：多半是上次崩溃留下的 socket 文件。
            if (!TryDelete(path))
                return AcquireResult.Unavailable;

            try
            {
                socket = Bind(path);
            }
            catch (Exception)
            {
                return AcquireResult.Unavailable;
            }
        }
        catch (Exception)
        {
            return AcquireResult.Unavailable;
        }

        instance = new SingleInstance(socket, path);
        instance.Listen(onActivate);
        return AcquireResult.Primary;
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;

        try
        {
            _cts.Cancel();
        }
        catch (Exception)
        {
        }

        try
        {
            _listener.Dispose();
        }
        catch (Exception)
        {
        }

        // 主实例自己删：留着的话下次启动会先撞上它，虽然能自愈，但多一次失败没必要。
        TryDelete(_path);
        _cts.Dispose();
    }

    // ---------------------------------------------------------------- 内部

    private static Socket Bind(string path)
    {
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);

        try
        {
            socket.Bind(new UnixDomainSocketEndPoint(path));

            // 只给当前用户连（默认受 umask 影响，明确写一下）。
            if (OperatingSystem.IsLinux())
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);

            socket.Listen(4);
            return socket;
        }
        catch (Exception)
        {
            socket.Dispose();
            throw;
        }
    }

    private void Listen(Action onActivate)
    {
        _ = Task.Run(async () =>
        {
            while (!_cts.IsCancellationRequested)
            {
                Socket client;

                try
                {
                    client = await _listener.AcceptAsync(_cts.Token).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    return;
                }

                using (client)
                {
                    try
                    {
                        var buffer = new byte[64];
                        var read = await client.ReceiveAsync(buffer, SocketFlags.None, _cts.Token).ConfigureAwait(false);
                        if (read <= 0 || !Encoding.UTF8.GetString(buffer, 0, read).StartsWith(ActivateMessage, StringComparison.Ordinal))
                            continue;

                        // 回了 ok 才算送到：后来者据此区分「真的叫醒了窗口」和「打进了一个没人听的 socket」。
                        await client.SendAsync(Encoding.UTF8.GetBytes(AckMessage), SocketFlags.None, _cts.Token)
                                    .ConfigureAwait(false);

                        onActivate();
                    }
                    catch (Exception)
                    {
                        // 对方提前断开之类，不影响主实例。
                    }
                }
            }
        });
    }

    /// <summary>叫已经在跑的那份把窗口抬出来。true = 对方收到并回了 ok。</summary>
    private static bool NotifyExisting(string path)
    {
        try
        {
            using var client = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);

            // 本地 socket 连不上时通常立刻失败；800ms 只是防某种半死状态把启动卡住。
            var connect = client.ConnectAsync(new UnixDomainSocketEndPoint(path));
            if (!connect.Wait(TimeSpan.FromMilliseconds(800)))
                return false;

            client.Send(Encoding.UTF8.GetBytes(ActivateMessage));

            var buffer = new byte[8];
            var read = client.Receive(buffer);
            return read > 0 && Encoding.UTF8.GetString(buffer, 0, read).StartsWith(AckMessage, StringComparison.Ordinal);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static string SocketPath(string? name)
    {
        var runtime = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");

        // XDG_RUNTIME_DIR 本身按用户隔离（/run/user/1000），直接放里面最稳；
        // 没有它时才退到临时目录，这时必须带用户名，否则同机两个用户会把对方当成「已有实例」。
        if (!string.IsNullOrEmpty(runtime) && Directory.Exists(runtime))
            return Path.Combine(runtime, name ?? "izumimusic.sock");

        var user = Environment.UserName;
        if (string.IsNullOrEmpty(user))
            user = "user";

        var file = string.IsNullOrEmpty(name) ? $"izumimusic-{user}.sock" : $"{name}-{user}.sock";
        return Path.Combine(Path.GetTempPath(), file);
    }

    private static bool TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);

            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }
}
