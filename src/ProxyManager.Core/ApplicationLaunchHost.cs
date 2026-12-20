using System.Diagnostics;
using System.IO.Pipes;
using System.Reflection;
using System.Text;
using System.Text.Json;

namespace ProxyManager.Core;

/// <summary>由独立桌面宿主持有 GUI 子进程输出管道，避免管理器退出时触发 EPIPE；Codex，2026-11-14。</summary>
public static class ApplicationLaunchHost
{
    public const string HostArgument = "--launch-host";
    private const int MaximumFrameBytes = 4 * 1024 * 1024;
    private static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan StartupGrace = TimeSpan.FromMilliseconds(900);

    /// <summary>经当前用户专用管道将启动信息交给隐藏桌面宿主，并等待启动确认；Codex，2026-11-14。</summary>
    public static async Task LaunchAsync(ProcessStartInfo target, string hostExecutablePath, CancellationToken cancellationToken)
    {
        if (!Path.IsPathFullyQualified(hostExecutablePath) || !File.Exists(hostExecutablePath))
        {
            throw new FileNotFoundException("无法定位桌面启动宿主", hostExecutablePath);
        }

        cancellationToken.ThrowIfCancellationRequested();
        string pipeName = "ProxyManagerLaunch-" + Guid.NewGuid().ToString("N");
        await using NamedPipeServerStream pipe = new(pipeName, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        ProcessStartInfo hostStartInfo = CreateHostStartInfo(hostExecutablePath, pipeName);
        using Process host = new() { StartInfo = hostStartInfo };
        if (!host.Start())
        {
            throw new InvalidOperationException("无法启动桌面启动宿主");
        }

        using CancellationTokenSource handshake = new(HandshakeTimeout);
        bool requestSent = false;
        try
        {
            await pipe.WaitForConnectionAsync(handshake.Token).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            LaunchRequest request = CreateRequest(target);
            await WriteFrameAsync(pipe, request, handshake.Token).ConfigureAwait(false);
            requestSent = true;
            byte[] responseBytes = await ReadFrameAsync(pipe, handshake.Token).ConfigureAwait(false);
            LaunchResponse response = JsonSerializer.Deserialize<LaunchResponse>(responseBytes)
                ?? throw new InvalidDataException("桌面启动宿主未返回启动结果");
            if (!response.Started)
            {
                string detail = string.IsNullOrWhiteSpace(response.Error) ? "程序启动后立即退出" : response.Error;
                throw new InvalidOperationException(detail);
            }
        }
        catch
        {
            if (!requestSent && !host.HasExited)
            {
                host.Kill(entireProcessTree: true);
            }

            throw;
        }

        return;
    }

    /// <summary>处理桌面应用的隐藏宿主入口，并持有实际程序的输出读取任务直至退出；Codex，2026-11-14。</summary>
    public static async Task<int> RunAsync(string pipeName)
    {
        if (string.IsNullOrWhiteSpace(pipeName) || pipeName.Length > 128)
        {
            return 2;
        }

        try
        {
            using CancellationTokenSource handshake = new(HandshakeTimeout);
            await using NamedPipeClientStream pipe = new(".", pipeName, PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await pipe.ConnectAsync(handshake.Token).ConfigureAwait(false);
            ProcessStartInfo target;
            try
            {
                byte[] requestBytes = await ReadFrameAsync(pipe, handshake.Token).ConfigureAwait(false);
                LaunchRequest request = JsonSerializer.Deserialize<LaunchRequest>(requestBytes)
                    ?? throw new InvalidDataException("桌面启动请求无效");
                target = CreateTargetStartInfo(request);
            }
            catch (Exception exception)
            {
                string error = exception.Message.Length > 500 ? exception.Message[..500] : exception.Message;
                await WriteFrameAsync(pipe, new LaunchResponse(false, null, null, error), handshake.Token).ConfigureAwait(false);
                return 1;
            }

            using Process process = new() { StartInfo = target, EnableRaisingEvents = true };
            try
            {
                if (!process.Start())
                {
                    await WriteFrameAsync(pipe, new LaunchResponse(false, null, null, "无法启动所配置的程序"), handshake.Token).ConfigureAwait(false);
                    return 1;
                }
            }
            catch (Exception exception)
            {
                string error = exception.Message.Length > 500 ? exception.Message[..500] : exception.Message;
                await WriteFrameAsync(pipe, new LaunchResponse(false, null, null, error), handshake.Token).ConfigureAwait(false);
                return 1;
            }

            Task stdoutPump = process.StandardOutput.BaseStream.CopyToAsync(Stream.Null);
            Task stderrPump = process.StandardError.BaseStream.CopyToAsync(Stream.Null);
            Task exitTask = process.WaitForExitAsync();
            Task firstCompletion = await Task.WhenAny(exitTask, Task.Delay(StartupGrace)).ConfigureAwait(false);
            if (firstCompletion == exitTask || process.HasExited)
            {
                await exitTask.ConfigureAwait(false);
                await Task.WhenAll(stdoutPump, stderrPump).ConfigureAwait(false);
                int exitCode = process.ExitCode;
                string message = "程序启动后立即退出，代码：" + exitCode.ToString(System.Globalization.CultureInfo.InvariantCulture);
                try
                {
                    await WriteFrameAsync(pipe, new LaunchResponse(false, process.Id, exitCode, message), handshake.Token).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // 客户端断开不改变已经退出的目标进程结果。
                }

                return exitCode == 0 ? 1 : exitCode;
            }

            try
            {
                await WriteFrameAsync(pipe, new LaunchResponse(true, process.Id, null, ""), handshake.Token).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // 无论握手客户端是否仍在线，都必须持有输出管道直至目标退出。
            }

            await exitTask.ConfigureAwait(false);
            await Task.WhenAll(stdoutPump, stderrPump).ConfigureAwait(false);
            return process.ExitCode;
        }
        catch (OperationCanceledException)
        {
            return 2;
        }
        catch (Exception)
        {
            return 1;
        }
    }

    /// <summary>创建适用于当前单文件应用或开发期 dotnet 启动的宿主命令；Codex，2026-11-14。</summary>
    private static ProcessStartInfo CreateHostStartInfo(string hostExecutablePath, string pipeName)
    {
        ProcessStartInfo startInfo = new(hostExecutablePath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = AppContext.BaseDirectory
        };
        if (string.Equals(Path.GetFileNameWithoutExtension(hostExecutablePath), "dotnet", StringComparison.OrdinalIgnoreCase))
        {
            string assemblyPath = Assembly.GetEntryAssembly()?.Location ?? "";
            if (string.IsNullOrWhiteSpace(assemblyPath) || !File.Exists(assemblyPath))
            {
                throw new InvalidOperationException("无法定位桌面应用程序集以启动隐藏宿主");
            }

            startInfo.ArgumentList.Add(assemblyPath);
        }

        startInfo.ArgumentList.Add(HostArgument);
        startInfo.ArgumentList.Add(pipeName);
        return startInfo;
    }

    /// <summary>复制目标进程的参数、工作目录和完整环境供宿主重建；Codex，2026-11-14。</summary>
    private static LaunchRequest CreateRequest(ProcessStartInfo target)
    {
        Dictionary<string, string> environment = new(StringComparer.OrdinalIgnoreCase);
        foreach (KeyValuePair<string, string?> entry in target.Environment)
        {
            if (entry.Value is not null)
            {
                environment[entry.Key] = entry.Value;
            }
        }

        return new LaunchRequest(target.FileName, target.ArgumentList.ToArray(), target.WorkingDirectory, environment);
    }

    /// <summary>重建目标启动信息并显式清空宿主自身环境差异；Codex，2026-11-14。</summary>
    private static ProcessStartInfo CreateTargetStartInfo(LaunchRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.FileName) || !Path.IsPathFullyQualified(request.FileName) || !File.Exists(request.FileName))
        {
            throw new InvalidDataException("启动请求中的程序路径无效");
        }

        if (string.IsNullOrWhiteSpace(request.WorkingDirectory) || !Path.IsPathFullyQualified(request.WorkingDirectory) || !Directory.Exists(request.WorkingDirectory))
        {
            throw new InvalidDataException("启动请求中的工作目录无效");
        }

        ProcessStartInfo startInfo = new(request.FileName)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = request.WorkingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (string argument in request.Arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        startInfo.Environment.Clear();
        foreach (KeyValuePair<string, string> entry in request.Environment)
        {
            startInfo.Environment[entry.Key] = entry.Value;
        }

        return startInfo;
    }

    /// <summary>以有界换行帧传输单条 JSON 消息；Codex，2026-11-14。</summary>
    private static async Task WriteFrameAsync<T>(Stream stream, T value, CancellationToken cancellationToken)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(value);
        if (bytes.Length > MaximumFrameBytes)
        {
            throw new InvalidDataException("桌面启动请求超过允许大小");
        }

        await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
        await stream.WriteAsync("\n"u8.ToArray(), cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        return;
    }

    /// <summary>逐字节读取有界 JSON 行，避免预读吞掉后续帧；Codex，2026-11-14。</summary>
    private static async Task<byte[]> ReadFrameAsync(Stream stream, CancellationToken cancellationToken)
    {
        using MemoryStream buffer = new();
        byte[] oneByte = new byte[1];
        while (true)
        {
            int count = await stream.ReadAsync(oneByte, cancellationToken).ConfigureAwait(false);
            if (count == 0)
            {
                throw new EndOfStreamException("桌面启动管道提前关闭");
            }

            if (oneByte[0] == (byte)'\n')
            {
                return buffer.ToArray();
            }

            if (buffer.Length >= MaximumFrameBytes)
            {
                throw new InvalidDataException("桌面启动管道帧超过允许大小");
            }

            buffer.WriteByte(oneByte[0]);
        }
    }

    private sealed record LaunchRequest(string FileName, string[] Arguments, string WorkingDirectory, Dictionary<string, string> Environment);
    private sealed record LaunchResponse(bool Started, int? ProcessId, int? ExitCode, string Error);
}
