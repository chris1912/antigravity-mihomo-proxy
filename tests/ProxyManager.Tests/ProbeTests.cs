using System.Net;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ProxyManager.Core;

namespace ProxyManager.Tests;

/// <summary>出口锁定必须测候选监听器，不能误用业务端口；Codex，2026-11-12。</summary>
[TestClass]
public sealed class ProbeTests
{
    [TestMethod]
    public async Task PinMismatchUsesIsolatedPortAndPreservesExternalFront()
    {
        string root = Path.Combine(Path.GetTempPath(), "proxy-v2-probe-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            using var http = new HttpClient(new StubDownload());
            using var cache = new SubscriptionCache(root, http);
            const string url = "https://example.invalid/sub";
            SubscriptionSnapshot snapshot = await cache.GetAsync(url, false);
            var processes = new FakeProcesses(root);
            int measuredPort = 0;
            var probe = new ProbeService(root, cache, processes, (_, _, _) => new FakeClient(), (port, _) => { measuredPort = port; return Task.FromResult("203.0.113.1"); });
            var binding = new PortBinding { Id = "b", OriginalPort = 7899, PreviewPort = 17880, Chain = new ChainSpec { Enabled = true, FrontMode = "local_port", FrontLocalPort = 7897, LandingSpec = "socks5://127.0.0.1:1080" } };
            var instance = new InstanceProfile { Id = "main", ControllerPort = 29090, SubscriptionUrl = url, ExpectedExitIp = "203.0.113.2", Bindings = [binding] };
            ProbeResult result = await probe.ProbeAsync(instance, binding, "node-a", true, new Dictionary<string, SubscriptionSnapshot> { [url] = snapshot }, "fake-secret", CancellationToken.None);
            Assert.AreEqual("pin_mismatch", result.Status);
            Assert.AreNotEqual(binding.PreviewPort, measuredPort);
            Assert.IsTrue(measuredPort is >= 17880 and <= 17999);
            Assert.IsFalse(processes.Ports.Contains(7897));
            Assert.IsTrue(processes.Stopped);
            StringAssert.Contains(processes.Config, "7897");
        }
        finally
        {
            if (!Path.GetFullPath(root).StartsWith(Path.Combine(Path.GetTempPath(), "proxy-v2-probe-"), StringComparison.OrdinalIgnoreCase)) { throw new InvalidOperationException("临时目录越界"); }
            Directory.Delete(root, true);
        }
        return;
    }

    private sealed class StubDownload : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("proxies: [{name: node-a, type: socks5, server: 127.0.0.1, port: 1080}]", Encoding.UTF8) });
        }
    }

    /// <summary>记录隔离启动参数，不创建系统进程；Codex，2026-11-12。</summary>
    private sealed class FakeProcesses(string root) : ICoreProcessManager
    {
        public string RuntimeRoot => root;
        public IReadOnlyCollection<int> Ports = [];
        public bool Stopped;
        public string Config = "";
        public string GetInstanceDirectory(string id) { return Path.Combine(root, id); }
        public Task EnsureRunningAsync(InstanceProfile instance, string configPath, CancellationToken ct) { throw new InvalidOperationException("探测不能启动业务核心"); }
        public Task StopAsync(string id, CancellationToken ct) { throw new InvalidOperationException("探测不能停止业务核心"); }
        public Task ReconcileAsync(InstanceProfile instance, string path, CancellationToken ct) { throw new InvalidOperationException("探测不能恢复业务核心"); }
        public Task StartIsolatedAsync(string id, string dir, string path, IReadOnlyCollection<int> ports, CancellationToken ct)
        {
            Ports = ports;
            Config = File.ReadAllText(path, Encoding.UTF8);
            return Task.CompletedTask;
        }
        public Task StopIsolatedAsync(string id, CancellationToken ct) { Stopped = true; return Task.CompletedTask; }
    }

    /// <summary>模拟选择读回，让测试只覆盖编排边界；Codex，2026-11-12。</summary>
    private sealed class FakeClient : IMihomoClient
    {
        private readonly Dictionary<string, string> selections = [];
        public Task ApplyConfigAsync(string path, CancellationToken ct, TimeSpan? budget = null) { return Task.CompletedTask; }
        public Task<string?> GetSelectionAsync(string group, CancellationToken ct) { return Task.FromResult(selections.GetValueOrDefault(group)); }
        public Task SetSelectionAsync(string group, string node, CancellationToken ct) { selections[group] = node; return Task.CompletedTask; }
        public Task<IReadOnlyList<MihomoConnection>> GetConnectionsAsync(CancellationToken ct) { return Task.FromResult<IReadOnlyList<MihomoConnection>>([]); }
        public Task CloseConnectionAsync(string id, CancellationToken ct) { return Task.CompletedTask; }
        public Task<IReadOnlyList<NodeInfo>> GetNodesAsync(CancellationToken ct) { return Task.FromResult<IReadOnlyList<NodeInfo>>([new("node-a", "Socks5")]); }
        public Task<IReadOnlyList<NodeInfo>> GetProviderNodesAsync(string provider, CancellationToken ct) { return GetNodesAsync(ct); }
        public Task<MihomoDelayResult> ProbeNodeAsync(string node, string url, CancellationToken ct) { return Task.FromResult(new MihomoDelayResult("reachable", "本地模拟", 1)); }
        public Task<string> GetVersionAsync(CancellationToken ct) { return Task.FromResult("v1.19.30"); }
        public void Dispose() { return; }
    }
}
