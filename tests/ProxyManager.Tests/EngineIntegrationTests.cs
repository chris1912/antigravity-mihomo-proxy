using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ProxyManager.Core;

namespace ProxyManager.Tests;

/// <summary>固定核心的回环集成检查，不发送外网流量；Codex，2026-11-12。</summary>
[TestClass]
public sealed class EngineIntegrationTests
{
    /// <summary>让固定核心解析生成器的严格双跳 YAML，不拨号；Codex，2026-11-12。</summary>
    [TestMethod]
    public async Task GeneratedStrictChainPassesPinnedSyntaxCheck()
    {
        string binary = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../mihomo.exe"));
        if (!File.Exists(binary)) { Assert.Inconclusive("未提供本地固定核心"); }
        string root = Path.Combine(Path.GetTempPath(), "proxy-v2-syntax-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var binding = new PortBinding { Id = "chain", OriginalPort = 7900, PreviewPort = 17880, Chain = new ChainSpec { Enabled = true, FrontMode = "local_port", FrontLocalPort = 7897, LandingSpec = "socks5://user:007@127.0.0.1:1080" } };
            var profile = new InstanceProfile { Id = "chatgpt", Kind = "chatgpt", StrictNoDirect = true, ControllerPort = 29090, Bindings = [binding] };
            string config = ConfigGenerator.Generate(profile, root, "fake-secret", new Dictionary<string, SubscriptionSnapshot>());
            var start = new ProcessStartInfo(binary) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (string arg in new[] { "-t", "-d", root, "-f", config }) { start.ArgumentList.Add(arg); }
            using Process process = Process.Start(start) ?? throw new InvalidOperationException("核心语法检查未启动");
            Task<string> output = process.StandardOutput.ReadToEndAsync();
            Task<string> error = process.StandardError.ReadToEndAsync();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try { await process.WaitForExitAsync(deadline.Token); }
            finally { if (!process.HasExited) { process.Kill(); await process.WaitForExitAsync(); } }
            Assert.AreEqual(0, process.ExitCode, await output + await error);
        }
        finally
        {
            if (!Path.GetFullPath(root).StartsWith(Path.Combine(Path.GetTempPath(), "proxy-v2-syntax-"), StringComparison.OrdinalIgnoreCase)) { throw new InvalidOperationException("测试目录越界"); }
            Directory.Delete(root, true);
        }
        return;
    }

