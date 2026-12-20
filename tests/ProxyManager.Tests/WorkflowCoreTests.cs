using System.Net;
using System.Net.Http;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ProxyManager.Core;

namespace ProxyManager.Tests;

/// <summary>核对目录加载、选择应用及隔离探测的核心工作流；Codex，2026-11-12。</summary>
[TestClass]
public sealed class WorkflowCoreTests
{
    private string _root = "";

    /// <summary>为每个工作流场景创建独立临时目录；Codex，2026-11-12。</summary>
    [TestInitialize]
    public void Setup()
    {
        _root = Path.Combine(Path.GetTempPath(), "proxy-v2-flow-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        return;
    }

    /// <summary>删除本测试创建的唯一临时目录；Codex，2026-11-12。</summary>
    [TestCleanup]
    public void Cleanup()
    {
        string prefix = Path.Combine(Path.GetTempPath(), "proxy-v2-flow-");
        if (!Path.GetFullPath(_root).StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("临时路径越界");
        }

        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, true);
        }

        return;
    }

    /// <summary>零端口实例可加载目录，且候选监听器不会写回实际设置；Codex，2026-11-12。</summary>
    [TestMethod]
    public async Task CatalogLoadUsesTemporaryBindingForInstanceWithoutPorts()
    {
        using HttpClient http = new(new DownloadHandler());
        using SubscriptionCache cache = new(Path.Combine(_root, "runtime", "v2"), http);
        FakeProcesses processes = new(_root);
        FakeClient client = new(["node-a", "node-b"]);
        using ManagerCoordinator manager = new(_root, subscriptionCache: cache, processManager: processes, clientFactory: (_, _, _) => client);
        await manager.InitializeAsync();
        InstanceProfile instance = manager.Settings.Instances[0];
        instance.SubscriptionUrl = "https://unit.test/subscription";
        instance.Bindings.Clear();
        await manager.SaveAsync();

        OperationResult result = await manager.LoadSubscriptionAsync(instance.Id, false);

        Assert.IsTrue(result.Success, result.Status + ": " + result.Message);
        Assert.AreEqual(0, instance.Bindings.Count);
        Assert.AreEqual(2, instance.CachedNodes.Count);
        Assert.IsTrue(processes.CandidateConfig.Contains("IN_catalog", StringComparison.Ordinal));
        Assert.AreEqual(1, processes.Started);
        Assert.AreEqual(1, processes.Stopped);
        Assert.AreEqual(0, processes.Ensured);
        return;
    }

    /// <summary>控制器先于 provider 就绪时等待节点，不能将短暂空目录误判为坏订阅；Codex，2026-11-12。</summary>
    [TestMethod]
    public async Task CatalogWaitsForProviderAfterControllerIsReady()
    {
        using HttpClient http = new(new DownloadHandler());
        using SubscriptionCache cache = new(Path.Combine(_root, "runtime", "v2"), http);
        FakeProcesses processes = new(_root);
        FakeClient client = new(["node-a", "node-b"]) { EmptyProviderReads = 3 };
        using ManagerCoordinator manager = new(_root, subscriptionCache: cache, processManager: processes, clientFactory: (_, _, _) => client);
        await manager.InitializeAsync();
        InstanceProfile instance = manager.Settings.Instances[0];
        instance.SubscriptionUrl = "https://unit.test/subscription";
        OperationResult result = await manager.LoadSubscriptionAsync(instance.Id, false);
        Assert.IsTrue(result.Success, result.Status + ": " + result.Message);
        Assert.AreEqual(2, instance.CachedNodes.Count);
        Assert.IsTrue(client.ProviderReads >= 4);
        Assert.AreEqual(1, processes.Stopped);
        return;
    }

    /// <summary>等待 provider 期间取消仍应清理候选核心并保留原目录；Codex，2026-11-12。</summary>
    [TestMethod]
    public async Task CancellingProviderReadinessWaitKeepsPreviousCatalog()
    {
        using HttpClient http = new(new DownloadHandler());
        using SubscriptionCache cache = new(Path.Combine(_root, "runtime", "v2"), http);
        FakeProcesses processes = new(_root);
        FakeClient client = new(["node-a"]) { EmptyProviderReads = 100 };
        using ManagerCoordinator manager = new(_root, subscriptionCache: cache, processManager: processes, clientFactory: (_, _, _) => client);
        await manager.InitializeAsync();
        InstanceProfile instance = manager.Settings.Instances[0];
        instance.SubscriptionUrl = "https://unit.test/subscription";
        instance.CachedNodes = [new("previous-node", "Socks5")];
        using var cancellation = new CancellationTokenSource();
        Task<OperationResult> pending = manager.LoadSubscriptionAsync(instance.Id, false, cancellationToken: cancellation.Token);
        await client.ProviderStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();
        OperationResult result = await pending;
        Assert.IsFalse(result.Success);
        Assert.AreEqual("previous-node", instance.CachedNodes.Single().Name);
        Assert.AreEqual(1, processes.Stopped);
        return;
    }

    /// <summary>深度探测等待隔离控制器就绪后再检查出口，不切换生产选择；Codex，2026-11-12。</summary>
    [TestMethod]
    public async Task DeepProbeWaitsForIsolatedControllerAndNeverStartsBusinessCore()
    {
        using HttpClient http = new(new DownloadHandler());
        using SubscriptionCache cache = new(Path.Combine(_root, "runtime", "v2"), http);
        FakeProcesses processes = new(_root);
        FakeClient client = new(["node-a"]) { VersionTimeouts = 3 };
        int measuredPort = 0;
        ProbeService probe = new(
            Path.Combine(_root, "runtime", "v2"),
            cache,
            processes,
            (_, _, _) => client,
            (port, _) => { measuredPort = port; return Task.FromResult("203.0.113.9"); },
            (_, _, _) => Task.FromResult(new ProbeResult("auth_required", "端点仅需认证", 12f, "")));
        string snapshotPath = Path.Combine(_root, "subscription.yaml");
        await File.WriteAllTextAsync(snapshotPath, "proxies: [{name: node-a, type: socks5, server: 127.0.0.1, port: 1080}]");
        SubscriptionSnapshot snapshot = new("", snapshotPath, DateTimeOffset.UtcNow);
        PortBinding binding = new() { Id = "binding", OriginalPort = 7899, PreviewPort = 17880, Node = "node-a" };
        InstanceProfile instance = new()
        {
            Id = "main",
            Name = "Test",
            Kind = "antigravity",
            SubscriptionUrl = "https://unit.test/subscription",
            ControllerPort = 29090,
            Bindings = [binding]
        };

        ProbeResult result = await probe.ProbeAsync(instance, binding, "node-a", true,
            new Dictionary<string, SubscriptionSnapshot> { [instance.SubscriptionUrl] = snapshot },
            "not-a-real-secret", CancellationToken.None);

        Assert.AreEqual("auth_required", result.Status);
        Assert.AreEqual("203.0.113.9", result.ExitIp);
        Assert.AreEqual(4, client.VersionReads);
        Assert.IsTrue(measuredPort is >= 17880 and <= 17999);
        Assert.AreNotEqual(binding.PreviewPort, measuredPort);
        Assert.AreEqual(1, processes.Started);
        Assert.AreEqual(1, processes.Stopped);
        Assert.AreEqual(0, processes.Ensured);
        Assert.AreEqual("node-a", binding.Node);
        return;
    }

    /// <summary>隔离候选端口不覆盖本地两跳前置服务端口；Codex，2026-11-12。</summary>
    [TestMethod]
    public async Task DeepProbeReservesLocalFrontPortFromCandidateListeners()
    {
        using HttpClient http = new(new DownloadHandler());
        using SubscriptionCache cache = new(Path.Combine(_root, "runtime", "v2"), http);
        FakeProcesses processes = new(_root);
        FakeClient client = new([]);
        ProbeService probe = new(
            Path.Combine(_root, "runtime", "v2"),
            cache,
            processes,
            (_, _, _) => client,
            (_, _) => Task.FromResult("203.0.113.9"),
            (_, _, _) => Task.FromResult(new ProbeResult("reachable", "模拟端点响应", 9f, "")));
        PortBinding binding = new()
        {
            Id = "binding",
            OriginalPort = 7899,
            PreviewPort = 17881,
            Chain = new ChainSpec
            {
                Enabled = true,
                FrontMode = "local_port",
                FrontLocalPort = 17880,
                LandingMode = "custom",
                LandingSpec = "socks5://127.0.0.1:1080"
            }
        };
        InstanceProfile instance = new() { Id = "main", Kind = "antigravity", ControllerPort = 29090, Bindings = [binding] };

        ProbeResult result = await probe.ProbeAsync(instance, binding, "unused", true,
            new Dictionary<string, SubscriptionSnapshot>(), "not-a-real-secret", CancellationToken.None);

        Assert.AreEqual("reachable", result.Status);
        Assert.IsFalse(processes.CandidatePorts.Contains(binding.Chain.FrontLocalPort));
        Assert.IsFalse(processes.CandidatePorts.Contains(binding.PreviewPort));
        Assert.AreEqual(2, processes.CandidatePorts.Count);
        Assert.AreEqual(1, processes.Stopped);
        return;
    }

    /// <summary>拒绝应用订阅中不存在的已保存节点，并保留原应用配置路径；Codex，2026-11-12。</summary>
    [TestMethod]
    public async Task ApplyRejectsStaleSavedNodeBeforeChangingAppliedConfig()
    {
        using HttpClient http = new(new DownloadHandler());
        using SubscriptionCache cache = new(Path.Combine(_root, "runtime", "v2"), http);
        FakeProcesses processes = new(_root);
        FakeClient client = new(["node-a"]);
        using ManagerCoordinator manager = new(_root, subscriptionCache: cache, processManager: processes, clientFactory: (_, _, _) => client);
        await manager.InitializeAsync();
        InstanceProfile instance = manager.Settings.Instances[0];
        instance.SubscriptionUrl = "https://unit.test/subscription";
        instance.Bindings[0].Node = "deleted-node";
        string previousConfig = Path.Combine(_root, "previous.yaml");
        await File.WriteAllTextAsync(previousConfig, "# previous verified config");
        instance.AppliedConfigPath = previousConfig;
        await manager.SaveAsync();

        OperationResult result = await manager.ApplyInstanceAsync(instance.Id);

        Assert.IsFalse(result.Success);
        Assert.AreEqual("# previous verified config", await File.ReadAllTextAsync(instance.AppliedConfigPath));
        Assert.AreEqual(previousConfig, instance.AppliedConfigPath);
        Assert.AreEqual(1, processes.Started);
        Assert.AreEqual(0, processes.Ensured);
        Assert.IsFalse(instance.NeedsReconcile);
        return;
    }

    /// <summary>完整应用拒绝未选择的订阅出口，目录加载仍可先显示候选节点；Codex，2026-11-12。</summary>
    [TestMethod]
    public async Task ApplyRequiresSubscriptionSelectionsWhileCatalogLoadDoesNot()
    {
        DownloadHandler download = new();
        using HttpClient http = new(download);
        using SubscriptionCache cache = new(Path.Combine(_root, "runtime", "v2"), http);
        FakeProcesses processes = new(_root);
        FakeClient client = new(["node-a"]);
        using ManagerCoordinator manager = new(_root, subscriptionCache: cache, processManager: processes, clientFactory: (_, _, _) => client);
        await manager.InitializeAsync();
        InstanceProfile instance = manager.Settings.Instances[0];
        PortBinding binding = instance.Bindings[0];
        instance.SubscriptionUrl = "https://unit.test/subscription";
        binding.Node = "";

        OperationResult missingDirect = await manager.ApplyInstanceAsync(instance.Id);
        Assert.IsFalse(missingDirect.Success);
        StringAssert.Contains(missingDirect.Message, "尚未选择出口节点");
        Assert.AreEqual(0, download.Calls);
        Assert.AreEqual(0, processes.Started);

        OperationResult catalog = await manager.LoadSubscriptionAsync(instance.Id, false);
        Assert.IsTrue(catalog.Success, catalog.Status + ": " + catalog.Message);
        Assert.AreEqual(1, download.Calls);
        Assert.AreEqual(1, processes.Started);
        Assert.AreEqual(0, processes.Ensured);
        return;
    }

    /// <summary>应用前指出订阅前置或落地角色未选，且允许不依赖订阅的自定义两跳出口；Codex，2026-11-12。</summary>
    [TestMethod]
    public async Task ChainApplyRequiresSubscriptionRolesButAllowsLocalCustomChain()
    {
        DownloadHandler download = new();
        using HttpClient http = new(download);
        using SubscriptionCache cache = new(Path.Combine(_root, "runtime", "v2"), http);
        FakeProcesses processes = new(_root);
        FakeClient client = new(["node-a"]);
        using ManagerCoordinator manager = new(_root, subscriptionCache: cache, processManager: processes, clientFactory: (_, _, _) => client);
        await manager.InitializeAsync();
        InstanceProfile instance = manager.Settings.Instances[0];
        PortBinding binding = instance.Bindings[0];
        instance.SubscriptionUrl = "https://unit.test/front";
        binding.Chain = new ChainSpec
        {
            Enabled = true,
            FrontMode = "subscription",
            LandingMode = "subscription",
            LandingSubscriptionUrl = "https://unit.test/landing"
        };

        OperationResult missingFront = await manager.ApplyInstanceAsync(instance.Id);
        Assert.IsFalse(missingFront.Success);
        StringAssert.Contains(missingFront.Message, "订阅前置节点");
        Assert.AreEqual(0, download.Calls);

        binding.Chain.FrontNode = "front-a";
        OperationResult missingLanding = await manager.ApplyInstanceAsync(instance.Id);
        Assert.IsFalse(missingLanding.Success);
        StringAssert.Contains(missingLanding.Message, "订阅落地节点");
        Assert.AreEqual(0, download.Calls);
        Assert.AreEqual(0, processes.Started);

        binding.Chain = new ChainSpec
        {
            Enabled = true,
            FrontMode = "local_port",
            FrontLocalPort = 7897,
            LandingMode = "custom",
            LandingSpec = "socks5://127.0.0.1:1080"
        };
        instance.SubscriptionUrl = "";
        OperationResult localCustom = await manager.ApplyInstanceAsync(instance.Id);
        Assert.IsTrue(localCustom.Success, localCustom.Status + ": " + localCustom.Message);
        Assert.AreEqual(0, download.Calls);
        Assert.IsTrue(File.Exists(instance.AppliedConfigPath));
        return;
    }

    /// <summary>订阅内容字节变化时不重算 applied.sha256，也不重建候选核心；Codex，2026-11-13。</summary>
    [TestMethod]
    public async Task SubscriptionContentChangeReusesAppliedConfigWithoutHashFile()
    {
        using MutableDownloadHandler download = new("proxies: [{name: '剩余流量：91.55 GB', type: socks5, server: 127.0.0.1, port: 1080}, {name: node-a, type: socks5, server: 127.0.0.1, port: 1081}]");
        using HttpClient http = new(download);
        using SubscriptionCache cache = new(Path.Combine(_root, "runtime", "v2"), http);
        FakeProcesses processes = new(_root);
        FakeClient client = new(["node-a"]);
        using ManagerCoordinator manager = new(_root, subscriptionCache: cache, processManager: processes, clientFactory: (_, _, _) => client, exitIpProbe: (_, _) => Task.FromResult("163.123.202.210"));
        await manager.InitializeAsync();

        InstanceProfile instance = manager.Settings.Instances[0];
        instance.SubscriptionUrl = "https://unit.test/subscription";
        instance.ExpectedExitIp = "163.123.202.210";
        instance.Bindings[0].Chain = new ChainSpec
        {
            Enabled = true,
            FrontMode = "subscription",
            FrontNode = "node-a",
            LandingMode = "custom",
            LandingSpec = "163.123.202.210:5495:user:pass"
        };
        await manager.SaveAsync();

        OperationResult firstApply = await manager.ApplyInstanceAsync(instance.Id);
        Assert.IsTrue(firstApply.Success, firstApply.Status + ": " + firstApply.Message);
        Assert.AreEqual("Applied", firstApply.Status);
        Assert.AreEqual(1, processes.Started);

        string fingerprintPath = Path.Combine(processes.GetInstanceDirectory(instance.Id), "applied.sha256");
        Assert.IsFalse(File.Exists(fingerprintPath), "新逻辑不应写入 applied.sha256");
        string sourcesPath = Path.Combine(Path.GetDirectoryName(instance.AppliedConfigPath)!, "sources.json");
        Assert.IsTrue(File.Exists(sourcesPath));

        // 模拟从旧版带 applied.sha256 且无 sources.json 的已应用配置升级，且订阅仅流量提示文本变化。
        File.Delete(sourcesPath);
        await File.WriteAllTextAsync(fingerprintPath, "legacy-hash-mismatch", Encoding.UTF8);
        download.Payload = "proxies: [{name: '剩余流量：90.53 GB', type: socks5, server: 127.0.0.1, port: 1080}, {name: node-a, type: socks5, server: 127.0.0.1, port: 1081}]";
        OperationResult refresh = await manager.LoadSubscriptionAsync(instance.Id, forceRefresh: true);
        Assert.IsTrue(refresh.Success, refresh.Status + ": " + refresh.Message);
        Assert.AreEqual(2, processes.Started);

        OperationResult secondApply = await manager.ApplyInstanceAsync(instance.Id);
        Assert.IsTrue(secondApply.Success, secondApply.Status + ": " + secondApply.Message);
        Assert.AreEqual("Unchanged", secondApply.Status);
        Assert.AreEqual(2, processes.Started, "订阅内容变化但结构未变时不得重建候选核心");
        Assert.IsFalse(File.Exists(fingerprintPath), "旧版 applied.sha256 应被清理");

        string locked = await manager.LockCurrentExitIpAsync(instance.Id, instance.Bindings[0].Id);
        Assert.AreEqual("163.123.202.210", locked);
        return;
    }

    /// <summary>结构设置或订阅地址改动但未重新应用时，锁定出口与配置校验必须拒绝放行；Codex，2026-11-13。</summary>
    [TestMethod]
    public async Task StructuralOrUrlChangeWithoutApplyIsRejected()
    {
        using MutableDownloadHandler download = new("proxies: [{name: node-a, type: socks5, server: 127.0.0.1, port: 1080}]");
        using HttpClient http = new(download);
        using SubscriptionCache cache = new(Path.Combine(_root, "runtime", "v2"), http);
        FakeProcesses processes = new(_root);
        FakeClient client = new(["node-a"]);
        using ManagerCoordinator manager = new(_root, subscriptionCache: cache, processManager: processes, clientFactory: (_, _, _) => client, exitIpProbe: (_, _) => Task.FromResult("1.2.3.4"));
        await manager.InitializeAsync();

        InstanceProfile instance = manager.Settings.Instances[0];
        instance.SubscriptionUrl = "https://unit.test/sub-a";
        instance.Bindings[0].Node = "node-a";
        await manager.SaveAsync();

        OperationResult applied = await manager.ApplyInstanceAsync(instance.Id);
        Assert.IsTrue(applied.Success, applied.Status + ": " + applied.Message);
        Assert.AreEqual(1, processes.Started);

        // 未应用即修改 DisableQuic，应被结构校验拦截。
        instance.Launch.DisableQuic = !instance.Launch.DisableQuic;
        InvalidOperationException quicMismatch = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => manager.LockCurrentExitIpAsync(instance.Id, instance.Bindings[0].Id));
        StringAssert.Contains(quicMismatch.Message, "重新应用");
        instance.Launch.DisableQuic = !instance.Launch.DisableQuic;

        // 未应用即修改订阅地址，sources.json 应检测到源地址变化并拦截；再应用则触发重建。
        instance.SubscriptionUrl = "https://unit.test/sub-b";
        InvalidOperationException urlMismatch = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => manager.LockCurrentExitIpAsync(instance.Id, instance.Bindings[0].Id));
        StringAssert.Contains(urlMismatch.Message, "重新应用");

        OperationResult reapplied = await manager.ApplyInstanceAsync(instance.Id);
        Assert.IsTrue(reapplied.Success, reapplied.Status + ": " + reapplied.Message);
        Assert.AreEqual("Applied", reapplied.Status);
        Assert.AreEqual(2, processes.Started);
        return;
    }

    /// <summary>出口 IP 探测内部超时抛出 TaskCanceledException 时应报告超时而非误报 Cancelled；Codex，2026-11-13。</summary>
    [TestMethod]
    public async Task InternalExitProbeTimeoutReportsFailedTimeoutInsteadOfCancelled()
    {
        using MutableDownloadHandler download = new("proxies: [{name: node-a, type: socks5, server: 127.0.0.1, port: 1080}]");
        using HttpClient http = new(download);
        using SubscriptionCache cache = new(Path.Combine(_root, "runtime", "v2"), http);
        FakeProcesses processes = new(_root);
        FakeClient client = new(["node-a"]);
        using CancellationTokenSource internalExpired = new();
        internalExpired.Cancel();
        using ManagerCoordinator manager = new(
            _root,
            subscriptionCache: cache,
            processManager: processes,
            clientFactory: (_, _, _) => client,
            exitIpProbe: (_, _) => Task.FromException<string>(new TaskCanceledException("HttpClient.Timeout of 4 seconds elapsing.", null, internalExpired.Token)));
        await manager.InitializeAsync();

        InstanceProfile instance = manager.Settings.Instances[0];
        instance.SubscriptionUrl = "https://unit.test/sub";
        instance.ExpectedExitIp = "163.123.202.210";
        instance.Bindings[0].Node = "node-a";
        await manager.SaveAsync();

        OperationResult timedOut = await manager.ApplyInstanceAsync(instance.Id, cancellationToken: CancellationToken.None);
        Assert.IsFalse(timedOut.Success);
        Assert.AreNotEqual("Cancelled", timedOut.Status);
        StringAssert.Contains(timedOut.Message, "超时");

        using CancellationTokenSource callerCancelled = new();
        callerCancelled.Cancel();
        OperationResult cancelled = await manager.ApplyInstanceAsync(instance.Id, cancellationToken: callerCancelled.Token);
        Assert.IsFalse(cancelled.Success);
        Assert.AreEqual("Cancelled", cancelled.Status);
        return;
    }

    /// <summary>允许同一测试切换订阅响应内容的本地处理器，不发起真实网络请求；Codex，2026-11-13。</summary>
    private sealed class MutableDownloadHandler(string initialPayload) : HttpMessageHandler
    {
        public string Payload { get; set; } = initialPayload;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(Payload, Encoding.UTF8)
            });
        }
    }

    /// <summary>提供固定的本地订阅原文，不发起网络连接；Codex，2026-11-12。</summary>
    private sealed class DownloadHandler : HttpMessageHandler
    {
        /// <summary>记录本测试中的本地快照获取次数；Codex，2026-11-12。</summary>
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            HttpResponseMessage response = new(HttpStatusCode.OK)
            {
                Content = new StringContent("proxies: [{name: node-a, type: socks5, server: 127.0.0.1, port: 1080}, {name: node-b, type: socks5, server: 127.0.0.1, port: 1081}]", Encoding.UTF8)
            };
            return Task.FromResult(response);
        }
    }

    /// <summary>记录候选核心生命周期并拒绝意外业务核心操作；Codex，2026-11-12。</summary>
    private sealed class FakeProcesses(string root) : ICoreProcessManager
    {
        public string RuntimeRoot => Path.Combine(root, "runtime", "v2");
        public int Started { get; private set; }
        public int Stopped { get; private set; }
        public int Ensured { get; private set; }
        public string CandidateConfig { get; private set; } = "";
        public IReadOnlyCollection<int> CandidatePorts { get; private set; } = [];

        public string GetInstanceDirectory(string instanceId)
        {
            return Path.Combine(RuntimeRoot, "instances", instanceId);
        }

        public Task EnsureRunningAsync(InstanceProfile instance, string configPath, CancellationToken cancellationToken)
        {
            Ensured++;
            return Task.CompletedTask;
        }

        public Task StopAsync(string instanceId, CancellationToken cancellationToken)
        {
            return Task.CompletedTask;
        }

        public Task ReconcileAsync(InstanceProfile instance, string configPath, CancellationToken cancellationToken)
        {
            throw new InvalidOperationException("目录加载和深度探测不能协调业务核心");
        }

        public Task StartIsolatedAsync(string runtimeId, string dataDirectory, string configPath, IReadOnlyCollection<int> ports, CancellationToken cancellationToken)
        {
            Started++;
            CandidateConfig = File.ReadAllText(configPath, Encoding.UTF8);
            CandidatePorts = ports.ToArray();
            return Task.CompletedTask;
        }

        public Task StopIsolatedAsync(string runtimeId, CancellationToken cancellationToken)
        {
            Stopped++;
            return Task.CompletedTask;
        }
    }

    /// <summary>提供节点目录、控制器启动延迟和选择读回；Codex，2026-11-12。</summary>
    private sealed class FakeClient(IReadOnlyList<string> nodeNames) : IMihomoClient
    {
        private readonly Dictionary<string, string> _selections = new(StringComparer.Ordinal);
        public int VersionTimeouts { get; init; }
        public int VersionReads { get; private set; }
        // 模拟控制器可读而 file provider 仍在初始化；Codex，2026-11-12。
        public int EmptyProviderReads { get; init; }
        public int ProviderReads { get; private set; }
        public TaskCompletionSource<bool> ProviderStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task ApplyConfigAsync(string absolutePath, CancellationToken cancellationToken, TimeSpan? requestBudget = null)
        {
            return Task.CompletedTask;
        }

        public Task<string?> GetSelectionAsync(string groupName, CancellationToken cancellationToken)
        {
            return Task.FromResult<string?>(_selections.GetValueOrDefault(groupName, "DIRECT"));
        }

        public Task SetSelectionAsync(string groupName, string node, CancellationToken cancellationToken)
        {
            if (!nodeNames.Contains(node, StringComparer.Ordinal) && node != "DIRECT" && node != "REJECT" && !node.StartsWith("EXIT_", StringComparison.Ordinal))
            {
                throw new InvalidDataException("节点不在当前 provider 目录");
            }

            _selections[groupName] = node;
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<MihomoConnection>> GetConnectionsAsync(CancellationToken cancellationToken)
        {
            return Task.FromResult<IReadOnlyList<MihomoConnection>>([]);
        }

        public Task CloseConnectionAsync(string id, CancellationToken cancellationToken)
        {
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<NodeInfo>> GetNodesAsync(CancellationToken cancellationToken)
        {
            return Task.FromResult<IReadOnlyList<NodeInfo>>(nodeNames.Select(static name => new NodeInfo(name, "Socks5")).ToArray());
        }

        public Task<IReadOnlyList<NodeInfo>> GetProviderNodesAsync(string providerName, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ProviderReads++;
            ProviderStarted.TrySetResult(true);
            if (ProviderReads <= EmptyProviderReads) { return Task.FromResult<IReadOnlyList<NodeInfo>>([]); }
            return GetNodesAsync(cancellationToken);
        }

        public Task<MihomoDelayResult> ProbeNodeAsync(string node, string targetUrl, CancellationToken cancellationToken)
        {
            return Task.FromResult(new MihomoDelayResult("reachable", "模拟延迟", 1f));
        }

        public Task<string> GetVersionAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            VersionReads++;
            if (VersionReads <= VersionTimeouts)
            {
                throw new TimeoutException("模拟核心控制器启动延迟");
            }

            return Task.FromResult("v1.19.30");
        }

        public void Dispose()
        {
            return;
        }
    }

}
