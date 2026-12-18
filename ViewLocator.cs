using System;
using System.Diagnostics.CodeAnalysis;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Lunote.ViewModels.Pages;
using Lunote.Views.Pages;

namespace Lunote;

/// <summary>
/// 页面 ViewModel → 页面视图。
///
/// 名字对不上是刻意的：ViewModel 叫 <c>XXXPageViewModel</c>，视图叫 <c>XXXPage</c>，
/// 而且分在两个文件夹里，所以不用字符串替换去猜，直接一张表列清楚。
/// </summary>
[RequiresUnreferencedCode(
    "Default implementation of ViewLocator involves reflection which may be trimmed away.",
    Url = "https://docs.avaloniaui.net/docs/concepts/view-locator")]
public class ViewLocator : IDataTemplate
{
    public Control? Build(object? param)
    {
        if (param is null)
            return null;

        var type = param.GetType();
        var viewType = type switch
        {
            _ when type == typeof(HomePageViewModel) => typeof(HomePage),
            _ when type == typeof(DailyPageViewModel) => typeof(DailyPage),
            _ when type == typeof(RadioPageViewModel) => typeof(RadioPage),
            _ when type == typeof(ToplistPageViewModel) => typeof(ToplistPage),
            _ when type == typeof(PurchasedPageViewModel) => typeof(PurchasedPage),
            _ when type == typeof(PlaylistsPageViewModel) => typeof(PlaylistsPage),
            _ when type == typeof(LocalPageViewModel) => typeof(LocalPage),
            _ when type == typeof(SettingsPageViewModel) => typeof(SettingsPage),
            _ when type == typeof(SearchPageViewModel) => typeof(SearchPage),
            _ when type == typeof(DetailPageViewModel) => typeof(DetailPage),
            _ => null,
        };

        if (viewType is not null)
            return (Control)Activator.CreateInstance(viewType)!;

        return new TextBlock { Text = $"没有对应的页面视图：{type.Name}" };
    }

    public bool Match(object? data) => data is PageViewModel;
}
