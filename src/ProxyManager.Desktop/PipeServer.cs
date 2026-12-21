using System.IO.Pipes;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;
using ProxyManager.Core;
using ProxyManager.V2.Ipc;
using Application = System.Windows.Application;

namespace ProxyManager.Desktop;

/// <summary>提供仅当前 Windows 用户可访问的异步 JSON 行协议；Codex，2026-11-12。</summary>
internal sealed class PipeServer : IAsyncDisposable
{
    private readonly ManagerCoordinator _manager;
    private readonly string _pipeName;
    private readonly string _diagnosticPath;
    private readonly Action _showWindow;
    /// <summary>负责主窗口操作的 WPF Dispatcher；Codex，2026-11-12。</summary>
    private readonly Dispatcher _dispatcher;
    private readonly SemaphoreSlim _diagnosticGate = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    /// <summary>已接收的客户端任务集合，供退出时取消并等待；Codex，2026-11-12。</summary>
    private readonly object _clientTasksGate = new();
    private readonly HashSet<Task> _clientTasks = [];
    /// <summary>确保多次释放共用同一次停止任务；Codex，2026-11-12。</summary>
    private readonly object _disposeGate = new();
    private Task? _listener;
    private Task? _disposeTask;

    /// <summary>保留既有构造入口并绑定当前应用 Dispatcher；Codex，2026-11-12。</summary>
    public PipeServer(ManagerCoordinator manager, string projectRoot, Action showWindow)
        : this(manager, projectRoot, showWindow, Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher)
    {
        return;
    }

    public PipeServer(ManagerCoordinator manager, string projectRoot, Action showWindow, Dispatcher dispatcher)
    {
        _manager = manager;
        _pipeName = IpcIdentity.GetPipeName(projectRoot);
        _diagnosticPath = Path.Combine(projectRoot, "runtime", "v2", "logs", "ipc.log");
        _showWindow = showWindow;
        _dispatcher = dispatcher;
        return;
    }

    /// <summary>把管道监听与请求处理放到后台，避免 UI 布局阻塞 CLI 状态检查；Codex，2026-11-12。</summary>
    public void Start()
    {
        lock (_disposeGate)
        {
            if (_disposeTask is not null)
            {
                throw new ObjectDisposedException(nameof(PipeServer));
            }

            _listener ??= Task.Run(() => AcceptLoopAsync(_stop.Token));
        }

        return;
    }

    /// <summary>顺序创建监听管道，并把每个连接交给独立异步处理；Codex，2026-11-12。</summary>
    private async Task AcceptLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            var pipe = new NamedPipeServerStream(_pipeName, PipeDirection.InOut, 16,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            try
            {
                await pipe.WaitForConnectionAsync(cancellationToken);
                TrackClient(HandleClientSafelyAsync(pipe, cancellationToken));
            }
            catch (OperationCanceledException)
            {
                await pipe.DisposeAsync();
                return;
            }
            catch (ObjectDisposedException)
            {
                await pipe.DisposeAsync();
                return;
            }
            catch (Exception ex)
            {
                await pipe.DisposeAsync();
                await LogErrorAsync("accept", ex);
                if (cancellationToken.IsCancellationRequested)
                {
                    return;
                }
            }
        }

