using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace ProxyManager.Core;

/// <summary>独立探测结果，不把端点响应描述为已验证的业务可用；Codex，2026-11-12。</summary>
public sealed record ProbeResult(string Status, string Message, float? Delay, string ExitIp)
{
    /// <summary>只记录探测响应明确提供的出口地区；Codex，2026-11-12。</summary>
    public string Region { get; init; } = "";
}

/// <summary>轻量节点探测与隔离核心深度探测；Codex，2026-11-12。</summary>
public sealed class ProbeService
{
    private const string DelayTarget = "https://www.gstatic.com/generate_204";
    private const string ExitIpTarget = "https://api.ipify.org";
    // 默认出口信息查询同时读取实际地区，不从节点名称推断；Codex，2026-11-12。
    private readonly bool _defaultExitProbe;
    private readonly string _dataRoot;
    private readonly SubscriptionCache _subscriptionCache;
    private readonly ICoreProcessManager _processManager;
    private readonly Func<string, int, string, IMihomoClient> _clientFactory;
    private readonly Func<int, CancellationToken, Task<string>> _exitIpProbe;
    /// <summary>可替换的业务端点探针，测试时避免真实外网；Codex，2026-11-12。</summary>
    private readonly Func<int, string, CancellationToken, Task<ProbeResult>> _endpointProbe;
    /// <summary>提供隔离控制器重试所用计时源；Codex，2026-11-12。</summary>
    private readonly TimeProvider _timeProvider;

    /// <summary>创建可替换控制器及出口查询的探测服务；Codex，2026-11-12。</summary>
    public ProbeService(
        string dataRoot,
        SubscriptionCache subscriptionCache,
        ICoreProcessManager processManager,
        Func<string, int, string, IMihomoClient> clientFactory,
        Func<int, CancellationToken, Task<string>>? exitIpProbe = null,
        Func<int, string, CancellationToken, Task<ProbeResult>>? endpointProbe = null,
        TimeProvider? timeProvider = null)
    {
        _dataRoot = Path.GetFullPath(dataRoot);
        _subscriptionCache = subscriptionCache;
        _processManager = processManager;
        _clientFactory = clientFactory;
        _defaultExitProbe = exitIpProbe is null;
        _exitIpProbe = exitIpProbe ?? QueryExitIpAsync;
        _endpointProbe = endpointProbe ?? ProbeEndpointAsync;
        _timeProvider = timeProvider ?? TimeProvider.System;
        return;
    }

