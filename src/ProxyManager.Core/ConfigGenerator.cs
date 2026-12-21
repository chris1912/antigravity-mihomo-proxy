using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using YamlDotNet.RepresentationModel;
using YamlDotNet.Serialization;

namespace ProxyManager.Core;

/// <summary>为实例生成不可变 Mihomo 配置及同代订阅文件；Codex，2026-11-12。</summary>
public static class ConfigGenerator
{
    private const string MainProviderName = "subscription";

    /// <summary>生成包含回环混合监听、独立选择组和链路配置的绝对配置路径；Codex，2026-11-12。</summary>
    public static string Generate(InstanceProfile instance, string dataDir, string secret, IReadOnlyDictionary<string, SubscriptionSnapshot> snapshots)
    {
        ArgumentNullException.ThrowIfNull(instance);
        ArgumentNullException.ThrowIfNull(snapshots);
        if (string.IsNullOrWhiteSpace(dataDir) || string.IsNullOrWhiteSpace(secret))
        {
            throw new ArgumentException("数据目录和控制密钥不能为空");
        }

        string instanceDirectory = Path.GetFullPath(dataDir);
        string generationDirectory = Path.Combine(instanceDirectory, "generations", Guid.NewGuid().ToString("N"));
        string providerDirectory = Path.Combine(generationDirectory, "providers");
        Directory.CreateDirectory(providerDirectory);

        Dictionary<string, object?> root = BuildRoot(instance, providerDirectory, secret, snapshots, copyProviderFiles: true, out Dictionary<string, string> providerSources);

        ISerializer serializer = new SerializerBuilder().Build();
        string yaml = serializer.Serialize(root);
        string configPath = Path.Combine(generationDirectory, "mihomo.yaml");
        File.WriteAllText(configPath, yaml, new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(generationDirectory, "sources.json"), JsonSerializer.Serialize(providerSources), new UTF8Encoding(false));
        return Path.GetFullPath(configPath);
    }

    /// <summary>按已应用配置文件结构与非涉密源标识核对当前设置，不计算订阅文件哈希；Codex，2026-11-13。</summary>
    internal static bool MatchesAppliedConfig(InstanceProfile instance, string secret)
    {
        ArgumentNullException.ThrowIfNull(instance);
        if (string.IsNullOrWhiteSpace(secret) ||
            string.IsNullOrWhiteSpace(instance.AppliedConfigPath) ||
            !File.Exists(instance.AppliedConfigPath) ||
            !instance.ActiveBindings.Any())
        {
            return false;
        }

        string fullConfigPath = Path.GetFullPath(instance.AppliedConfigPath);
        string? generationDirectory = Path.GetDirectoryName(fullConfigPath);
        if (string.IsNullOrWhiteSpace(generationDirectory))
        {
            return false;
        }

        string providerDirectory = Path.Combine(generationDirectory, "providers");
        Dictionary<string, object?> expectedRoot;
        Dictionary<string, string> expectedSources;
        try
        {
            expectedRoot = BuildRoot(instance, providerDirectory, secret, snapshots: null, copyProviderFiles: false, out expectedSources);
        }
        catch (Exception)
        {
            return false;
        }

        foreach (string providerName in expectedSources.Keys)
        {
            if (!File.Exists(Path.Combine(providerDirectory, providerName + ".yaml")))
            {
                return false;
            }
        }

        string sourcesPath = Path.Combine(generationDirectory, "sources.json");
        if (File.Exists(sourcesPath))
        {
            try
            {
                Dictionary<string, string>? actualSources = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(sourcesPath, Encoding.UTF8));
                if (actualSources is null || actualSources.Count != expectedSources.Count)
                {
                    return false;
                }

                foreach ((string providerName, string expectedUrlKey) in expectedSources)
                {
                    if (!actualSources.TryGetValue(providerName, out string? actualUrlKey) ||
                        !string.Equals(actualUrlKey, expectedUrlKey, StringComparison.OrdinalIgnoreCase))
                    {
                        return false;
                    }
                }
            }
            catch (Exception)
            {
                return false;
            }
        }

