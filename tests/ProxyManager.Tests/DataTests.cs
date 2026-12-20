using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ProxyManager.Core;

namespace ProxyManager.Tests;

/// <summary>隔离临时根目录，不读取用户设置；Codex，2026-11-12。</summary>
[TestClass]
public sealed class DataTests
{
    private string root = "";

    [TestInitialize]
    public void Setup()
    {
        root = Path.Combine(Path.GetTempPath(), "proxy-v2-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return;
    }

    [TestCleanup]
    public void Cleanup()
    {
        string full = Path.GetFullPath(root);
        string prefix = Path.Combine(Path.GetTempPath(), "proxy-v2-test-");
        if (!full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) { throw new InvalidOperationException("临时目录越界"); }
        Directory.Delete(full, true);
        return;
    }

    [TestMethod]
    public async Task LegacyImportIsIsolatedAndIdempotent()
    {
        Directory.CreateDirectory(Path.Combine(root, "config"));
        string source = Path.Combine(root, "config", "settings.json");
        const string text = """{"subscriptionUrl":"https://example.invalid/sub","selectedNode":"中文🇨🇳","proxyPort":7899,"controllerPort":19090,"strictNoDirect":true,"disableQuic":false,"expectedExitIp":"203.0.113.5","portMappings":[{"port":7899,"node":"中文🇨🇳"}],"customInstances":[],"futureField":"preserved"}""";
        await File.WriteAllTextAsync(source, text, new UTF8Encoding(false));
        var store = new SettingsStore(root);
        ManagerSettings settings = await store.LoadAsync();
        Assert.AreEqual(2, settings.SchemaVersion);
        Assert.IsTrue(settings.Instances.Any(x => x.Kind == "chatgpt"));
        var main = settings.Instances.Single(x => x.Kind == "antigravity");
        Assert.AreEqual("中文🇨🇳", main.Bindings[0].Node);
        Assert.IsTrue(main.StrictNoDirect);
        Assert.IsFalse(main.Launch.DisableQuic);
        Assert.AreEqual("203.0.113.5", main.ExpectedExitIp);
        Assert.AreEqual(7899, main.Bindings[0].OriginalPort);
        Assert.IsTrue(main.Bindings[0].PreviewPort is >= 17880 and <= 17999);
        Assert.IsTrue(main.ControllerPort is >= 29090 and <= 29199);
        main.Name = "修改后的名称";
        await store.SaveAsync(settings);
        Assert.AreEqual("修改后的名称", (await store.LoadAsync()).Instances.Single(x => x.Id == main.Id).Name);
        Assert.AreEqual(text, await File.ReadAllTextAsync(source, Encoding.UTF8));
        return;
    }

    [TestMethod]
    public void UnsafeInstanceDirectoryIsRejected()
    {
        var store = new SettingsStore(root);
        Assert.ThrowsExactly<InvalidDataException>(() => store.GetInstanceDirectory("../outside"));
        return;
    }

    /// <summary>允许恢复旧版代理端口，同时继续拒绝端口重复；Codex，2026-11-12。</summary>
    [TestMethod]
    public async Task OriginalProxyPortsCanBeRestoredWithoutAllowingDuplicates()
    {
        var store = new SettingsStore(root);
        ManagerSettings settings = await store.LoadAsync();
        foreach (InstanceProfile profile in settings.Instances)
        {
            foreach (PortBinding binding in profile.Bindings) { binding.PreviewPort = binding.OriginalPort; }
        }
        await store.SaveAsync(settings);
        ManagerSettings loaded = await store.LoadAsync();
        Assert.IsTrue(loaded.Instances.SelectMany(item => item.Bindings).All(item => item.PreviewPort == item.OriginalPort));
        loaded.Instances[1].Bindings[0].PreviewPort = loaded.Instances[0].Bindings[0].PreviewPort;
        Assert.ThrowsExactly<InvalidDataException>(() => SettingsStore.Validate(loaded));
        return;
    }

    [TestMethod]
    public async Task CorruptPrimaryDoesNotOverwriteValidBackup()
    {
        var store = new SettingsStore(root);
        ManagerSettings settings = await store.LoadAsync();
        settings.Instances[0].Name = "有效备份";
        await store.SaveAsync(settings);
        settings.Instances[0].Name = "后续版本";
        await store.SaveAsync(settings);
        string primary = Path.Combine(store.DataRoot, "settings.json");
        await File.WriteAllTextAsync(primary, "{broken", new UTF8Encoding(false));
        ManagerSettings restored = await store.LoadAsync();
        Assert.AreEqual("有效备份", restored.Instances[0].Name);
        await store.SaveAsync(restored);
        Assert.AreEqual("有效备份", (await store.LoadAsync()).Instances[0].Name);
        Assert.IsTrue((await File.ReadAllTextAsync(primary + ".bak")).Contains("schemaVersion", StringComparison.Ordinal));
        return;
    }

    [TestMethod]
    public async Task DuplicatePortsAreRejectedBeforePersistence()
    {
        var store = new SettingsStore(root);
        ManagerSettings settings = await store.LoadAsync();
        settings.Instances[1].Bindings[0].PreviewPort = settings.Instances[0].Bindings[0].PreviewPort;
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => store.SaveAsync(settings));
        return;
    }