    /// <summary>验证显式配置路径、选择读回和逐连接关闭；Codex，2026-11-12。</summary>
    [TestMethod]
    public async Task PinnedCoreReloadAndConnectionOwnership()
    {
        string binary = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../mihomo.exe"));
        if (!File.Exists(binary)) { Assert.Inconclusive("未提供本地固定核心"); }
        string root = Path.Combine(Path.GetTempPath(), "proxy-v2-engine-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        int controller = FreePort();
        int inbound = FreePort();
        while (inbound == controller) { inbound = FreePort(); }
        var echo = new TcpListener(IPAddress.Loopback, 0);
        echo.Start();
        int destination = ((IPEndPoint)echo.LocalEndpoint).Port;
        string initial = WriteConfig(root, "first.json", controller, inbound, "node-a");
        var info = new ProcessStartInfo(binary) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string argument in new[] { "-d", root, "-f", initial }) { info.ArgumentList.Add(argument); }
        using Process process = Process.Start(info) ?? throw new InvalidOperationException("无法启动测试核心");
        Task stdout = process.StandardOutput.ReadToEndAsync();
        Task stderr = process.StandardError.ReadToEndAsync();
        using var handler = new HttpClientHandler { UseProxy = false };
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://127.0.0.1:" + controller), Timeout = TimeSpan.FromSeconds(2) };
        http.DefaultRequestHeaders.Authorization = new("Bearer", "integration-secret");
        try
        {
            await WaitForController(http, process);
            using JsonDocument version = JsonDocument.Parse(await http.GetStringAsync("/version"));
            Assert.AreEqual("v1.19.30", version.RootElement.GetProperty("version").GetString());
            string next = WriteConfig(root, "second.json", controller, inbound, "node-b");
            using var reload = await http.PutAsync("/configs?force=true", new StringContent(JsonSerializer.Serialize(new { path = next }), Encoding.UTF8, "application/json"));
            Assert.AreEqual(HttpStatusCode.NoContent, reload.StatusCode);
            using var selected = await http.PutAsync("/proxies/TEST", new StringContent("{\"name\":\"node-b\"}", Encoding.UTF8, "application/json"));
            Assert.AreEqual(HttpStatusCode.NoContent, selected.StatusCode);
            using JsonDocument group = JsonDocument.Parse(await http.GetStringAsync("/proxies/TEST"));
            Assert.AreEqual("node-b", group.RootElement.GetProperty("now").GetString());
            using JsonDocument provider = JsonDocument.Parse(await http.GetStringAsync("/providers/proxies/nodes"));
            Assert.AreEqual("node-b", provider.RootElement.GetProperty("proxies")[0].GetProperty("name").GetString());
            using var tunnel = new TcpClient();
            await tunnel.ConnectAsync(IPAddress.Loopback, inbound);
            byte[] connect = Encoding.ASCII.GetBytes($"CONNECT 127.0.0.1:{destination} HTTP/1.1\r\nHost: 127.0.0.1:{destination}\r\n\r\n");
            await tunnel.GetStream().WriteAsync(connect);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using TcpClient destinationClient = await echo.AcceptTcpClientAsync(timeout.Token);
            byte[] response = new byte[1024];
            int read = await tunnel.GetStream().ReadAsync(response, timeout.Token);
            StringAssert.Contains(Encoding.ASCII.GetString(response, 0, read), "200");
            using JsonDocument connections = JsonDocument.Parse(await http.GetStringAsync("/connections"));
            JsonElement connection = connections.RootElement.GetProperty("connections").EnumerateArray().Single(c => c.GetProperty("metadata").GetProperty("inboundName").GetString() == "v2-test-listener");
            Assert.AreEqual(inbound.ToString(), connection.GetProperty("metadata").GetProperty("inboundPort").GetString());
            string id = connection.GetProperty("id").GetString() ?? throw new InvalidDataException("连接无ID");
            using var close = await http.DeleteAsync("/connections/" + Uri.EscapeDataString(id));
            Assert.AreEqual(HttpStatusCode.NoContent, close.StatusCode);
            using JsonDocument after = JsonDocument.Parse(await http.GetStringAsync("/connections"));
            JsonElement remaining = after.RootElement.GetProperty("connections");
            Assert.IsTrue(remaining.ValueKind == JsonValueKind.Null || !remaining.EnumerateArray().Any(c => c.GetProperty("id").GetString() == id));
        }
        finally
        {
            echo.Stop();
            if (!process.HasExited) { process.Kill(); await process.WaitForExitAsync(); }
            await Task.WhenAll(stdout, stderr);
            string safeRoot = Path.GetFullPath(root);
            if (!safeRoot.StartsWith(Path.Combine(Path.GetTempPath(), "proxy-v2-engine-"), StringComparison.OrdinalIgnoreCase)) { throw new InvalidOperationException("临时路径越界"); }
            Directory.Delete(safeRoot, true);
        }
        return;
    }

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static string WriteConfig(string root, string name, int controller, int inbound, string node)
    {
        string provider = Path.Combine(root, name + ".nodes.json");
        File.WriteAllText(provider, JsonSerializer.Serialize(new { proxies = new[] { new { name = node, type = "direct" } } }), new UTF8Encoding(false));
        var config = new Dictionary<string, object?>
        {
            ["external-controller"] = "127.0.0.1:" + controller,
            ["secret"] = "integration-secret",
            ["allow-lan"] = false,
            ["bind-address"] = "127.0.0.1",
            ["listeners"] = new[] { new { name = "v2-test-listener", type = "mixed", listen = "127.0.0.1", port = inbound, proxy = "TEST" } },
            ["proxy-providers"] = new Dictionary<string, object> { ["nodes"] = new { type = "file", path = provider } },
            ["proxy-groups"] = new[] { new { name = "TEST", type = "select", use = new[] { "nodes" } } },
            ["rules"] = new[] { "MATCH,TEST" }
        };
        string path = Path.Combine(root, name);
        File.WriteAllText(path, JsonSerializer.Serialize(config), new UTF8Encoding(false));
        return path;
    }

    private static async Task WaitForController(HttpClient http, Process process)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!deadline.IsCancellationRequested)
        {
            if (process.HasExited) { throw new InvalidOperationException("测试核心提前退出"); }
            try { using var response = await http.GetAsync("/version", deadline.Token); if (response.IsSuccessStatusCode) { return; } }
            catch (HttpRequestException) { }
            await Task.Delay(100, deadline.Token);
        }
        throw new TimeoutException("测试核心就绪超时");
    }
}
