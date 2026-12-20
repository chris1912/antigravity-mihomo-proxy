using System.Diagnostics;
using System.ComponentModel;
using System.Net;
using System.Text;
using System.Text.Json;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("ProxyManager.Tests")]

namespace ProxyManager.Core;

/// <summary>自动发现的 ChatGPT 桌面端与 Codex CLI 路径；Codex，2026-11-13。</summary>
public sealed record ChatGptTarget(string ExecutablePath, string ActualExePath, string CodexBinPath);

/// <summary>提供 ChatGPT 桌面端发现、连接核验、防火墙围栏和系统代理重启；Codex，2026-11-13。</summary>
public sealed class ChatGptDesktopService
{
    private const string FirewallPrefix = "ProxyManagerV2-ChatGPT-Proxy-Guard";
    private readonly Func<string, IReadOnlyDictionary<string, object?>, bool, CancellationToken, Task<string>> _runScript;

    /// <summary>创建使用隐藏 PowerShell 子进程的服务；Codex，2026-11-13。</summary>
    public ChatGptDesktopService()
    {
        _runScript = RunPowerShellAsync;
        return;
    }

    /// <summary>创建可注入只读脚本结果的服务，仅用于自动化测试；Codex，2026-11-13。</summary>
    internal ChatGptDesktopService(Func<string, IReadOnlyDictionary<string, object?>, bool, CancellationToken, Task<string>> runScript)
    {
        ArgumentNullException.ThrowIfNull(runScript);
        _runScript = runScript;
        return;
    }

    /// <summary>自动查找 ChatGPT 可执行文件及 Codex CLI，无需手工输入路径；Codex，2026-11-13。</summary>
    public async Task<ChatGptTarget> ResolveAsync(CancellationToken cancellationToken = default)
    {
        string json = await _runScript(ResolveScript, new Dictionary<string, object?>(), false, cancellationToken).ConfigureAwait(false);
        ChatGptTarget? target = JsonSerializer.Deserialize<ChatGptTarget>(json);
        if (target is null || string.IsNullOrWhiteSpace(target.ExecutablePath) || string.IsNullOrWhiteSpace(target.ActualExePath))
        {
            throw new InvalidOperationException("未找到 ChatGPT 桌面端可执行文件。");
        }

        return target;
    }

    /// <summary>核验当前 ChatGPT 应用树已建立的 TCP 连接，并明确标注快照范围；Codex，2026-11-13。</summary>
    public async Task<string> GetConnectionsReportAsync(int proxyPort, CancellationToken cancellationToken = default)
    {
        if (proxyPort is < 1 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(proxyPort));
        }

        ChatGptTarget target = await ResolveAsync(cancellationToken).ConfigureAwait(false);
        var input = new Dictionary<string, object?>
        {
            ["ActualExePath"] = target.ActualExePath,
            ["ProxyPort"] = proxyPort,
            ["SystemProxyPorts"] = new[] { 7897, 7898 }
        };
        string json = await _runScript(ConnectionScript, input, false, cancellationToken).ConfigureAwait(false);
        ConnectionSnapshot? snapshot = JsonSerializer.Deserialize<ConnectionSnapshot>(json);
        if (snapshot is null)
        {
            throw new InvalidDataException("无法解析 ChatGPT TCP 快照。");
        }

