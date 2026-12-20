using System.IO.Pipes;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Security.Principal;
using ProxyManager.Core;
using ProxyManager.V2.Ipc;

namespace ProxyManager.Desktop;

/// <summary>向已运行的当前用户桌面管理器发送有限时异步请求；Codex，2026-11-12。</summary>
public static class IpcClient
{
    /// <summary>发送带版本、请求 ID 和超时的 JSON 行请求；Codex，2026-11-12。</summary>
    public static async Task<IpcResponse> SendAsync(string projectRoot, string action, object payload, TimeSpan? timeout = null)
    {
        using var budget = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(45));
        await using var pipe = new NamedPipeClientStream(".", IpcIdentity.GetPipeName(projectRoot), PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, TokenImpersonationLevel.Identification);
        await pipe.ConnectAsync(budget.Token);
        var request = new IpcRequest(IpcIdentity.ProtocolVersion, Guid.NewGuid().ToString("N"), action, IpcJson.Element(payload));
        var requestBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(request, IpcJson.WireOptions) + "\n");
        if (requestBytes.Length > IpcIdentity.MaxFrameBytes)
        {
            throw new InvalidDataException("IPC 请求超过 1 MiB");
        }

        await pipe.WriteAsync(requestBytes, budget.Token);
        await pipe.FlushAsync(budget.Token);
        var responseBytes = await ReadFrameAsync(pipe, budget.Token);
        var response = JsonSerializer.Deserialize<IpcResponse>(responseBytes, IpcJson.WireOptions)
            ?? throw new InvalidDataException("IPC 响应无效");
        if (response.Version != IpcIdentity.ProtocolVersion || response.RequestId != request.RequestId)
        {
            throw new InvalidDataException("IPC 响应版本或请求 ID 不匹配");
        }

        return response;
    }

    /// <summary>限制响应帧大小，按换行符停止读取；Codex，2026-11-12。</summary>
    private static async Task<byte[]> ReadFrameAsync(Stream stream, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        var oneByte = new byte[1];
        while (true)
        {
            var count = await stream.ReadAsync(oneByte.AsMemory(), cancellationToken);
            if (count == 0)
            {
                throw new EndOfStreamException("IPC 响应未结束于换行符");
            }

            if (oneByte[0] == (byte)'\n')
            {
                return buffer.ToArray();
            }

            if (buffer.Length >= IpcIdentity.MaxFrameBytes)
            {
                throw new InvalidDataException("IPC 响应超过 1 MiB");
            }

            buffer.WriteByte(oneByte[0]);
        }
    }
}
