using System.Diagnostics;
using System.IO.Pipes;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ProxyManager.Core;

namespace ProxyManager.Tests;

/// <summary>检查 Antigravity 路径发现及隔离启动宿主，不启动真实桌面应用；Codex，2026-11-14。</summary>
[TestClass]
public sealed class ApplicationLauncherTests
{
    /// <summary>有效手动路径优先于实例名称触发的自动发现；Codex，2026-11-14。</summary>
    [TestMethod]
    public void DiscoveryPreservesAnExistingManualPath()
    {
        string root = CreateTemporaryDirectory();
        try
        {
            string configuredPath = Path.Combine(root, "My Antigravity.exe");
            File.WriteAllBytes(configuredPath, []);
            string normalPath = CreateFixture(root, "Local", "Programs", "antigravity", "Antigravity.exe");
            string selected = AntigravityDiscovery.ResolveExecutablePath(configuredPath, "Antigravity IDE", Path.Combine(root, "Local"), Path.Combine(root, "ProgramFiles"));
            Assert.AreEqual(Path.GetFullPath(configuredPath), selected);
            Assert.AreNotEqual(normalPath, selected);
        }
        finally
        {
            DeleteTemporaryDirectory(root);
        }

        return;
    }

    /// <summary>旧 IDE 路径和名称均迁移至 App，不再影响发现顺序；Codex。</summary>
    [TestMethod]
    public void DiscoverySelectsNormalAndIdeInstallPathsByIntent()
    {
        string root = CreateTemporaryDirectory();
        try
        {
            string localAppData = Path.Combine(root, "Local");
            string programFiles = Path.Combine(root, "ProgramFiles");
            string normalPath = CreateFixture(localAppData, "Programs", "antigravity", "Antigravity.exe");
            string idePath = CreateFixture(localAppData, "Programs", "Antigravity IDE", "Antigravity IDE.exe");
            string normal = AntigravityDiscovery.ResolveExecutablePath("", "Antigravity", localAppData, programFiles);
            string ide = AntigravityDiscovery.ResolveExecutablePath("", "Antigravity IDE", localAppData, programFiles);
            Assert.AreEqual(normalPath, normal);
            Assert.AreEqual(normalPath, ide);
            Assert.AreEqual(normalPath, AntigravityDiscovery.ResolveExecutablePath(idePath, "Antigravity", localAppData, programFiles));
        }
        finally
        {
            DeleteTemporaryDirectory(root);
        }

        return;
    }

    /// <summary>只安装 IDE 时必须报告 App 缺失，禁止静默启动 IDE；Codex。</summary>
    [TestMethod]
    public void DiscoveryRejectsIdeWhenAppIsMissing()
    {
        string root = CreateTemporaryDirectory();
        try
        {
            string ide = CreateFixture(root, "Programs", "Antigravity IDE", "Antigravity IDE.exe");
            Assert.ThrowsExactly<FileNotFoundException>(() => AntigravityDiscovery.ResolveExecutablePath(ide, "Antigravity IDE", root, ""));
        }
        finally { DeleteTemporaryDirectory(root); }
        return;
    }

    /// <summary>核对 Antigravity Chromium 本地回环绕过与代理环境；Codex，2026-11-14。</summary>
    [TestMethod]
    public void AntigravityStartInfoKeepsLoopbackOutOfTheProxy()
    {
        string root = CreateTemporaryDirectory();
        try
        {
            string executable = Path.Combine(root, "Antigravity.exe");
            File.WriteAllBytes(executable, []);
            PortBinding binding = new() { Id = "main", OriginalPort = 7899, PreviewPort = 17899 };
            InstanceProfile instance = new()
            {
                Id = "main",
                Kind = "antigravity",
                Bindings = [binding],
                Launch = new LaunchProfile { ExecutablePath = executable }
            };
            ProcessStartInfo startInfo = ApplicationLauncher.CreateStartInfo(instance, binding, []);
            CollectionAssert.Contains(startInfo.ArgumentList.ToArray(), "--proxy-bypass-list=localhost;127.0.0.1;[::1]");
            Assert.AreEqual("localhost,127.0.0.1,::1", startInfo.Environment["NO_PROXY"]);
        }
        finally
        {
            DeleteTemporaryDirectory(root);
        }

        return;
    }