        return FormatConnectionReport(snapshot, proxyPort);
    }

    /// <summary>读取实际 V2 防火墙规则；零条规则为关闭，部分或无效配置抛出异常；Codex，2026-11-13。</summary>
    public async Task<bool> GetFirewallGuardAsync(CancellationToken cancellationToken = default)
    {
        ChatGptTarget target;
        try
        {
            target = await ResolveAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidOperationException)
        {
            throw new InvalidOperationException("ChatGPT 路径未解析，无法读取 V2 防火墙状态。");
        }

        string json = await RunFirewallReadAsync(FirewallScript, FirewallInput(target, false, "read"), cancellationToken).ConfigureAwait(false);
        FirewallSnapshot? snapshot = JsonSerializer.Deserialize<FirewallSnapshot>(json);
        if (snapshot is null)
        {
            throw new InvalidDataException("无法读取 V2 防火墙规则状态。");
        }

        if (snapshot.RuleCount == 0)
        {
            return false;
        }

        if (!snapshot.Enabled || snapshot.CoveredPrograms < snapshot.ExpectedPrograms)
        {
            throw new InvalidOperationException("V2 防火墙围栏规则不完整或已禁用，无法安全显示为关闭。");
        }

        return true;
    }

    /// <summary>只增删本程序 V2 前缀规则，并在系统回读后确认结果；Codex，2026-11-13。</summary>
    public async Task SetFirewallGuardAsync(bool enabled, CancellationToken cancellationToken = default)
    {
        Dictionary<string, object?> input;
        if (enabled)
        {
            ChatGptTarget target = await ResolveAsync(cancellationToken).ConfigureAwait(false);
            input = FirewallInput(target, true, "enable");
        }
        else
        {
            input = new Dictionary<string, object?> { ["Mode"] = "disable", ["Prefix"] = FirewallPrefix, ["Targets"] = Array.Empty<string>() };
        }

        string json = await _runScript(FirewallScript, input, true, cancellationToken).ConfigureAwait(false);
        FirewallSnapshot? result = JsonSerializer.Deserialize<FirewallSnapshot>(json);
        if (result is null || (enabled && (!result.Enabled || result.CoveredPrograms < result.ExpectedPrograms)) || (!enabled && result.RuleCount != 0))
        {
            throw new InvalidOperationException("Windows 防火墙未能确认请求的 V2 围栏状态。");
        }

        return;
    }

    /// <summary>停止解析出的 ChatGPT 主应用进程树并以 Windows 系统代理重新启动；Codex，2026-11-13。</summary>
    public async Task RestartWithSystemProxyAsync(CancellationToken cancellationToken = default)
    {
        ChatGptTarget target = await ResolveAsync(cancellationToken).ConfigureAwait(false);
        EnsureNoLegacyCodexShim(target);
        var input = new Dictionary<string, object?>
        {
            ["ActualExePath"] = target.ActualExePath,
            ["LaunchPath"] = target.ExecutablePath,
            ["FirewallPrefix"] = "CRM-ChatGPT-Proxy-Guard",
            ["LegacyProgramPaths"] = new[] { target.ActualExePath, target.CodexBinPath },
            ["ManagerProcessId"] = Environment.ProcessId,
            ["TimeoutSeconds"] = 120
        };
        bool v2GuardEnabled = await GetFirewallGuardAsync(cancellationToken).ConfigureAwait(false);
        if (v2GuardEnabled)
        {
            throw new InvalidOperationException("V2 防火墙围栏仍在阻断系统代理端口；请先通过本程序关闭 V2 围栏，再重试。");
        }

        bool legacyConflict = await HasLegacyFirewallConflictAsync(target, cancellationToken).ConfigureAwait(false);
        if (legacyConflict)
        {
            throw new InvalidOperationException("检测到旧 CRM 防火墙规则仍阻断系统代理端口；请在原工具切回，V2 不会修改旧规则。");
        }

        cancellationToken.ThrowIfCancellationRequested();
        CodexProxyShim.UseSystem(target);
        _ = await _runScript(RestartScript, input, false, CancellationToken.None).ConfigureAwait(false);
        return;
    }

    private async Task<string> RunFirewallReadAsync(string script, IReadOnlyDictionary<string, object?> input, CancellationToken cancellationToken)
    {
        try
        {
            return await _runScript(script, input, false, cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidOperationException exception) when (IsAccessDenied(exception))
        {
            return await _runScript(script, input, true, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<bool> HasLegacyFirewallConflictAsync(ChatGptTarget target, CancellationToken cancellationToken)
    {
        var input = new Dictionary<string, object?>
        {
            ["Prefix"] = "CRM-ChatGPT-Proxy-Guard",
            ["Targets"] = new[] { target.ActualExePath, target.CodexBinPath }
        };
        string json = await RunFirewallReadAsync(LegacyFirewallScript, input, cancellationToken).ConfigureAwait(false);
        LegacyFirewallSnapshot? snapshot = JsonSerializer.Deserialize<LegacyFirewallSnapshot>(json);
        if (snapshot is null)
        {
            throw new InvalidDataException("无法确认旧版 ChatGPT 防火墙规则状态，系统代理重启已停止。");
        }

        return snapshot.Conflict;
    }

    private static bool IsAccessDenied(InvalidOperationException exception)
    {
        return exception.Message.Contains("access is denied", StringComparison.OrdinalIgnoreCase)
            || exception.Message.Contains("access denied", StringComparison.OrdinalIgnoreCase)
            || exception.Message.Contains("拒绝访问", StringComparison.OrdinalIgnoreCase)
            || exception.Message.Contains("AccessDenied", StringComparison.OrdinalIgnoreCase);
    }

    private static Dictionary<string, object?> FirewallInput(ChatGptTarget target, bool enabled, string mode)
    {
        List<string> paths = new[] { target.ActualExePath, target.CodexBinPath }
            .Where(path => !string.IsNullOrWhiteSpace(path) && File.Exists(path))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (paths.Count == 0)
        {
            throw new InvalidOperationException("未找到 ChatGPT.exe 或 codex.exe，无法建立防火墙围栏。");
        }

        return new Dictionary<string, object?>
        {
            ["Targets"] = paths,
            ["Enabled"] = enabled,
            ["Mode"] = mode,
            ["Prefix"] = FirewallPrefix,
            ["Generation"] = Guid.NewGuid().ToString("N")
        };
    }

    private static void EnsureNoLegacyCodexShim(ChatGptTarget target)
    {
        EnsureNoLegacyCodexShim(target, CodexProxyShim.GetDefaultRoot());
        return;
    }

    /// <summary>检查当前 Codex 二进制根目录下是否存在非 V2 管理的旧 shim/override 文件；Codex，2026-11-13。</summary>
    internal static void EnsureNoLegacyCodexShim(ChatGptTarget target, string defaultRoot)
    {
        if (string.IsNullOrWhiteSpace(target.CodexBinPath))
        {
            return;
        }

        string? initialDirectory = Path.GetDirectoryName(target.CodexBinPath);
        if (!string.IsNullOrWhiteSpace(initialDirectory) && Directory.Exists(defaultRoot) && CodexProxyShim.IsSameOrSubdirectory(initialDirectory, defaultRoot))
        {
            string normalizedRoot = Path.GetFullPath(defaultRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string[] dirs = CodexProxyShim.ResolveVerifiedDirectories(normalizedRoot)
                .Append(Path.GetFullPath(initialDirectory))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            bool anyOwned = false;
            foreach (string dir in dirs)
            {
                bool hasFiles = File.Exists(Path.Combine(dir, "winhttp.dll")) || File.Exists(Path.Combine(dir, "codex-proxy-override.txt"));
                if (!hasFiles) { continue; }
                if (CodexProxyShim.IsOwned(dir))
                {
                    anyOwned = true;
                    continue;
                }
                if (string.Equals(dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), normalizedRoot, StringComparison.OrdinalIgnoreCase)
                    && !File.Exists(Path.Combine(normalizedRoot, "winhttp.dll")))
                {
                    continue;
                }
                throw new InvalidOperationException("检测到旧版 Codex 代理 shim/override；请在原工具切回后再重启，V2 不会修改旧文件。");
            }
            if ((File.Exists(Path.Combine(normalizedRoot, "winhttp.dll")) || File.Exists(Path.Combine(normalizedRoot, "codex-proxy-override.txt")))
                && !CodexProxyShim.IsOwned(normalizedRoot)
                && (File.Exists(Path.Combine(normalizedRoot, "winhttp.dll")) || !anyOwned))
            {
                throw new InvalidOperationException("检测到旧版 Codex 代理 shim/override；请在原工具切回后再重启，V2 不会修改旧文件。");
            }
            return;
        }

        string? directory = initialDirectory;
        for (int depth = 0; !string.IsNullOrWhiteSpace(directory) && depth < 3; depth++)
        {
            if (depth == 0 && CodexProxyShim.IsOwned(directory)) { return; }
            if (File.Exists(Path.Combine(directory, "winhttp.dll")) || File.Exists(Path.Combine(directory, "codex-proxy-override.txt")))
            {
                throw new InvalidOperationException("检测到旧版 Codex 代理 shim/override；请在原工具切回后再重启，V2 不会修改旧文件。");
            }

            directory = Directory.GetParent(directory)?.FullName;
        }

        return;
    }

    /// <summary>将一次 TCP 快照分为专用代理、系统代理、本地连接和公网直连；Codex，2026-11-13。</summary>
    private static string FormatConnectionReport(ConnectionSnapshot snapshot, int proxyPort)
    {
        if (!snapshot.SnapshotOk)
        {
            return "TCP 快照获取失败，当前连接状态未验证。快照不包含 UDP/QUIC，也不代表后续连接。";
        }

        if (!snapshot.Running)
        {
            return "ChatGPT 桌面端当前未运行。TCP 快照不包含 UDP/QUIC，也不代表后续连接。";
        }

        NetConnection[] connections = snapshot.Connections ?? [];
        if (connections.Length == 0)
        {
            return $"已建立 TCP 快照：未发现活动 TCP 连接，结果未验证。进程数：{snapshot.ProcessCount}。不包含 UDP/QUIC，也不代表后续连接。";
        }

        List<string> lines = [];
        int dedicated = 0;
        int system = 0;
        int direct = 0;
        int local = 0;
        foreach (NetConnection connection in connections)
        {
            string category;
            if (System.Net.IPAddress.TryParse(connection.RemoteAddress, out var remote) && System.Net.IPAddress.IsLoopback(remote) && connection.RemotePort == proxyPort)
            {
                category = "专用代理";
                dedicated++;
            }
            else if (connection.RemotePort is 7897 or 7898)
            {
                category = "系统代理端口";
                system++;
            }
            else if (IPAddress.TryParse(connection.RemoteAddress, out IPAddress? address) && IPAddress.IsLoopback(address))
            {
                category = "本地连接";
                local++;
            }
            else
            {
                category = "公网直连";
                direct++;
            }

            lines.Add($"{connection.ProcessName} PID {connection.ProcessId}: {connection.RemoteAddress}:{connection.RemotePort} ({category})");
        }

        string verdict = system + direct > 0 ? "发现非专用代理连接，请检查。" : dedicated > 0 ? "当前 TCP 快照中的公网连接均走专用代理。" : "未发现可验证的公网代理连接，结果未验证。";
        lines.Insert(0, $"已建立 TCP 快照：{snapshot.ProcessCount} 个 ChatGPT 应用树进程，{connections.Length} 条连接（专用代理 {dedicated}、系统代理端口 {system}、公网直连 {direct}、本地 {local}）。{verdict}");
        lines.Add("范围：不包含 UDP/QUIC，也不代表后续连接。");
        return string.Join(Environment.NewLine, lines);
    }

    /// <summary>以隐藏、隔离的 PowerShell 进程执行静态脚本和 UTF-8 JSON 输入；Codex，2026-11-13。</summary>
    private static async Task<string> RunPowerShellAsync(string script, IReadOnlyDictionary<string, object?> payload, bool elevated, CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("ChatGPT 桌面端服务仅支持 Windows。");
        }

        string id = Guid.NewGuid().ToString("N");
        string scriptPath = Path.Combine(Path.GetTempPath(), "proxy-manager-chatgpt-" + id + ".ps1");
        string inputPath = Path.Combine(Path.GetTempPath(), "proxy-manager-chatgpt-" + id + ".json");
        string outputPath = Path.Combine(Path.GetTempPath(), "proxy-manager-chatgpt-" + id + ".out.json");
        Dictionary<string, object?> config = payload.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
        config["ResultPath"] = outputPath;
        int timeoutSeconds = payload.TryGetValue("TimeoutSeconds", out object? configuredTimeout) && configuredTimeout is int seconds ? Math.Clamp(seconds, 10, 120) : elevated ? 120 : 30;
        bool cleanupFiles = true;
        try
        {
            File.WriteAllText(scriptPath, script, new UTF8Encoding(true));
            File.WriteAllText(inputPath, JsonSerializer.Serialize(config), new UTF8Encoding(false));
            ProcessStartInfo start = new(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"))
            {
                UseShellExecute = elevated,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                RedirectStandardOutput = !elevated,
                RedirectStandardError = !elevated
            };
            if (elevated)
            {
                start.Verb = "runas";
            }
            else
            {
                start.StandardOutputEncoding = Encoding.UTF8;
                start.StandardErrorEncoding = Encoding.UTF8;
            }

            start.ArgumentList.Add("-NoLogo");
            start.ArgumentList.Add("-NoProfile");
            start.ArgumentList.Add("-NonInteractive");
            start.ArgumentList.Add("-File");
            start.ArgumentList.Add(scriptPath);
            start.ArgumentList.Add("-ConfigPath");
            start.ArgumentList.Add(inputPath);

            Process process;
            try
            {
                process = Process.Start(start) ?? throw new InvalidOperationException("无法启动 PowerShell 子进程。");
            }
            catch (Win32Exception exception) when (elevated && exception.NativeErrorCode == 1223)
            {
                throw new InvalidOperationException("用户取消了管理员授权，V2 防火墙规则未更改。", exception);
            }

            using (process)
            {
            Task<string> stdout = elevated ? Task.FromResult(string.Empty) : process.StandardOutput.ReadToEndAsync();
            Task<string> stderr = elevated ? Task.FromResult(string.Empty) : process.StandardError.ReadToEndAsync();
            using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(timeoutSeconds));
            using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
            try
            {
                await process.WaitForExitAsync(linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                if (!process.HasExited)
                {
                    try
                    {
                        process.Kill(true);
                        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                    }
                    catch (Exception exception) when (exception is Win32Exception or InvalidOperationException or TimeoutException)
                    {
                        cleanupFiles = false;
                        throw new TimeoutException("PowerShell 后台进程可能仍在执行，临时输入已保留；请重新核对防火墙规则状态。", exception);
                    }
                }

                if (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                {
                    throw new TimeoutException($"PowerShell 操作超过 {timeoutSeconds} 秒。");
                }

                throw;
            }

            string output = await stdout.ConfigureAwait(false);
            string error = await stderr.ConfigureAwait(false);
            if (process.ExitCode != 0)
            {
                throw new InvalidOperationException(string.IsNullOrWhiteSpace(error) ? "PowerShell 操作失败。" : error.Trim());
            }

            if (File.Exists(outputPath))
            {
                return File.ReadAllText(outputPath, Encoding.UTF8);
            }

            return output.Trim();
            }
        }
        finally
        {
            foreach (string file in cleanupFiles ? new[] { scriptPath, inputPath, outputPath } : Array.Empty<string>())
            {
                try
                {
                    File.Delete(file);
                }
                catch (IOException)
                {
                    // Ignore temporary-file cleanup failures.
                }
                catch (UnauthorizedAccessException)
                {
                    // Elevated helper may still hold a temporary file after exit.
                }
            }
        }
    }

    private sealed record ConnectionSnapshot(bool Running, bool SnapshotOk, int ProcessCount, NetConnection[]? Connections);
    private sealed record NetConnection(int ProcessId, string ProcessName, string RemoteAddress, int RemotePort);
    private sealed record FirewallSnapshot(bool Enabled, int RuleCount, int CoveredPrograms, int ExpectedPrograms);
    private sealed record LegacyFirewallSnapshot(bool Conflict);

    private const string ResolveScript = """
param([string]$ConfigPath)
$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)
$cfg = Get-Content -LiteralPath $ConfigPath -Raw -Encoding UTF8 | ConvertFrom-Json
$candidates = [System.Collections.Generic.List[string]]::new()
$aliasPath = Join-Path $env:LOCALAPPDATA 'Microsoft\WindowsApps\chatgpt-desktop.exe'
if (Test-Path -LiteralPath $aliasPath -PathType Leaf) { $candidates.Add($aliasPath) }
$appxPath = ''
# 同时识别独立 ChatGPT 和集成版本，只选确有 ChatGPT.exe 的包；启动与进程核验使用同一目标。
$packages = @(Get-AppxPackage -ErrorAction SilentlyContinue | Where-Object { $_.Name -like 'OpenAI.ChatGPT*' -or $_.Name -like 'OpenAI.Codex*' } | Sort-Object Version -Descending)
foreach ($package in $packages) {
    foreach ($relative in @('app\ChatGPT.exe','ChatGPT.exe')) {
        $candidate = Join-Path $package.InstallLocation $relative
        if (Test-Path -LiteralPath $candidate -PathType Leaf) { $appxPath = $candidate; break }
    }
    if ($appxPath) { break }
}
if ($appxPath) { $candidates.Insert(0,$appxPath) }
$candidates.Add((Join-Path $env:LOCALAPPDATA 'Programs\ChatGPT\ChatGPT.exe'))
if ($env:ProgramFiles) { $candidates.Add((Join-Path $env:ProgramFiles 'ChatGPT\ChatGPT.exe')) }
$exe = $candidates | Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } | Select-Object -First 1
$codex = ''
$base = Join-Path $env:LOCALAPPDATA 'OpenAI\Codex\bin'
if (Test-Path -LiteralPath $base -PathType Container) {
    $codex = Get-ChildItem -LiteralPath $base -Filter 'codex.exe' -Recurse -File -ErrorAction SilentlyContinue | Select-Object -First 1 -ExpandProperty FullName
}
$actual = $exe
$json = [pscustomobject]@{ ExecutablePath = [string]$exe; ActualExePath = [string]$actual; CodexBinPath = [string]$codex } | ConvertTo-Json -Compress
[System.IO.File]::WriteAllText($cfg.ResultPath, $json, [System.Text.UTF8Encoding]::new($false))
""";

    private const string ConnectionScript = """
param([string]$ConfigPath)
$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)
$cfg = Get-Content -LiteralPath $ConfigPath -Raw -Encoding UTF8 | ConvertFrom-Json
$all = @(Get-CimInstance Win32_Process -ErrorAction Stop | Where-Object { $_.Name -ne 'codex-windows-sandbox-service.exe' })
$roots = @($all | Where-Object { [string]::Equals($_.ExecutablePath, $cfg.ActualExePath, [System.StringComparison]::OrdinalIgnoreCase) })
$ids = [System.Collections.Generic.HashSet[int]]::new()
foreach ($root in $roots) { $null = $ids.Add([int]$root.ProcessId) }
$changed = $true
while ($changed) {
    $changed = $false
    foreach ($proc in $all) { if ($ids.Contains([int]$proc.ParentProcessId) -and $ids.Add([int]$proc.ProcessId)) { $changed = $true } }
}
$connections = @()
$snapshotOk = $true
if ($ids.Count -gt 0) {
    try {
        $ownerIds = @($ids | ForEach-Object { $_ })
        $connections = @(Get-NetTCPConnection -OwningProcess $ownerIds -State Established -ErrorAction Stop | ForEach-Object {
            $tcp = $_
            $owner = $all | Where-Object { $_.ProcessId -eq $tcp.OwningProcess } | Select-Object -First 1
            [pscustomobject]@{ ProcessId = [int]$tcp.OwningProcess; ProcessName = [string]$owner.Name; RemoteAddress = [string]$tcp.RemoteAddress; RemotePort = [int]$tcp.RemotePort }
        })
    } catch { $snapshotOk = $false }
}
$result = [pscustomobject]@{ Running = ($roots.Count -gt 0); SnapshotOk = $snapshotOk; ProcessCount = $ids.Count; Connections = @($connections) } | ConvertTo-Json -Compress -Depth 5
[System.IO.File]::WriteAllText($cfg.ResultPath, $result, [System.Text.UTF8Encoding]::new($false))
""";

    private const string FirewallScript = """
param([string]$ConfigPath)
$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)
$cfg = Get-Content -LiteralPath $ConfigPath -Raw -Encoding UTF8 | ConvertFrom-Json
function Get-GuardState {
    $rules = @(Get-NetFirewallRule -ErrorAction Stop | Where-Object { $_.Name.StartsWith([string]$cfg.Prefix, [StringComparison]::Ordinal) })
    $programs = @($cfg.Targets | Select-Object -Unique)
    $covered = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)
    foreach ($rule in $rules) {
        try {
            $app = Get-NetFirewallApplicationFilter -AssociatedNetFirewallRule $rule
            $port = Get-NetFirewallPortFilter -AssociatedNetFirewallRule $rule
            if ($rule.Enabled -eq 'True' -and $rule.Direction -eq 'Outbound' -and $rule.Action -eq 'Block' -and $port.Protocol -eq 'TCP' -and @($port.RemotePort) -contains '7897' -and @($port.RemotePort) -contains '7898' -and $programs -contains [string]$app.Program) { $null = $covered.Add([string]$app.Program) }
        } catch { }
    }
    return [pscustomobject]@{ Enabled = ($programs.Count -gt 0 -and $covered.Count -eq $programs.Count); RuleCount = $rules.Count; CoveredPrograms = $covered.Count; ExpectedPrograms = $programs.Count }
}
if ($cfg.Mode -eq 'disable') {
    $rules = @(Get-NetFirewallRule -ErrorAction Stop | Where-Object { $_.Name.StartsWith([string]$cfg.Prefix, [StringComparison]::Ordinal) })
    if ($rules.Count -gt 0) { $rules | Remove-NetFirewallRule -ErrorAction Stop }
    $state = Get-GuardState
    if ($state.RuleCount -ne 0) { throw '部分 V2 防火墙规则仍存在。' }
} elseif ($cfg.Mode -eq 'enable') {
    $created = [System.Collections.Generic.List[string]]::new()
    try {
        $index = 0
        foreach ($program in $cfg.Targets) {
            $name = $cfg.Prefix + '-' + $cfg.Generation + '-' + $index
            $null = New-NetFirewallRule -Name $name -DisplayName ('Proxy Manager V2 ChatGPT guard ' + $index) -Direction Outbound -Program $program -Action Block -Protocol TCP -RemotePort @(7897, 7898) -Enabled True -ErrorAction Stop
            $created.Add($name)
            $index++
        }
        $state = Get-GuardState
        if (-not $state.Enabled) { throw '新建的 V2 防火墙规则未能完整回读。' }
        $rules = @(Get-NetFirewallRule -ErrorAction Stop | Where-Object { $_.Name.StartsWith([string]$cfg.Prefix, [StringComparison]::Ordinal) })
        $rules | Where-Object { $_.Name -notin $created } | Remove-NetFirewallRule -ErrorAction Stop
    } catch {
        foreach ($name in $created) { Get-NetFirewallRule -Name $name -ErrorAction SilentlyContinue | Remove-NetFirewallRule -ErrorAction SilentlyContinue }
        throw
    }
}
$state = Get-GuardState
$json = $state | ConvertTo-Json -Compress
[System.IO.File]::WriteAllText($cfg.ResultPath, $json, [System.Text.UTF8Encoding]::new($false))
""";

    // 旧围栏只读检查，与 V2 规则独立；Codex，2026-11-13。
    private const string LegacyFirewallScript = """
param([string]$ConfigPath)
$ErrorActionPreference = 'Stop'
$cfg = Get-Content -LiteralPath $ConfigPath -Raw -Encoding UTF8 | ConvertFrom-Json
$conflict = $false
$rules = @(Get-NetFirewallRule -ErrorAction Stop | Where-Object { $_.Name.StartsWith([string]$cfg.Prefix, [StringComparison]::Ordinal) })
foreach ($rule in $rules) {
    if ($rule.Enabled -ne 'True' -or $rule.Direction -ne 'Outbound' -or $rule.Action -ne 'Block') { continue }
    $app = Get-NetFirewallApplicationFilter -AssociatedNetFirewallRule $rule -ErrorAction Stop
    $port = Get-NetFirewallPortFilter -AssociatedNetFirewallRule $rule -ErrorAction Stop
    if (@($cfg.Targets) -contains [string]$app.Program -and $port.Protocol -eq 'TCP' -and (@($port.RemotePort) -contains '7897' -or @($port.RemotePort) -contains '7898')) { $conflict = $true }
}
[IO.File]::WriteAllText($cfg.ResultPath, (@{Conflict=$conflict}|ConvertTo-Json -Compress), [Text.UTF8Encoding]::new($false))
""";

    // 此脚本仅由明确确认的系统代理切回入口调用；Codex，2026-11-13。
    private const string RestartScript = """
param([string]$ConfigPath)
$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)
$cfg = Get-Content -LiteralPath $ConfigPath -Raw -Encoding UTF8 | ConvertFrom-Json
$systemProxy = Get-ItemProperty -LiteralPath 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Internet Settings' -ErrorAction Stop
if ($systemProxy.ProxyEnable -ne 1 -or [string]$systemProxy.ProxyServer -notmatch '(?i)(127\.0\.0\.1|localhost):789[78](;|$)') { throw '系统代理未启用或未指向本机 7897/7898；为避免直连，未结束 ChatGPT。' }
$all = @(Get-CimInstance Win32_Process -ErrorAction Stop | Where-Object { $_.Name -ne 'codex-windows-sandbox-service.exe' })
$roots = @($all | Where-Object { [string]::Equals($_.ExecutablePath, $cfg.ActualExePath, [System.StringComparison]::OrdinalIgnoreCase) })
$ids = [System.Collections.Generic.HashSet[int]]::new()
foreach ($root in $roots) { $null = $ids.Add([int]$root.ProcessId) }
$changed = $true
while ($changed) { $changed = $false; foreach ($proc in $all) { if ($ids.Contains([int]$proc.ParentProcessId) -and $ids.Add([int]$proc.ProcessId)) { $changed = $true } } }
# 保留管理器及其核心、执行此操作的 helper，避免把自身任务中途终止。
$protected = [System.Collections.Generic.HashSet[int]]::new()
$null = $protected.Add([int]$cfg.ManagerProcessId)
$null = $protected.Add([int]$PID)
$changed = $true
while ($changed) { $changed = $false; foreach ($proc in $all) { if ($protected.Contains([int]$proc.ParentProcessId) -and $protected.Add([int]$proc.ProcessId)) { $changed = $true } } }
$ordered = @($all | Where-Object { $ids.Contains([int]$_.ProcessId) -and -not $protected.Contains([int]$_.ProcessId) } | Sort-Object @{Expression={ $depth = 0; $parent = $_.ParentProcessId; while ($parent -and $depth -lt 64) { $depth++; $p = $all | Where-Object { $_.ProcessId -eq $parent } | Select-Object -First 1; if ($null -eq $p) { break }; $parent = $p.ParentProcessId }; -$depth } })
foreach ($proc in $ordered) {
    $current = Get-CimInstance Win32_Process -Filter ('ProcessId = ' + [int]$proc.ProcessId) -ErrorAction SilentlyContinue
    if ($null -ne $current -and $current.CreationDate -eq $proc.CreationDate -and [string]::Equals($current.ExecutablePath, $proc.ExecutablePath, [StringComparison]::OrdinalIgnoreCase)) {
        Stop-Process -Id ([int]$current.ProcessId) -Force -ErrorAction Stop
    }
}
Start-Sleep -Milliseconds 250
$remaining = @(Get-CimInstance Win32_Process -ErrorAction Stop | Where-Object { [string]::Equals($_.ExecutablePath, $cfg.ActualExePath, [System.StringComparison]::OrdinalIgnoreCase) })
if ($remaining.Count -gt 0) { throw 'ChatGPT 主进程未能安全停止，未重新启动。' }
foreach ($name in @('HTTP_PROXY','HTTPS_PROXY','ALL_PROXY','http_proxy','https_proxy','all_proxy','NO_PROXY','no_proxy')) { Remove-Item ('Env:' + $name) -ErrorAction SilentlyContinue }
$process = Start-Process -FilePath $cfg.LaunchPath -PassThru -ErrorAction Stop
if ($null -eq $process) { throw '未获得 ChatGPT 启动进程' }
[System.IO.File]::WriteAllText($cfg.ResultPath, '{"Started":true}', [System.Text.UTF8Encoding]::new($false))
""";
}
