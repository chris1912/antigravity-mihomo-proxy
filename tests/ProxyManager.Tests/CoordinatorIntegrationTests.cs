using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ProxyManager.Core;

namespace ProxyManager.Tests;

/// <summary>从缓存到候选验证再到生效的真实回环闭环；Codex，2026-11-12。</summary>
[TestClass]
public sealed class CoordinatorIntegrationTests
{
    /// <summary>只运行复制到临时项目的固定核心，不加载真实订阅；Codex，2026-11-12。</summary>
    [TestMethod]
    public async Task RealCoordinatorAppliesSwitchesAndStopsOnlyItsOwnCore()
    {
        string binary = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../mihomo.exe"));
        if (!File.Exists(binary)) { Assert.Inconclusive("需提供固定核心"); }
        string root = Path.Combine(Path.GetTempPath(), "proxy-v2-full-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        File.Copy(binary, Path.Combine(root, "mihomo.exe"));
        LocalDownload download = new();
        using var http = new HttpClient(download);
        using var cache = new SubscriptionCache(Path.Combine(root, "runtime", "v2"), http);
        using var manager = new ManagerCoordinator(root, subscriptionCache: cache);
        string id = "";
        try
        {
            await manager.InitializeAsync();
            InstanceProfile instance = manager.Settings.Instances[0];
            id = instance.Id;
            instance.SubscriptionUrl = "https://example.invalid/local-fixture";
            instance.Bindings[0].Node = "old";
            OperationResult applied = await manager.ApplyInstanceAsync(id);
            Assert.IsTrue(applied.Success, applied.Status + ": " + applied.Message);
            Assert.IsTrue(File.Exists(instance.AppliedConfigPath));
            string manifestPath = Path.Combine(root, "runtime", "v2", "manifests", id + ".json");
            string originalManifest = await File.ReadAllTextAsync(manifestPath, Encoding.UTF8);
            OperationResult switched = await manager.SwitchPortAsync(id, instance.Bindings[0].Id, "new");
            Assert.IsTrue(switched.Success, switched.Status + ": " + switched.Message);
            Assert.AreEqual(originalManifest, await File.ReadAllTextAsync(manifestPath, Encoding.UTF8));
            Assert.AreEqual("new", instance.Bindings[0].Node);
            List<float> elapsed = [];
            for (int index = 0; index < 20; index++)
            {
                var watch = Stopwatch.StartNew();
                OperationResult repeated = await manager.SwitchPortAsync(id, instance.Bindings[0].Id, index % 2 == 0 ? "old" : "new");
                Assert.IsTrue(repeated.Success, repeated.Message);
                elapsed.Add((float)watch.Elapsed.TotalMilliseconds);
            }
            elapsed.Sort();
            float p95 = elapsed[18];
            Assert.IsTrue(p95 < 1000f, "本地健康控制器普通切换 P95 超过 1 秒");
            string metrics = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../.codex/sol-luna-runs/2026-11-12-v2/performance.json"));
            Directory.CreateDirectory(Path.GetDirectoryName(metrics)!);
            await File.WriteAllTextAsync(metrics, JsonSerializer.Serialize(new { sampleCount = elapsed.Count, switchP95Ms = p95, minimumMs = elapsed[0], maximumMs = elapsed[^1], scope = "loopback-only synthetic nodes; no remote service calls" }), new UTF8Encoding(false));
            await manager.ReconcileAsync(id);
            Assert.IsFalse(instance.NeedsReconcile);
            // 同名节点的服务器端口变化必须重载快照，不能按结构未变提前返回；Codex，2026-11-14。
            string previousGeneration = instance.AppliedConfigPath;
            download.Revision = 1;
            Assert.IsTrue((await manager.LoadSubscriptionAsync(id, true)).Success);
            OperationResult refreshed = await manager.ApplyInstanceAsync(id);
            Assert.IsTrue(refreshed.Success, refreshed.Message);
            Assert.AreNotEqual(previousGeneration, instance.AppliedConfigPath);
            string activeProvider = Path.Combine(Path.GetDirectoryName(instance.AppliedConfigPath)!, "providers", "subscription.yaml");
            StringAssert.Contains(await File.ReadAllTextAsync(activeProvider), "1081");
            Assert.AreEqual(originalManifest, await File.ReadAllTextAsync(manifestPath, Encoding.UTF8));

            // 错误候选预检不得停止外部监听或本实例正在工作的核心；Codex，2026-11-14。
            using var occupied = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
            occupied.Start();
            int occupiedPort = ((IPEndPoint)occupied.LocalEndpoint).Port;
            InstanceProfile invalid = JsonDefaults.Clone(instance);
            invalid.Bindings[0].PreviewPort = occupiedPort;
            invalid.Bindings[0].Node = "missing-node";
            Assert.IsFalse((await manager.ValidateProfileForApplyAsync(invalid)).Success);
            Assert.IsTrue(occupied.Server.IsBound);
            Assert.AreEqual(originalManifest, await File.ReadAllTextAsync(manifestPath, Encoding.UTF8));
            await manager.StopInstanceAsync(id);
            Assert.IsFalse(File.Exists(manifestPath));
        }
        finally
        {
            await CleanupOwnedTestProcesses(root);
            if (!Path.GetFullPath(root).StartsWith(Path.Combine(Path.GetTempPath(), "proxy-v2-full-"), StringComparison.OrdinalIgnoreCase)) { throw new InvalidOperationException("测试目录越界"); }
            for (int attempt = 0; ; attempt++)
            {
                try { Directory.Delete(root, true); break; }
                catch (Exception error) when (attempt < 10 && error is IOException or UnauthorizedAccessException) { await Task.Delay(100); }
            }
        }
        return;
    }

    /// <summary>仅清理本测试复制映像且启动时间吻合的进程；Codex，2026-11-12。</summary>
    private static async Task CleanupOwnedTestProcesses(string root)
    {
        string directory = Path.Combine(root, "runtime", "v2", "manifests");
        if (!Directory.Exists(directory)) { return; }
        foreach (string file in Directory.GetFiles(directory, "*.json"))
        {
            using JsonDocument document = JsonDocument.Parse(await File.ReadAllTextAsync(file, Encoding.UTF8));
            JsonElement manifest = document.RootElement;
            int pid = manifest.GetProperty("processId").GetInt32();
            DateTimeOffset started = manifest.GetProperty("startedAt").GetDateTimeOffset();
            try
            {
                using Process process = Process.GetProcessById(pid);
                if (process.StartTime.ToUniversalTime() == started.UtcDateTime && string.Equals(process.MainModule?.FileName, Path.Combine(root, "mihomo.exe"), StringComparison.OrdinalIgnoreCase))
                {
                    process.Kill();
                    await process.WaitForExitAsync();
                }
            }
            catch (ArgumentException) { }
        }
        return;
    }

    private sealed class LocalDownload : HttpMessageHandler
    {
        // 只改变同名节点的目标地址，模拟订阅更新；Codex，2026-11-14。
        public int Revision { get; set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            string content = JsonSerializer.Serialize(new { proxies = new[] { new { name = "old", type = "socks5", server = "127.0.0.1", port = 1080 + Revision }, new { name = "new", type = "socks5", server = "127.0.0.1", port = 1080 + Revision } } });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(content, Encoding.UTF8) });
        }
    }
}
