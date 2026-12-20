using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ProxyManager.Core;

/// <summary>控制器连接记录中经过校验的入站归属信息；Codex，2026-11-12。</summary>
public sealed record MihomoConnection(string Id, int? InboundPort, string? InboundName);

/// <summary>节点延迟接口的状态摘要；Codex，2026-11-12。</summary>
public sealed record MihomoDelayResult(string Status, string Message, float? Delay);

/// <summary>控制器操作抽象，允许在不启动真实核心时验证编排；Codex，2026-11-12。</summary>
public interface IMihomoClient : IDisposable
{
    /// <summary>通过控制器原子加载配置路径；调用方提供总操作取消预算；Codex，2026-11-12。</summary>
    Task ApplyConfigAsync(string absolutePath, CancellationToken cancellationToken, TimeSpan? requestBudget = null);
    /// <summary>读取命名选择组的当前节点；Codex，2026-11-12。</summary>
    Task<string?> GetSelectionAsync(string groupName, CancellationToken cancellationToken);
    /// <summary>写入命名选择组节点；调用方需单独读回确认；Codex，2026-11-12。</summary>
    Task SetSelectionAsync(string groupName, string node, CancellationToken cancellationToken);
    /// <summary>读取连接 ID 与入站元数据；Codex，2026-11-12。</summary>
    Task<IReadOnlyList<MihomoConnection>> GetConnectionsAsync(CancellationToken cancellationToken);
    /// <summary>按控制器 ID 删除指定连接；Codex，2026-11-12。</summary>
    Task CloseConnectionAsync(string id, CancellationToken cancellationToken);
    /// <summary>读取主订阅 provider 中已加载节点；Codex，2026-11-12。</summary>
    Task<IReadOnlyList<NodeInfo>> GetNodesAsync(CancellationToken cancellationToken);
    /// <summary>读取指定 provider 中已加载节点；Codex，2026-11-12。</summary>
    Task<IReadOnlyList<NodeInfo>> GetProviderNodesAsync(string providerName, CancellationToken cancellationToken);
    /// <summary>调用节点延迟接口并返回经分类的诊断状态；Codex，2026-11-12。</summary>
    Task<MihomoDelayResult> ProbeNodeAsync(string node, string targetUrl, CancellationToken cancellationToken);
    /// <summary>调用订阅提供器节点健康检查；默认实现兼容现有客户端替身；Codex，2026-11-12。</summary>
    Task<MihomoDelayResult> ProbeProviderNodeAsync(string providerName, string node, string targetUrl, CancellationToken cancellationToken)
    {
        return ProbeNodeAsync(node, targetUrl, cancellationToken);
    }
    /// <summary>读取核心版本；Codex，2026-11-12。</summary>
    Task<string> GetVersionAsync(CancellationToken cancellationToken);
}

/// <summary>对单实例 Mihomo 控制器执行短时、无系统代理的 HTTP 请求；Codex，2026-11-12。</summary>
public sealed class MihomoClient : IMihomoClient, IDisposable
{
    /// <summary>控制器元数据请求默认单次预算；Codex，2026-11-12。</summary>
    private static readonly TimeSpan RequestBudget = TimeSpan.FromSeconds(2);
    /// <summary>节点延迟请求预算覆盖核心八秒目标超时；Codex，2026-11-12。</summary>
    private static readonly TimeSpan DelayRequestBudget = TimeSpan.FromSeconds(10);
    private const int DelayTimeoutMilliseconds = 8000;
    /// <summary>禁用系统代理的本机 HTTP 客户端；Codex，2026-11-12。</summary>
    private readonly HttpClient _httpClient;
    /// <summary>为测试和可取消请求提供一致的计时来源；Codex，2026-11-12。</summary>
    private readonly TimeProvider _timeProvider;

