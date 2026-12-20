using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ProxyManager.Core;

namespace ProxyManager.Tests;

/// <summary>用只读脚本响应验证 ChatGPT 桌面服务，不启动真实应用或修改系统规则；Codex，2026-11-13。</summary>
[TestClass]
public sealed class ChatGptDesktopTests
{
    /// <summary>验证路径发现解析执行别名、实际程序和 Codex CLI 路径；Codex，2026-11-13。</summary>
    [TestMethod]
    public async Task ResolveAsyncReturnsAutomaticallyDiscoveredPaths()
    {
        using ProgramFixtures programs = new();
        List<string> scripts = [];
        ChatGptDesktopService service = CreateService(programs, script =>
        {
            scripts.Add(script);
            return programs.TargetJson;
        });

        ChatGptTarget target = await service.ResolveAsync();

        Assert.AreEqual(programs.ChatGptPath, target.ExecutablePath);
        Assert.AreEqual(programs.ChatGptPath, target.ActualExePath);
        Assert.AreEqual(programs.CodexPath, target.CodexBinPath);
        Assert.AreEqual(1, scripts.Count);
        StringAssert.Contains(scripts[0], "Get-AppxPackage");
        return;
    }

    /// <summary>验证空连接快照不会报告代理成功，并说明快照覆盖范围；Codex，2026-11-13。</summary>
    [TestMethod]
    public async Task EmptyTcpSnapshotIsReportedAsUnverified()
    {
        using ProgramFixtures programs = new();
        ChatGptDesktopService service = CreateService(programs, script =>
        {
            if (script.Contains("Get-NetTCPConnection", StringComparison.Ordinal))
            {
                return JsonSerializer.Serialize(new { Running = true, SnapshotOk = true, ProcessCount = 2, Connections = Array.Empty<object>() });
            }

            return programs.TargetJson;
        });

        string report = await service.GetConnectionsReportAsync(7900);

        StringAssert.Contains(report, "已建立 TCP 快照");
        StringAssert.Contains(report, "结果未验证");
        StringAssert.Contains(report, "UDP/QUIC");
        return;
    }

    /// <summary>验证快照中的公网直连被标记为需要检查；Codex，2026-11-13。</summary>
    [TestMethod]
    public async Task PublicTcpConnectionIsReportedAsDirect()
    {
        using ProgramFixtures programs = new();
        ChatGptDesktopService service = CreateService(programs, script =>
        {
            if (script.Contains("Get-NetTCPConnection", StringComparison.Ordinal))
            {
                object[] connections = [new { ProcessId = 42, ProcessName = "ChatGPT", RemoteAddress = "203.0.113.8", RemotePort = 443 }];
                return JsonSerializer.Serialize(new { Running = true, SnapshotOk = true, ProcessCount = 1, Connections = connections });
            }

            return programs.TargetJson;
        });

        string report = await service.GetConnectionsReportAsync(7900);

        StringAssert.Contains(report, "公网直连");
        StringAssert.Contains(report, "发现非专用代理连接");
        StringAssert.Contains(report, "不包含 UDP/QUIC");
        return;
    }

