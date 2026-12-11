using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using SkiaSharp;

namespace IzumiMusic.Services.QQMusic;

/// <summary>
/// 歌单编辑: 改名 / 改简介 / 换封面。
///
/// 网页端改歌单走的是 <c>PlaylistBaseWrite/EditPlaylist</c>, 它不认 "只改封面" 这种局部更新:
/// <c>mask</c> 是一个字段位图, 带上哪几位就要把哪几个字段一起发过去, 漏一个就被清空。
/// 所以这里统一先读一次 <c>uniform_getDissinfo</c> 拿到现状, 只替换调用方要改的那一项,
/// 其余原样回写。改封面就是 "读完 + 换 picurl + 写回"。
/// </summary>
public partial class QQMusicClient
{
    /// <summary>EditPlaylist 的字段掩码: 名字 / 简介 / 封面 / 公开性, 一次全发。</summary>
    private const int EditMask = 95;

    /// <summary>上传封面时的业务位, 歌单封面固定用这个。</summary>
    private const string CoverBusId = "songlist";

    /// <summary>上传前把图缩到这个边长以内。网页编辑器自己的预览也就 700。</summary>
    private const int CoverMaxSide = 800;

    /// <summary>
    /// 歌单的可编辑字段。读不到时返回 null。
    /// </summary>
    public static async Task<PlaylistMeta?> GetPlaylistMetaAsync(long dirId, CancellationToken ct = default)
    {
        if (Account is not { } s)
            throw new QQMusicException("请先登录");

        if (dirId <= 0)
            throw new QQMusicException("这个歌单没有可用的编号");

        var data = await RpcAsync(
            "music.srfDissInfo.aiDissInfo",
            "uniform_get_Dissinfo",
            new JsonObject
            {
                ["dirid"] = dirId,
                ["optype"] = 3,
                ["tag"] = 1,
                ["userinfo"] = 0,
                ["pic_dpi"] = 300,
            },
            AuthComm(),
            cookie: s.Cookie,
            ct: ct);

        if (!data.TryGetProperty("dirinfo", out var info) || info.ValueKind != JsonValueKind.Object)
            return null;

        var tags = new List<string>();
        if (info.TryGetProperty("tag", out var tagArr) && tagArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var tag in tagArr.EnumerateArray())
            {
                if (tag.ValueKind != JsonValueKind.Object)
                    continue;
                var id = Number(tag, "id");
                if (id > 0)
                    tags.Add(id.ToString());
            }
        }

