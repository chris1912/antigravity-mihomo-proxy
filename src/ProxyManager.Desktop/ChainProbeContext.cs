using System.IO;
using System.Net.NetworkInformation;
using ProxyManager.Core;
using YamlDotNet.RepresentationModel;

namespace ProxyManager.Desktop;

/// <summary>复用现有隔离核心探测，不保存或切换业务实例；Codex，2026-11-13。</summary>
internal sealed class ChainProbeContext
{
    private readonly string _root;
    private readonly InstanceProfile _profile;
    private readonly PortBinding _binding;

    internal ChainProbeContext(string root, InstanceProfile profile, PortBinding binding)
    {
        _root = root; _profile = JsonDefaults.Clone(profile); _binding = JsonDefaults.Clone(binding);
        return;
    }

    /// <summary>独立候选配置与订阅缓存传给现有 ProbeService；始终使用临时监听端口。</summary>
    internal async Task<ProbeResult> ProbeAsync(ChainSpec chain, CancellationToken token)
    {
        InstanceProfile profile = JsonDefaults.Clone(_profile);
        PortBinding binding = JsonDefaults.Clone(_binding);
        binding.Chain = JsonDefaults.Clone(chain);
        profile.Bindings = [binding];
        bool mainNeeded = chain.FrontMode == "subscription" || chain.LandingMode == "subscription" && string.IsNullOrWhiteSpace(chain.LandingSubscriptionUrl);
        if (!mainNeeded) { profile.SubscriptionUrl = ""; }
        using var cache = new SubscriptionCache(Path.Combine(_root, "runtime", "v2"));
        var snapshots = new Dictionary<string, SubscriptionSnapshot>(StringComparer.Ordinal);
        foreach (string url in new[] { profile.SubscriptionUrl, chain.LandingMode == "subscription" ? chain.LandingSubscriptionUrl : "" }.Where(url => !string.IsNullOrWhiteSpace(url)).Distinct())
        {
            snapshots[url] = await cache.GetAsync(url, false, token);
        }
        var service = new ProbeService(Path.Combine(_root, "runtime", "v2"), cache, new CoreProcessManager(_root),
            (_, port, secret) => new MihomoClient("http://127.0.0.1:" + port, secret));
        string node = chain.FrontMode == "subscription" ? chain.FrontNode : chain.LandingNode;
        return await service.ProbeAsync(profile, binding, node, true, snapshots, "", token, "exit");
    }

    /// <summary>只读取订阅中的节点名，异常由窗口脱敏呈现。</summary>
    internal async Task<string[]> LoadNodesAsync(string url, CancellationToken token)
    {
        using var cache = new SubscriptionCache(Path.Combine(_root, "runtime", "v2"));
        SubscriptionSnapshot snapshot = await cache.GetAsync(url, false, token);
        string text = await File.ReadAllTextAsync(snapshot.ContentPath, System.Text.Encoding.UTF8, token);
        var yaml = new YamlStream(); yaml.Load(new StringReader(text));
        if (yaml.Documents[0].RootNode is not YamlMappingNode map || !map.Children.TryGetValue(new YamlScalarNode("proxies"), out YamlNode? proxies) || proxies is not YamlSequenceNode sequence)
        {
            throw new InvalidDataException("订阅中没有可选择的 proxies 节点。");
        }
        return sequence.Children.OfType<YamlMappingNode>().Select(node => node.Children.TryGetValue(new YamlScalarNode("name"), out YamlNode? name) ? name.ToString() : "").Where(name => name.Length > 0).ToArray();
    }

    /// <summary>显示常用系统端口及其他模块入口，排除同核心端口。</summary>
    internal static string[] Suggestions(ManagerSettings settings, InstanceProfile current)
    {
        HashSet<int> forbidden = current.Bindings.Select(binding => binding.PreviewPort).Append(current.ControllerPort).ToHashSet();
        HashSet<int> active = IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Select(endpoint => endpoint.Port).ToHashSet();
        return new[] { (Port: 7897, Name: "系统代理"), (Port: 7898, Name: "系统备用代理") }
            .Concat(settings.Instances.Where(instance => instance.Id != current.Id).SelectMany(instance => instance.Bindings.Select(binding => (Port: binding.PreviewPort, Name: instance.Name))))
            .Where(item => !forbidden.Contains(item.Port)).DistinctBy(item => item.Port)
            .Select(item => $"{item.Port} - {item.Name} [{(active.Contains(item.Port) ? "工作中" : "未监听")}]").ToArray();
    }
}