    /// <summary>验证关闭调用方后宿主仍会排空隔离子进程的大量输出；Codex，2026-11-14。</summary>
    [TestMethod]
    public async Task LaunchHostDrainsOutputAfterTheCallerReturns()
    {
        string? detectedHostPath = FindDesktopHostPath();
        if (detectedHostPath is null)
        {
            Assert.Inconclusive("需先编译桌面宿主项目");
        }

        string hostPath = detectedHostPath ?? throw new AssertFailedException("未找到桌面启动宿主");
        string root = CreateTemporaryDirectory();
        string scriptPath = Path.Combine(root, "output fixture.ps1");
        string sentinelPath = Path.Combine(root, "finished.txt");
        string script = "$ErrorActionPreference = 'Stop'\n"
            + "for ($i = 0; $i -lt 3000; $i++) { [Console]::Out.WriteLine(('stdout-' + $i.ToString() + ('x' * 128))); [Console]::Error.WriteLine(('stderr-' + $i.ToString() + ('y' * 128))) }\n"
            + "Start-Sleep -Milliseconds 1200\n"
            + "[IO.File]::WriteAllText($args[0], 'complete', [Text.UTF8Encoding]::new($false))\n";
        File.WriteAllText(scriptPath, script, new System.Text.UTF8Encoding(false));
        try
        {
            string powershellPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe");
            if (!File.Exists(powershellPath))
            {
                Assert.Inconclusive("需要 Windows PowerShell 作为隔离子进程夹具");
            }

            ProcessStartInfo target = new(powershellPath)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = root
            };
            target.ArgumentList.Add("-NoLogo");
            target.ArgumentList.Add("-NoProfile");
            target.ArgumentList.Add("-NonInteractive");
            target.ArgumentList.Add("-File");
            target.ArgumentList.Add(scriptPath);
            target.ArgumentList.Add(sentinelPath);
            await ApplicationLaunchHost.LaunchAsync(target, hostPath, CancellationToken.None);
            await WaitForFileAsync(sentinelPath, TimeSpan.FromSeconds(15));
            Assert.AreEqual("complete", File.ReadAllText(sentinelPath, System.Text.Encoding.UTF8));
        }
        finally
        {
            DeleteTemporaryDirectory(root);
        }