        return;
    }

    /// <summary>跟踪每个客户端直到完成，避免退出时遗失其任务；Codex，2026-11-12。</summary>
    private void TrackClient(Task clientTask)
    {
        lock (_clientTasksGate)
        {
            _clientTasks.Add(clientTask);
        }

        _ = clientTask.ContinueWith(completed =>
        {
            lock (_clientTasksGate)
            {
                _clientTasks.Remove(completed);
            }
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return;
    }

    /// <summary>记录处理外层异常，确保后台客户端任务不会无人观察；Codex，2026-11-12。</summary>
    private async Task HandleClientSafelyAsync(NamedPipeServerStream pipe, CancellationToken serverToken)
    {
        try
        {
            await HandleClientAsync(pipe, serverToken);
        }
        catch (Exception ex)
        {
            await LogErrorAsync("client", ex);
        }

        return;
    }

    /// <summary>限制单条请求长度与处理时间，并回送对应请求 ID；Codex，2026-11-12。</summary>
    private async Task HandleClientAsync(NamedPipeServerStream pipe, CancellationToken serverToken)
    {
        var requestId = "";
        var stage = "read-frame";
        await using (pipe)
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(serverToken))
        {
            timeout.CancelAfter(TimeSpan.FromSeconds(45));
            try
            {
                var bytes = await ReadFrameAsync(pipe, timeout.Token);
                stage = "deserialize";
                var request = JsonSerializer.Deserialize<IpcRequest>(bytes, IpcJson.WireOptions)
                    ?? throw new InvalidDataException("IPC 请求为空");
                requestId = request.RequestId.Length <= 128 && !request.RequestId.Any(char.IsControl) ? request.RequestId : "";
                stage = "validate-request";
                if (request.Version != IpcIdentity.ProtocolVersion || string.IsNullOrWhiteSpace(request.RequestId) || request.RequestId.Length > 128)
                {
                    throw new InvalidDataException("IPC 协议版本或请求 ID 无效");
                }

                // CLI 运行时间由子程序决定；仅此动作等待真实退出码，管理请求仍有限时。
                if (string.Equals(request.Action, "launch", StringComparison.OrdinalIgnoreCase)) { timeout.CancelAfter(Timeout.InfiniteTimeSpan); }

                stage = "dispatch";
                var payload = await DispatchAsync(request, timeout.Token);
                var safePayload = IpcSafety.RedactPayload(payload);
                var hasResult = safePayload.ValueKind == JsonValueKind.Object;
                var operationSucceeded = !hasResult || !safePayload.TryGetProperty("success", out var successValue) || successValue.ValueKind != JsonValueKind.False;
                var message = operationSucceeded ? "完成" : safePayload.TryGetProperty("message", out var detail) ? IpcSafety.RedactText(detail.GetString() ?? "操作失败") : "操作失败";
                stage = "write-response";
                await WriteResponseAsync(pipe, new IpcResponse(IpcIdentity.ProtocolVersion, requestId, operationSucceeded, message, safePayload), timeout.Token);
            }
            catch (Exception ex)
            {
                await LogErrorAsync(stage, ex);
                var response = new IpcResponse(IpcIdentity.ProtocolVersion, requestId, false, IpcSafety.RedactText(ex.Message), IpcJson.Element<object?>(null));
                try
                {
                    using var writeBudget = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    await WriteResponseAsync(pipe, response, writeBudget.Token);
                }
                catch (Exception writeError)
                {
                    await LogErrorAsync("write-error-response", writeError);
                    return;
                }
            }
        }

        return;
    }

    /// <summary>按已知动作调用运行时并确保实例动作异步串行；Codex，2026-11-12。</summary>
    private async Task<JsonElement> DispatchAsync(IpcRequest request, CancellationToken cancellationToken)
    {
        switch (request.Action.ToLowerInvariant())
        {
            case "status":
                await InstanceLockRegistry.SettingsLock.WaitAsync(cancellationToken);
                try
                {
                    var rows = _manager.Settings.Instances.Select(instance => new
                    {
                        instance.Id, instance.Name, instance.Kind, instance.ControllerPort,
                        bindings = instance.Bindings.Select(binding => new { binding.Id, binding.OriginalPort, binding.PreviewPort, binding.Node, assigned = binding.IsAssigned })
                    });
                    return IpcJson.Element(rows);
                }
                finally
                {
                    InstanceLockRegistry.SettingsLock.Release();
                }
            case "show":
                await _dispatcher.InvokeAsync(() =>
                {
                    if (!cancellationToken.IsCancellationRequested)
                    {
                        _showWindow();
                    }

                    return;
                });
                return IpcJson.Element(new { shown = true });
            case "start":
            {
                var id = Read<IdRequest>(request).InstanceId;
                return await WithInstanceAsync(id, cancellationToken, async () => IpcJson.Element(await _manager.ApplyInstanceAsync(id, null, cancellationToken)));
            }
            case "stop":
            {
                var id = Read<IdRequest>(request).InstanceId;
                return await WithInstanceAsync(id, cancellationToken, async () =>
                {
                    await _manager.StopInstanceAsync(id, cancellationToken);
                    return IpcJson.Element(new { stopped = true });
                });
            }
            case "load":
            case "refresh":
            {
                var input = Read<LoadRequest>(request);
                var force = request.Action.Equals("refresh", StringComparison.OrdinalIgnoreCase) || input.Force;
                return await WithInstanceAsync(input.InstanceId, cancellationToken,
                    async () => IpcJson.Element(await _manager.LoadSubscriptionAsync(input.InstanceId, force, null, cancellationToken)));
            }
            case "switch":
            {
                var input = Read<SwitchRequest>(request);
                return await WithInstanceAsync(input.InstanceId, cancellationToken,
                    async () => IpcJson.Element(await _manager.SwitchPortAsync(input.InstanceId, input.BindingId, input.Node, null, cancellationToken)));
            }
            case "probe":
            {
                var input = Read<ProbeRequest>(request);
                return await WithInstanceAsync(input.InstanceId, cancellationToken,
                    async () => IpcJson.Element(await _manager.ProbeAsync(input.InstanceId, input.BindingId, input.Node, input.Deep, null, cancellationToken)));
            }
            case "launch":
            {
                var input = Read<LaunchRequest>(request);
                return await WithInstanceAsync(input.InstanceId, cancellationToken, async () =>
                {
                    var exitCode = await _manager.LaunchAsync(input.InstanceId, input.BindingId, input.Args ?? [], cancellationToken);
                    return IpcJson.Element(new { exitCode });
                });
            }
            case "reconcile":
            {
                var input = Read<IdRequest>(request);
                return await WithInstanceAsync(input.InstanceId, cancellationToken, async () =>
                {
                    await _manager.ReconcileAsync(input.InstanceId, cancellationToken);
                    return IpcJson.Element(new { reconciled = true });
                });
            }
            case "nodes":
            {
                var input = Read<IdRequest>(request);
                return await WithInstanceAsync(input.InstanceId, cancellationToken,
                    async () => IpcJson.Element(await _manager.GetNodesAsync(input.InstanceId)));
            }
            case "report":
            {
                var input = Read<IdRequest>(request);
                return await WithInstanceAsync(input.InstanceId, cancellationToken,
                    async () => IpcJson.Element(await _manager.GetConnectionReportAsync(input.InstanceId, cancellationToken)));
            }
            default:
                throw new InvalidDataException($"未知 IPC 动作：{request.Action}");
        }
    }

    /// <summary>持有实例协调锁直到操作完成；Codex，2026-11-12。</summary>
    private static async Task<T> WithInstanceAsync<T>(string id, CancellationToken cancellationToken, Func<Task<T>> action)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            throw new InvalidDataException("缺少 instanceId");
        }

        var gate = InstanceLockRegistry.ForInstance(id);
        await gate.WaitAsync(cancellationToken);
        try
        {
            return await action();
        }
        finally
        {
            gate.Release();
        }
    }

    private static T Read<T>(IpcRequest request) where T : class
    {
        return IpcJson.Read<T>(request.Payload) ?? throw new InvalidDataException("请求负载无效");
    }

    /// <summary>记录 IPC 阶段与脱敏异常信息，不记录请求负载；Codex，2026-11-12。</summary>
    private async Task LogErrorAsync(string stage, Exception exception)
    {
        try
        {
            await _diagnosticGate.WaitAsync();
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_diagnosticPath)!);
                var safeError = IpcSafety.RedactReport(exception.ToString());
                var entry = $"{DateTimeOffset.UtcNow:O} [{stage}] {exception.GetType().Name}{Environment.NewLine}{safeError}{Environment.NewLine}";
                await File.AppendAllTextAsync(_diagnosticPath, entry, new UTF8Encoding(false));
            }
            finally
            {
                _diagnosticGate.Release();
            }
        }
        catch (Exception logError)
        {
            System.Diagnostics.Trace.WriteLine(logError.GetType().Name);
        }

        return;
    }

    /// <summary>逐字节读取一行，避免超长输入占用无界内存；Codex，2026-11-12。</summary>
    private static async Task<byte[]> ReadFrameAsync(Stream stream, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        var oneByte = new byte[1];
        while (true)
        {
            var count = await stream.ReadAsync(oneByte.AsMemory(), cancellationToken);
            if (count == 0)
            {
                throw new EndOfStreamException("IPC 请求未结束于换行符");
            }

            if (oneByte[0] == (byte)'\n')
            {
                return buffer.ToArray();
            }

            if (buffer.Length >= IpcIdentity.MaxFrameBytes)
            {
                throw new InvalidDataException("IPC 请求超过 1 MiB");
            }

            buffer.WriteByte(oneByte[0]);
        }
    }

    private static async Task WriteResponseAsync(Stream stream, IpcResponse response, CancellationToken cancellationToken)
    {
        var json = JsonSerializer.Serialize(response, IpcJson.WireOptions) + "\n";
        var bytes = Encoding.UTF8.GetBytes(json);
        if (bytes.Length > IpcIdentity.MaxFrameBytes)
        {
            throw new InvalidDataException("IPC 响应超过 1 MiB");
        }

        await stream.WriteAsync(bytes, cancellationToken);
        await stream.FlushAsync(cancellationToken);
    }

    /// <summary>停止监听并等待已接受客户端收尾，重复调用复用同一任务；Codex，2026-11-12。</summary>
    public ValueTask DisposeAsync()
    {
        lock (_disposeGate)
        {
            _disposeTask ??= DisposeCoreAsync();
            return new ValueTask(_disposeTask);
        }
    }

    /// <summary>停止监听并等待全部已接收客户端收尾；Codex，2026-11-12。</summary>
    private async Task DisposeCoreAsync()
    {
        try
        {
            await _stop.CancelAsync();
            if (_listener is not null)
            {
                try
                {
                    await _listener;
                }
                catch (OperationCanceledException)
                {
                    // Cancellation ends the accept loop.
                }
                catch (Exception ex)
                {
                    await LogErrorAsync("listener-shutdown", ex);
                }
            }

            while (true)
            {
                Task[] clients;
                lock (_clientTasksGate)
                {
                    clients = _clientTasks.ToArray();
                }

                if (clients.Length == 0)
                {
                    break;
                }

                await Task.WhenAll(clients);
            }
        }
        finally
        {
            _stop.Dispose();
        }

        return;
    }

    private sealed record IdRequest(string InstanceId);
    private sealed record LoadRequest(string InstanceId, bool Force = false);
    private sealed record SwitchRequest(string InstanceId, string BindingId, string Node);
    private sealed record ProbeRequest(string InstanceId, string BindingId, string Node, bool Deep = false);
    private sealed record LaunchRequest(string InstanceId, string BindingId, string[]? Args);
}
