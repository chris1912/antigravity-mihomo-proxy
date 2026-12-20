using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ProxyManager.Core;
using ProxyManager.Desktop;

namespace ProxyManager.Tests;

/// <summary>只用临时 Mihomo 副本和回环监听核验端口接管保护；Codex，2026-11-14。</summary>
[TestClass]
[DoNotParallelize]
public sealed class PortTakeoverTests
{
    /// <summary>查询可展示临时占用者，明确释放只会结束临时副本；Codex，2026-11-14。</summary>
    [TestMethod]
    public async Task QueryAndConfirmedReleaseUseOnlyUniqueLoopbackFixture()
    {
        await using Fixture fixture = await Fixture.StartAsync("takeover-" + Guid.NewGuid().ToString("N") + ".exe");
        using TcpListener managerListener = new(IPAddress.Loopback, 0);
        managerListener.Start();
        int managerPort = ((IPEndPoint)managerListener.LocalEndpoint).Port;
        Dictionary<int, PortConflictInspector.PortOwner[]> snapshot = await PortConflictInspector.QueryManyAsync([fixture.Port, managerPort], CancellationToken.None);
        PortConflictInspector.PortOwner owner = snapshot[fixture.Port].Single(item => item.Pid == fixture.Process.Id);
        Assert.AreEqual(fixture.Executable, owner.ImagePath, ignoreCase: true);
        Assert.IsTrue(owner.Ports.Contains(fixture.Port));
        Assert.AreEqual(WindowsIdentity.GetCurrent().User?.Value, owner.OwnerSid);
        Assert.AreEqual(Environment.ProcessId, snapshot[managerPort].Single().Pid);

        await PortConflictInspector.ReleaseAsync(owner, fixture.Port, Path.Combine(fixture.Root, "manager"), CancellationToken.None);
        await fixture.WaitForExitAsync();
        await fixture.WaitForPortClosedAsync();
        Assert.IsFalse(PortConflictInspector.IsListening(fixture.Port));
        return;
    }

