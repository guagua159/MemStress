using System.Text.Json;
using System.Text.Json.Nodes;

namespace MemStress.Core;

/// <summary>
/// 小型 JSON 偏好文件的公共持久化原语。
///
/// 三个偏好类（ChunkPreference / TimingPreference / UiPreference）此前各自复制了
/// 「文件不存在返回默认对象、JsonNode.Parse 失败回退默认、File.WriteAllText + 缩进 JSON、
/// 写失败静默」整条链路。它们的字段和校验不同，但 I/O 与降级语义完全相同；
/// 合并后各调用方只负责把自己的字段映射成 JsonObject。
/// </summary>
internal static class PreferenceFile
{
    internal static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    internal static JsonObject? ReadObject(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            return JsonNode.Parse(File.ReadAllText(path)) as JsonObject;
        }
        catch { return null; }
    }

    internal static void WriteObject(string path, JsonObject value)
    {
        try { File.WriteAllText(path, value.ToJsonString(Indented)); }
        catch { /* 只读安装目录：调用方下次启动回退默认值 */ }
    }

    internal static int ReadInt(JsonObject? obj, string name, int fallback) =>
        obj?[name]?.GetValue<int>() ?? fallback;

    internal static bool ReadBool(JsonObject? obj, string name, bool fallback) =>
        obj?[name]?.GetValue<bool>() ?? fallback;

    internal static string ReadString(JsonObject? obj, string name, string fallback) =>
        obj?[name]?.GetValue<string>() ?? fallback;
}