        return;
    }

    /// <summary>零退出码也不能掩盖启动确认期内立即退出；Codex，2026-11-14。</summary>
    [TestMethod]
    public async Task LaunchHostReportsAnImmediateZeroExitAsFailure()
    {
        string? detectedHostPath = FindDesktopHostPath();
        if (detectedHostPath is null)
        {
            Assert.Inconclusive("需先编译桌面宿主项目");
        }

        string hostPath = detectedHostPath ?? throw new AssertFailedException("未找到桌面启动宿主");
        string powershellPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe");
        if (!File.Exists(powershellPath))
        {
            Assert.Inconclusive("需要 Windows 命令解释器作为立即退出夹具");
        }

        string root = CreateTemporaryDirectory();
        string scriptPath = Path.Combine(root, "exit fixture.ps1");
        File.WriteAllText(scriptPath, "exit 0\n", new System.Text.UTF8Encoding(false));
        try
        {
            ProcessStartInfo target = new(powershellPath)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = root
            };
            // 此夹具专门使用 cmd 的 exit 内建命令，避免 PowerShell 冷启动超过启动确认期。
            target.ArgumentList.Add("/d");
            target.ArgumentList.Add("/c");
            target.ArgumentList.Add("exit 0");
            InvalidOperationException failure = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
                async () => await ApplicationLaunchHost.LaunchAsync(target, hostPath, CancellationToken.None));
            StringAssert.Contains(failure.Message, "程序启动后立即退出");
        }
        finally
        {
            DeleteTemporaryDirectory(root);
        }

        return;
    }

    /// <summary>客户端发出启动请求后断开时，宿主仍排空目标 stdout 与 stderr；Codex，2026-11-14。</summary>
    [TestMethod]
    public async Task LaunchHostKeepsDrainingWhenClientDisconnectsBeforeAcknowledgement()
    {
        string? detectedHostPath = FindDesktopHostPath();
        if (detectedHostPath is null)
        {
            Assert.Inconclusive("需先编译桌面宿主项目");
        }

        string hostPath = detectedHostPath ?? throw new AssertFailedException("未找到桌面启动宿主");
        string powershellPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe");
        if (!File.Exists(powershellPath))
        {
            Assert.Inconclusive("需要 Windows PowerShell 作为隔离子进程夹具");
        }

        string root = CreateTemporaryDirectory();
        string scriptPath = Path.Combine(root, "disconnected fixture.ps1");
        string sentinelPath = Path.Combine(root, "finished.txt");
        string script = "$ErrorActionPreference = 'Stop'\n"
            + "for ($i = 0; $i -lt 5000; $i++) { [Console]::Out.WriteLine(('stdout-' + $i.ToString() + ('x' * 128))); [Console]::Error.WriteLine(('stderr-' + $i.ToString() + ('y' * 128))) }\n"
            + "Start-Sleep -Milliseconds 1200\n"
            + "[IO.File]::WriteAllText($args[0], 'complete', [Text.UTF8Encoding]::new($false))\n";
        File.WriteAllText(scriptPath, script, new System.Text.UTF8Encoding(false));
        string pipeName = "ProxyManagerLaunchTest-" + Guid.NewGuid().ToString("N");
        await using NamedPipeServerStream pipe = new(pipeName, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using Process host = new()
        {
            StartInfo = CreateHostProcessStartInfo(hostPath, pipeName)
        };
        try
        {
            using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(20));
            Assert.IsTrue(host.Start(), "桌面宿主未启动");
            await pipe.WaitForConnectionAsync(deadline.Token);
            ProcessStartInfo target = CreatePowerShellFixture(powershellPath, root, scriptPath, sentinelPath);
            Dictionary<string, string> environment = target.Environment
                .Where(entry => entry.Value is not null)
                .ToDictionary(entry => entry.Key, entry => entry.Value ?? "", StringComparer.OrdinalIgnoreCase);
            object request = new
            {
                FileName = target.FileName,
                Arguments = target.ArgumentList.ToArray(),
                WorkingDirectory = target.WorkingDirectory,
                Environment = environment
            };
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(request);
            await pipe.WriteAsync(bytes, deadline.Token);
            await pipe.WriteAsync("\n"u8.ToArray(), deadline.Token);
            await pipe.FlushAsync(deadline.Token);
            await pipe.DisposeAsync();
            await WaitForFileAsync(sentinelPath, TimeSpan.FromSeconds(15));
            await host.WaitForExitAsync(deadline.Token);
            Assert.AreEqual(0, host.ExitCode);
            Assert.AreEqual("complete", File.ReadAllText(sentinelPath, System.Text.Encoding.UTF8));
        }
        finally
        {
            if (!host.HasExited)
            {
                host.Kill(entireProcessTree: true);
                await host.WaitForExitAsync();
            }

            DeleteTemporaryDirectory(root);
        }

        return;
    }

    /// <summary>在系统临时目录创建隔离夹具目录；Codex，2026-11-14。</summary>
    private static string CreateTemporaryDirectory()
    {
        string path = Path.Combine(Path.GetTempPath(), "v2-launch-fixture-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    /// <summary>创建内容为空的可发现路径夹具；Codex，2026-11-14。</summary>
    private static string CreateFixture(string root, params string[] segments)
    {
        string path = segments.Aggregate(root, Path.Combine);
        Directory.CreateDirectory(Path.GetDirectoryName(path) ?? throw new InvalidOperationException("夹具目录无效"));
        File.WriteAllBytes(path, []);
        return Path.GetFullPath(path);
    }

    /// <summary>仅清除当前测试创建且位于系统临时目录中的夹具；Codex，2026-11-14。</summary>
    private static void DeleteTemporaryDirectory(string root)
    {
        string temporaryRoot = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        string fullPath = Path.GetFullPath(root);
        if (!fullPath.StartsWith(temporaryRoot, StringComparison.OrdinalIgnoreCase) || !Directory.Exists(fullPath))
        {
            return;
        }

        // 子进程写完标记后还可能短暂持有工作目录；只重试当前夹具，不结束外部进程。
        for (int attempt = 0; ; attempt++)
        {
            try { Directory.Delete(fullPath, true); break; }
            catch (IOException) when (attempt < 19) { Thread.Sleep(250); }
        }
        return;
    }

    /// <summary>查找本次测试构建对应的桌面宿主应用程序；Codex，2026-11-14。</summary>
    private static string? FindDesktopHostPath()
    {
        string assemblyPath = typeof(ProxyManager.Desktop.App).Assembly.Location;
        string sibling = Path.ChangeExtension(assemblyPath, ".exe");
        if (File.Exists(sibling))
        {
            return sibling;
        }

        string projectRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../"));
        foreach (string configuration in new[] { "Debug", "Release" })
        {
            string candidate = Path.Combine(projectRoot, "src", "ProxyManager.Desktop", "bin", configuration, "net10.0-windows", "ProxyManager.Desktop.exe");
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    /// <summary>构造隔离桌面宿主进程启动参数；Codex，2026-11-14。</summary>
    private static ProcessStartInfo CreateHostProcessStartInfo(string hostPath, string pipeName)
    {
        ProcessStartInfo startInfo = new(hostPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(hostPath) ?? AppContext.BaseDirectory
        };
        startInfo.ArgumentList.Add(ApplicationLaunchHost.HostArgument);
        startInfo.ArgumentList.Add(pipeName);
        return startInfo;
    }

    /// <summary>创建输出量可填满匿名管道的 PowerShell 隔离夹具；Codex，2026-11-14。</summary>
    private static ProcessStartInfo CreatePowerShellFixture(string powershellPath, string workingDirectory, string scriptPath, string sentinelPath)
    {
        ProcessStartInfo target = new(powershellPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = workingDirectory
        };
        target.ArgumentList.Add("-NoLogo");
        target.ArgumentList.Add("-NoProfile");
        target.ArgumentList.Add("-NonInteractive");
        target.ArgumentList.Add("-File");
        target.ArgumentList.Add(scriptPath);
        target.ArgumentList.Add(sentinelPath);
        return target;
    }

    /// <summary>等待隔离子进程写入完成标记并限定最长等待时间；Codex，2026-11-14。</summary>
    private static async Task WaitForFileAsync(string path, TimeSpan timeout)
    {
        using CancellationTokenSource deadline = new(timeout);
        while (!File.Exists(path))
        {
            await Task.Delay(TimeSpan.FromMilliseconds(50), deadline.Token);
        }

        return;
    }
}