        try
        {
            string expectedYaml = new SerializerBuilder().Build().Serialize(expectedRoot);
            string actualYaml = File.ReadAllText(fullConfigPath, Encoding.UTF8);
            YamlNode actualNode = LoadSingleYamlRoot(actualYaml);
            YamlNode expectedNode = LoadSingleYamlRoot(expectedYaml);
            return YamlNodesEqual(actualNode, expectedNode);
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>构建 Mihomo 配置字典和提供器源地址键映射；仅完整生成时复制订阅原文；Codex，2026-11-13。</summary>
    private static Dictionary<string, object?> BuildRoot(
        InstanceProfile instance,
        string providerDirectory,
        string secret,
        IReadOnlyDictionary<string, SubscriptionSnapshot>? snapshots,
        bool copyProviderFiles,
        out Dictionary<string, string> providerSources)
    {
        SettingsStore.Validate(new ManagerSettings { Instances = [instance] });
        if (!instance.ActiveBindings.Any())
        {
            throw new InvalidDataException("尚未选择出口节点，请至少为一个端口指派节点。");
        }

        providerSources = new Dictionary<string, string>(StringComparer.Ordinal);
        Dictionary<string, object?> providers = new(StringComparer.Ordinal);
        List<Dictionary<string, object?>> proxies = [];
        List<Dictionary<string, object?>> groups = [];
        List<Dictionary<string, object?>> listeners = [];
        Dictionary<string, object?> subRules = new(StringComparer.Ordinal);
        bool strictNoDirect = instance.StrictNoDirect || instance.Kind.Equals("chatgpt", StringComparison.OrdinalIgnoreCase);
        string? mainProvider = null;
        if (!string.IsNullOrWhiteSpace(instance.SubscriptionUrl))
        {
            mainProvider = AddSubscriptionProvider(providers, providerSources, providerDirectory, MainProviderName, instance.SubscriptionUrl, "", "", snapshots, copyProviderFiles);
        }

        foreach (PortBinding binding in instance.ActiveBindings)
        {
            listeners.Add(new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["name"] = binding.InboundName,
                ["type"] = "mixed",
                ["port"] = binding.PreviewPort,
                ["listen"] = "127.0.0.1",
                ["proxy"] = binding.GroupName
            });

            // 禁 QUIC 使用入口专属规则，避免 proxy 强制出口跳过规则；Codex，2026-11-12。
            listeners[^1]["udp"] = true;
            if (instance.Launch.DisableQuic)
            {
                listeners[^1].Remove("proxy");
                string ruleName = "RULE_" + binding.Id;
                listeners[^1]["rule"] = ruleName;
                subRules[ruleName] = new List<string> { "AND,((NETWORK,UDP),(DST-PORT,443)),REJECT", "MATCH," + binding.GroupName };
            }

            ChainSpec? chain = binding.Chain;
            if (chain is { Enabled: true })
            {
                AddChainGroups(instance, binding, chain, mainProvider, providers, providerSources, proxies, groups, providerDirectory, snapshots, copyProviderFiles);
                continue;
            }

            Dictionary<string, object?> group = NewSelectGroup(binding.GroupName);
            if (mainProvider is not null)
            {
                group["use"] = new List<string> { mainProvider };
            }

            List<string> choices = [];
            if (!strictNoDirect)
            {
                choices.Add("DIRECT");
            }

            if (mainProvider is null && choices.Count == 0)
            {
                choices.Add("REJECT");
            }

            if (choices.Count > 0)
            {
                group["proxies"] = choices;
            }

            groups.Add(group);
        }

        Dictionary<string, object?> root = new(StringComparer.Ordinal)
        {
            ["allow-lan"] = false,
            ["bind-address"] = "127.0.0.1",
            ["mode"] = "rule",
            ["log-level"] = "info",
            ["external-controller"] = "127.0.0.1:" + instance.ControllerPort,
            ["secret"] = secret,
            ["rules"] = new List<string> { "MATCH,REJECT" },
            ["listeners"] = listeners,
            ["proxy-groups"] = groups
        };
        if (subRules.Count > 0) { root["sub-rules"] = subRules; }
        if (strictNoDirect)
        {
            foreach (Dictionary<string, object?> provider in providers.Values.OfType<Dictionary<string, object?>>())
            {
                provider["exclude-type"] = "direct";
            }
        }
        if (providers.Count > 0)
        {
            root["proxy-providers"] = providers;
        }

        if (proxies.Count > 0)
        {
            root["proxies"] = proxies;
        }

        return root;
    }