    /// <summary>创建仅访问回环控制器的客户端，测试可注入消息处理器；Codex，2026-11-12。</summary>
    public MihomoClient(string controllerBaseAddress, string? secret = null, HttpMessageHandler? handler = null, TimeProvider? timeProvider = null)
    {
        Uri baseAddress = new(controllerBaseAddress, UriKind.Absolute);
        if (baseAddress.Scheme != Uri.UriSchemeHttp || !baseAddress.IsLoopback || baseAddress.UserInfo.Length > 0)
        {
            throw new ArgumentException("控制器地址必须是无凭据的本机 HTTP 地址", nameof(controllerBaseAddress));
        }

        _timeProvider = timeProvider ?? TimeProvider.System;
        HttpMessageHandler actualHandler = handler ?? new SocketsHttpHandler { UseProxy = false, ConnectTimeout = RequestBudget };
        _httpClient = new HttpClient(actualHandler, true) { BaseAddress = new Uri(baseAddress.ToString().TrimEnd('/') + "/"), Timeout = Timeout.InfiniteTimeSpan };
        if (!string.IsNullOrEmpty(secret))
        {
            _httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", secret);
        }
    }

    /// <summary>让核心原子加载一个不可变配置文件；Codex，2026-11-12。</summary>
    public async Task ApplyConfigAsync(string absolutePath, CancellationToken cancellationToken, TimeSpan? requestBudget = null)
    {
        if (!Path.IsPathFullyQualified(absolutePath))
        {
            throw new ArgumentException("配置路径必须为绝对路径", nameof(absolutePath));
        }

        using JsonDocument response = await SendJsonAsync(HttpMethod.Put, "configs?force=true", new { path = Path.GetFullPath(absolutePath) }, cancellationToken, requestBudget ?? TimeSpan.FromSeconds(45)).ConfigureAwait(false);
        _ = response.RootElement;
        return;
    }

    /// <summary>读取一个命名选择组当前节点；Codex，2026-11-12。</summary>
    public async Task<string?> GetSelectionAsync(string groupName, CancellationToken cancellationToken)
    {
        ValidateSegment(groupName, nameof(groupName));
        using JsonDocument response = await SendJsonAsync(HttpMethod.Get, "proxies/" + Uri.EscapeDataString(groupName), null, cancellationToken).ConfigureAwait(false);
        if (response.RootElement.TryGetProperty("now", out JsonElement now) && now.ValueKind == JsonValueKind.String)
        {
            return now.GetString();
        }

        return null;
    }

    /// <summary>向一个命名选择组提交节点选择；读回确认由调用方完成；Codex，2026-11-12。</summary>
    public async Task SetSelectionAsync(string groupName, string node, CancellationToken cancellationToken)
    {
        ValidateSegment(groupName, nameof(groupName));
        ValidateSegment(node, nameof(node));
        using JsonDocument response = await SendJsonAsync(HttpMethod.Put, "proxies/" + Uri.EscapeDataString(groupName), new { name = node }, cancellationToken).ConfigureAwait(false);
        _ = response.RootElement;
        return;
    }

    /// <summary>读取控制器公开的连接元数据，不推测缺失的入站归属；Codex，2026-11-12。</summary>
    public async Task<IReadOnlyList<MihomoConnection>> GetConnectionsAsync(CancellationToken cancellationToken)
    {
        using JsonDocument response = await SendJsonAsync(HttpMethod.Get, "connections", null, cancellationToken).ConfigureAwait(false);
        if (!response.RootElement.TryGetProperty("connections", out JsonElement connections) || connections.ValueKind == JsonValueKind.Null)
        {
            return [];
        }

        if (connections.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidDataException("控制器连接列表格式无效");
        }

        List<MihomoConnection> result = [];
        foreach (JsonElement connection in connections.EnumerateArray())
        {
            if (connection.ValueKind != JsonValueKind.Object || !connection.TryGetProperty("id", out JsonElement idElement) || idElement.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(idElement.GetString()))
            {
                continue;
            }

            int? inboundPort = null;
            string? inboundName = null;
            if (connection.TryGetProperty("metadata", out JsonElement metadata) && metadata.ValueKind == JsonValueKind.Object)
            {
                if (metadata.TryGetProperty("inboundPort", out JsonElement portElement) && TryReadPort(portElement, out int port))
                {
                    inboundPort = port;
                }

                if (metadata.TryGetProperty("inboundName", out JsonElement nameElement) && nameElement.ValueKind == JsonValueKind.String)
                {
                    inboundName = nameElement.GetString();
                }
            }

            result.Add(new MihomoConnection(idElement.GetString()!, inboundPort, inboundName));
        }

        return result;
    }

