using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ProxyManager.Core;

namespace ProxyManager.Tests;

/// <summary>控制器协议与连接归属的无网络回归；Codex，2026-11-12。</summary>
[TestClass]
public sealed class ControllerTests
{
    [TestMethod]
    public async Task NoContentResponsesAreAcceptedAndAuthorizationIsSent()
    {
        var handler = new RecordingHandler();
        using var client = new MihomoClient("http://127.0.0.1:29090", "fake-secret", handler);
        await client.SetSelectionAsync("中文🇨🇳", "节点 A", CancellationToken.None);
        Assert.AreEqual("Bearer fake-secret", handler.Authorization);
        Assert.AreEqual(HttpMethod.Put, handler.Method);
        using JsonDocument selection = JsonDocument.Parse(handler.Body);
        Assert.AreEqual("节点 A", selection.RootElement.GetProperty("name").GetString());
        await client.CloseConnectionAsync("test-id", CancellationToken.None);
        StringAssert.Contains(handler.Path, "connections/test-id");
        Assert.AreNotEqual("/connections", handler.Path);
        return;
    }

    [TestMethod]
    public async Task ReloadAlwaysSendsExplicitAbsolutePath()
    {
        var handler = new RecordingHandler();
        using var client = new MihomoClient("http://127.0.0.1:29090", handler: handler);
        string path = Path.Combine(Path.GetTempPath(), "fake-generation", "mihomo.yaml");
        await client.ApplyConfigAsync(path, CancellationToken.None);
        using JsonDocument body = JsonDocument.Parse(handler.Body);
        Assert.AreEqual(Path.GetFullPath(path), body.RootElement.GetProperty("path").GetString());
        StringAssert.Contains(handler.Path, "configs?force=true");
        return;
    }

    [TestMethod]
    [DataRow("{\"id\":\"a\",\"metadata\":{\"inboundPort\":\"17880\",\"inboundName\":\"IN_b\"}}", true)]
    [DataRow("{\"id\":\"a\",\"metadata\":{\"inboundPort\":17880,\"inboundName\":\"IN_b\"}}", true)]
    [DataRow("{\"id\":\"a\",\"metadata\":{\"inboundPort\":\"17881\",\"inboundName\":\"IN_b\"}}", false)]
    [DataRow("{\"id\":\"a\",\"metadata\":{\"inboundPort\":\"17880\",\"inboundName\":\"IN_other\"}}", false)]
    [DataRow("{\"id\":\"a\",\"metadata\":{\"inboundPort\":\"0\"}}", false)]
    [DataRow("{\"id\":\"a\"}", false)]
    public void ConnectionOwnershipRejectsAmbiguity(string json, bool expected)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        var binding = new PortBinding { Id = "b", PreviewPort = 17880 };
        Assert.AreEqual(expected, MihomoClient.TryGetOwnedConnectionId(document.RootElement, binding, out string? id));
        Assert.AreEqual(expected ? "a" : null, id);
        return;
    }

    [TestMethod]
    public void RemoteControllerIsRejected()
    {
        Assert.ThrowsExactly<ArgumentException>(() => new MihomoClient("http://example.invalid:9090"));
        return;
    }

    [TestMethod]
    public async Task CallerCancellationStopsPendingRequest()
    {
        var handler = new PendingHandler();
        using var client = new MihomoClient("http://127.0.0.1:29090", handler: handler);
        using var cancellation = new CancellationTokenSource();
        Task<string> request = client.GetVersionAsync(cancellation.Token);
        await handler.Started.Task;
        cancellation.Cancel();
        bool canceled = false;
        try { await request; } catch (OperationCanceledException) { canceled = true; }
        Assert.IsTrue(canceled);
        return;
    }

    /// <summary>通过握手准确取消在途请求；Codex，2026-11-12。</summary>
    private sealed class PendingHandler : HttpMessageHandler
    {
        public TaskCompletionSource<bool> Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Started.TrySetResult(true);
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException("取消后的请求不得返回成功");
        }
    }

    /// <summary>记录请求而不访问控制器；Codex，2026-11-12。</summary>
    private sealed class RecordingHandler : HttpMessageHandler
    {
        public string Body = "";
        public string Path = "";
        public string Authorization = "";
        public HttpMethod? Method;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Path = request.RequestUri?.PathAndQuery ?? "";
            Method = request.Method;
            Authorization = request.Headers.Authorization?.ToString() ?? "";
            Body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.NoContent) { Content = new StringContent("", Encoding.UTF8) };
        }
    }
}