    /// <summary>验证只有覆盖全部目标程序的真实 V2 规则才显示为启用；Codex，2026-11-13。</summary>
    [TestMethod]
    public async Task FirewallStatusRejectsPartialProgramCoverage()
    {
        using ProgramFixtures programs = new();
        bool fullCoverage = true;
        ChatGptDesktopService service = CreateService(programs, script =>
        {
            if (script.Contains("function Get-GuardState", StringComparison.Ordinal))
            {
                return JsonSerializer.Serialize(new { Enabled = fullCoverage, RuleCount = 2, CoveredPrograms = fullCoverage ? 2 : 1, ExpectedPrograms = 2 });
            }

            return programs.TargetJson;
        });

        Assert.IsTrue(await service.GetFirewallGuardAsync());
        fullCoverage = false;
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => service.GetFirewallGuardAsync());
        return;
    }

    /// <summary>读权限不足时只重试提权读取，不误报围栏关闭；Codex，2026-11-13。</summary>
    [TestMethod]
    public async Task FirewallReadRetriesAuthorizationWithoutAssumingDisabled()
    {
        using ProgramFixtures programs = new();
        int elevatedReads = 0;
        var service = new ChatGptDesktopService((script, input, elevated, token) =>
        {
            if (!script.Contains("function Get-GuardState", StringComparison.Ordinal)) { return Task.FromResult(programs.TargetJson); }
            if (!elevated) { throw new InvalidOperationException("Access is denied"); }
            elevatedReads++;
            return Task.FromResult("{\"Enabled\":true,\"RuleCount\":2,\"CoveredPrograms\":2,\"ExpectedPrograms\":2}");
        });
        Assert.IsTrue(await service.GetFirewallGuardAsync());
        Assert.AreEqual(1, elevatedReads);
        return;
    }

    /// <summary>围栏写操作仅传递 V2 前缀和准确的目标程序，确认读回后才成功；Codex，2026-11-13。</summary>
    [TestMethod]
    public async Task FirewallWriteUsesV2NamespaceAndRequiresReadback()
    {
        using ProgramFixtures programs = new();
        int writes = 0;
        var service = new ChatGptDesktopService((script, input, elevated, token) =>
        {
            if (!input.TryGetValue("Mode", out object? mode) || mode?.ToString() != "enable") { return Task.FromResult(programs.TargetJson); }
            Assert.IsTrue(elevated);
            Assert.AreEqual("ProxyManagerV2-ChatGPT-Proxy-Guard", input["Prefix"]);
            Assert.IsFalse(script.Contains("CRM-ChatGPT-Proxy-Guard", StringComparison.Ordinal));
            Assert.AreEqual(2, ((IEnumerable<string>)input["Targets"]!).Count());
            writes++;
            return Task.FromResult("{\"Enabled\":false,\"RuleCount\":1,\"CoveredPrograms\":1,\"ExpectedPrograms\":2}");
        });
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => service.SetFirewallGuardAsync(true));
        Assert.AreEqual(1, writes);
        return;
    }

    /// <summary>旧 DLL 劫持仍存在时，在任何终止动作前拒绝系统代理重启；Codex，2026-11-13。</summary>
    [TestMethod]
    public async Task LegacyShimBlocksRestartBeforeAnyProcessMutation()
    {
        using ProgramFixtures programs = new();
        string shim = Path.Combine(Path.GetDirectoryName(programs.CodexPath)!, "codex-proxy-override.txt");
        await File.WriteAllTextAsync(shim, "7900", new System.Text.UTF8Encoding(false));
        int queries = 0;
        var service = new ChatGptDesktopService((script, input, elevated, token) => { queries++; return Task.FromResult(programs.TargetJson); });
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => service.RestartWithSystemProxyAsync());
        Assert.AreEqual(1, queries, "发现旧 shim 后只能完成发现查询，不得执行停止进程脚本");
        return;
    }

    /// <summary>验证 codex.exe 同时位于根目录与哈希子目录时不误报越界，并完整安装与切回系统代理；Codex，2026-11-13。</summary>
    [TestMethod]
    public void CodexShimInstallAndUseSystemHandleRootAndSubdirectoryCodexExe()
    {
        string sandbox = Path.Combine(Path.GetTempPath(), "chatgpt-desktop-tests-" + Guid.NewGuid().ToString("N"));
        string binRoot = Path.Combine(sandbox, "OpenAI", "Codex", "bin");
        string subDir = Path.Combine(binRoot, "9e1da79431da526b");
        string rootExe = Path.Combine(binRoot, "codex.exe");
        string subExe = Path.Combine(subDir, "codex.exe");
        Directory.CreateDirectory(binRoot);
        Directory.CreateDirectory(subDir);
        File.WriteAllBytes(rootExe, []);
        File.WriteAllBytes(subExe, []);
        File.WriteAllText(Path.Combine(subDir, "codex-proxy-override.txt"), "127.0.0.1:7897", new System.Text.UTF8Encoding(false));

        try
        {
            var target = new ChatGptTarget(Path.Combine(sandbox, "ChatGPT.exe"), Path.Combine(sandbox, "ChatGPT.exe"), rootExe);
            CodexProxyShim.Install(target, 7900, binRoot, _ => false);

            Assert.IsTrue(CodexProxyShim.IsOwned(binRoot), "bin 根目录应完成自研 winhttp 部署");
            Assert.IsTrue(CodexProxyShim.IsOwned(subDir), "哈希子目录应完成自研 winhttp 部署");
            Assert.AreEqual("127.0.0.1:7900", File.ReadAllText(Path.Combine(binRoot, "codex-proxy-override.txt")));
            Assert.AreEqual("127.0.0.1:7900", File.ReadAllText(Path.Combine(subDir, "codex-proxy-override.txt")));
            Assert.AreEqual("127.0.0.1:7897", File.ReadAllText(Path.Combine(subDir, "codex-proxy-override.txt.before-v2")));

            ChatGptDesktopService.EnsureNoLegacyCodexShim(target, binRoot);
            CodexProxyShim.UseSystem(target, binRoot);

            Assert.AreEqual("system", File.ReadAllText(Path.Combine(binRoot, "codex-proxy-override.txt")));
            Assert.AreEqual("system", File.ReadAllText(Path.Combine(subDir, "codex-proxy-override.txt")));
            Assert.IsFalse(File.Exists(Path.Combine(sandbox, "OpenAI", "Codex", "codex-proxy-override.txt")), "不应写到 bin 上级目录");

            File.WriteAllBytes(Path.Combine(subDir, "winhttp.dll"), [1, 2, 3, 4]);
            Assert.ThrowsExactly<InvalidOperationException>(() => ChatGptDesktopService.EnsureNoLegacyCodexShim(target, binRoot));
        }
        finally
        {
            if (Path.GetFullPath(sandbox).StartsWith(Path.Combine(Path.GetTempPath(), "chatgpt-desktop-tests-"), StringComparison.OrdinalIgnoreCase))
            {
                Directory.Delete(sandbox, recursive: true);
            }
        }
        return;
    }

    /// <summary>验证同名近似前缀目录仍被判定为越界；Codex，2026-11-13。</summary>
    [TestMethod]
    public void CodexShimBoundaryRejectsSiblingPrefixDirectory()
    {
        string root = Path.Combine(Path.GetTempPath(), "OpenAI", "Codex", "bin");
        string sibling = Path.Combine(Path.GetTempPath(), "OpenAI", "Codex", "bin2");
        string child = Path.Combine(root, "9e1da79431da526b");

        Assert.IsTrue(CodexProxyShim.IsSameOrSubdirectory(root, root));
        Assert.IsTrue(CodexProxyShim.IsSameOrSubdirectory(child, root));
        Assert.IsFalse(CodexProxyShim.IsSameOrSubdirectory(sibling, root));
        return;
    }

    /// <summary>通过脚本结果注入替代操作系统调用；Codex，2026-11-13。</summary>
    private static ChatGptDesktopService CreateService(ProgramFixtures programs, Func<string, string> response)
    {
        return new ChatGptDesktopService((script, arguments, elevated, cancellationToken) =>
        {
            return Task.FromResult(response(script));
        });
    }

    /// <summary>为解析和规则读取提供临时空文件，避免运行或修改真实程序；Codex，2026-11-13。</summary>
    private sealed class ProgramFixtures : IDisposable
    {
        private readonly string _root;

        public string ChatGptPath { get; }
        public string CodexPath { get; }
        public string TargetJson { get; }

        public ProgramFixtures()
        {
            _root = Path.Combine(Path.GetTempPath(), "chatgpt-desktop-tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_root);
            ChatGptPath = Path.Combine(_root, "ChatGPT.exe");
            CodexPath = Path.Combine(_root, "codex.exe");
            File.WriteAllBytes(ChatGptPath, []);
            File.WriteAllBytes(CodexPath, []);
            TargetJson = JsonSerializer.Serialize(new ChatGptTarget(ChatGptPath, ChatGptPath, CodexPath));
            return;
        }

        public void Dispose()
        {
            if (!Path.GetFullPath(_root).StartsWith(Path.Combine(Path.GetTempPath(), "chatgpt-desktop-tests-"), StringComparison.OrdinalIgnoreCase)) { throw new InvalidOperationException("测试目录越界"); }
            Directory.Delete(_root, recursive: true);
            return;
        }
    }
}
