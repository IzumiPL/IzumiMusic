using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using IzumiMusic.Models;

namespace IzumiMusic.Services;

/// <summary>
/// 本地音乐：扫目录、读标签、算时长。
///
/// 不做完整的标签库：只解析实际用得上的四个字段（标题 / 歌手 / 专辑 / 时长），
/// 覆盖 mp3(ID3v2)、flac(Vorbis comment)、m4a(mvhd)、wav。读不到就退回文件名，
/// 文件名再认不出「歌手 - 歌名」就整段当标题，不会因为标签缺失就丢掉这个文件。
///
/// 全部在后台线程做：一个目录几百首，同步解析会把界面卡住。
/// </summary>
public static class LocalLibrary
{
    /// <summary>认得出的扩展名。miniaudio 能解的格式不止这些，但列表里只列常见的。</summary>
    public static readonly string[] Extensions =
        [".mp3", ".flac", ".m4a", ".aac", ".wav", ".ogg", ".wma", ".ape"];

    /// <summary>
    /// 扫描一个目录（含子目录）。返回按「歌手 + 歌名」排好的曲目。
    /// 单个文件解析失败不影响其它文件——本地音乐的目录里总会有几个坏文件。
    /// </summary>
    public static Task<IReadOnlyList<Track>> ScanAsync(
        string folder, IProgress<string>? progress = null, CancellationToken ct = default)
    {
        return Task.Run<IReadOnlyList<Track>>(() =>
        {
            var tracks = new List<Track>();
            if (!Directory.Exists(folder))
                return tracks;

            var files = Directory
                .EnumerateFiles(folder, "*.*", SearchOption.AllDirectories)
                .Where(path => Extensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase))
                .ToList();

            for (var i = 0; i < files.Count; i++)
            {
                ct.ThrowIfCancellationRequested();

                // 每 25 个报一次进度：状态栏刷得太勤会盖住其它消息。
                if (i % 25 == 0)
                    progress?.Report($"正在读取本地文件 {i}/{files.Count}…");

                if (TryRead(files[i]) is { } track)
                    tracks.Add(track);
            }

            tracks.Sort(static (a, b) =>
            {
                var byArtist = string.Compare(a.ArtistName, b.ArtistName, StringComparison.CurrentCulture);
                return byArtist != 0
                    ? byArtist
                    : string.Compare(a.Name, b.Name, StringComparison.CurrentCulture);
            });

            return tracks;
        }, ct);
    }

    /// <summary>读一个文件的标签。解不出来返回 null（文件还在，只是不进列表）。</summary>
    public static Track? TryRead(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length == 0)
                return null;

            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var tags = new Tags();

            var head = new byte[12];
            var read = stream.Read(head, 0, head.Length);
            stream.Position = 0;

            double? duration = null;
            if (read >= 10 && head[0] == 'I' && head[1] == 'D' && head[2] == '3')
                duration = ReadId3(stream, tags);
            else if (read >= 4 && head[0] == 'f' && head[1] == 'L' && head[2] == 'a' && head[3] == 'C')
                duration = ReadFlac(stream, tags);
            else if (read >= 12 && head[4] == 'f' && head[5] == 't' && head[6] == 'y' && head[7] == 'p')
                duration = ReadM4a(stream, tags, info.Length);
            else if (read >= 12 && head[0] == 'R' && head[1] == 'I' && head[2] == 'F' && head[3] == 'F')
                duration = ReadWav(stream);
            else
                duration = ReadMp3(stream, tags, info.Length);

            var durationMs = duration is null ? 0 : (long)Math.Round(duration.Value * 1000);

            var (name, artist) = FallbackName(path, tags);

            return new Track
            {
                Id = 0,
                Mid = "",
                Name = name,
                ArtistName = artist,
                AlbumName = tags.Album ?? "",
                DurationMs = durationMs,
                LocalPath = path,
            };
        }
        catch (Exception)
        {
            // 权限、被占用、损坏：都不该让整次扫描失败。
            return null;
        }
    }

    /// <summary>
    /// 标题 / 歌手兜底：标签优先，其次「歌手 - 歌名」文件名，再次整个文件名。
    /// </summary>
    private static (string Name, string Artist) FallbackName(string path, Tags tags)
    {
        var title = tags.Title;
        var artist = tags.Artist;

        if (string.IsNullOrWhiteSpace(title))
        {
            var stem = Path.GetFileNameWithoutExtension(path).Trim();

            // 「A - B」是最常见的命名法；只切第一个分隔符，歌名里带横线的不会被切碎。
            var split = stem.IndexOf(" - ", StringComparison.Ordinal);
            if (split > 0)
            {
                artist ??= stem[..split].Trim();
                stem = stem[(split + 3)..].Trim();
            }

            title = stem.Length > 0 ? stem : Path.GetFileName(path);
        }

        return (title, string.IsNullOrWhiteSpace(artist) ? "未知歌手" : artist);
    }

    // ---------------------------------------------------------------- 容器解析

    private sealed class Tags
    {
        public string? Title;
        public string? Artist;
        public string? Album;
    }

    /// <summary>
    /// ID3v2 标签头。顺带把第一帧的位置交给 mp3 时长估算。
    /// 返回时长（秒），拿不到返回 null。
    /// </summary>
    private static double? ReadId3(Stream stream, Tags tags)
    {
        var header = new byte[10];
        if (stream.Read(header, 0, 10) != 10)
            return null;

        var size = Synchsafe(header, 6, 4);
        var audioStart = 10 + size;

        // ID3v2 里的帧长度是 synchsafe 的还是普通的，看主版本号。
        var major = header[3];

        var end = Math.Min(audioStart, (int)Math.Min(stream.Length, int.MaxValue));
        var buffer = new byte[Math.Max(0, end - 10)];
        stream.Position = 10;
        var got = stream.Read(buffer, 0, buffer.Length);
        if (got < buffer.Length)
            Array.Resize(ref buffer, got);

        var offset = 0;

        // v2.3 / v2.4 的扩展头要跳过：紧跟在主头后面，长度在它自己的前 4 个字节。
        if ((header[5] & 0x40) != 0 && buffer.Length >= 4)
        {
            var extSize = major >= 4 ? Synchsafe(buffer, 0, 4) : (int)ReadUInt32BE(buffer, 0);
            offset = major >= 4 ? extSize : 4 + extSize;
        }

        while (offset + 10 <= buffer.Length)
        {
            var idLength = major <= 2 ? 3 : 4;
            var id = Encoding.ASCII.GetString(buffer, offset, idLength);
            if (id.Length == 0 || id[0] == '\0')
                break;

            int frameSize;
            int frameHeaderSize;
            if (major <= 2)
            {
                frameSize = (buffer[offset + 3] << 16) | (buffer[offset + 4] << 8) | buffer[offset + 5];
                frameHeaderSize = 6;
            }
            else
            {
                frameSize = major >= 4
                    ? Synchsafe(buffer, offset + 4, 4)
                    : (int)ReadUInt32BE(buffer, offset + 4);
                frameHeaderSize = 10;
            }

            var body = offset + frameHeaderSize;
            if (frameSize <= 0 || body + frameSize > buffer.Length)
                break;

            var value = ReadTextFrame(buffer, body, frameSize);
            switch (id)
            {
                case "TIT2" or "TT2":
                    tags.Title ??= value;
                    break;
                case "TPE1" or "TP1":
                    tags.Artist ??= value;
                    break;
                case "TALB" or "TAL":
                    tags.Album ??= value;
                    break;
            }

            offset = body + frameSize;
        }

        // 标签之后就是音频数据，从那里起按 mp3 估算时长。
        stream.Position = Math.Min(audioStart, stream.Length);
        return ReadMp3(stream, tags, stream.Length);
    }

    /// <summary>ID3 文本帧：第一个字节是编码，后面才是文本。</summary>
    private static string ReadTextFrame(byte[] buffer, int offset, int length)
    {
        if (length <= 1)
            return "";

        var encoding = buffer[offset];
        var text = buffer.AsSpan(offset + 1, length - 1);
        try
        {
            return encoding switch
            {
                0 => Encoding.Latin1.GetString(text).Trim('\0', ' '),
                1 => Encoding.Unicode.GetString(text).Trim('\0', ' '),
                2 => Encoding.BigEndianUnicode.GetString(text).Trim('\0', ' '),
                _ => Encoding.UTF8.GetString(text).Trim('\0', ' '),
            };
        }
        catch (Exception)
        {
            return "";
        }
    }

    /// <summary>FLAC：STREAMINFO 给时长，VORBIS_COMMENT 给标签。</summary>
    private static double? ReadFlac(Stream stream, Tags tags)
    {
        stream.Position = 4;

        var header = new byte[4];
        double? duration = null;

        while (stream.Read(header, 0, 4) == 4)
        {
            var last = (header[0] & 0x80) != 0;
            var type = header[0] & 0x7F;
            var length = (header[1] << 16) | (header[2] << 8) | header[3];

            if (type == 0 && length >= 34)
            {
                var info = new byte[34];
                if (stream.Read(info, 0, 34) != 34)
                    return duration;

                // 采样率 20 位 + 声道 3 位 + 位深 5 位 + 总采样数 36 位，从第 10 字节开始。
                ulong bits = 0;
                for (var i = 10; i < 18; i++)
                    bits = (bits << 8) | info[i];

                var sampleRate = (int)(bits >> 44);
                var totalSamples = (long)(bits & 0xFFFFFFFFFUL);
                if (sampleRate > 0 && totalSamples > 0)
                    duration = (double)totalSamples / sampleRate;

                stream.Position += length - 34;
            }
            else if (type == 4)
            {
                var block = new byte[length];
                if (stream.Read(block, 0, length) != length)
                    return duration;
                ReadVorbisComment(block, tags);
            }
            else
            {
                stream.Position += length;
            }

            if (last)
                break;
        }

        return duration;
    }

    private static void ReadVorbisComment(byte[] block, Tags tags)
    {
        var offset = 0;
        var vendorLength = (int)ReadUInt32LE(block, 0);
        offset += 4 + vendorLength;
        if (offset + 4 > block.Length)
            return;

        var count = (int)ReadUInt32LE(block, offset);
        offset += 4;

        for (var i = 0; i < count && offset + 4 <= block.Length; i++)
        {
            var length = (int)ReadUInt32LE(block, offset);
            offset += 4;
            if (length <= 0 || offset + length > block.Length)
                break;

            var text = Encoding.UTF8.GetString(block, offset, length);
            offset += length;

            var eq = text.IndexOf('=');
            if (eq <= 0)
                continue;

            var key = text[..eq].ToUpperInvariant();
            var value = text[(eq + 1)..];
            switch (key)
            {
                case "TITLE":
                    tags.Title ??= value;
                    break;
                case "ARTIST":
                    tags.Artist ??= value;
                    break;
                case "ALBUM":
                    tags.Album ??= value;
                    break;
            }
        }
    }

    /// <summary>m4a：顺着 atom 找 moov/mvhd，取 timescale + duration。</summary>
    private static double? ReadM4a(Stream stream, Tags tags, long fileLength)
    {
        // 标签在 moov/udta/meta/ilst 里，层级深、还要解 data atom；
        // 这里只取 mvhd 的时长，歌名走文件名兜底。
        stream.Position = 0;
        var header = new byte[8];

        while (stream.Position + 8 <= fileLength)
        {
            if (stream.Read(header, 0, 8) != 8)
                return null;

            var size = (long)ReadUInt32BE(header, 0);
            var type = Encoding.ASCII.GetString(header, 4, 4);

            if (size == 1)
            {
                // 64 位长度（size 字段后面还有 8 字节）。
                var large = new byte[8];
                if (stream.Read(large, 0, 8) != 8)
                    return null;
                size = (long)ReadUInt64BE(large, 0);
                if (size < 16)
                    return null;
                stream.Position += size - 16;
                continue;
            }

            if (size < 8)
                return null;

            if (type == "moov")
            {
                // 进 moov 里找 mvhd。
                var moovEnd = stream.Position - 8 + size;
                while (stream.Position + 8 <= moovEnd)
                {
                    var innerStart = stream.Position;
                    if (stream.Read(header, 0, 8) != 8)
                        return null;

                    var innerSize = (long)ReadUInt32BE(header, 0);
                    var innerType = Encoding.ASCII.GetString(header, 4, 4);
                    if (innerSize < 8)
                        return null;

                    if (innerType == "mvhd")
                    {
                        var payload = new byte[Math.Min(32, innerSize - 8)];
                        if (stream.Read(payload, 0, payload.Length) != payload.Length)
                            return null;

                        var version = payload[0];
                        var timescale = version == 1
                            ? (long)ReadUInt32BE(payload, 20)
                            : (long)ReadUInt32BE(payload, 12);
                        long duration = version == 1
                            ? (long)ReadUInt64BE(payload, 24)
                            : (long)ReadUInt32BE(payload, 16);

                        return timescale > 0 ? (double)duration / timescale : null;
                    }

                    stream.Position = innerStart + innerSize;
                }

                return null;
            }

            stream.Position = stream.Position - 8 + size;
        }

        return null;
    }

    /// <summary>wav：byte rate + data 长度。</summary>
    private static double? ReadWav(Stream stream)
    {
        stream.Position = 12;
        var header = new byte[8];
        long byteRate = 0;
        long dataSize = 0;

        while (stream.Read(header, 0, 8) == 8)
        {
            var type = Encoding.ASCII.GetString(header, 0, 4);
            var size = ReadUInt32LE(header, 4);

            if (type == "fmt " && size >= 16)
            {
                var fmt = new byte[16];
                if (stream.Read(fmt, 0, 16) != 16)
                    return null;
                byteRate = ReadUInt32LE(fmt, 8);
                stream.Position += size - 16;
            }
            else if (type == "data")
            {
                dataSize = Math.Min(size, (long)Math.Max(0, stream.Length - stream.Position));
                break;
            }
            else
            {
                stream.Position += size + (size % 2);
            }
        }

        return byteRate > 0 && dataSize > 0 ? (double)dataSize / byteRate : null;
    }

    /// <summary>
    /// mp3 时长。优先读 Xing / Info 头里的帧数（VBR 才算得准），
    /// 没有就按第一帧的码率做 CBR 估算——对绝大多数文件误差在一秒内。
    /// </summary>
    private static double? ReadMp3(Stream stream, Tags tags, long fileLength)
    {
        var probe = new byte[4 << 10];
        stream.Position = Math.Min(stream.Position, Math.Max(0, stream.Length - 1));
        var got = stream.Read(probe, 0, probe.Length);
        if (got < 4)
            return null;

        // 找帧同步字 0xFF 0xEx。
        var start = -1;
        for (var i = 0; i + 4 <= got; i++)
        {
            if (probe[i] == 0xFF && (probe[i + 1] & 0xE0) == 0xE0)
            {
                start = i;
                break;
            }
        }

        if (start < 0)
            return null;

        var b1 = probe[start + 1];
        var b2 = probe[start + 2];
        var versionBits = (b1 >> 3) & 0x03; // 3 = MPEG1, 2 = MPEG2, 0 = MPEG2.5
        var layerBits = (b1 >> 1) & 0x03;
        var bitrateIndex = (b2 >> 4) & 0x0F;
        var sampleRateIndex = (b2 >> 2) & 0x03;

        var sampleRate = versionBits switch
        {
            3 => sampleRateIndex switch { 0 => 44100, 1 => 48000, 2 => 32000, _ => 0 },
            2 => sampleRateIndex switch { 0 => 22050, 1 => 24000, 2 => 16000, _ => 0 },
            _ => sampleRateIndex switch { 0 => 11025, 1 => 12000, 2 => 8000, _ => 0 },
        };

        if (sampleRate == 0)
            return null;

        var samplesPerFrame = layerBits == 3 ? 384 : versionBits == 3 ? 1152 : 576;

        // Xing / Info 头：位置取决于 MPEG 版本与声道模式，直接在前 200 字节里找。
        var xingOffset = -1;
        for (var i = start; i + 4 <= Math.Min(got, start + 200); i++)
        {
            if ((probe[i] == 'X' && probe[i + 1] == 'i' && probe[i + 2] == 'n' && probe[i + 3] == 'g')
                || (probe[i] == 'I' && probe[i + 1] == 'n' && probe[i + 2] == 'f' && probe[i + 3] == 'o'))
            {
                xingOffset = i;
                break;
            }
        }

        if (xingOffset > 0 && xingOffset + 12 <= got)
        {
            var flags = ReadUInt32BE(probe, xingOffset + 4);
            var cursor = xingOffset + 8;
            if ((flags & 0x1) != 0 && cursor + 4 <= got)
            {
                var frames = ReadUInt32BE(probe, cursor);
                if (frames > 0)
                    return (double)frames * samplesPerFrame / sampleRate;
            }
        }

        // CBR：按第一帧的码率换算剩下的字节。
        var bitrate = Mp3Bitrate(versionBits, layerBits, bitrateIndex);
        if (bitrate <= 0)
            return null;

        var audioBytes = Math.Max(0, fileLength - (stream.Position - got + start));
        return audioBytes * 8.0 / bitrate;
    }

    private static int Mp3Bitrate(int versionBits, int layerBits, int index)
    {
        if (index <= 0 || index >= 15)
            return 0;

        // MPEG1
        if (versionBits == 3)
        {
            int[] layer1 = [0, 32, 64, 96, 128, 160, 192, 224, 256, 288, 320, 352, 384, 416, 448];
            int[] layer2 = [0, 32, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320, 384];
            int[] layer3 = [0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320];
            return (layerBits switch { 3 => layer1, 2 => layer2, _ => layer3 })[index] * 1000;
        }

        // MPEG2 / 2.5：只有一半的码率表。
        int[] l1 = [0, 32, 48, 56, 64, 80, 96, 112, 128, 144, 160, 176, 192, 224, 256];
        int[] l23 = [0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160];
        return (layerBits == 3 ? l1 : l23)[index] * 1000;
    }

    // ---------------------------------------------------------------- 小工具

    /// <summary>ID3 用的「同步安全整数」：每字节只用低 7 位。</summary>
    private static int Synchsafe(byte[] buffer, int offset, int count)
    {
        var value = 0;
        for (var i = 0; i < count; i++)
            value = (value << 7) | (buffer[offset + i] & 0x7F);
        return value;
    }

    private static uint ReadUInt32BE(byte[] buffer, int offset) =>
        (uint)((buffer[offset] << 24) | (buffer[offset + 1] << 16) | (buffer[offset + 2] << 8) | buffer[offset + 3]);

    private static uint ReadUInt32LE(byte[] buffer, int offset) =>
        (uint)((buffer[offset + 3] << 24) | (buffer[offset + 2] << 16) | (buffer[offset + 1] << 8) | buffer[offset]);

    private static ulong ReadUInt64BE(byte[] buffer, int offset) =>
        ((ulong)ReadUInt32BE(buffer, offset) << 32) | ReadUInt32BE(buffer, offset + 4);

    /// <summary>把毫秒格式化成 m:ss，列表里显示用。</summary>
    public static string FormatDuration(long ms) =>
        TimeSpan.FromMilliseconds(ms) is var t && t > TimeSpan.Zero
            ? $"{(int)t.TotalMinutes}:{t.Seconds:D2}"
            : "--:--";

    /// <summary>目录里的曲目数（给设置页显示用，不解析标签）。</summary>
    public static int CountFiles(string folder)
    {
        try
        {
            return Directory.Exists(folder)
                ? Directory.EnumerateFiles(folder, "*.*", SearchOption.AllDirectories)
                    .Count(path => Extensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase))
                : 0;
        }
        catch (Exception)
        {
            return 0;
        }
    }

    /// <summary>把相对路径换成给人看的「目录名」。</summary>
    public static string FolderName(string folder)
    {
        var trimmed = folder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var name = Path.GetFileName(trimmed);
        return name.Length > 0 ? name : trimmed;
    }
}