    /// <summary>生成前置选择组的稳定名称；Codex，2026-11-12。</summary>
    public static string FrontGroup(PortBinding binding)
    {
        ArgumentNullException.ThrowIfNull(binding);
        EnsureSafeId(binding.Id);
        return "FRONT_" + binding.Id;
    }

    /// <summary>生成落地订阅提供者的稳定名称；Codex，2026-11-12。</summary>
    public static string LandingProvider(PortBinding binding)
    {
        ArgumentNullException.ThrowIfNull(binding);
        EnsureSafeId(binding.Id);
        return "LANDING_" + binding.Id;
    }

    /// <summary>构造当前选择组到已选节点的映射；订阅前置默认沿用该绑定节点；Codex，2026-11-14。</summary>
    public static IDictionary<string, string> GetSelections(InstanceProfile instance)
    {
        ArgumentNullException.ThrowIfNull(instance);
        Dictionary<string, string> selections = new(StringComparer.Ordinal);
        foreach (PortBinding binding in instance.ActiveBindings)
        {
            ChainSpec? chain = binding.Chain;
            if (chain is not { Enabled: true })
            {
                AddSelection(selections, binding.GroupName, binding.Node);
                continue;
            }

            if (chain.FrontMode == "subscription")
            {
                AddSelection(selections, FrontGroup(binding), string.IsNullOrWhiteSpace(chain.FrontNode) ? binding.Node : chain.FrontNode);
            }

            if (chain.LandingMode == "subscription")
            {
                if (!string.IsNullOrWhiteSpace(chain.LandingNode))
                {
                    AddSelection(selections, binding.GroupName, PrefixFor(LandingProvider(binding)) + chain.LandingNode);
                }
            }
            else if (chain.LandingMode == "custom")
            {
                string exitName = string.IsNullOrWhiteSpace(chain.LandingNode) ? "EXIT_" + binding.Id : chain.LandingNode;
                Dictionary<string, object?> node = LandingNodeParser.Parse(chain.LandingSpec, exitName, FrontGroup(binding));
                AddSelection(selections, binding.GroupName, node["name"]?.ToString() ?? "");
            }
        }

        return selections;
    }

