using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ProxyManager.Core;
using ProxyManager.V2.Ipc;

namespace ProxyManager.Tests;

/// <summary>独立空项目下验证真实当前用户管道，不启动核心；Codex，2026-11-12。</summary>
[TestClass]
public sealed class DesktopIpcTests
{
    [TestMethod]
    public async Task DesktopRejectsWrongVersionAndPreservesRequestId()
    {
        string project = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../"));
        string executable = Path.Combine(project, "src", "ProxyManager.Desktop", "bin", "Release", "net10.0-windows", "ProxyManager.Desktop.exe");
        if (!File.Exists(executable)) { Assert.Inconclusive("需先编译桌面项目"); }
        string root = Path.Combine(Path.GetTempPath(), "proxy-v2-ipc-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var start = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true };
        foreach (string argument in new[] { "--background", "--project-root", root }) { start.ArgumentList.Add(argument); }
        using Process process = Process.Start(start) ?? throw new InvalidOperationException("桌面测试进程未创建");
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            IpcResponse rejected = await Send(root, new IpcRequest(999, "test-version", "status", IpcJson.Element(new { })), timeout.Token);
            Assert.IsFalse(rejected.Success);
            Assert.AreEqual("test-version", rejected.RequestId);
            IpcResponse accepted = await Send(root, new IpcRequest(1, "test-status", "status", IpcJson.Element(new { })), timeout.Token);
            Assert.IsTrue(accepted.Success);
            Assert.AreEqual("test-status", accepted.RequestId);
            IpcResponse operationFailure = await Send(root, new IpcRequest(1, "test-missing-instance", "start", IpcJson.Element(new { instanceId = "does-not-exist" })), timeout.Token);
            Assert.IsFalse(operationFailure.Success);
            Assert.AreEqual("test-missing-instance", operationFailure.RequestId);
            Assert.IsFalse(Directory.Exists(Path.Combine(root, "runtime", "v2", "manifests")));
            string cli = Path.Combine(project, "src", "ProxyManager.Cli", "bin", "Release", "net10.0-windows", "ProxyManager.Cli.exe");
            Assert.IsTrue(File.Exists(cli), "需编译 CLI");
            var command = new ProcessStartInfo(cli) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (string argument in new[] { "status", "--project-root", root }) { command.ArgumentList.Add(argument); }
            using Process child = Process.Start(command) ?? throw new InvalidOperationException("CLI测试未启动");
            Task<string> output = child.StandardOutput.ReadToEndAsync();
            Task<string> error = child.StandardError.ReadToEndAsync();
            try { await child.WaitForExitAsync(timeout.Token); }
            finally { if (!child.HasExited) { child.Kill(); await child.WaitForExitAsync(); } }
            Assert.AreEqual(0, child.ExitCode, await error);
            using JsonDocument cliResult = JsonDocument.Parse(await output);
            Assert.IsTrue(cliResult.RootElement.GetProperty("success").GetBoolean());
        }
        catch (Exception failure)
        {
            string logs = Path.Combine(root, "runtime", "v2", "logs");
            string diagnostics = Directory.Exists(logs) ? string.Join("\n", Directory.GetFiles(logs).Select(File.ReadAllText)) : "no IPC diagnostic log";
            throw new InvalidOperationException($"Background exited={process.HasExited}; exit={(process.HasExited ? process.ExitCode.ToString() : "running")}; {diagnostics}", failure);
        }
        finally
        {
            if (!process.HasExited) { process.Kill(); await process.WaitForExitAsync(); }
            if (!Path.GetFullPath(root).StartsWith(Path.Combine(Path.GetTempPath(), "proxy-v2-ipc-"), StringComparison.OrdinalIgnoreCase)) { throw new InvalidOperationException("测试目录越界"); }
            Directory.Delete(root, true);
        }
        return;
    }

    private static async Task<IpcResponse> Send(string root, IpcRequest request, CancellationToken token)
    {
        await using var pipe = new NamedPipeClientStream(".", IpcIdentity.GetPipeName(root), PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, System.Security.Principal.TokenImpersonationLevel.Identification);
        await pipe.ConnectAsync(token);
        byte[] bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(request, new JsonSerializerOptions(JsonDefaults.Options) { WriteIndented = false }) + "\n");
        await pipe.WriteAsync(bytes, token);
        await pipe.FlushAsync(token);
        using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
        string json = await reader.ReadLineAsync(token) ?? throw new InvalidDataException("管道未返回响应");
        return JsonSerializer.Deserialize<IpcResponse>(json, JsonDefaults.Options) ?? throw new InvalidDataException("响应无效");
    }
}
