using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Windows.Threading;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ProxyManager.Core;
using ProxyManager.Desktop;

namespace ProxyManager.Tests;

/// <summary>固定 Mihomo 与回环代理验证实际两跳流量；Codex，2026-11-14。</summary>
[TestClass]
public sealed class ChainFlowIntegrationTests
{
    /// <summary>证明两入口都经前置和落地；切换一组时另一入口的活动隧道仍可用；Codex，2026-11-14。</summary>
    [TestMethod]
    public async Task PinnedCoreTraversesTwoHopsAndKeepsOtherInboundAliveAcrossSelectionChange()
    {
        string binary = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../mihomo.exe"));
        if (!File.Exists(binary)) { Assert.Inconclusive("未提供本地固定核心"); }

        string root = Path.Combine(Path.GetTempPath(), "proxy-v2-chain-flow-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(30));
        await using RecordingHttpConnectProxy frontA = new();
        await using RecordingHttpConnectProxy frontB = new();
        await using RecordingHttpConnectProxy exit = new();
        using TcpListener destinationA = new(IPAddress.Loopback, 0);
        using TcpListener destinationB = new(IPAddress.Loopback, 0);
        destinationA.Start();
        destinationB.Start();
        int destinationPortA = ((IPEndPoint)destinationA.LocalEndpoint).Port;
        int destinationPortB = ((IPEndPoint)destinationB.LocalEndpoint).Port;
        HashSet<int> reserved = [frontA.Port, frontB.Port, exit.Port, destinationPortA, destinationPortB];
        int controllerPort = FindAvailablePort(29090, 29199, reserved);
        int inboundPortA = FindAvailablePort(17880, 17999, reserved);
        int inboundPortB = FindAvailablePort(17880, 17999, reserved);
        const string payloadA = "chain-flow-a";
        const string payloadB = "chain-flow-b";
        Task<string>? destinationTaskA = null;
        Task<string>? destinationTaskB = null;
        Process? process = null;
        Task<string>? stdout = null;
        Task<string>? stderr = null;

        try
        {
            destinationTaskA = ReceiveAndRespondAsync(destinationA, payloadA, deadline.Token);
            destinationTaskB = ReceiveAndRespondAsync(destinationB, payloadB, deadline.Token);
            string subscriptionUrl = "https://local.invalid/proxies";
            string providerPath = Path.Combine(root, "controlled-nodes.yaml");
            string provider = $"proxies:\n  - name: first-hop-a\n    type: http\n    server: 127.0.0.1\n    port: {frontA.Port}\n  - name: first-hop-b\n    type: http\n    server: 127.0.0.1\n    port: {frontB.Port}\n";
            await File.WriteAllTextAsync(providerPath, provider, new UTF8Encoding(false), deadline.Token);

            PortBinding bindingA = new()
            {
                Id = "chain_a",
                OriginalPort = 7901,
                PreviewPort = inboundPortA,
                Node = "first-hop-a",
                Chain = new ChainSpec { Enabled = true, FrontMode = "subscription", LandingMode = "custom", LandingSpec = $"http://127.0.0.1:{exit.Port}" }
            };
            PortBinding bindingB = new()
            {
                Id = "chain_b",
                OriginalPort = 7902,
                PreviewPort = inboundPortB,
                Node = "first-hop-a",
                Chain = new ChainSpec { Enabled = true, FrontMode = "subscription", FrontNode = "first-hop-a", LandingMode = "custom", LandingSpec = $"http://127.0.0.1:{exit.Port}" }
            };
            InstanceProfile profile = new()
            {
                Id = "chain-flow",
                Kind = "general",
                SubscriptionUrl = subscriptionUrl,
                ControllerPort = controllerPort,
                StrictNoDirect = true,
                Launch = new LaunchProfile { DisableQuic = true },
                Bindings = [bindingA, bindingB]
            };
            IReadOnlyDictionary<string, SubscriptionSnapshot> snapshots = new Dictionary<string, SubscriptionSnapshot>(StringComparer.Ordinal)
            {
                [subscriptionUrl] = new SubscriptionSnapshot("local-fixture", providerPath, DateTimeOffset.UtcNow)
            };
            string config = ConfigGenerator.Generate(profile, root, "chain-flow-secret", snapshots);
            IDictionary<string, string> selections = ConfigGenerator.GetSelections(profile);
            Assert.AreEqual("first-hop-a", selections[ConfigGenerator.FrontGroup(bindingA)], "空的链路前置应回退到该绑定的已选节点");
            string generatedYaml = await File.ReadAllTextAsync(config, Encoding.UTF8, deadline.Token);
            StringAssert.Contains(generatedYaml, "exclude-type: direct");
            StringAssert.Contains(generatedYaml, "AND,((NETWORK,UDP),(DST-PORT,443)),REJECT");

            ProcessStartInfo start = new(binary) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (string argument in new[] { "-d", root, "-f", config }) { start.ArgumentList.Add(argument); }
            process = Process.Start(start) ?? throw new InvalidOperationException("固定核心未启动");
            stdout = process.StandardOutput.ReadToEndAsync();
            stderr = process.StandardError.ReadToEndAsync();
            using HttpClientHandler handler = new() { UseProxy = false };
            using HttpClient http = new(handler)
            {
                BaseAddress = new Uri("http://127.0.0.1:" + controllerPort),
                Timeout = TimeSpan.FromSeconds(2)
            };
            http.DefaultRequestHeaders.Authorization = new("Bearer", "chain-flow-secret");
            await WaitForControllerAsync(http, process, deadline.Token);
            using JsonDocument version = JsonDocument.Parse(await http.GetStringAsync("/version", deadline.Token));
            Assert.AreEqual("v1.19.30", version.RootElement.GetProperty("version").GetString());

            foreach ((string group, string selection) in selections)
            {
                await SelectAsync(http, group, selection, deadline.Token);
            }

            using TcpClient heldTunnel = await OpenTunnelAsync(inboundPortB, destinationPortB, deadline.Token);
            await SelectAsync(http, ConfigGenerator.FrontGroup(bindingA), "first-hop-b", deadline.Token);
            Assert.AreEqual("first-hop-b", await ReadSelectionAsync(http, ConfigGenerator.FrontGroup(bindingA), deadline.Token));
            Assert.AreEqual("first-hop-a", await ReadSelectionAsync(http, ConfigGenerator.FrontGroup(bindingB), deadline.Token));

            using TcpClient newTunnel = await OpenTunnelAsync(inboundPortA, destinationPortA, deadline.Token);
            await CompletePayloadExchangeAsync(newTunnel, payloadA, destinationTaskA, deadline.Token);
            Assert.IsTrue(frontB.Targets.Contains("127.0.0.1:" + exit.Port), "切换后的第一跳未连接到落地代理");
            Assert.IsTrue(exit.Targets.Contains("127.0.0.1:" + destinationPortA), "落地代理未连接到目标服务");

            await CompletePayloadExchangeAsync(heldTunnel, payloadB, destinationTaskB, deadline.Token);
            Assert.IsTrue(frontA.Targets.Contains("127.0.0.1:" + exit.Port), "第二入口未保留经第一跳到落地代理的连接");
            Assert.IsTrue(exit.Targets.Contains("127.0.0.1:" + destinationPortB), "第二入口的目标流量未从落地代理到达");
            Assert.IsTrue(frontA.Failures.IsEmpty && frontB.Failures.IsEmpty && exit.Failures.IsEmpty, "受控代理收到无效 CONNECT 请求");
        }
        finally
        {
            deadline.Cancel();
            if (process is not null && !process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
            }

            if (stdout is not null && stderr is not null) { await Task.WhenAll(stdout, stderr); }
            await ObserveCleanupAsync(destinationTaskA);
            await ObserveCleanupAsync(destinationTaskB);
            string safeRoot = Path.GetFullPath(root);
            if (!safeRoot.StartsWith(Path.Combine(Path.GetTempPath(), "proxy-v2-chain-flow-"), StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("集成测试临时路径越界");
            }

            Directory.Delete(safeRoot, true);
        }

        return;
    }

    /// <summary>验证落地 URI、host:port:user:pass 和单节点 YAML 都保留凭据与拨号覆盖；Codex，2026-11-14。</summary>
    [TestMethod]
    public void CustomLandingFormsPreserveCredentialsAndFrontDialer()
    {
        Dictionary<string, object?> uri = LandingNodeParser.Parse("socks5://alice:p%40ss@127.0.0.1:1080", "uri-exit", "front");
        Assert.AreEqual("p@ss", uri["password"]);
        Assert.AreEqual("front", uri["dialer-proxy"]);
        Assert.AreEqual(true, uri["udp"]);

        Dictionary<string, object?> socksAlias = LandingNodeParser.Parse("socks://127.0.0.1:1083", "alias-exit", "front");
        Assert.AreEqual("socks5", socksAlias["type"]);
        Assert.AreEqual(true, socksAlias["udp"]);

        Dictionary<string, object?> hostPort = LandingNodeParser.Parse("127.0.0.1:1081:alice:p:with:colon", "text-exit", "front");
        Assert.AreEqual("p:with:colon", hostPort["password"]);
        Assert.AreEqual("front", hostPort["dialer-proxy"]);
        Assert.AreEqual(true, hostPort["udp"]);

        Dictionary<string, object?> hostPortWithoutCredentials = LandingNodeParser.Parse("127.0.0.1:1084", "open-exit", "front");
        Assert.IsFalse(hostPortWithoutCredentials.ContainsKey("username"));
        Assert.AreEqual(true, hostPortWithoutCredentials["udp"]);

        Dictionary<string, object?> yaml = LandingNodeParser.Parse("type: http\nserver: 127.0.0.1\nport: 1082\nusername: \"true\"\npassword: \"007\"\n", "yaml-exit", "front");
        Assert.AreEqual("007", yaml["password"]);
        Assert.AreEqual("front", yaml["dialer-proxy"]);
        return;
    }

    /// <summary>复测失败后不复用两分钟前的旧通过记录；Codex，2026-11-14。</summary>
    [TestMethod]
    public async Task FailedRetestInvalidatesEarlierSuccessfulResult()
    {
        string signature = await RunOnStaAsync(() =>
        {
            int attempts = 0;
            ChainSpec chain = new()
            {
                Enabled = true,
                FrontMode = "subscription",
                FrontNode = "first-hop",
                LandingMode = "custom",
                LandingSpec = "http://127.0.0.1:8080"
            };
            PortBinding binding = new() { Id = "chain_ui", OriginalPort = 7900, PreviewPort = 17880, Node = "first-hop", Chain = chain };
            InstanceProfile profile = new()
            {
                Id = "chain-ui",
                Kind = "general",
                SubscriptionUrl = "https://example.invalid/sub",
                ControllerPort = 29090,
                Bindings = [binding]
            };
            ChainDialog dialog = new(chain, profile.SubscriptionUrl);
            dialog.ConfigureContext(profile, binding, [], (_, _) =>
            {
                attempts++;
                ProbeResult result = attempts == 1
                    ? new ProbeResult("reachable", "本地模拟成功", null, "203.0.113.1")
                    : new ProbeResult("timeout", "本地模拟失败", null, "");
                return Task.FromResult(result);
            }, (_, _) => Task.FromResult(Array.Empty<string>()));

            Exception? interactionFailure = null;
            string resultSignature = "";
            DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(20) };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                try
                {
                    MethodInfo testMethod = typeof(ChainDialog).GetMethod("TestCurrentAsync", BindingFlags.Instance | BindingFlags.NonPublic)
                        ?? throw new InvalidOperationException("缺少链路隔离测试入口");
                    Task<bool> firstTest = (Task<bool>)testMethod.Invoke(dialog, null)!;
                    Assert.IsTrue(firstTest.GetAwaiter().GetResult());
                    Task<bool> failedRetest = (Task<bool>)testMethod.Invoke(dialog, null)!;
                    Assert.IsFalse(failedRetest.GetAwaiter().GetResult());
                    FieldInfo signatureField = typeof(ChainDialog).GetField("_testedSignature", BindingFlags.Instance | BindingFlags.NonPublic)
                        ?? throw new InvalidOperationException("缺少链路测试签名状态");
                    resultSignature = (string)(signatureField.GetValue(dialog) ?? "");
                    Assert.AreEqual(2, attempts);
                }
                catch (Exception exception)
                {
                    interactionFailure = exception;
                }

                dialog.Close();
            };
            timer.Start();
            _ = dialog.ShowDialog();
            if (interactionFailure is not null) { throw new InvalidOperationException("链路复测状态断言失败", interactionFailure); }
            return resultSignature;
        });

        Assert.AreEqual("", signature);
        return;
    }

