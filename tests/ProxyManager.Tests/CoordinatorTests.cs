using System.Net;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ProxyManager.Core;

namespace ProxyManager.Tests;

/// <summary>在假控制器验证切换提交、回滚与归属，不连接业务核心；Codex，2026-11-12。</summary>
[TestClass]
public sealed class CoordinatorTests
{
    private string root = "";
    [TestInitialize]
    public void Setup() { root = Path.Combine(Path.GetTempPath(), "proxy-v2-coordinator-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root); return; }
    [TestCleanup]
    public void Cleanup()
    {
        if (!Path.GetFullPath(root).StartsWith(Path.Combine(Path.GetTempPath(), "proxy-v2-coordinator-"), StringComparison.OrdinalIgnoreCase)) { throw new InvalidOperationException("临时路径越界"); }
        Directory.Delete(root, true);
        return;
    }

    [TestMethod]
    public async Task SuccessfulSwitchPersistsThenClosesOnlyOwnedIds()
    {
        var fake = new FakeClient();
        var processes = new FakeProcesses(root);
        using var manager = new ManagerCoordinator(root, processManager: processes, clientFactory: (_, _, _) => fake);
        await manager.InitializeAsync();
        var instance = Prepare(manager);
        var binding = instance.Bindings[0];
        fake.Connections = [new("owned", binding.PreviewPort, binding.InboundName), new("other", binding.PreviewPort + 1, "IN_other"), new("ambiguous", binding.PreviewPort, null)];
        OperationResult result = await manager.SwitchPortAsync(instance.Id, binding.Id, "new");
        Assert.IsTrue(result.Success);
        Assert.AreEqual("AppliedWithReconnectWarning", result.Status);
        CollectionAssert.AreEqual(new[] { "owned" }, fake.Closed.ToArray());
        Assert.AreEqual("new", (await new SettingsStore(root).LoadAsync()).Instances[0].Bindings[0].Node);
        Assert.AreEqual(0, processes.Started);
        Assert.AreEqual(0, fake.Reloads);
        return;
    }

    [TestMethod]
    public async Task ReadbackFailureRestoresOldSelectionAndDoesNotPersistNewNode()
    {
        var fake = new FakeClient { WrongNewReadback = true };
        using var manager = new ManagerCoordinator(root, processManager: new FakeProcesses(root), clientFactory: (_, _, _) => fake);
        await manager.InitializeAsync();
        var instance = Prepare(manager);
        await manager.SaveAsync();
        OperationResult result = await manager.SwitchPortAsync(instance.Id, instance.Bindings[0].Id, "new");
        Assert.IsFalse(result.Success);
        Assert.AreEqual("old", fake.Selected);
        Assert.AreEqual("old", (await new SettingsStore(root).LoadAsync()).Instances[0].Bindings[0].Node);
        Assert.AreEqual(0, fake.Closed.Count);
        return;
    }

    [TestMethod]
    public async Task UnconfirmedRollbackBlocksFollowingMutation()
    {
        var fake = new FakeClient { FailWrites = true };
        using var manager = new ManagerCoordinator(root, processManager: new FakeProcesses(root), clientFactory: (_, _, _) => fake);
        await manager.InitializeAsync();
        var instance = Prepare(manager);
        OperationResult result = await manager.SwitchPortAsync(instance.Id, instance.Bindings[0].Id, "new");
        Assert.AreEqual("NeedsReconcile", result.Status);
        Assert.IsTrue(instance.NeedsReconcile);
        int attempts = fake.Writes;
        Assert.IsFalse((await manager.SwitchPortAsync(instance.Id, instance.Bindings[0].Id, "another")).Success);
        Assert.AreEqual(attempts, fake.Writes);
        return;
    }

    /// <summary>新目录尚未应用时不能被仍在运行的旧核心节点覆盖；Codex，2026-11-12。</summary>
    [TestMethod]
    public async Task CatalogReadKeepsNewlyLoadedNodesInsteadOfOldCoreProvider()
    {
        var fake = new FakeClient();
        using var manager = new ManagerCoordinator(root, processManager: new FakeProcesses(root), clientFactory: (_, _, _) => fake);
        await manager.InitializeAsync();
        var instance = Prepare(manager);
        instance.SubscriptionUrl = "https://example.invalid/new-subscription";
        instance.CachedNodes = [new("new-catalog-only", "Socks5")];
        List<NodeInfo> nodes = await manager.GetNodesAsync(instance.Id);
        Assert.AreEqual("new-catalog-only", nodes.Single().Name);
        return;
    }

    private InstanceProfile Prepare(ManagerCoordinator manager)
    {
        InstanceProfile instance = manager.Settings.Instances[0];
        instance.Bindings[0].Node = "old";
        string file = Path.Combine(root, "runtime", "v2", "fake-applied.yaml");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, "# fake applied config");
        instance.AppliedConfigPath = file;
        return instance;
    }

    [TestMethod]
    public async Task PinnedSwitchNeverMutatesBusinessSelectorBeforeCandidatePasses()
    {
        var business = new FakeClient();
        var processes = new FakeProcesses(root);
        bool measuredCandidate = false;
        using var manager = new ManagerCoordinator(root, processManager: processes,
            clientFactory: (id, _, _) => id.StartsWith("candidate-", StringComparison.Ordinal) ? new FakeClient() : business,
            exitIpProbe: (port, _) => { measuredCandidate = port != 17880; return Task.FromResult("203.0.113.1"); });
        await manager.InitializeAsync();
        var instance = Prepare(manager);
        instance.ExpectedExitIp = "203.0.113.2";
        instance.SubscriptionUrl = "https://example.invalid/sub";
        string providers = Path.Combine(Path.GetDirectoryName(instance.AppliedConfigPath)!, "providers");
        Directory.CreateDirectory(providers);
        await File.WriteAllTextAsync(Path.Combine(providers, "subscription.yaml"), "proxies: [{name: old, type: direct}, {name: new, type: direct}]");
        OperationResult result = await manager.SwitchPortAsync(instance.Id, instance.Bindings[0].Id, "new");
        Assert.AreEqual("PinMismatch", result.Status);
        Assert.IsTrue(measuredCandidate);
        Assert.AreEqual(0, business.Writes);
        Assert.AreEqual("old", instance.Bindings[0].Node);
        return;
    }

    [TestMethod]
    public async Task QueuedSwitchesKeepOnlyNewestPendingRequest()
    {
        var fake = new FakeClient { PauseFirstWrite = true };
        using var manager = new ManagerCoordinator(root, processManager: new FakeProcesses(root), clientFactory: (_, _, _) => fake);
        await manager.InitializeAsync();
        var instance = Prepare(manager);
        string binding = instance.Bindings[0].Id;
        Task<OperationResult> first = manager.SwitchPortAsync(instance.Id, binding, "one");
        await fake.WriteEntered.Task;
        Task<OperationResult> superseded = manager.SwitchPortAsync(instance.Id, binding, "two");
        Task<OperationResult> newest = manager.SwitchPortAsync(instance.Id, binding, "three");
        fake.ReleaseWrite.TrySetResult(true);
        Assert.IsTrue((await first).Success);
        Assert.AreEqual("Superseded", (await superseded).Status);
        Assert.IsTrue((await newest).Success);
        Assert.AreEqual("three", instance.Bindings[0].Node);
        Assert.AreEqual(2, fake.Writes);
        return;
    }

    [TestMethod]
    public async Task EditingOneInstancePreservesOtherRuntimeReferences()
    {
        using var manager = new ManagerCoordinator(root);
        await manager.InitializeAsync();
        InstanceProfile untouched = manager.Settings.Instances[1];
        await manager.EditSettingsAsync(settings => settings.Instances[0].Name = "编辑名称");
        Assert.AreSame(untouched, manager.Settings.Instances[1]);
        Assert.AreEqual("编辑名称", manager.Settings.Instances[0].Name);
        return;
    }

    /// <summary>禁止切换路径意外启动或重载核心；Codex，2026-11-12。</summary>
    private sealed class FakeProcesses(string root) : ICoreProcessManager
    {
        public int Started;
        public string RuntimeRoot => Path.Combine(root, "runtime", "v2");
        public string GetInstanceDirectory(string id) { return Path.Combine(RuntimeRoot, "instances", id); }
        public Task EnsureRunningAsync(InstanceProfile instance, string path, CancellationToken token) { Started++; return Task.CompletedTask; }
        public Task StopAsync(string id, CancellationToken token) { return Task.CompletedTask; }
        public Task ReconcileAsync(InstanceProfile instance, string path, CancellationToken token) { return Task.CompletedTask; }
        public Task StartIsolatedAsync(string id, string dir, string path, IReadOnlyCollection<int> ports, CancellationToken token) { Started++; return Task.CompletedTask; }
        public Task StopIsolatedAsync(string id, CancellationToken token) { return Task.CompletedTask; }
    }

    /// <summary>可模拟部分生效与回滚失败的真实测试替身；Codex，2026-11-12。</summary>
    private sealed class FakeClient : IMihomoClient
    {
        public string Selected = "old";
        public bool WrongNewReadback;
        public bool FailWrites;
        public int Writes;
        public int Reloads;
        public bool PauseFirstWrite;
        public TaskCompletionSource<bool> WriteEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> ReleaseWrite = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<string> Closed = [];
        public IReadOnlyList<MihomoConnection> Connections = [];
        public Task ApplyConfigAsync(string path, CancellationToken token, TimeSpan? budget = null) { Reloads++; return Task.CompletedTask; }
        public Task<string?> GetSelectionAsync(string group, CancellationToken token) { return Task.FromResult<string?>(WrongNewReadback && Selected == "new" ? "wrong" : Selected); }
        public async Task SetSelectionAsync(string group, string node, CancellationToken token)
        {
            Writes++;
            if (PauseFirstWrite) { PauseFirstWrite = false; WriteEntered.TrySetResult(true); await ReleaseWrite.Task.WaitAsync(token); }
            if (FailWrites) { throw new IOException("模拟控制器写失败"); }
            Selected = node;
            return;
        }
        public Task<IReadOnlyList<MihomoConnection>> GetConnectionsAsync(CancellationToken token) { return Task.FromResult(Connections); }
        public Task CloseConnectionAsync(string id, CancellationToken token) { Closed.Add(id); return Task.CompletedTask; }
        public Task<IReadOnlyList<NodeInfo>> GetNodesAsync(CancellationToken token) { return Task.FromResult<IReadOnlyList<NodeInfo>>([new("old", "Socks5"), new("new", "Socks5")]); }
        public Task<IReadOnlyList<NodeInfo>> GetProviderNodesAsync(string provider, CancellationToken token) { return GetNodesAsync(token); }
        public Task<MihomoDelayResult> ProbeNodeAsync(string node, string url, CancellationToken token) { return Task.FromResult(new MihomoDelayResult("reachable", "模拟", 1)); }
        public Task<string> GetVersionAsync(CancellationToken token) { return Task.FromResult("v1.19.30"); }
        public void Dispose() { return; }
    }
}