    [TestMethod]
    public async Task SameSubscriptionDownloadsOnceAndPreservesBytes()
    {
        byte[] bytes = Encoding.UTF8.GetBytes("proxies:\n  - name: 中文🇨🇳\n    type: socks5\n    server: 127.0.0.1\n    port: 18080\n");
        var handler = new DownloadHandler(bytes);
        using var client = new HttpClient(handler);
        var cache = new SubscriptionCache(Path.Combine(root, "cache"), client);
        Task<SubscriptionSnapshot>[] tasks = Enumerable.Range(0, 8).Select(_ => cache.GetAsync("https://example.invalid/sub", false)).ToArray();
        SubscriptionSnapshot[] results = await Task.WhenAll(tasks);
        Assert.AreEqual(1, handler.Calls);
        Assert.IsTrue(results.All(x => x.ContentPath == results[0].ContentPath));
        CollectionAssert.AreEqual(bytes, await File.ReadAllBytesAsync(results[0].ContentPath));
        await cache.PromoteAsync(results[0]);
        await cache.GetAsync("https://example.invalid/sub", false);
        Assert.AreEqual(1, handler.Calls);
        return;
    }

    [TestMethod]
    public async Task FailedRefreshDoesNotDestroyExistingSnapshot()
    {
        var handler = new DownloadHandler(Encoding.UTF8.GetBytes("proxies: []"));
        using var client = new HttpClient(handler);
        var cache = new SubscriptionCache(Path.Combine(root, "cache"), client);
        SubscriptionSnapshot good = await cache.GetAsync("https://example.invalid/sub", false);
        await cache.PromoteAsync(good);
        handler.Fail = true;
        try { await cache.GetAsync("https://example.invalid/sub", true); } catch (Exception) { }
        Assert.IsTrue(File.Exists(good.ContentPath));
        Assert.AreEqual("proxies: []", await File.ReadAllTextAsync(good.ContentPath));
        return;
    }

    [TestMethod]
    public async Task StrictConfigUsesNamedListenersAndImmutableProviders()
    {
        string input = Path.Combine(root, "source.yaml");
        await File.WriteAllTextAsync(input, "proxies: []", new UTF8Encoding(false));
        var profile = new InstanceProfile { Id = "cg", Kind = "chatgpt", ControllerPort = 29095, StrictNoDirect = true, SubscriptionUrl = "https://example.invalid/sub", Bindings = [new PortBinding { Id = "binding1", OriginalPort = 7900, PreviewPort = 17900, Node = "中文🇨🇳" }] };
        var snapshots = new Dictionary<string, SubscriptionSnapshot> { [profile.SubscriptionUrl] = new("key", input, DateTimeOffset.UtcNow) };
        string directory = Path.Combine(root, "instance");
        string first = ConfigGenerator.Generate(profile, directory, "test-secret", snapshots);
        string second = ConfigGenerator.Generate(profile, directory, "test-secret", snapshots);
        Assert.AreNotEqual(first, second);
        string yaml = await File.ReadAllTextAsync(first);
        StringAssert.Contains(yaml, "IN_binding1");
        StringAssert.Contains(yaml, "PORT_binding1");
        Assert.IsFalse(yaml.Contains("DIRECT", StringComparison.Ordinal));
        Assert.IsTrue(Path.GetFullPath(first).StartsWith(Path.GetFullPath(directory) + Path.DirectorySeparatorChar));
        return;
    }

    /// <summary>只模拟 HTTP，不发送网络请求；Codex，2026-11-12。</summary>
    private sealed class DownloadHandler(byte[] bytes) : HttpMessageHandler
    {
        public int Calls;
        public bool Fail;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            await Task.Delay(30, cancellationToken);
            return new HttpResponseMessage(Fail ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
        }
    }
}
