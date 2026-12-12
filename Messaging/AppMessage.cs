using System;
using System.Collections.Generic;
using CommunityToolkit.Mvvm.Messaging;
using IzumiMusic.Models;
using IzumiMusic.Views;

namespace IzumiMusic.Messaging;

/// <summary>
/// 应用内唯一的消息通道。
///
/// 以前 View 和 ViewModel、ViewModel 和 ViewModel 之间都直接握引用，
/// 改一个页面的构造函数会牵动半个工程。现在只有三条路：
/// <list type="number">
/// <item>View 绑定自己 DataContext 上的属性（只读，不算持有）；</item>
/// <item>要「做事」就 <see cref="Send{TMessage}"/> 一条消息；</item>
/// <item>要「同步状态」就读 <c>Services.Runtime</c> 下那几个共享状态服务。</item>
/// </list>
///
/// 用 <see cref="WeakReferenceMessenger"/> 而不是强引用的信使：
/// 页面、窗口都是长命对象，但弹窗 / 桌面歌词会反复开关，
/// 弱引用让它们关掉之后自然被回收，不必逐个写反注册。
/// </summary>
public static class AppMessage
{
    public static IMessenger Messenger => WeakReferenceMessenger.Default;

    public static void Send<TMessage>(TMessage message) where TMessage : class
        => Messenger.Send(message);

    /// <summary>注册一条处理逻辑。处理器里不要阻塞——消息是同步派发的。</summary>
    public static void Handle<TMessage>(object recipient, Action<TMessage> handler)
        where TMessage : class
        => Messenger.Register<TMessage>(recipient, (_, message) => handler(message));

    public static void UnregisterAll(object recipient) => Messenger.UnregisterAll(recipient);

    // ------------------------------------------------------------ 导航

    public static void Navigate(MusicPage page, bool force = false)
        => Send(new NavigationRequestMessage(page, force));

    public static void Back() => Send(new BackRequestMessage());

    public static void Search(string query) => Send(new SearchRequestMessage(query));

    // ------------------------------------------------------------ 播放

    public static void Play(TrackRow? row) => Send(new PlayTrackMessage(row));

    public static void PlayList(IReadOnlyList<TrackRow> rows, TrackRow? start = null)
        => Send(new PlayTracksMessage(rows, start));

    public static void Command(PlaybackCommandKind command)
        => Send(new PlaybackCommandMessage(command));

    public static void ToggleLike(TrackRow row) => Send(new ToggleLikeRequestMessage(row));

    // ------------------------------------------------------------ 状态与提示

    /// <summary>只写状态，不弹条。播放流程里那些「必然发生」的步骤走它。</summary>
    public static void SetStatus(string text)
        => Send(new StatusMessage(text));

    /// <summary>写状态 + 弹一条普通提示。</summary>
    public static void Say(string text)
        => Send(new StatusMessage(text, StatusLevel.Info, InfoBar: true));

    public static void SaySuccess(string text)
        => Send(new StatusMessage(text, StatusLevel.Success, InfoBar: true));

    public static void SayWarn(string text)
        => Send(new StatusMessage(text, StatusLevel.Warning, InfoBar: true));

    public static void SayError(string text)
        => Send(new StatusMessage(text, StatusLevel.Error, InfoBar: true));

    // ------------------------------------------------------------ 弹窗 / 窗口

    public static void OpenDialog(DialogKind kind, string? title = null)
        => Send(new DialogRequestMessage(kind, title));

    public static void CloseDialog(DialogKind kind)
        => Send(new DialogCloseRequestMessage(kind));
}
