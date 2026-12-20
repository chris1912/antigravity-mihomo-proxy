using System.Security.Principal;
using System.Security.Cryptography;
using System.IO;
using System.Text;
using System.Text.Json;
using ProxyManager.Core;

namespace ProxyManager.V2.Ipc;

/// <summary>桌面与 CLI 共用的当前用户本地 IPC 协议；Codex，2026-11-12。</summary>
public sealed record IpcRequest(int Version, string RequestId, string Action, JsonElement Payload);
/// <summary>每个请求对应一个版本化响应；Codex，2026-11-12。</summary>
public sealed record IpcResponse(int Version, string RequestId, bool Success, string Message, JsonElement Payload);

/// <summary>按规范化项目路径和 Windows 用户隔离桌面实例；Codex，2026-11-12。</summary>
public static class IpcIdentity
{
    public const int ProtocolVersion = 1;
    public const int MaxFrameBytes = 1024 * 1024;

    public static string GetPipeName(string projectRoot)
    {
        return "ProxyManagerV2." + GetKey(projectRoot);
    }

    public static string GetMutexName(string projectRoot)
    {
        return "Local\\ProxyManagerV2." + GetKey(projectRoot);
    }

    private static string GetKey(string projectRoot)
    {
        var root = Path.GetFullPath(projectRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var sid = WindowsIdentity.GetCurrent().User?.Value ?? Environment.UserName;
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(root.ToUpperInvariant() + "|" + sid));
        return Convert.ToHexString(bytes.AsSpan(0, 16)).ToLowerInvariant();
    }
}

/// <summary>IPC 请求负载序列化辅助方法；Codex，2026-11-12。</summary>
public static class IpcJson
{
    public static JsonSerializerOptions WireOptions { get; } = new(JsonDefaults.Options) { WriteIndented = false };

    public static JsonElement Element<T>(T value)
    {
        return JsonSerializer.SerializeToElement(value, JsonDefaults.Options);
    }

    public static T? Read<T>(JsonElement value)
    {
        return value.Deserialize<T>(JsonDefaults.Options);
    }
}

/// <summary>隐藏 IPC 错误与报告中的凭据、订阅地址和本机路径；Codex，2026-11-12。</summary>
public static class IpcSafety
{
    public static string RedactText(string value)
    {
        var safe = RedactContent(value);
        return safe.Length > 500 ? safe[..500] : safe;
    }

    public static string RedactReport(string value)
    {
        return RedactContent(value);
    }

    public static JsonElement RedactPayload(JsonElement value)
    {
        var serialized = JsonSerializer.Serialize(value, JsonDefaults.Options);
        using var document = JsonDocument.Parse(RedactContent(serialized));
        return document.RootElement.Clone();
    }

    private static string RedactContent(string value)
    {
        var safe = System.Text.RegularExpressions.Regex.Replace(value, @"(?i)https?://[^\s<>""']+", "[URL 已隐藏]");
        safe = System.Text.RegularExpressions.Regex.Replace(safe, @"(?i)\b[A-Z]:\\[^\s<>""']+", "[路径已隐藏]");
        safe = System.Text.RegularExpressions.Regex.Replace(safe, "(?i)(\"(?:password|token|secret|authorization|api[-_ ]?key)\"\\s*:\\s*)\"[^\"]*\"", "$1\"[凭据已隐藏]\"");
        safe = System.Text.RegularExpressions.Regex.Replace(safe, @"(?i)\b(password|token|secret|authorization|api[-_ ]?key)\s*[:=]\s*\S+", "$1=[凭据已隐藏]");
        return safe;
    }
}