    /// <summary>执行控制器延迟探测；深度模式另起临时核心并验证实际出口；Codex，2026-11-12。</summary>
    public async Task<ProbeResult> ProbeAsync(InstanceProfile instance, PortBinding binding, string node, bool deep, IReadOnlyDictionary<string, SubscriptionSnapshot> snapshots, string instanceSecret, CancellationToken cancellationToken, string? service = null)
    {
        if (service is not null && service is not ("gemini" or "chatgpt" or "exit"))
        {
            throw new ArgumentException("业务探测目标必须是 gemini、chatgpt 或 exit", nameof(service));
        }

        bool delayOnly = !deep && service is null;
        if (delayOnly && !string.IsNullOrWhiteSpace(instance.AppliedConfigPath) && File.Exists(instance.AppliedConfigPath))
        {
            try
            {
                using IMihomoClient client = _clientFactory(instance.Id, instance.ControllerPort, instanceSecret);
                (string Provider, string Node)? providerNode = ResolveProviderNode(instance, binding, node);
                MihomoDelayResult delay = providerNode.HasValue
                    ? await client.ProbeProviderNodeAsync(providerNode.Value.Provider, providerNode.Value.Node, DelayTarget, cancellationToken).ConfigureAwait(false)
                    : await client.ProbeNodeAsync(node, DelayTarget, cancellationToken).ConfigureAwait(false);
                if (delay.Status == "node_not_found" && snapshots.Count > 0)
                {
                    return await ProbeIsolatedAsync(instance, binding, node, snapshots, true, null, cancellationToken).ConfigureAwait(false);
                }

                return new ProbeResult(delay.Status, delay.Message, delay.Delay, "");
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception) when (exception is TimeoutException or IOException)
            {
                return new ProbeResult(exception is TimeoutException ? "timeout" : "controller_error", exception.Message, null, "");
            }
            catch (Exception exception)
            {
                return new ProbeResult("probe_error", exception.Message, null, "");
            }
        }

        if (delayOnly && ResolveProviderNode(instance, binding, node) is null)
        {
            return new ProbeResult("node_not_found", "节点不属于当前订阅提供器，无法建立隔离探测", null, "");
        }

        return await ProbeIsolatedAsync(instance, binding, node, snapshots, delayOnly, service ?? DefaultBusinessService(instance.Kind), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>等待隔离控制器就绪，避免将进程启动后的短暂连接竞态误报为节点失败；Codex，2026-11-12。</summary>
    private async Task<string> WaitForControllerAsync(IMihomoClient client, CancellationToken cancellationToken)
    {
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(15), _timeProvider);
        using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        Exception? lastFailure = null;
        while (!timeout.IsCancellationRequested)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return await client.GetVersionAsync(linked.Token).ConfigureAwait(false);
            }
            catch (TimeoutException exception)
            {
                lastFailure = exception;
            }
            catch (IOException exception)
            {
                lastFailure = exception;
            }

            try
            {
                await Task.Delay(TimeSpan.FromMilliseconds(150), _timeProvider, linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                break;
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        throw new TimeoutException("隔离核心控制器未在就绪预算内响应", lastFailure);
    }

    private async Task<ProbeResult> ProbeIsolatedAsync(InstanceProfile instance, PortBinding binding, string node, IReadOnlyDictionary<string, SubscriptionSnapshot> snapshots, bool delayOnly, string? service, CancellationToken cancellationToken)
    {
        string runtimeId = "candidate-" + Guid.NewGuid().ToString("N");
        string candidateDirectory = Path.Combine(_processManager.RuntimeRoot, "candidates", runtimeId);
        InstanceProfile candidate = delayOnly ? CreateCatalogCandidate(instance, binding, node, runtimeId) : CreateCandidate(instance, binding, node, runtimeId);
        string secret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        string configPath = "";
        bool started = false;
        bool verified = false;
        try
        {
            configPath = ConfigGenerator.Generate(candidate, candidateDirectory, secret, snapshots);
            await _processManager.StartIsolatedAsync(runtimeId, candidateDirectory, configPath, GetCandidatePorts(candidate), cancellationToken).ConfigureAwait(false);
            started = true;
            using IMihomoClient client = _clientFactory(runtimeId, candidate.ControllerPort, secret);
            string version = await WaitForControllerAsync(client, cancellationToken).ConfigureAwait(false);
            if (!string.Equals(version, "v1.19.30", StringComparison.OrdinalIgnoreCase))
            {
                return new ProbeResult("core_error", "隔离核心版本不符合项目基线", null, "");
            }

            IReadOnlyList<NodeInfo> nodes = string.IsNullOrWhiteSpace(candidate.SubscriptionUrl) ? [] : await client.GetNodesAsync(cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(candidate.SubscriptionUrl) && nodes.Count == 0)
            {
                return new ProbeResult("provider_error", "订阅提供器未读回目标节点", null, "");
            }

            IDictionary<string, string> expectedSelections = ConfigGenerator.GetSelections(candidate);
            foreach (PortBinding candidatePort in candidate.Bindings.Where(item => item.Chain is { Enabled: true, LandingMode: "subscription" }))
            {
                IReadOnlyList<NodeInfo> landingNodes = await client.GetProviderNodesAsync(ConfigGenerator.LandingProvider(candidatePort), cancellationToken).ConfigureAwait(false);
                if (landingNodes.Count == 0) { return new("provider_error", "隔离落地订阅没有可用节点", null, ""); }
                if (!expectedSelections.ContainsKey(candidatePort.GroupName)) { expectedSelections[candidatePort.GroupName] = landingNodes[0].Name; }
            }
            foreach ((string group, string expected) in expectedSelections)
            {
                await client.SetSelectionAsync(group, expected, cancellationToken).ConfigureAwait(false);
                string? actual = await client.GetSelectionAsync(group, cancellationToken).ConfigureAwait(false);
                if (!string.Equals(actual, expected, StringComparison.Ordinal))
                {
                    return new ProbeResult("selection_error", "隔离核心选择组读回与配置不一致", null, "");
                }
            }

            foreach (SubscriptionSnapshot snapshot in snapshots.Where(item => item.Key == candidate.SubscriptionUrl || candidate.Bindings.Any(port => port.Chain is { Enabled: true, LandingMode: "subscription" } chain && chain.LandingSubscriptionUrl == item.Key)).Select(item => item.Value).Where(item => !string.IsNullOrEmpty(item.Key)).DistinctBy(static snapshot => snapshot.Key))
            {
                await _subscriptionCache.PromoteAsync(snapshot, cancellationToken).ConfigureAwait(false);
            }

            verified = true;

            PortBinding candidateBinding = candidate.Bindings.Single(item => item.Id == binding.Id);
            if (delayOnly)
            {
                MihomoDelayResult delay = await client.ProbeNodeAsync(candidateBinding.GroupName, DelayTarget, cancellationToken).ConfigureAwait(false);
                return new ProbeResult(delay.Status, delay.Message, delay.Delay, "");
            }

            string region = "";
            string exitIp;
            if (_defaultExitProbe)
            {
                try
                {
                    (exitIp, region) = await QueryExitDetailsAsync(candidateBinding.PreviewPort, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception failure) when (!cancellationToken.IsCancellationRequested && failure is HttpRequestException or OperationCanceledException or InvalidDataException)
                {
                    exitIp = await _exitIpProbe(candidateBinding.PreviewPort, cancellationToken).ConfigureAwait(false);
                }
            }
            else { exitIp = await _exitIpProbe(candidateBinding.PreviewPort, cancellationToken).ConfigureAwait(false); }
            if (!IPAddress.TryParse(exitIp, out _))
            {
                return new ProbeResult("exit_ip_error", "无法从隔离监听器读取有效出口 IP", null, "");
            }

            if (!string.IsNullOrWhiteSpace(instance.ExpectedExitIp) && !string.Equals(exitIp, instance.ExpectedExitIp.Trim(), StringComparison.Ordinal))
            {
                return new ProbeResult("pin_mismatch", "隔离出口与固定 IP 不匹配", null, exitIp) { Region = region };
            }

            if (service == "exit")
            {
                return new ProbeResult("reachable", "出口 IP 查询成功；未调用模型 API", null, exitIp) { Region = region };
            }

            try
            {
                ProbeResult endpoint = await _endpointProbe(candidateBinding.PreviewPort, service ?? DefaultBusinessService(instance.Kind), cancellationToken).ConfigureAwait(false);
                return endpoint with { ExitIp = exitIp, Region = region };
            }
            catch (HttpRequestException) { return new("endpoint_error", "已取得出口 IP，但业务端点连接失败", null, exitIp) { Region = region }; }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return new("timeout", "已取得出口 IP，但业务端点读取超时", null, exitIp) { Region = region }; }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (!verified)
            {
                await RejectSnapshotsAsync(snapshots).ConfigureAwait(false);
            }

            throw;
        }
        catch (OperationCanceledException)
        {
            if (!verified)
            {
                await RejectSnapshotsAsync(snapshots).ConfigureAwait(false);
            }

            return new ProbeResult("timeout", "隔离核心深度探测超时", null, "");
        }
        catch (TimeoutException exception)
        {
            if (!verified)
            {
                await RejectSnapshotsAsync(snapshots).ConfigureAwait(false);
            }

            return new ProbeResult("timeout", verified ? exception.Message : "隔离核心控制器未在就绪预算内响应", null, "");
        }
        catch (Exception)
        {
            if (!verified)
            {
                await RejectSnapshotsAsync(snapshots).ConfigureAwait(false);
            }

            return new ProbeResult("probe_error", "隔离核心深度探测失败", null, "");
        }
        finally
        {
            if (started)
            {
                using CancellationTokenSource cleanup = new(TimeSpan.FromSeconds(5));
                await _processManager.StopIsolatedAsync(runtimeId, cleanup.Token).ConfigureAwait(false);
            }
        }
    }

    /// <summary>将界面节点名映射到实际订阅提供器和原始节点名；Codex，2026-11-12。</summary>
    private static (string Provider, string Node)? ResolveProviderNode(InstanceProfile instance, PortBinding binding, string node)
    {
        if (binding.Chain is { Enabled: true, LandingMode: "subscription" })
        {
            string provider = ConfigGenerator.LandingProvider(binding);
            string prefix = "[" + provider + "] ";
            if (node.StartsWith(prefix, StringComparison.Ordinal))
            {
                return (provider, node[prefix.Length..]);
            }
        }

        if (!string.IsNullOrWhiteSpace(instance.SubscriptionUrl))
        {
            return ("subscription", node);
        }

        return null;
    }

    /// <summary>为深度业务探测选择 Gemini 或 ChatGPT API；Codex，2026-11-12。</summary>
    private static string DefaultBusinessService(string kind)
    {
        return string.Equals(kind, "antigravity", StringComparison.OrdinalIgnoreCase) ? "gemini" : "chatgpt";
    }

    /// <summary>创建只包含待测提供器和节点的隔离延迟候选，不加载未完成业务链；Codex，2026-11-12。</summary>
    private static InstanceProfile CreateCatalogCandidate(InstanceProfile source, PortBinding testedBinding, string node, string runtimeId)
    {
        (string Provider, string Node) target = ResolveProviderNode(source, testedBinding, node) ?? throw new InvalidOperationException("节点不属于当前订阅提供器");
        string subscriptionUrl = target.Provider == "subscription"
            ? source.SubscriptionUrl
            : string.IsNullOrWhiteSpace(testedBinding.Chain?.LandingSubscriptionUrl) ? source.SubscriptionUrl : testedBinding.Chain.LandingSubscriptionUrl;
        if (string.IsNullOrWhiteSpace(subscriptionUrl))
        {
            throw new InvalidOperationException("隔离节点探测缺少订阅来源");
        }

        InstanceProfile candidate = JsonDefaults.Clone(source);
        candidate.Id = runtimeId;
        candidate.SubscriptionUrl = subscriptionUrl;
        HashSet<int> reserved = source.Bindings
            .Select(item => item.PreviewPort)
            .Append(source.ControllerPort)
            .Concat(source.Bindings.Where(static item => item.Chain is { Enabled: true, FrontMode: "local_port" }).Select(static item => item.Chain!.FrontLocalPort))
            .ToHashSet();
        candidate.Bindings = candidate.Bindings.Where(item => item.Id == testedBinding.Id).ToList();
        candidate.ControllerPort = FindFreePort(29090, 29199, reserved);
        foreach (PortBinding candidateBinding in candidate.Bindings)
        {
            candidateBinding.PreviewPort = FindFreePort(17880, 17999, reserved);
            candidateBinding.Chain = null;
            candidateBinding.Node = target.Node;
        }

        return candidate;
    }

    /// <summary>克隆单个目标绑定并避免候选端口覆盖外部本地前置；Codex，2026-11-12。</summary>
    private static InstanceProfile CreateCandidate(InstanceProfile source, PortBinding testedBinding, string node, string runtimeId)
    {
        InstanceProfile candidate = JsonDefaults.Clone(source);
        candidate.Id = runtimeId;
        HashSet<int> reserved = source.Bindings
            .Select(item => item.PreviewPort)
            .Append(source.ControllerPort)
            .Concat(source.Bindings
                .Where(static item => item.Chain is { Enabled: true, FrontMode: "local_port" })
                .Select(static item => item.Chain!.FrontLocalPort))
            .ToHashSet();
        candidate.Bindings = candidate.Bindings.Where(item => item.Id == testedBinding.Id).ToList();
        candidate.ControllerPort = FindFreePort(29090, 29199, reserved);
        foreach (PortBinding binding in candidate.Bindings)
        {
            binding.PreviewPort = FindFreePort(17880, 17999, reserved);

            if (string.Equals(binding.Id, testedBinding.Id, StringComparison.Ordinal) && node != "__KEEP_SELECTION__")
            {
                string landingPrefix = "[" + ConfigGenerator.LandingProvider(binding) + "] ";
                if (binding.Chain is { Enabled: true, LandingMode: "subscription" } landing && node.StartsWith(landingPrefix, StringComparison.Ordinal)) { landing.LandingNode = node[landingPrefix.Length..]; }
                else if (binding.Chain is { Enabled: true, FrontMode: "local_port", LandingMode: "subscription" } localLanding) { localLanding.LandingNode = node; }
                else if (binding.Chain is { Enabled: true, FrontMode: "subscription" } chain) { chain.FrontNode = node; }
                else if (binding.Chain is not { Enabled: true }) { binding.Node = node; }
            }
        }

        return candidate;
    }

    private static IReadOnlyCollection<int> GetCandidatePorts(InstanceProfile candidate)
    {
        List<int> ports = [candidate.ControllerPort];
        foreach (PortBinding binding in candidate.Bindings)
        {
            ports.Add(binding.PreviewPort);
        }

        return ports;
    }

    private static int FindFreePort(int first, int last, HashSet<int> reserved)
    {
        for (int port = first; port <= last; port++)
        {
            if (reserved.Contains(port)) { continue; }
            try { using var listener = new TcpListener(IPAddress.Loopback, port); listener.Start(); reserved.Add(port); return port; }
            catch (SocketException) { }
        }
        throw new InvalidOperationException("没有可用的隔离探测端口");
    }

    /// <summary>仅经候选监听器识别端点响应，不证明账号业务成功；Codex，2026-11-12。</summary>
    private static async Task<ProbeResult> ProbeEndpointAsync(int port, string kind, CancellationToken cancellationToken)
    {
        string url = kind is "antigravity" or "gemini" ? "https://generativelanguage.googleapis.com/v1beta/models" : "https://api.openai.com/v1/models";
        using var handler = new SocketsHttpHandler { UseProxy = true, Proxy = new WebProxy("http://127.0.0.1:" + port), ConnectTimeout = TimeSpan.FromSeconds(3) };
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(4) };
        var watch = System.Diagnostics.Stopwatch.StartNew();
        using HttpResponseMessage response = await client.GetAsync(url, cancellationToken).ConfigureAwait(false);
        int code = (int)response.StatusCode;
        string body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        float elapsed = (float)watch.Elapsed.TotalMilliseconds;
        return ClassifyEndpointResponse(code, body, elapsed);
    }

    /// <summary>按真实响应区分认证、地区与服务异常，不将权限错误称业务可用；Codex，2026-11-12。</summary>
    private static ProbeResult ClassifyEndpointResponse(int code, string body, float elapsed)
    {
        if (body.Contains("location is not supported", StringComparison.OrdinalIgnoreCase) || body.Contains("Country, region, or territory not supported", StringComparison.OrdinalIgnoreCase) || body.Contains("unsupported_country", StringComparison.OrdinalIgnoreCase)) { return new("geo_error", "端点明确拒绝当前地区", elapsed, ""); }
        if (code >= 500) { return new("server_error", "远端服务返回 HTTP " + code, elapsed, ""); }
        if (code is 400 or 401 or 403) { return new("auth_required", "端点可达，认证或权限尚未验证（HTTP " + code + "）", elapsed, ""); }
        return code == 200 ? new("reachable", "端点响应，实际登录业务仍需验证", elapsed, "") : new("endpoint_error", "端点返回 HTTP " + code, elapsed, "");
    }

    /// <summary>通过同一个隔离出口读取 IP 和服务报告的地区代码；Codex，2026-11-12。</summary>
    private static async Task<(string Ip, string Region)> QueryExitDetailsAsync(int port, CancellationToken token)
    {
        using var handler = new SocketsHttpHandler { UseProxy = true, Proxy = new WebProxy("http://127.0.0.1:" + port), ConnectTimeout = TimeSpan.FromSeconds(2) };
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(3) };
        string trace = await client.GetStringAsync("https://www.cloudflare.com/cdn-cgi/trace", token).ConfigureAwait(false);
        string ip = "";
        string region = "";
        foreach (string line in trace.Split('\n'))
        {
            if (line.StartsWith("ip=", StringComparison.Ordinal)) { ip = line[3..].Trim(); }
            if (line.StartsWith("loc=", StringComparison.Ordinal)) { region = line[4..].Trim(); }
        }
        if (!IPAddress.TryParse(ip, out _)) { throw new InvalidDataException("出口信息未包含有效 IP"); }
        return (ip, region);
    }

    private static Task<string> QueryExitIpAsync(int port, CancellationToken cancellationToken)
    {
        return ManagerCoordinator.QueryExitIpAsync(port, cancellationToken);
    }

    private async Task RejectSnapshotsAsync(IReadOnlyDictionary<string, SubscriptionSnapshot> snapshots)
    {
        foreach (SubscriptionSnapshot snapshot in snapshots.Values.Where(item => !string.IsNullOrEmpty(item.Key)).DistinctBy(static snapshot => snapshot.Key))
        {
            try
            {
                await _subscriptionCache.RejectAsync(snapshot, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // 保留最后有效缓存；失败原因不包含订阅地址。
            }
        }

        return;
    }
}