        return new PlaylistMeta(
            dirId,
            Text(info, "title", "dirName") ?? "",
            Text(info, "desc", "dirDesc") ?? "",
            Number(info, "dir_show", "dirShow") != 2,
            Https(Text(info, "picurl", "picUrl") ?? ""),
            Https(Text(info, "picurl2", "picUrl2") ?? ""),
            string.Join(",", tags));
    }

    /// <summary>
    /// 改歌单. 传 null 的项保持原样。
    /// </summary>
    public static async Task EditPlaylistAsync(
        long dirId,
        string? name = null,
        string? desc = null,
        string? coverUrl = null,
        bool? isPublic = null,
        CancellationToken ct = default)
    {
        if (Account is not { } s)
            throw new QQMusicException("请先登录");

        var meta = await GetPlaylistMetaAsync(dirId, ct)
                   ?? throw new QQMusicException("读不到这张歌单的现状, 先刷新一下再试");

        var data = await RpcAsync(
            "music.musicasset.PlaylistBaseWrite",
            "EditPlaylist",
            new JsonObject
            {
                ["dirId"] = dirId,
                ["mask"] = EditMask,
                ["dirNewName"] = name ?? meta.Name,
                ["dirNewDesc"] = desc ?? meta.Desc,
                ["dirNewPicUrl"] = coverUrl ?? meta.CoverUrl,
                ["dirNewPicUrl2"] = meta.PicUrl2,
                ["dirNewtaglist"] = meta.Tags,
                ["dirShow"] = (isPublic ?? meta.IsPublic) ? 1 : 2,
            },
            AuthComm(),
            cookie: s.Cookie,
            ct: ct);

        EnsureWriteOk(data, "EditPlaylist");
    }

    /// <summary>
    /// 把本地图片传成歌单封面, 返回 QQ 音乐给的图片地址。
    ///
    /// <c>FileSystem/PutImage</c> 收的是 data URL, 内容必须是正方形 JPEG (网页端是
    /// canvas 裁好再 <c>toDataURL("image/jpeg")</c>), 所以这里先居中裁方再压到 800 以内。
    /// </summary>
    public static async Task<string> UploadPlaylistCoverAsync(string path, CancellationToken ct = default)
    {
        if (Account is not { } s)
            throw new QQMusicException("请先登录");

        var jpeg = await Task.Run(() => SquareJpeg(path), ct);
        var fileName = $"{s.Uin}_{DateTimeOffset.Now.ToUnixTimeMilliseconds()}.jpg";

        var data = await RpcAsync(
            "music.filesys.FileSystem",
            "PutImage",
            new JsonObject
            {
                ["BusID"] = CoverBusId,
                ["FileName"] = fileName,
                ["Data"] = "data:image/jpeg;base64," + Convert.ToBase64String(jpeg),
            },
            AuthComm(),
            cookie: s.Cookie,
            ct: ct);

        var err = Number(data, "ErrCode");
        var url = Text(data, "URL", "url");
        if (err != 0 || string.IsNullOrWhiteSpace(url))
        {
            var msg = Text(data, "ErrMsg", "msg");
            throw new QQMusicException(msg is { Length: > 0 } m ? $"封面没传上去: {m}" : "封面没传上去");
        }

        return Https(url);
    }

    /// <summary>
    /// 换封面并同步到账号: 先传图, 再把地址写进歌单。返回 QQ 音乐上的图片地址。
    /// </summary>
    public static async Task<string> SetPlaylistCoverAsync(
        long dirId, string localPath, CancellationToken ct = default)
    {
        var url = await UploadPlaylistCoverAsync(localPath, ct);
        await EditPlaylistAsync(dirId, coverUrl: url, ct: ct);
        return url;
    }

    /// <summary>
    /// 居中裁成正方形、缩到 <see cref="CoverMaxSide"/> 以内, 再编码成 JPEG。
    /// 用 Skia (Avalonia 自带), 不额外引图像库。
    /// </summary>
    private static byte[] SquareJpeg(string path)
    {
        if (!File.Exists(path))
            throw new QQMusicException("找不到这张图片");

        using var source = SKBitmap.Decode(path)
                           ?? throw new QQMusicException("这张图读不出来, 换一张试试");

        var side = Math.Min(source.Width, source.Height);
        var left = (source.Width - side) / 2;
        var top = (source.Height - side) / 2;
        var target = Math.Min(side, CoverMaxSide);

        var info = new SKImageInfo(target, target, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var square = new SKBitmap(info);
        using (var canvas = new SKCanvas(square))
        {
            canvas.Clear(SKColors.Transparent);
            canvas.DrawBitmap(
                source,
                new SKRect(left, top, left + side, top + side),
                new SKRect(0, 0, target, target));
        }

        using var image = SKImage.FromBitmap(square);
        using var encoded = image.Encode(SKEncodedImageFormat.Jpeg, 90);
        return encoded.ToArray();
    }
}

/// <summary>
/// 一张歌单的可编辑现状。字段和 <c>uniform_getDissinfo</c> 的 <c>dirinfo</c> 一一对应。
/// </summary>
public sealed record PlaylistMeta(
    long DirId,
    string Name,
    string Desc,
    bool IsPublic,
    string CoverUrl,
    string PicUrl2,
    string Tags);
