using System.Globalization;
using System.Text;
using System.Text.Json;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace ProxyManager.Core;

/// <summary>把受限落地节点 URI 或单节点 YAML 转为 Mihomo 代理映射；Codex，2026-11-12。</summary>
public static class LandingNodeParser
{
    /// <summary>解析单个自定义节点并强制覆盖名称与前置拨号组；Codex，2026-11-12。</summary>
    public static Dictionary<string, object?> Parse(string spec, string name, string dialerProxy)
    {
        if (string.IsNullOrWhiteSpace(spec))
        {
            throw new InvalidDataException("落地节点配置不能为空");
        }

        string text = spec.Trim();
        Dictionary<string, object?> proxy;
        if (LooksLikeYaml(text))
        {
            proxy = ParseYamlNode(text);
        }
        else if (text.StartsWith("vmess://", StringComparison.OrdinalIgnoreCase))
        {
            proxy = ParseVmess(text, name);
        }
        else if (text.Contains("://", StringComparison.Ordinal))
        {
            proxy = ParseUriNode(text, name);
        }
        else
        {
            proxy = ParseHostPortCredentials(text, name);
        }

        string type = GetString(proxy, "type").ToLowerInvariant();
        if (type is "direct" or "reject" or "block" or "pass" || string.IsNullOrWhiteSpace(type))
        {
            throw new InvalidDataException("落地节点不能是 direct 或 reject");
        }

        string selectedName = !string.IsNullOrWhiteSpace(name) ? name.Trim() : GetString(proxy, "name");
        if (string.IsNullOrWhiteSpace(selectedName))
        {
            throw new InvalidDataException("落地节点名称不能为空");
        }

        proxy["name"] = selectedName;
        if (!string.IsNullOrWhiteSpace(dialerProxy))
        {
            proxy["dialer-proxy"] = dialerProxy;
        }
        else
        {
            proxy.Remove("dialer-proxy");
        }

        return proxy;
    }

    /// <summary>判断输入是否为明显的多行或映射 YAML；Codex，2026-11-12。</summary>
    private static bool LooksLikeYaml(string text)
    {
        return text.StartsWith("---", StringComparison.Ordinal) || text.Contains('\n') || text.StartsWith('{') || text.StartsWith("proxies:", StringComparison.Ordinal);
    }

    /// <summary>解析只含一个代理对象的 YAML 文档；Codex，2026-11-12。</summary>
    private static Dictionary<string, object?> ParseYamlNode(string text)
    {
        YamlStream stream = new();
        using StringReader reader = new(text);
        stream.Load(reader);
        if (stream.Documents.Count != 1)
        {
            throw new InvalidDataException("落地 YAML 必须且只能包含一个文档");
        }

        object? root = ConvertYamlNode(stream.Documents[0].RootNode, 0);
        Dictionary<string, object?>? proxy = root as Dictionary<string, object?>;
        if (root is List<object?> list && list.Count == 1)
        {
            proxy = list[0] as Dictionary<string, object?>;
        }

        if (proxy is not null && proxy.TryGetValue("proxies", out object? proxyList) && proxyList is List<object?> proxies && proxies.Count == 1)
        {
            proxy = proxies[0] as Dictionary<string, object?>;
        }

        if (proxy is null || !proxy.ContainsKey("type"))
        {
            throw new InvalidDataException("落地 YAML 必须是单个 Mihomo 代理节点");
        }

        ValidateNodeFields(proxy);
        return proxy;
    }

    /// <summary>将 YAML 标量、列表和映射转换为安全的 CLR 数据；Codex，2026-11-12。</summary>
    private static object? ConvertYamlNode(YamlNode node, int depth, string? fieldName = null)
    {
        if (depth > 32)
        {
            throw new InvalidDataException("落地 YAML 嵌套过深");
        }

        if (node is YamlScalarNode scalar)
        {
            return ConvertYamlScalar(scalar, fieldName);
        }

        if (node is YamlSequenceNode sequence)
        {
            return sequence.Children.Select(child => ConvertYamlNode(child, depth + 1, fieldName)).ToList();
        }

        if (node is YamlMappingNode mapping)
        {
            Dictionary<string, object?> result = new(StringComparer.Ordinal);
            foreach (KeyValuePair<YamlNode, YamlNode> item in mapping.Children)
            {
                if (item.Key is not YamlScalarNode keyNode || string.IsNullOrWhiteSpace(keyNode.Value))
                {
                    throw new InvalidDataException("落地 YAML 节点键无效");
                }

                string key = keyNode.Value;
                if (!result.TryAdd(key, ConvertYamlNode(item.Value, depth + 1, key)))
                {
                    throw new InvalidDataException("落地 YAML 节点键重复");
                }
            }

            return result;
        }