    /// <summary>为启用链路增加前置选择组、落地节点和入口选择组，并保留 SOCKS5 UDP；Codex，2026-11-14。</summary>
    private static void AddChainGroups(InstanceProfile instance, PortBinding binding, ChainSpec chain, string? mainProvider,
        Dictionary<string, object?> providers, Dictionary<string, string> providerSources, List<Dictionary<string, object?>> proxies,
        List<Dictionary<string, object?>> groups, string providerDirectory, IReadOnlyDictionary<string, SubscriptionSnapshot>? snapshots,
        bool copyProviderFiles)
    {
        string frontGroupName = FrontGroup(binding);
        Dictionary<string, object?> frontGroup = NewSelectGroup(frontGroupName);
        if (chain.FrontMode == "subscription")
        {
            if (mainProvider is null)
            {
                throw new InvalidDataException("订阅前置链路缺少实例主订阅");
            }

            frontGroup["use"] = new List<string> { mainProvider };
            frontGroup["proxies"] = new List<string> { "REJECT" };
        }
        else
        {
            if (instance.Bindings.Any(item => item.PreviewPort == chain.FrontLocalPort) || instance.ControllerPort == chain.FrontLocalPort)
            {
                throw new InvalidDataException("本地前置端口不能与实例预览或控制端口冲突");
            }

            string localName = LocalFrontName(binding);
            Dictionary<string, object?> localProxy = new(StringComparer.Ordinal)
            {
                ["name"] = localName,
                ["type"] = chain.FrontLocalProtocol,
                ["server"] = "127.0.0.1",
                ["port"] = chain.FrontLocalPort
            };
            if (chain.FrontLocalProtocol == "socks5") { localProxy["udp"] = true; }
            proxies.Add(localProxy);
            frontGroup["proxies"] = new List<string> { localName };
        }

        groups.Add(frontGroup);
        Dictionary<string, object?> landingGroup = NewSelectGroup(binding.GroupName);
        if (chain.LandingMode == "subscription")
        {
            string landingUrl = string.IsNullOrWhiteSpace(chain.LandingSubscriptionUrl) ? instance.SubscriptionUrl : chain.LandingSubscriptionUrl;
            if (string.IsNullOrWhiteSpace(landingUrl))
            {
                throw new InvalidDataException("订阅落地链路缺少主订阅或独立订阅");
            }
            else
            {
                string providerName = LandingProvider(binding);
                AddSubscriptionProvider(providers, providerSources, providerDirectory, providerName, landingUrl, PrefixFor(providerName), frontGroupName, snapshots, copyProviderFiles);
                landingGroup["use"] = new List<string> { providerName };
                landingGroup["proxies"] = new List<string> { "REJECT" };
            }
        }
        else
        {
            string exitName = string.IsNullOrWhiteSpace(chain.LandingNode) ? "EXIT_" + binding.Id : chain.LandingNode;
            Dictionary<string, object?> landingNode = LandingNodeParser.Parse(chain.LandingSpec, exitName, frontGroupName);
            string nodeName = landingNode["name"]?.ToString() ?? throw new InvalidDataException("落地节点名称无效");
            proxies.Add(landingNode);
            landingGroup["proxies"] = new List<string> { nodeName };
        }

        groups.Add(landingGroup);
        return;
    }

    /// <summary>复制订阅原文并添加 file provider 及可选拨号覆盖；对比配置结构时仅构造路径定义；Codex，2026-11-12。</summary>
    private static string AddSubscriptionProvider(Dictionary<string, object?> providers, Dictionary<string, string> providerSources, string providerDirectory,
        string providerName, string url, string additionalPrefix, string dialerProxy, IReadOnlyDictionary<string, SubscriptionSnapshot>? snapshots, bool copyProviderFiles)
    {
        string contentPath = Path.Combine(providerDirectory, providerName + ".yaml");
        if (copyProviderFiles)
        {
            if (snapshots is null || !snapshots.TryGetValue(url, out SubscriptionSnapshot? snapshot) || snapshot is null || !File.Exists(snapshot.ContentPath))
            {
                throw new InvalidDataException("缺少所需订阅快照");
            }

            File.Copy(snapshot.ContentPath, contentPath, false);
        }

        providerSources[providerName] = UrlKey(url);
        Dictionary<string, object?> provider = new(StringComparer.Ordinal)
        {
            ["type"] = "file",
            ["path"] = Path.GetFullPath(contentPath)
        };
        if (!string.IsNullOrWhiteSpace(additionalPrefix) || !string.IsNullOrWhiteSpace(dialerProxy))
        {
            Dictionary<string, object?> overrides = new(StringComparer.Ordinal);
            if (!string.IsNullOrWhiteSpace(additionalPrefix))
            {
                overrides["additional-prefix"] = additionalPrefix;
            }

            if (!string.IsNullOrWhiteSpace(dialerProxy))
            {
                overrides["dialer-proxy"] = dialerProxy;
            }

            provider["override"] = overrides;
        }

        if (!providers.TryAdd(providerName, provider))
        {
            throw new InvalidDataException("订阅提供者名称重复");
        }

        return providerName;
    }