    /// <summary>选择 Mihomo 控制器允许范围内未占用的端口；Codex，2026-11-14。</summary>
    private static int FindAvailablePort(int first, int last, HashSet<int> reserved)
    {
        for (int port = first; port <= last; port++)
        {
            if (reserved.Contains(port)) { continue; }
            try
            {
                using TcpListener listener = new(IPAddress.Loopback, port);
                listener.Start();
                listener.Stop();
                reserved.Add(port);
                return port;
            }
            catch (SocketException)
            {
                continue;
            }
        }

        throw new InvalidOperationException("测试没有可用的 Mihomo 监听端口");
    }

    /// <summary>在带 Dispatcher 消息泵的 STA 线程运行 WPF 链路对话框断言；Codex，2026-11-14。</summary>
    private static async Task<T> RunOnStaAsync<T>(Func<T> action)
    {
        TaskCompletionSource<T> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Thread thread = new(() =>
        {
            Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
            _ = dispatcher.InvokeAsync(() =>
            {
                try
                {
                    completion.TrySetResult(action());
                }
                catch (Exception exception)
                {
                    completion.TrySetException(exception);
                }
                finally
                {
                    dispatcher.BeginInvokeShutdown(DispatcherPriority.Background);
                }
            });
            Dispatcher.Run();
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        T result = await completion.Task.WaitAsync(TimeSpan.FromSeconds(20));
        thread.Join(TimeSpan.FromSeconds(3));
        return result;
    }

    /// <summary>轮询固定核心控制器，直到它启动或测试预算耗尽；Codex，2026-11-14。</summary>
    private static async Task WaitForControllerAsync(HttpClient http, Process process, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            if (process.HasExited) { throw new InvalidOperationException("固定核心启动后提前退出"); }
            try
            {
                using HttpResponseMessage response = await http.GetAsync("/version", token);
                if (response.IsSuccessStatusCode) { return; }
                await Task.Delay(100, token);
            }
            catch (HttpRequestException)
            {
                await Task.Delay(100, token);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                await Task.Delay(100, token);
            }
        }

        throw new TimeoutException("固定核心控制器启动超时");
    }

    /// <summary>将一个选择写入控制器并核对实际读回；Codex，2026-11-14。</summary>
    private static async Task SelectAsync(HttpClient http, string group, string node, CancellationToken token)
    {
        string path = "/proxies/" + Uri.EscapeDataString(group);
        using StringContent content = new(JsonSerializer.Serialize(new { name = node }), Encoding.UTF8, "application/json");
        using HttpResponseMessage response = await http.PutAsync(path, content, token);
        Assert.AreEqual(HttpStatusCode.NoContent, response.StatusCode, await response.Content.ReadAsStringAsync(token));
        Assert.AreEqual(node, await ReadSelectionAsync(http, group, token));
        return;
    }

    /// <summary>读取策略组选中的节点名称；Codex，2026-11-14。</summary>
    private static async Task<string?> ReadSelectionAsync(HttpClient http, string group, CancellationToken token)
    {
        using JsonDocument document = JsonDocument.Parse(await http.GetStringAsync("/proxies/" + Uri.EscapeDataString(group), token));
        return document.RootElement.GetProperty("now").GetString();
    }

    /// <summary>通过本地混合监听器发起 HTTP CONNECT 并保留已建立隧道；Codex，2026-11-14。</summary>
    private static async Task<TcpClient> OpenTunnelAsync(int inboundPort, int destinationPort, CancellationToken token)
    {
        TcpClient client = new();
        try
        {
            await client.ConnectAsync(IPAddress.Loopback, inboundPort, token);
            NetworkStream stream = client.GetStream();
            string request = $"CONNECT 127.0.0.1:{destinationPort} HTTP/1.1\r\nHost: 127.0.0.1:{destinationPort}\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(request), token);
            string response = await ReadHeadersAsync(stream, token);
            if (!response.StartsWith("HTTP/1.1 200", StringComparison.Ordinal) && !response.StartsWith("HTTP/1.0 200", StringComparison.Ordinal))
            {
                throw new IOException("Mihomo 未建立本地目标隧道：" + response.Split("\r\n", StringSplitOptions.None)[0]);
            }

            return client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    /// <summary>在目标服务收发唯一标记，证明通过隧道到达实际出口；Codex，2026-11-14。</summary>
    private static async Task CompletePayloadExchangeAsync(TcpClient tunnel, string expectedPayload, Task<string>? destinationTask, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(destinationTask);
        byte[] request = Encoding.ASCII.GetBytes(expectedPayload);
        await tunnel.GetStream().WriteAsync(request, token);
        string received = await destinationTask.WaitAsync(token);
        Assert.AreEqual(expectedPayload, received);
        string expectedReply = "exit-ok:" + expectedPayload;
        byte[] response = new byte[Encoding.ASCII.GetByteCount(expectedReply)];
        await tunnel.GetStream().ReadExactlyAsync(response, token);
        Assert.AreEqual(expectedReply, Encoding.ASCII.GetString(response));
        return;
    }

    /// <summary>接收固定长度标记并回写证明文本，随后关闭目标端连接；Codex，2026-11-14。</summary>
    private static async Task<string> ReceiveAndRespondAsync(TcpListener listener, string expectedPayload, CancellationToken token)
    {
        using TcpClient client = await listener.AcceptTcpClientAsync(token);
        NetworkStream stream = client.GetStream();
        byte[] request = new byte[Encoding.ASCII.GetByteCount(expectedPayload)];
        await stream.ReadExactlyAsync(request, token);
        string received = Encoding.ASCII.GetString(request);
        byte[] response = Encoding.ASCII.GetBytes("exit-ok:" + received);
        await stream.WriteAsync(response, token);
        return received;
    }

    /// <summary>逐字节读取 HTTP 头部，避免吞掉 CONNECT 后的隧道数据；Codex，2026-11-14。</summary>
    private static async Task<string> ReadHeadersAsync(Stream stream, CancellationToken token)
    {
        StringBuilder header = new();
        byte[] buffer = new byte[1];
        while (header.Length < 8192)
        {
            int read = await stream.ReadAsync(buffer, token);
            if (read == 0) { throw new EndOfStreamException("HTTP CONNECT 头部不完整"); }
            header.Append((char)buffer[0]);
            int length = header.Length;
            if (length >= 4 && header[length - 4] == '\r' && header[length - 3] == '\n' && header[length - 2] == '\r' && header[length - 1] == '\n')
            {
                return header.ToString();
            }
        }

        throw new InvalidDataException("HTTP CONNECT 头部超过限制");
    }

    /// <summary>取消后吸收目标端仅用于清理的网络异常；Codex，2026-11-14。</summary>
    private static async Task ObserveCleanupAsync(Task<string>? task)
    {
        if (task is null) { return; }
        try
        {
            _ = await task;
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (IOException)
        {
            return;
        }
        catch (SocketException)
        {
            return;
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        return;
    }

    /// <summary>可观察 Mihomo 实际连接目标的本地 HTTP CONNECT 代理；Codex，2026-11-14。</summary>
    private sealed class RecordingHttpConnectProxy : IAsyncDisposable
    {
        // 只绑定 loopback 并在关闭时取消所有受控转发；Codex，2026-11-14。
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        // 记录仍在处理的隧道任务与 Mihomo 实际请求的目标；Codex，2026-11-14。
        private readonly ConcurrentBag<Task> _sessions = [];
        private readonly ConcurrentQueue<string> _targets = new();
        // 把代理协议或转发异常留给集成断言；Codex，2026-11-14。
        private readonly ConcurrentQueue<Exception> _failures = new();
        // 接受循环在监听生命周期内保持运行；Codex，2026-11-14。
        private readonly Task _acceptLoop;

        /// <summary>受控代理正在监听的回环端口；Codex，2026-11-14。</summary>
        public int Port { get; }

        /// <summary>每个 CONNECT 请求中的目标地址；Codex，2026-11-14。</summary>
        public string[] Targets
        {
            get { return _targets.ToArray(); }
        }

        /// <summary>代理处理时发现的非预期协议或转发异常；Codex，2026-11-14。</summary>
        public ConcurrentQueue<Exception> Failures
        {
            get { return _failures; }
        }

        /// <summary>启动只绑定回环地址的可观测代理；Codex，2026-11-14。</summary>
        public RecordingHttpConnectProxy()
        {
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _acceptLoop = AcceptLoopAsync();
            return;
        }

        /// <summary>接受并并行处理 Mihomo 建立的 CONNECT 隧道；Codex，2026-11-14。</summary>
        private async Task AcceptLoopAsync()
        {
            while (!_stop.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(_stop.Token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (SocketException) when (_stop.IsCancellationRequested)
                {
                    break;
                }

                _sessions.Add(HandleClientAsync(client, _stop.Token));
            }

            return;
        }

        /// <summary>记录 CONNECT 目标并在本地代理和下一跳间双向转发；Codex，2026-11-14。</summary>
        private async Task HandleClientAsync(TcpClient client, CancellationToken token)
        {
            using (client)
            {
                try
                {
                    NetworkStream clientStream = client.GetStream();
                    string request = await ReadHeadersAsync(clientStream, token);
                    string firstLine = request.Split("\r\n", StringSplitOptions.None)[0];
                    string[] parts = firstLine.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length != 3 || parts[0] != "CONNECT") { throw new InvalidDataException("请求不是 HTTP CONNECT"); }
                    string authority = parts[1];
                    int separator = authority.LastIndexOf(':');
                    if (separator <= 0 || !int.TryParse(authority[(separator + 1)..], out int port) || port is < 1 or > 65535)
                    {
                        throw new InvalidDataException("CONNECT 目标端口无效");
                    }

                    string host = authority[..separator].Trim('[', ']');
                    _targets.Enqueue(authority);
                    using TcpClient remote = new();
                    await remote.ConnectAsync(host, port, token);
                    NetworkStream remoteStream = remote.GetStream();
                    await clientStream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 200 Connection Established\r\n\r\n"), token);
                    Task outgoing = clientStream.CopyToAsync(remoteStream, 81920, token);
                    Task incoming = remoteStream.CopyToAsync(clientStream, 81920, token);
                    await Task.WhenAll(outgoing, incoming);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    return;
                }
                catch (IOException) when (token.IsCancellationRequested)
                {
                    return;
                }
                catch (SocketException) when (token.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception exception)
                {
                    _failures.Enqueue(exception);
                    return;
                }
            }

            return;
        }

        /// <summary>停止监听并等待代理会话释放临时套接字；Codex，2026-11-14。</summary>
        public async ValueTask DisposeAsync()
        {
            _stop.Cancel();
            _listener.Stop();
            try
            {
                await _acceptLoop.WaitAsync(TimeSpan.FromSeconds(3));
            }
            catch (TimeoutException)
            {
                _failures.Enqueue(new TimeoutException("受控前置代理停止超时"));
            }

            try
            {
                await Task.WhenAll(_sessions.ToArray()).WaitAsync(TimeSpan.FromSeconds(3));
            }
            catch (Exception exception) when (exception is TimeoutException or OperationCanceledException or IOException or SocketException)
            {
                _failures.Enqueue(exception);
            }

            _stop.Dispose();
            return;
        }
    }
}