    /// <summary>已取消、PID 启动时刻变化或所属用户变化时必须保留占用进程；Codex，2026-11-14。</summary>
    [TestMethod]
    public async Task CancellationAndStaleIdentityLeaveFixtureRunning()
    {
        await using Fixture fixture = await Fixture.StartAsync("takeover-" + Guid.NewGuid().ToString("N") + ".exe");
        PortConflictInspector.PortOwner owner = (await PortConflictInspector.QueryAsync(fixture.Port, CancellationToken.None))
            .Single(item => item.Pid == fixture.Process.Id);

        using CancellationTokenSource cancelled = new();
        cancelled.Cancel();
        await Assert.ThrowsExactlyAsync<OperationCanceledException>(async () =>
            await PortConflictInspector.ReleaseAsync(owner, fixture.Port, fixture.Root, cancelled.Token));
        PortConflictInspector.PortOwner staleStart = owner with { StartTicks = owner.StartTicks + 1 };
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () =>
            await PortConflictInspector.ReleaseAsync(staleStart, fixture.Port, fixture.Root, CancellationToken.None));
        PortConflictInspector.PortOwner staleUser = owner with { OwnerSid = "S-1-5-18" };
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () =>
            await PortConflictInspector.ReleaseAsync(staleUser, fixture.Port, fixture.Root, CancellationToken.None));
        Assert.IsFalse(fixture.Process.HasExited);
        Assert.IsTrue(PortConflictInspector.IsListening(fixture.Port));
        return;
    }

    /// <summary>系统程序、其他用户程序和伪造部署参数均不进入可接管名单；Codex，2026-11-14。</summary>
    [TestMethod]
    public void ProtectedAndLookalikeProcessesAreRejected()
    {
        if (!OperatingSystem.IsWindows()) { Assert.Inconclusive("此身份保护检查仅在 Windows 上运行。"); }
        string sid = WindowsIdentity.GetCurrent().User?.Value ?? throw new InvalidOperationException("当前用户 SID 不可用。");
        int pid = Environment.ProcessId + 100;
        string reference = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "SyntheticProtectedDeployment");
        string? previous = Environment.GetEnvironmentVariable("MIHOMO_PROTECTED_DEPLOYMENT");
        Environment.SetEnvironmentVariable("MIHOMO_PROTECTED_DEPLOYMENT", reference);
        try
        {
        PortConflictInspector.PortOwner lookalike = new(pid, 1, Path.Combine(reference, "helper.exe"), $"helper --data {reference}", sid, [1]);
        Assert.IsFalse(PortConflictInspector.IsReferenceDeployment(lookalike));
        Assert.IsNotNull(PortConflictInspector.ProtectionReason(lookalike, Path.GetTempPath()));

        string windowsImage = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "notepad.exe");
        PortConflictInspector.PortOwner system = new(pid, 1, windowsImage, windowsImage, sid, [1]);
        Assert.IsNotNull(PortConflictInspector.ProtectionReason(system, Path.GetTempPath()));
        PortConflictInspector.PortOwner foreign = new(pid, 1, Path.Combine(Path.GetTempPath(), "foreign.exe"), "foreign.exe", "S-1-5-18", [1]);
        Assert.IsNotNull(PortConflictInspector.ProtectionReason(foreign, Path.GetTempPath()));

        PortConflictInspector.PortOwner referenceCore = new(pid, 1, Path.Combine(reference, "mihomo.exe"), "mihomo.exe -d runtime", sid, [1]);
        Assert.IsTrue(PortConflictInspector.IsReferenceDeployment(referenceCore));
        }
        finally { Environment.SetEnvironmentVariable("MIHOMO_PROTECTED_DEPLOYMENT", previous); }
        return;
    }

    /// <summary>仅精确匹配正在运行的 manifest 可证明归属，过期启动时刻或 PID 必须拒绝；Codex，2026-11-14。</summary>
    [TestMethod]
    public async Task ManifestMustMatchTheLiveCopiedCoreIdentity()
    {
        await using Fixture fixture = await Fixture.StartAsync("mihomo.exe");
        CoreProcessManager manager = new(fixture.Root);
        fixture.WriteManifest(fixture.Process.Id, fixture.Process.StartTime.ToUniversalTime());
        Assert.IsTrue(manager.IsVerifiedOwner(fixture.RuntimeId, fixture.Process.Id));
        Assert.IsFalse(manager.IsVerifiedOwner("another-instance", fixture.Process.Id));

        fixture.WriteManifest(fixture.Process.Id, fixture.Process.StartTime.ToUniversalTime().AddSeconds(-1));
        Assert.IsFalse(manager.IsVerifiedOwner(fixture.RuntimeId, fixture.Process.Id));
        fixture.WriteManifest(fixture.Process.Id + 100, fixture.Process.StartTime.ToUniversalTime());
        Assert.IsFalse(manager.IsVerifiedOwner(fixture.RuntimeId, fixture.Process.Id));
        return;
    }

    /// <summary>每个测试使用系统分配的本机回环端口；Codex，2026-11-14。</summary>
    private static int GetFreePort()
    {
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    /// <summary>保存被复制核心的临时目录，并在结束后只清理该目录；Codex，2026-11-14。</summary>
    private sealed class Fixture : IAsyncDisposable
    {
        /// <summary>唯一临时根目录；Codex，2026-11-14。</summary>
        internal string Root { get; }
        /// <summary>临时 Mihomo 可执行文件路径；Codex，2026-11-14。</summary>
        internal string Executable { get; }
        /// <summary>临时运行清单 ID；Codex，2026-11-14。</summary>
        internal string RuntimeId { get; } = "takeover-test";
        /// <summary>临时 Mihomo 数据目录；Codex，2026-11-14。</summary>
        internal string DataDirectory { get; }
        /// <summary>临时 Mihomo 配置路径；Codex，2026-11-14。</summary>
        internal string ConfigPath { get; }
        /// <summary>仅绑定 loopback 的动态 TCP 端口；Codex，2026-11-14。</summary>
        internal int Port { get; }
        /// <summary>测试启动的唯一核心进程；Codex，2026-11-14。</summary>
        internal Process Process { get; }
        /// <summary>持续读取子进程标准输出；Codex，2026-11-14。</summary>
        private readonly Task<string> _stdout;
        /// <summary>持续读取子进程标准错误；Codex，2026-11-14。</summary>
        private readonly Task<string> _stderr;

        /// <summary>创建本地测试进程和文件路径；Codex，2026-11-14。</summary>
        private Fixture(string root, string executable, string dataDirectory, string configPath, int port, Process process)
        {
            Root = root;
            Executable = executable;
            DataDirectory = dataDirectory;
            ConfigPath = configPath;
            Port = port;
            Process = process;
            _stdout = process.StandardOutput.ReadToEndAsync();
            _stderr = process.StandardError.ReadToEndAsync();
            return;
        }

        /// <summary>复制仓库 Mihomo 并只在临时目录的 loopback 端口启动；Codex，2026-11-14。</summary>
        internal static async Task<Fixture> StartAsync(string executableName)
        {
            if (!OperatingSystem.IsWindows()) { Assert.Inconclusive("端口占用查询依赖 Windows TCP/UDP 表。"); }
            string source = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../mihomo.exe"));
            if (!File.Exists(source)) { Assert.Inconclusive("仓库未提供本地 Mihomo 测试核心。"); }
            string root = Path.Combine(Path.GetTempPath(), "proxy-port-takeover-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                string executable = Path.Combine(root, executableName);
                File.Copy(source, executable);
                string dataDirectory = Path.Combine(root, "runtime", "v2", "instances", "takeover-test");
                Directory.CreateDirectory(dataDirectory);
                int port = GetFreePort();
                string configPath = Path.Combine(dataDirectory, "config.yaml");
                File.WriteAllText(configPath, $"mixed-port: {port}\nallow-lan: false\nbind-address: 127.0.0.1\nmode: direct\nlog-level: error\n", new UTF8Encoding(false));
                ProcessStartInfo start = new(executable)
                {
                    WorkingDirectory = root,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                start.ArgumentList.Add("-d");
                start.ArgumentList.Add(dataDirectory);
                start.ArgumentList.Add("-f");
                start.ArgumentList.Add(configPath);
                Process process = Process.Start(start) ?? throw new InvalidOperationException("临时回环核心未启动。");
                Fixture fixture = new(root, executable, dataDirectory, configPath, port, process);
                try
                {
                    await fixture.WaitForListenerAsync();
                    return fixture;
                }
                catch
                {
                    await fixture.DisposeAsync();
                    throw;
                }
            }
            catch
            {
                if (Directory.Exists(root)) { DeleteTemporaryRoot(root); }
                throw;
            }
        }

        /// <summary>等待复制核心只在其回环测试端口监听；Codex，2026-11-14。</summary>
        private async Task WaitForListenerAsync()
        {
            long deadline = Environment.TickCount64 + 15000;
            while (!PortConflictInspector.IsListening(Port))
            {
                if (Process.HasExited) { throw new InvalidOperationException("临时 Mihomo 已退出：" + await _stderr + await _stdout); }
                if (Environment.TickCount64 >= deadline) { throw new TimeoutException("临时 Mihomo 未在回环端口启动。"); }
                await Task.Delay(100);
            }

            return;
        }

        /// <summary>等待端口检查器确认临时核心已退出；Codex，2026-11-14。</summary>
        internal async Task WaitForExitAsync()
        {
            using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(5));
            await Process.WaitForExitAsync(timeout.Token);
            await Task.WhenAll(_stdout, _stderr);
            return;
        }

        /// <summary>等待操作系统的监听器快照移除已退出的临时核心；Codex，2026-11-14。</summary>
        internal async Task WaitForPortClosedAsync()
        {
            long deadline = Environment.TickCount64 + 6000;
            while (PortConflictInspector.IsListening(Port))
            {
                if (Environment.TickCount64 >= deadline) { throw new TimeoutException("测试核心退出后，监听器快照仍未释放回环端口。"); }
                await Task.Delay(100);
            }

            return;
        }

        /// <summary>写入格式与运行时一致的 manifest，用于验证 PID/启动时刻绑定；Codex，2026-11-14。</summary>
        internal void WriteManifest(int pid, DateTimeOffset startedAt)
        {
            string manifestPath = Path.Combine(Root, "runtime", "v2", "manifests", RuntimeId + ".json");
            Directory.CreateDirectory(Path.GetDirectoryName(manifestPath)!);
            object manifest = new
            {
                runtimeId = RuntimeId,
                processId = pid,
                startedAt,
                executablePath = Executable,
                dataDirectory = DataDirectory,
                configPath = ConfigPath,
                controllerPort = 0
            };
            File.WriteAllText(manifestPath, JsonSerializer.Serialize(manifest, JsonDefaults.Options), new UTF8Encoding(false));
            return;
        }

        /// <summary>终止测试副本、收尾输出并核对后递归删除临时根目录；Codex，2026-11-14。</summary>
        public async ValueTask DisposeAsync()
        {
            if (!Process.HasExited)
            {
                Process.Kill(entireProcessTree: false);
                using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(5));
                await Process.WaitForExitAsync(timeout.Token);
            }

            await Task.WhenAll(_stdout, _stderr);
            Process.Dispose();
            DeleteTemporaryRoot(Root);
            return;
        }

        /// <summary>只允许递归删除本测试此前创建的 temp 子目录；Codex，2026-11-14。</summary>
        private static void DeleteTemporaryRoot(string root)
        {
            string fullRoot = Path.GetFullPath(root);
            string tempRoot = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string boundary = tempRoot + Path.DirectorySeparatorChar;
            if (!fullRoot.StartsWith(boundary, StringComparison.OrdinalIgnoreCase)
                || !Path.GetFileName(fullRoot).StartsWith("proxy-port-takeover-", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("拒绝清理测试目录边界之外的路径。");
            }

            if (Directory.Exists(fullRoot)) { Directory.Delete(fullRoot, true); }
            return;
        }
    }
}