    /// <summary>创建一个 Mihomo select 组定义；Codex，2026-11-12。</summary>
    private static Dictionary<string, object?> NewSelectGroup(string name)
    {
        return new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["name"] = name,
            ["type"] = "select"
        };
    }

    /// <summary>为选择字典添加非空的初始选中节点；Codex，2026-11-12。</summary>
    private static void AddSelection(Dictionary<string, string> selections, string group, string node)
    {
        if (!string.IsNullOrWhiteSpace(node))
        {
            selections[group] = node;
        }

        return;
    }

    /// <summary>生成不与其他提供者重名的节点前缀；Codex，2026-11-12。</summary>
    private static string PrefixFor(string providerName)
    {
        return "[" + providerName + "] ";
    }

    /// <summary>生成本地前置代理的稳定名称；Codex，2026-11-12。</summary>
    private static string LocalFrontName(PortBinding binding)
    {
        return "LOCAL_FRONT_" + binding.Id;
    }

    /// <summary>检查由模型提供的 ID 是否可安全用作 Mihomo 标识；Codex，2026-11-12。</summary>
    private static void EnsureSafeId(string id)
    {
        if (string.IsNullOrWhiteSpace(id) || id.Length > 64 || !id.All(character => char.IsAsciiLetterOrDigit(character) || character is '_' or '-'))
        {
            throw new InvalidDataException("实例绑定 ID 不安全");
        }

        return;
    }

    private static string UrlKey(string url)
    {
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(url))).ToLowerInvariant();
    }

    private static YamlNode LoadSingleYamlRoot(string content)
    {
        YamlStream stream = new();
        using StringReader reader = new(content);
        stream.Load(reader);
        if (stream.Documents.Count != 1)
        {
            throw new InvalidDataException("YAML 配置文档数量无效");
        }

        return stream.Documents[0].RootNode;
    }

    private static bool YamlNodesEqual(YamlNode left, YamlNode right, bool inProxyProviders = false, int providerDepth = 0)
    {
        if (left is YamlScalarNode leftScalar && right is YamlScalarNode rightScalar)
        {
            if (inProxyProviders && providerDepth == 3)
            {
                return string.Equals(Path.GetFullPath(leftScalar.Value ?? ""), Path.GetFullPath(rightScalar.Value ?? ""), StringComparison.OrdinalIgnoreCase);
            }

            return string.Equals(leftScalar.Value, rightScalar.Value, StringComparison.Ordinal);
        }

        if (left is YamlSequenceNode leftSequence && right is YamlSequenceNode rightSequence)
        {
            if (leftSequence.Children.Count != rightSequence.Children.Count)
            {
                return false;
            }

            for (int index = 0; index < leftSequence.Children.Count; index++)
            {
                if (!YamlNodesEqual(leftSequence.Children[index], rightSequence.Children[index]))
                {
                    return false;
                }
            }

            return true;
        }

        if (left is YamlMappingNode leftMapping && right is YamlMappingNode rightMapping)
        {
            if (leftMapping.Children.Count != rightMapping.Children.Count)
            {
                return false;
            }

            foreach ((YamlNode keyNode, YamlNode leftValue) in leftMapping.Children)
            {
                if (!rightMapping.Children.TryGetValue(keyNode, out YamlNode? rightValue))
                {
                    return false;
                }

                string keyName = (keyNode as YamlScalarNode)?.Value ?? "";
                bool childInProviders = inProxyProviders
                    ? providerDepth < 2 || (providerDepth == 2 && string.Equals(keyName, "path", StringComparison.Ordinal))
                    : providerDepth == 0 && string.Equals(keyName, "proxy-providers", StringComparison.Ordinal);
                int childDepth = childInProviders ? providerDepth + 1 : 0;
                if (!YamlNodesEqual(leftValue, rightValue, childInProviders, childDepth))
                {
                    return false;
                }
            }

            return true;
        }

        return false;
    }
}