    /// <summary>关闭控制器明确指定的一条连接；Codex，2026-11-12。</summary>
    public async Task CloseConnectionAsync(string id, CancellationToken cancellationToken)
    {
        ValidateSegment(id, nameof(id));
        using JsonDocument response = await SendJsonAsync(HttpMethod.Delete, "connections/" + Uri.EscapeDataString(id), null, cancellationToken).ConfigureAwait(false);
        _ = response.RootElement;
        return;
    }

    /// <summary>从主订阅代理提供器读取已加载节点；不触发订阅下载或延迟探测；Codex，2026-11-12。</summary>
    public async Task<IReadOnlyList<NodeInfo>> GetNodesAsync(CancellationToken cancellationToken)
    {
        return await GetProviderNodesAsync("subscription", cancellationToken).ConfigureAwait(false);
    }

    /// <summary>按提供器名读取控制器已加载节点，不进行外网下载；Codex，2026-11-12。</summary>
    public async Task<IReadOnlyList<NodeInfo>> GetProviderNodesAsync(string providerName, CancellationToken cancellationToken)
    {
        ValidateSegment(providerName, nameof(providerName));
        using JsonDocument response = await SendJsonAsync(HttpMethod.Get, "providers/proxies/" + Uri.EscapeDataString(providerName), null, cancellationToken).ConfigureAwait(false);
        if (!response.RootElement.TryGetProperty("proxies", out JsonElement proxies) || proxies.ValueKind == JsonValueKind.Null)
        {
            return [];
        }

        if (proxies.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidDataException("订阅提供器节点列表格式无效");
        }

        List<NodeInfo> nodes = [];
        foreach (JsonElement proxy in proxies.EnumerateArray())
        {
            if (proxy.TryGetProperty("name", out JsonElement name) && name.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(name.GetString()))
            {
                string type = proxy.TryGetProperty("type", out JsonElement typeElement) && typeElement.ValueKind == JsonValueKind.String ? typeElement.GetString() ?? "未知" : "未知";
                nodes.Add(new NodeInfo(name.GetString()!, type));
            }
        }

        return nodes;
    }