        throw new InvalidDataException("落地 YAML 节点类型无效");
    }

    /// <summary>按布尔、整数、Float32 和字符串顺序解析 YAML 标量；Codex，2026-11-12。</summary>
    private static object ConvertYamlScalar(YamlScalarNode scalar, string? fieldName)
    {
        string value = scalar.Value ?? "";
        string tag = scalar.Tag.ToString();
        if (scalar.Style != ScalarStyle.Plain || tag.EndsWith(":str", StringComparison.Ordinal) || tag == "!!str")
        {
            return value;
        }

        if ((fieldName is "port" or "alterId" or "server-port") && int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int integer))
        {
            return integer;
        }

        if ((fieldName is "tls" or "udp" or "skip-cert-verify" or "tfo" or "mptcp") && bool.TryParse(value, out bool boolean))
        {
            return boolean;
        }

        return value;
    }

    /// <summary>解析已编码 JSON 的 VMess URI；Codex，2026-11-12。</summary>
    private static Dictionary<string, object?> ParseVmess(string spec, string requestedName)
    {
        string encoded = spec["vmess://".Length..].Split('#', 2)[0];
        using JsonDocument document = JsonDocument.Parse(DecodeBase64(encoded));
        JsonElement root = document.RootElement;
        string host = JsonString(root, "add");
        int port = JsonPort(root, "port");
        string uuid = JsonString(root, "id");
        if (string.IsNullOrWhiteSpace(host) || string.IsNullOrWhiteSpace(uuid))
        {
            throw new InvalidDataException("VMess 节点字段不完整");
        }

        Dictionary<string, object?> proxy = NewProxy(ChooseName(requestedName, JsonString(root, "ps"), host), "vmess", host, port);
        proxy["uuid"] = uuid;
        proxy["alterId"] = JsonInt(root, "aid", 0);
        proxy["cipher"] = JsonString(root, "scy", "auto");
        string network = JsonString(root, "net", "tcp");
        AddNetworkOptions(proxy, network, JsonString(root, "path"), JsonString(root, "host"));
        if (JsonString(root, "tls").Equals("tls", StringComparison.OrdinalIgnoreCase))
        {
            proxy["tls"] = true;
            CopyIfNotEmpty(proxy, "servername", JsonString(root, "sni"));
        }

        return proxy;
    }

    /// <summary>解析 HTTP、SOCKS、Shadowsocks、VLESS、Trojan 及 Hysteria2 URI；Codex，2026-11-14。</summary>
    private static Dictionary<string, object?> ParseUriNode(string spec, string requestedName)
    {
        if (!Uri.TryCreate(spec, UriKind.Absolute, out Uri? uri))
        {
            throw new InvalidDataException("落地节点 URI 格式无效");
        }

        string scheme = uri.Scheme.ToLowerInvariant();
        Dictionary<string, object?> proxy;
        if (scheme is "http" or "https" or "socks" or "socks5")
        {
            proxy = ParseHttpOrSocks(uri, requestedName, scheme);
        }
        else if (scheme == "ss")
        {
            proxy = ParseShadowsocks(uri, spec, requestedName);
        }
        else if (scheme is "vless" or "trojan" or "hy2" or "hysteria2")
        {
            proxy = ParseAuthenticatedUri(uri, requestedName, scheme);
        }
        else
        {
            throw new InvalidDataException("落地节点 URI 协议不受支持");
        }

        ValidateNodeFields(proxy);
        return proxy;
    }

    /// <summary>把 HTTP、HTTPS 和 SOCKS 地址转换为标准节点字段；SOCKS 默认启用 UDP；Codex，2026-11-14。</summary>
    private static Dictionary<string, object?> ParseHttpOrSocks(Uri uri, string requestedName, string scheme)
    {
        int port = GetUriPort(uri);
        string type = scheme is "socks" or "socks5" ? "socks5" : "http";
        Dictionary<string, object?> proxy = NewProxy(ChooseName(requestedName, GetFragment(uri), uri.Host), type, uri.IdnHost, port);
        AddUserPassword(proxy, uri.UserInfo);
        if (type == "socks5") { proxy["udp"] = true; }
        if (scheme == "https")
        {
            proxy["tls"] = true;
            CopyIfNotEmpty(proxy, "servername", QueryValues(uri).GetValueOrDefault("sni", ""));
        }

        return proxy;
    }

    /// <summary>把 Shadowsocks URI 的方法、密码和服务器拆分成 Mihomo 字段；Codex，2026-11-12。</summary>
    private static Dictionary<string, object?> ParseShadowsocks(Uri uri, string spec, string requestedName)
    {
        Uri resolvedUri = uri;
        if (uri.Port < 1)
        {
            string body = spec["ss://".Length..].Split('#', 2)[0];
            string decoded = TryDecodeBase64(body) ?? "";
            if (decoded.Contains('@', StringComparison.Ordinal) && Uri.TryCreate("ss://" + decoded, UriKind.Absolute, out Uri? decodedUri))
            {
                resolvedUri = decodedUri;
            }
        }

        int port = GetUriPort(resolvedUri);
        string userInfo = Uri.UnescapeDataString(resolvedUri.UserInfo);
        string credentials = TryDecodeBase64(userInfo) ?? userInfo;
        int separator = credentials.IndexOf(':');
        if (separator <= 0 || separator == credentials.Length - 1)
        {
            throw new InvalidDataException("Shadowsocks URI 缺少加密方法或密码");
        }

        string cipher = credentials[..separator];
        string password = credentials[(separator + 1)..];
        Dictionary<string, object?> proxy = NewProxy(ChooseName(requestedName, GetFragment(resolvedUri), resolvedUri.Host), "ss", resolvedUri.IdnHost, port);
        proxy["cipher"] = cipher;
        proxy["password"] = password;
        return proxy;
    }

    /// <summary>解析 VLESS、Trojan 和 Hysteria2 的凭据、TLS 与传输参数；Codex，2026-11-12。</summary>
    private static Dictionary<string, object?> ParseAuthenticatedUri(Uri uri, string requestedName, string scheme)
    {
        int port = GetUriPort(uri);
        Dictionary<string, string> query = QueryValues(uri);
        string type = scheme is "hy2" or "hysteria2" ? "hysteria2" : scheme;
        Dictionary<string, object?> proxy = NewProxy(ChooseName(requestedName, GetFragment(uri), uri.Host), type, uri.IdnHost, port);
        string credential = Uri.UnescapeDataString(uri.UserInfo);
        if (type == "trojan" || type == "hysteria2")
        {
            if (string.IsNullOrWhiteSpace(credential))
            {
                throw new InvalidDataException("落地 URI 缺少密码");
            }

            proxy["password"] = credential;
        }
        else
        {
            if (string.IsNullOrWhiteSpace(credential))
            {
                throw new InvalidDataException("VLESS URI 缺少 UUID");
            }

            proxy["uuid"] = credential;
            CopyIfNotEmpty(proxy, "flow", query.GetValueOrDefault("flow", ""));
        }

        string security = query.GetValueOrDefault("security", type == "trojan" ? "tls" : "");
        if (type == "trojan" || security.Equals("tls", StringComparison.OrdinalIgnoreCase) || security.Equals("reality", StringComparison.OrdinalIgnoreCase))
        {
            proxy["tls"] = true;
            CopyIfNotEmpty(proxy, "servername", query.GetValueOrDefault("sni", query.GetValueOrDefault("servername", "")));
            CopyIfNotEmpty(proxy, "client-fingerprint", query.GetValueOrDefault("fp", ""));
            string insecure = query.GetValueOrDefault("insecure", "");
            if (insecure is "1" or "true")
            {
                proxy["skip-cert-verify"] = true;
            }
        }

        if (security.Equals("reality", StringComparison.OrdinalIgnoreCase))
        {
            Dictionary<string, object?> reality = new(StringComparer.Ordinal);
            CopyIfNotEmpty(reality, "public-key", query.GetValueOrDefault("pbk", ""));
            CopyIfNotEmpty(reality, "short-id", query.GetValueOrDefault("sid", ""));
            if (reality.Count > 0)
            {
                proxy["reality-opts"] = reality;
            }
        }

        if (type == "hysteria2")
        {
            CopyIfNotEmpty(proxy, "obfs", query.GetValueOrDefault("obfs", ""));
            CopyIfNotEmpty(proxy, "obfs-password", query.GetValueOrDefault("obfs-password", ""));
        }

        AddNetworkOptions(proxy, query.GetValueOrDefault("type", "tcp"), query.GetValueOrDefault("path", ""), query.GetValueOrDefault("host", ""));
        return proxy;
    }

    /// <summary>解析 host:port 或带可选凭据的简写；密码支持后续冒号；Codex，2026-11-14。</summary>
    private static Dictionary<string, object?> ParseHostPortCredentials(string text, string requestedName)
    {
        string host;
        string remainder;
        if (text.StartsWith("[", StringComparison.Ordinal))
        {
            int close = text.IndexOf(']');
            if (close <= 1 || close + 1 >= text.Length || text[close + 1] != ':')
            {
                throw new InvalidDataException("IPv6 落地节点格式无效");
            }

            host = text[1..close];
            remainder = text[(close + 2)..];
        }
        else
        {
            int first = text.IndexOf(':');
            if (first <= 0)
            {
                throw new InvalidDataException("落地节点必须是 URI、YAML 或 host:port:user:pass");
            }

            host = text[..first];
            remainder = text[(first + 1)..];
        }

        string[] pieces = remainder.Split(':', 3);
        if (pieces.Length is not (1 or 3) || !int.TryParse(pieces[0], NumberStyles.None, CultureInfo.InvariantCulture, out int port) || port is < 1 or > 65535)
        {
            throw new InvalidDataException("落地节点端口、用户名或密码无效");
        }

        Dictionary<string, object?> proxy = NewProxy(ChooseName(requestedName, "", host), "socks5", host, port);
        proxy["udp"] = true;
        if (pieces.Length == 3)
        {
            CopyIfNotEmpty(proxy, "username", pieces[1]);
            CopyIfNotEmpty(proxy, "password", pieces[2]);
        }

        return proxy;
    }

    /// <summary>验证 YAML 代理节点类型、服务器和整数端口；Codex，2026-11-12。</summary>
    private static void ValidateNodeFields(Dictionary<string, object?> proxy)
    {
        string type = GetString(proxy, "type").ToLowerInvariant();
        if (type is not ("http" or "socks5" or "ss" or "vmess" or "vless" or "trojan" or "hysteria2" or "hy2"))
        {
            throw new InvalidDataException("落地 YAML 节点协议不受支持");
        }

        if (type == "hy2")
        {
            proxy["type"] = "hysteria2";
            type = "hysteria2";
        }

        string server = GetString(proxy, "server");
        object? portValue = proxy.GetValueOrDefault("port");
        int port = portValue is int integer ? integer : portValue is long large && large is >= 1 and <= 65535
            ? (int)large
            : portValue is string textPort && int.TryParse(textPort, NumberStyles.None, CultureInfo.InvariantCulture, out int parsedPort)
                ? parsedPort
                : 0;
        if (string.IsNullOrWhiteSpace(server) || port is < 1 or > 65535)
        {
            throw new InvalidDataException("落地 YAML 节点缺少有效服务器或端口");
        }

        proxy["port"] = port;
        return;
    }

    /// <summary>创建标准代理对象并统一字段类型；Codex，2026-11-12。</summary>
    private static Dictionary<string, object?> NewProxy(string name, string type, string server, int port)
    {
        return new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["name"] = name,
            ["type"] = type,
            ["server"] = server,
            ["port"] = port
        };
    }

    /// <summary>解析 HTTP 或 SOCKS 用户密码；Codex，2026-11-12。</summary>
    private static void AddUserPassword(Dictionary<string, object?> proxy, string userInfo)
    {
        if (string.IsNullOrWhiteSpace(userInfo))
        {
            return;
        }

        string decoded = Uri.UnescapeDataString(userInfo);
        int separator = decoded.IndexOf(':');
        if (separator < 0)
        {
            proxy["username"] = decoded;
            return;
        }

        proxy["username"] = decoded[..separator];
        proxy["password"] = decoded[(separator + 1)..];
        return;
    }

    /// <summary>添加 WebSocket 或 gRPC 的常用传输选项；Codex，2026-11-12。</summary>
    private static void AddNetworkOptions(Dictionary<string, object?> proxy, string network, string path, string host)
    {
        string normalized = network.ToLowerInvariant();
        if (normalized is "ws" or "websocket")
        {
            Dictionary<string, object?> options = new(StringComparer.Ordinal) { ["path"] = path };
            if (!string.IsNullOrWhiteSpace(host))
            {
                options["headers"] = new Dictionary<string, object?> { ["Host"] = host };
            }

            proxy["network"] = "ws";
            proxy["ws-opts"] = options;
            return;
        }

        if (normalized == "grpc")
        {
            proxy["network"] = "grpc";
            proxy["grpc-opts"] = new Dictionary<string, object?> { ["grpc-service-name"] = path.TrimStart('/') };
            return;
        }

        if (!string.IsNullOrWhiteSpace(normalized) && normalized != "tcp")
        {
            proxy["network"] = normalized;
        }

        return;
    }

    /// <summary>把 URI 查询部分拆为小写键和值；Codex，2026-11-12。</summary>
    private static Dictionary<string, string> QueryValues(Uri uri)
    {
        Dictionary<string, string> values = new(StringComparer.OrdinalIgnoreCase);
        string query = uri.Query.TrimStart('?');
        foreach (string segment in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            string[] pair = segment.Split('=', 2);
            string key = Uri.UnescapeDataString(pair[0].Replace('+', ' '));
            string value = pair.Length == 2 ? Uri.UnescapeDataString(pair[1].Replace('+', ' ')) : "";
            values[key] = value;
        }

        return values;
    }

    /// <summary>获取协议片段名称；Codex，2026-11-12。</summary>
    private static string GetFragment(Uri uri)
    {
        return string.IsNullOrWhiteSpace(uri.Fragment) ? "" : Uri.UnescapeDataString(uri.Fragment.TrimStart('#'));
    }

    /// <summary>取优先名称、URI 片段或服务器名作为节点名；Codex，2026-11-12。</summary>
    private static string ChooseName(string requestedName, string fragment, string fallback)
    {
        if (!string.IsNullOrWhiteSpace(requestedName))
        {
            return requestedName.Trim();
        }

        if (!string.IsNullOrWhiteSpace(fragment))
        {
            return fragment;
        }

        return fallback;
    }

    /// <summary>从 URI 读取且校验端口；Codex，2026-11-12。</summary>
    private static int GetUriPort(Uri uri)
    {
        if (uri.Port is < 1 or > 65535)
        {
            throw new InvalidDataException("落地 URI 缺少有效端口");
        }

        return uri.Port;
    }

    /// <summary>解码 base64 或 base64url 文本；Codex，2026-11-12。</summary>
    private static string DecodeBase64(string value)
    {
        return TryDecodeBase64(value) ?? throw new InvalidDataException("落地节点 base64 编码无效");
    }

    /// <summary>尝试解码 base64 而不泄露原始凭据；Codex，2026-11-12。</summary>
    private static string? TryDecodeBase64(string value)
    {
        try
        {
            string normalized = value.Replace('-', '+').Replace('_', '/');
            normalized += new string('=', (4 - normalized.Length % 4) % 4);
            return Encoding.UTF8.GetString(Convert.FromBase64String(normalized));
        }
        catch (FormatException)
        {
            return null;
        }
    }

    /// <summary>复制非空字段到节点映射；Codex，2026-11-12。</summary>
    private static void CopyIfNotEmpty(Dictionary<string, object?> target, string key, string value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            target[key] = value;
        }

        return;
    }

    /// <summary>读取节点映射中的字符串字段；Codex，2026-11-12。</summary>
    private static string GetString(Dictionary<string, object?> value, string key)
    {
        return value.TryGetValue(key, out object? found) ? found?.ToString() ?? "" : "";
    }

    /// <summary>读取 VMess JSON 中的字符串字段；Codex，2026-11-12。</summary>
    private static string JsonString(JsonElement root, string name, string fallback = "")
    {
        if (root.TryGetProperty(name, out JsonElement value))
        {
            if (value.ValueKind == JsonValueKind.String)
            {
                return value.GetString() ?? fallback;
            }

            if (value.ValueKind is JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False)
            {
                return value.ToString();
            }
        }

        return fallback;
    }

    /// <summary>读取并校验 VMess JSON 端口；Codex，2026-11-12。</summary>
    private static int JsonPort(JsonElement root, string name)
    {
        int port = JsonInt(root, name, 0);
        if (port is < 1 or > 65535)
        {
            throw new InvalidDataException("VMess 节点端口无效");
        }

        return port;
    }

    /// <summary>读取 VMess JSON 整数字段；Codex，2026-11-12。</summary>
    private static int JsonInt(JsonElement root, string name, int fallback)
    {
        if (root.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int result))
        {
            return result;
        }

        if (root.TryGetProperty(name, out value) && value.ValueKind == JsonValueKind.String && int.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out result))
        {
            return result;
        }

        return fallback;
    }
}
