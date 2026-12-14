using System.Text.Json.Serialization;
using IzumiMusic.Services.QQMusic;

namespace IzumiMusic.Services;

/// <summary>
/// 配置文件的序列化元数据，由源生成器在编译期产出。
///
/// 走 <c>JsonSerializer.Serialize(value, Context.Default.Type)</c> 这条路径时，
/// 读写都直接调生成出来的代码，运行期不再反射扫属性——这样发布时开了裁剪 / AOT
/// 也不会因为「属性在发布版里被裁掉」而把配置写成一堆空字段。
/// 新增字段只要加在 <see cref="AppSettings"/> 上，这里不用跟着改。
/// </summary>
[JsonSourceGenerationOptions(
    WriteIndented = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(AppSettings))]
internal sealed partial class SettingsJsonContext : JsonSerializerContext;

/// <summary>登录凭证那份 JSON 的序列化元数据，同上。</summary>
[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(AccountSession))]
internal sealed partial class SessionJsonContext : JsonSerializerContext;

/// <summary>上次退出时的播放现场（队列 / 进度），同上。</summary>
[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(PlaybackMemory))]
internal sealed partial class PlaybackJsonContext : JsonSerializerContext;