    /// <summary>调用 Mihomo 延迟端点；Codex，2026-11-12。</summary>
    public async Task<MihomoDelayResult> ProbeNodeAsync(string node, string targetUrl, CancellationToken cancellationToken)
    {
        ValidateSegment(node, nameof(node));
        string route = "proxies/" + Uri.EscapeDataString(node) + "/delay?timeout=" + DelayTimeoutMilliseconds.ToString(CultureInfo.InvariantCulture) + "&url=" + EncodeTargetUrl(targetUrl);
        return await ProbeDelayRouteAsync(route, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>通过 provider healthcheck 探测订阅节点；Codex，2026-11-12。</summary>
    public async Task<MihomoDelayResult> ProbeProviderNodeAsync(string providerName, string node, string targetUrl, CancellationToken cancellationToken)
    {
        ValidateSegment(providerName, nameof(providerName));
        ValidateSegment(node, nameof(node));
        string route = "providers/proxies/" + Uri.EscapeDataString(providerName) + "/" + Uri.EscapeDataString(node) + "/healthcheck?timeout=" + DelayTimeoutMilliseconds.ToString(CultureInfo.InvariantCulture) + "&url=" + EncodeTargetUrl(targetUrl);
        return await ProbeDelayRouteAsync(route, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>对 delay 与 provider healthcheck 应用相同错误分类；Codex，2026-11-12。</summary>
    private async Task<MihomoDelayResult> ProbeDelayRouteAsync(string route, CancellationToken cancellationToken)
    {
        try
        {
            using JsonDocument response = await SendJsonAsync(HttpMethod.Get, route, null, cancellationToken, DelayRequestBudget).ConfigureAwait(false);
            if (response.RootElement.TryGetProperty("delay", out JsonElement delayElement) && TryReadFloat(delayElement, out float delay))
            {
                return new MihomoDelayResult("reachable", "目标端点在探测超时内响应", delay);
            }

            return new MihomoDelayResult("server_error", "探测响应缺少有效延迟", null);
        }
        catch (MihomoHttpException exception)
        {
            string status = exception.Category switch
            {
                "not_found" => "node_not_found",
                "auth_error" => "controller_error",
                "geo_error" => "geo_error",
                "server_error" => "server_error",
                _ => "endpoint_error"
            };
            string detail = exception.SafeDetail.Length == 0 ? "" : ": " + exception.SafeDetail;
            return new MihomoDelayResult(status, "控制器探测请求返回 HTTP " + exception.StatusCode.ToString(CultureInfo.InvariantCulture) + detail, null);
        }
        catch (TimeoutException)
        {
            return new MihomoDelayResult("timeout", "节点探测超过 8 秒目标预算", null);
        }
        catch (IOException)
        {
            return new MihomoDelayResult("controller_error", "无法连接本机 Mihomo 控制器", null);
        }
    }

    /// <summary>验证并编码延迟探测目标；Codex，2026-11-12。</summary>
    private static string EncodeTargetUrl(string targetUrl)
    {
        if (!Uri.TryCreate(targetUrl, UriKind.Absolute, out Uri? target) || target.Scheme is not ("http" or "https"))
        {
            throw new ArgumentException("探测目标必须是 HTTP 或 HTTPS 绝对地址", nameof(targetUrl));
        }

        return Uri.EscapeDataString(target.ToString());
    }

    /// <summary>读取核心版本号供连接报告使用；Codex，2026-11-12。</summary>
    public async Task<string> GetVersionAsync(CancellationToken cancellationToken)
    {
        using JsonDocument response = await SendJsonAsync(HttpMethod.Get, "version", null, cancellationToken).ConfigureAwait(false);
        return response.RootElement.TryGetProperty("version", out JsonElement version) && version.ValueKind == JsonValueKind.String ? version.GetString() ?? "未知" : "未知";
    }

    /// <summary>只在入站端口与入站名称同时精确匹配时返回连接 ID；Codex，2026-11-12。</summary>
    public static bool TryGetOwnedConnectionId(JsonElement connection, PortBinding binding, out string? id)
    {
        id = null;
        if (connection.ValueKind != JsonValueKind.Object || binding.PreviewPort <= 0 || !connection.TryGetProperty("id", out JsonElement idElement) || idElement.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(idElement.GetString()))
        {
            return false;
        }

        if (!connection.TryGetProperty("metadata", out JsonElement metadata) || metadata.ValueKind != JsonValueKind.Object ||
            !metadata.TryGetProperty("inboundPort", out JsonElement portElement) || !TryReadPort(portElement, out int port) ||
            !metadata.TryGetProperty("inboundName", out JsonElement nameElement) || nameElement.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        if (port != binding.PreviewPort || !string.Equals(nameElement.GetString(), binding.InboundName, StringComparison.Ordinal))
        {
            return false;
        }

        id = idElement.GetString();
        return true;
    }

    /// <summary>对已解析连接应用同一组双重归属条件；Codex，2026-11-12。</summary>
    public static bool IsOwnedConnection(MihomoConnection connection, PortBinding binding)
    {
        return !string.IsNullOrWhiteSpace(connection.Id) && connection.InboundPort == binding.PreviewPort && connection.InboundName is not null && string.Equals(connection.InboundName, binding.InboundName, StringComparison.Ordinal);
    }

    /// <summary>释放 HTTP 处理器；Codex，2026-11-12。</summary>
    public void Dispose()
    {
        _httpClient.Dispose();
        return;
    }

    /// <summary>发送限时 JSON 请求并把 URL、响应正文和控制凭据留在异常边界内；Codex，2026-11-12。</summary>
    private async Task<JsonDocument> SendJsonAsync(HttpMethod method, string route, object? body, CancellationToken cancellationToken, TimeSpan? requestBudget = null)
    {
        using CancellationTokenSource budget = new(requestBudget ?? RequestBudget, _timeProvider);
        using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, budget.Token);
        using HttpRequestMessage request = new(method, route);
        if (body is not null)
        {
            request.Content = new StringContent(JsonSerializer.Serialize(body, JsonDefaults.Options), Encoding.UTF8, "application/json");
        }

        try
        {
            using HttpResponseMessage response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token).ConfigureAwait(false);
            string responseBody = await response.Content.ReadAsStringAsync(linked.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                throw new MihomoHttpException((int)response.StatusCode, responseBody);
            }

            if (string.IsNullOrWhiteSpace(responseBody))
            {
                return JsonDocument.Parse("{}");
            }

            try
            {
                return JsonDocument.Parse(responseBody);
            }
            catch (JsonException exception)
            {
                throw new InvalidDataException("控制器返回了无效 JSON", exception);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("控制器请求超过 2 秒预算");
        }
        catch (HttpRequestException)
        {
            throw new IOException("无法连接本机 Mihomo 控制器");
        }
    }

    private static void ValidateSegment(string value, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Contains('\r') || value.Contains('\n'))
        {
            throw new ArgumentException("控制器资源名称无效", parameterName);
        }

        return;
    }

    private static bool TryReadPort(JsonElement element, out int port)
    {
        if (element.ValueKind == JsonValueKind.Number && element.TryGetInt32(out port))
        {
            return port > 0;
        }

        if (element.ValueKind == JsonValueKind.String && int.TryParse(element.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out port))
        {
            return port > 0;
        }

        port = 0;
        return false;
    }

    private static bool TryReadFloat(JsonElement element, out float value)
    {
        if (element.ValueKind == JsonValueKind.Number && element.TryGetSingle(out value))
        {
            return value >= 0;
        }

        value = 0;
        return false;
    }

    private sealed class MihomoHttpException : Exception
    {
        private static readonly Regex SecretRedactor = new("(?i)([\\\"']?(?:token|authorization|password|secret|api[_-]?key)[\\\"']?\\s*[:=]\\s*[\\\"']?)[^\\s,;\\\"'}]+", RegexOptions.Compiled | RegexOptions.CultureInvariant);
        private static readonly Regex UrlRedactor = new("(?i)https?://[^\\s\\\"'<>]+", RegexOptions.Compiled | RegexOptions.CultureInvariant);

        public MihomoHttpException(int statusCode, string body) : base("Mihomo 控制器返回 HTTP 错误")
        {
            StatusCode = statusCode;
            Category = Classify(statusCode, body);
            SafeDetail = SafeBody(body);
            return;
        }

        public int StatusCode { get; }
        public string Category { get; }
        public string SafeDetail { get; }

        /// <summary>压平错误正文并删除凭据或 URL，保留短诊断原文；Codex，2026-11-12。</summary>
        private static string SafeBody(string body)
        {
            string line = body.Replace('\r', ' ').Replace('\n', ' ');
            string sanitized = UrlRedactor.Replace(SecretRedactor.Replace(line, "$1[REDACTED]"), "[URL]").Trim();
            return sanitized.Length <= 200 ? sanitized : sanitized[..200];
        }

        /// <summary>只从状态和有限错误标记提取诊断类别，不保留远端原文；Codex，2026-11-12。</summary>
        private static string Classify(int statusCode, string body)
        {
            bool geo = body.Contains("LOCATION_NOT_ELIGIBLE", StringComparison.OrdinalIgnoreCase) || body.Contains("region", StringComparison.OrdinalIgnoreCase) || body.Contains("location", StringComparison.OrdinalIgnoreCase);
            if (geo)
            {
                return "geo_error";
            }

            if (statusCode == 404)
            {
                return "not_found";
            }

            if (statusCode == 401 || statusCode == 403 || body.Contains("status code: 401", StringComparison.OrdinalIgnoreCase) || body.Contains("status code: 403", StringComparison.OrdinalIgnoreCase))
            {
                return "auth_error";
            }

            if (statusCode >= 500 || Regex.IsMatch(body, "(?i)status(?:\\s+code)?[\\s:=\\\"']+5\\d\\d"))
            {
                return "server_error";
            }

            return "network_error";
        }
    }
}
