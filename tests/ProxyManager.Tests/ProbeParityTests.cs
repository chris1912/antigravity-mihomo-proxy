using System.Net;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ProxyManager.Core;

namespace ProxyManager.Tests;

/// <summary>锁定旧版延迟探测应保留 404 原因的回归用例；Codex，2026-11-12。</summary>
[TestClass]
public sealed class ProbeParityTests
{
    /// <summary>认证响应与地区、远端异常分别展示，避免误称完整业务可用；Codex，2026-11-12。</summary>
    [TestMethod]
    [DataRow(403, "API key required", "auth_required")]
    [DataRow(400, "User location is not supported", "geo_error")]
    [DataRow(403, "unsupported_country_region_territory", "geo_error")]
    [DataRow(503, "unavailable", "server_error")]
    [DataRow(200, "{}", "reachable")]
    public void BusinessResponsesKeepAuthenticationAndRegionDistinct(int code, string body, string expected)
    {
        var method = typeof(ProbeService).GetMethod("ClassifyEndpointResponse", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
        var result = (ProbeResult)method.Invoke(null, [code, body, 25f])!;
        Assert.AreEqual(expected, result.Status);
        Assert.IsFalse(result.Message.Contains("业务可用", StringComparison.Ordinal));
        return;
    }

    /// <summary>实际固定核心必须通过 provider 路由测试节点，不改业务选择；Codex，2026-11-12。</summary>
    [TestMethod]
    public async Task RealProviderDelayWorksWithoutChangingBusinessSelection()
    {
        string root = Path.Combine(Path.GetTempPath(), "proxy-v2-provider-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var proxy = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        proxy.Start();
        int proxyPort = ((IPEndPoint)proxy.LocalEndpoint).Port;
        int controller = FindFreePort(29090, 29199);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        Task responder = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    using var socket = await proxy.AcceptTcpClientAsync(stop.Token);
                    await using var stream = socket.GetStream();
                    byte[] buffer = new byte[4096];
                    _ = await stream.ReadAsync(buffer.AsMemory(), stop.Token);
                    await Task.Delay(20, stop.Token);
                    await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 204 No Content\r\nConnection: close\r\n\r\n"), stop.Token);
                }
                catch (OperationCanceledException) { return; }
            }
            return;
        });
        System.Diagnostics.Process? core = null;
        try
        {
            string provider = Path.Combine(root, "nodes.yaml").Replace('\\', '/');
            await File.WriteAllTextAsync(provider, $"proxies: [{{name: '测试 Emoji 🌏', type: direct}}]", new UTF8Encoding(false));
            string config = Path.Combine(root, "config.yaml");
            await File.WriteAllTextAsync(config, $"external-controller: 127.0.0.1:{controller}\nproxy-providers:\n  subscription:\n    type: file\n    path: '{provider}'\nproxy-groups:\n  - name: TEST\n    type: select\n    use: [subscription]\nrules: ['MATCH,TEST']\n", new UTF8Encoding(false));
            string binary = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../mihomo.exe"));
            var start = new System.Diagnostics.ProcessStartInfo(binary) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (string arg in new[] { "-d", root, "-f", config }) { start.ArgumentList.Add(arg); }
            core = System.Diagnostics.Process.Start(start) ?? throw new InvalidOperationException("测试核心启动失败");
            Task output = core.StandardOutput.ReadToEndAsync();
            Task error = core.StandardError.ReadToEndAsync();
            using var client = new MihomoClient("http://127.0.0.1:" + controller);
            while (true)
            {
                try { if ((await client.GetNodesAsync(stop.Token)).Count > 0) { break; } }
                catch (Exception failure) when (failure is IOException or TimeoutException) { if (core.HasExited) { throw new InvalidOperationException(await core.StandardError.ReadToEndAsync()); } }
                await Task.Delay(50, stop.Token);
            }
            string? previous = await client.GetSelectionAsync("TEST", stop.Token);
            MihomoDelayResult wrong = await client.ProbeNodeAsync("测试 Emoji 🌏", $"http://127.0.0.1:{proxyPort}/204", stop.Token);
            Assert.AreEqual("node_not_found", wrong.Status);
            MihomoDelayResult correct = await client.ProbeProviderNodeAsync("subscription", "测试 Emoji 🌏", $"http://127.0.0.1:{proxyPort}/204", stop.Token);
            Assert.AreEqual("reachable", correct.Status, correct.Message);
            Assert.IsTrue(correct.Delay > 0);
            Assert.AreEqual(previous, await client.GetSelectionAsync("TEST", stop.Token));
            // 同一固定核心核对严格模式过滤真实 direct provider 节点及专属规则语法；Codex，2026-11-12。
            await File.WriteAllTextAsync(provider, "proxies: [{name: bypass, type: direct}, {name: proxied, type: socks5, server: 127.0.0.1, port: 1080}]", new UTF8Encoding(false));
            var binding = new PortBinding { Id = "strict", OriginalPort = 7899, PreviewPort = FindFreePort(17880, 17999), Node = "proxied" };
            var instance = new InstanceProfile { Id = "strict-instance", ControllerPort = controller, StrictNoDirect = true, SubscriptionUrl = "https://local.invalid/sub", Bindings = [binding] };
            string generated = ConfigGenerator.Generate(instance, root, "test-secret", new Dictionary<string, SubscriptionSnapshot> { [instance.SubscriptionUrl] = new("", provider, DateTimeOffset.UtcNow) });
            string yaml = await File.ReadAllTextAsync(generated);
            StringAssert.Contains(yaml, "AND,((NETWORK,UDP),(DST-PORT,443)),REJECT");
            StringAssert.Contains(yaml, "rule: RULE_strict");
            Assert.IsFalse(yaml.Contains("proxy: PORT_strict", StringComparison.Ordinal), "强制 proxy 会跳过 QUIC 拒绝规则");
            await client.ApplyConfigAsync(generated, stop.Token);
            using var strictClient = new MihomoClient("http://127.0.0.1:" + controller, "test-secret");
            IReadOnlyList<NodeInfo> filtered = await strictClient.GetNodesAsync(stop.Token);
            Assert.AreEqual(1, filtered.Count);
            Assert.AreEqual("proxied", filtered[0].Name);
            // 仅在临时配置将拒绝目标改为本机随机端口，验证 UDP 规则真生效且 TCP 不受该条件影响；Codex，2026-11-12。
            using var destination = new System.Net.Sockets.UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            using var sender = new System.Net.Sockets.UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            int destinationPort = ((IPEndPoint)destination.Client.LocalEndPoint!).Port;
            instance.StrictNoDirect = false;
            instance.Bindings[0].Node = "bypass";
            string blocked = ConfigGenerator.Generate(instance, root, "test-secret", new Dictionary<string, SubscriptionSnapshot> { [instance.SubscriptionUrl] = new("", provider, DateTimeOffset.UtcNow) });
            await File.WriteAllTextAsync(blocked, (await File.ReadAllTextAsync(blocked)).Replace("DST-PORT,443", "DST-PORT," + destinationPort), new UTF8Encoding(false));
            await strictClient.ApplyConfigAsync(blocked, stop.Token);
            await strictClient.SetSelectionAsync(binding.GroupName, "bypass", stop.Token);
            byte[] packet = [0, 0, 0, 1, 127, 0, 0, 1, (byte)(destinationPort >> 8), (byte)destinationPort, 65];
            await sender.SendAsync(packet, new IPEndPoint(IPAddress.Loopback, binding.PreviewPort), stop.Token);
            using (var rejectedBudget = new CancellationTokenSource(500))
            {
                try { await destination.ReceiveAsync(rejectedBudget.Token); Assert.Fail("禁用 QUIC 的 UDP 拒绝规则被固定策略组绕过"); }
                catch (OperationCanceledException) when (rejectedBudget.IsCancellationRequested) { }
            }
            instance.Launch.DisableQuic = false;
            string allowed = ConfigGenerator.Generate(instance, root, "test-secret", new Dictionary<string, SubscriptionSnapshot> { [instance.SubscriptionUrl] = new("", provider, DateTimeOffset.UtcNow) });
            await strictClient.ApplyConfigAsync(allowed, stop.Token);
            await strictClient.SetSelectionAsync(binding.GroupName, "bypass", stop.Token);
            await sender.SendAsync(packet, new IPEndPoint(IPAddress.Loopback, binding.PreviewPort), stop.Token);
            using var acceptedBudget = new CancellationTokenSource(2000);
            Assert.AreEqual(65, (await destination.ReceiveAsync(acceptedBudget.Token)).Buffer.Single());
        }
        finally
        {
            if (core is not null) { if (!core.HasExited) { core.Kill(); await core.WaitForExitAsync(); } core.Dispose(); }
            stop.Cancel(); proxy.Stop(); await responder;
            if (!Path.GetFullPath(root).StartsWith(Path.Combine(Path.GetTempPath(), "proxy-v2-provider-test-"), StringComparison.OrdinalIgnoreCase)) { throw new InvalidOperationException("测试目录越界"); }
            for (int attempt = 0; ; attempt++)
            {
                try { Directory.Delete(root, true); break; }
                catch (Exception failure) when (attempt < 10 && failure is IOException or UnauthorizedAccessException) { await Task.Delay(100); }
            }
        }
        return;
    }

    /// <summary>重现 provider 节点错误落入全局代理路由后被误报 network_error；Codex，2026-11-12。</summary>
    [TestMethod]
    public async Task MihomoDelayProbePreservesNodeNotFoundInsteadOfNetworkError()
    {
        using var handler = new NotFoundHandler();
        using var client = new MihomoClient("http://127.0.0.1:9090", handler: handler);
        MihomoDelayResult result = await client.ProbeNodeAsync("subscription node", "https://www.gstatic.com/generate_204", CancellationToken.None);

        Assert.AreEqual("node_not_found", result.Status);
        StringAssert.Contains(result.Message, "404");
        return;
    }

    /// <summary>为隔离配置分配未占用的 V2 测试端口；Codex，2026-11-12。</summary>
    private static int FindFreePort(int first, int last)
    {
        for (int port = first; port <= last; port++)
        {
            var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, port);
            try { listener.Start(); return port; }
            catch (System.Net.Sockets.SocketException) { }
            finally { listener.Stop(); }
        }
        throw new InvalidOperationException("测试端口池已用尽");
    }

    /// <summary>用固定 404 响应复现 Mihomo 对非全局代理名称的处理；Codex，2026-11-12。</summary>
    private sealed class NotFoundHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)
            {
                Content = new StringContent("{\"message\":\"Resource not found\"}", Encoding.UTF8, "application/json")
            });
        }
    }
}
