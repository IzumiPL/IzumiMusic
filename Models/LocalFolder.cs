using System;
using System.Text.Json.Serialization;
using IzumiMusic.Services;

namespace IzumiMusic.Models;

/// <summary>
/// 侧栏「本地」下面的一条目录；一个目录可以是任何盘上的任何文件夹。
///
/// 标识用 <see cref="Id"/> 而不是路径：侧栏的选中键是字符串，
/// 一旦跟着路径走，用户把目录改名 / 挪位置之后「当前选中哪一项」当场就失效了。
/// 名字也不从路径实时算——用户可以让「电影原声」指向任意叫什么都行的目录。
/// </summary>
public sealed class LocalFolder
{
    public string Id { get; set; } = "";

    public string Name { get; set; } = "";

    public string Path { get; set; } = "";

    /// <summary>路径末级目录名。设置页在名字旁边用它做副标题。</summary>
    [JsonIgnore]
    public string FolderName => LocalLibrary.FolderName(Path);

    /// <summary>目录还在不在。被用户删掉 / 拔掉移动硬盘时，设置页要能看出来。</summary>
    [JsonIgnore]
    public bool IsMissing => !System.IO.Directory.Exists(Path);

    public static LocalFolder Create(string path, string? name) => new()
    {
        Id = Guid.NewGuid().ToString("N")[..8],
        Name = string.IsNullOrWhiteSpace(name) ? LocalLibrary.FolderName(path) : name.Trim(),
        Path = path,
    };
}
