using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.NetworkInformation;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("ProxyManager.Tests")]

namespace ProxyManager.Desktop;

/// <summary>查询冲突端口并复核占用进程；停止动作只能由确认后的界面调用；Codex，2026-11-13。</summary>
internal static class PortConflictInspector
{
    // 私人部署路径只在本机文件中保存，公开源码不包含用户目录。
    private static string ProtectedDeployment
    {
        get
        {
            string configured = Environment.GetEnvironmentVariable("MIHOMO_PROTECTED_DEPLOYMENT") ?? "";
            string file = Path.Combine(AppContext.BaseDirectory, "runtime", "v2", "protected-deployment.txt");
            if (string.IsNullOrWhiteSpace(configured) && File.Exists(file)) { configured = File.ReadAllText(file, Encoding.UTF8).Trim(); }
            return Path.IsPathFullyQualified(configured) ? Path.GetFullPath(configured).TrimEnd('\\', '/') : "";
        }
    }

    /// <summary>先用系统快照快速判断，没有占用时不启动查询子进程。</summary>
    internal static bool IsListening(int port)
    {
        IPGlobalProperties properties = IPGlobalProperties.GetIPGlobalProperties();
        return properties.GetActiveTcpListeners().Any(endpoint => endpoint.Port == port)
            || properties.GetActiveUdpListeners().Any(endpoint => endpoint.Port == port);
    }

    /// <summary>后台读取 TCP/UDP 占用者和身份；查询可取消，不在界面线程等待系统命令。</summary>
    internal static async Task<PortOwner[]> QueryAsync(int port, CancellationToken token)
    {
        Dictionary<int, PortOwner[]> ownersByPort = await QueryManyAsync([port], token);
        if (ownersByPort.TryGetValue(port, out PortOwner[]? owners)) { return owners; }
        return [];
    }

    /// <summary>用一次 PowerShell 系统快照核查多个请求端口，PID 信息对同一进程复用；Codex，2026-11-14。</summary>
    internal static async Task<Dictionary<int, PortOwner[]>> QueryManyAsync(IEnumerable<int> ports, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(ports);
        token.ThrowIfCancellationRequested();
        int[] requested = ports.Distinct().Order().ToArray();
        if (requested.Any(port => port is < 1 or > 65535)) { throw new ArgumentOutOfRangeException(nameof(ports)); }
        Dictionary<int, PortOwner[]> ownersByPort = [];
        foreach (int port in requested) { ownersByPort.Add(port, []); }
        if (requested.Length == 0 || !requested.Any(IsListening)) { return ownersByPort; }

        var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        info.ArgumentList.Add("-NoProfile"); info.ArgumentList.Add("-NonInteractive"); info.ArgumentList.Add("-Command"); info.ArgumentList.Add(QueryScript);
        info.Environment["PROXY_MANAGER_QUERY_PORTS"] = string.Join(",", requested.Select(port => port.ToString(CultureInfo.InvariantCulture)));
        using Process process = Process.Start(info) ?? throw new InvalidOperationException("无法启动端口占用查询。");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            Task<string> output = process.StandardOutput.ReadToEndAsync(timeout.Token);
            Task<string> error = process.StandardError.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            string json = await output;
            _ = await error;
            if (process.ExitCode != 0) { throw new InvalidOperationException("无法核实端口占用者，未结束任何进程。"); }
            PortSnapshot? snapshot = JsonSerializer.Deserialize<PortSnapshot>(json);
            PortOwner[] owners = snapshot?.Owners ?? throw new InvalidDataException("端口占用查询返回无效结果。");
            foreach (int port in requested)
            {
                PortOwner[] matching = owners.Where(owner => owner.Ports.Contains(port)).ToArray();
                if (matching.Length == 0 && IsListening(port)) { throw new InvalidOperationException("端口仍被占用，但无法核实占用者；请改用其他端口。"); }
                ownersByPort[port] = matching;
            }

            return ownersByPort;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException("端口占用查询超时，未结束任何进程。");
        }
        finally
        {
            if (!process.HasExited) { process.Kill(entireProcessTree: true); }
        }
    }

    /// <summary>保护另一处部署、系统、其他用户和身份无法验证的进程。</summary>
    internal static string? ProtectionReason(PortOwner owner, string projectRoot)
    {
        string image = owner.ImagePath.Replace('/', '\\');
        string command = owner.CommandLine.Replace('/', '\\');
        string protectedDeployment = ProtectedDeployment;
        if (protectedDeployment.Length > 0 && (image.StartsWith(protectedDeployment + "\\", StringComparison.OrdinalIgnoreCase)
            || command.Contains(protectedDeployment, StringComparison.OrdinalIgnoreCase)))
        {
            return "属于受保护的 Antigravity 运行部署，不能在此关闭。";
        }

        if (owner.Pid <= 4 || owner.Pid == Environment.ProcessId || owner.StartTicks <= 0 || string.IsNullOrWhiteSpace(image) || string.IsNullOrWhiteSpace(command))
        {
            return "系统进程、当前管理器或身份信息不完整，不能安全关闭。";
        }

        if (!string.Equals(owner.OwnerSid, WindowsIdentity.GetCurrent().User?.Value, StringComparison.Ordinal))
        {
            return "占用者不属于当前用户或无法核实所属用户，不能关闭。";
        }

        if (image.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.Windows) + "\\", StringComparison.OrdinalIgnoreCase))
        {
            return "Windows 系统程序受到保护，请改用其他端口。";
        }

        if (string.Equals(image, Path.Combine(projectRoot, "mihomo.exe"), StringComparison.OrdinalIgnoreCase))
        {
            return "本项目核心必须通过实例清单核验后停止。";
        }

        return null;
    }

    /// <summary>确认后重新查询，PID、启动时间和映像一致才停止单个进程，不结束进程树。</summary>
    internal static async Task ReleaseAsync(PortOwner expected, int port, string projectRoot, CancellationToken token, bool confirmedDeploymentTakeover = false)
    {
        token.ThrowIfCancellationRequested();
        PortOwner? current = (await QueryAsync(port, token)).FirstOrDefault(owner => owner.Pid == expected.Pid);
        if (current is null) { return; }
        if (current.StartTicks != expected.StartTicks || !string.Equals(current.ImagePath, expected.ImagePath, StringComparison.OrdinalIgnoreCase)
            || current.CommandLine != expected.CommandLine || current.OwnerSid != expected.OwnerSid || !current.Ports.Order().SequenceEqual(expected.Ports.Order()))
        {
            throw new InvalidOperationException("占用进程身份或监听端口已改变，请重新检测并确认。");
        }

        string? blocked = ProtectionReason(current, projectRoot);
        if (blocked is not null && !(confirmedDeploymentTakeover && IsReferenceDeployment(current))) { throw new InvalidOperationException(blocked); }
        token.ThrowIfCancellationRequested();
        using Process process = Process.GetProcessById(current.Pid);
        _ = process.SafeHandle;
        if (process.StartTime.ToUniversalTime().Ticks != current.StartTicks
            || !string.Equals(process.MainModule?.FileName, current.ImagePath, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("进程身份复核失败，未结束占用者。");
        }

        process.Kill(entireProcessTree: false);
        await process.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        return;
    }

    /// <summary>原部署仅在应用前明确确认接管时允许释放；Codex，2026-11-14。</summary>
    internal static bool IsReferenceDeployment(PortOwner owner)
    {
        if (owner.Pid <= 4 || owner.Pid == Environment.ProcessId || owner.StartTicks <= 0
            || string.IsNullOrWhiteSpace(owner.ImagePath) || string.IsNullOrWhiteSpace(owner.CommandLine)
            || !string.Equals(owner.OwnerSid, WindowsIdentity.GetCurrent().User?.Value, StringComparison.Ordinal))
        {
            return false;
        }

        string protectedDeployment = ProtectedDeployment;
        if (protectedDeployment.Length == 0) { return false; }
        string referenceCore = Path.Combine(protectedDeployment, "mihomo.exe");
        try
        {
            return string.Equals(Path.GetFullPath(owner.ImagePath), Path.GetFullPath(referenceCore), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    // 不把命令行显示给用户，避免其中的敏感参数进入提示；身份核验仍使用完整原值。
    internal sealed record PortOwner(int Pid, long StartTicks, string ImagePath, string CommandLine, string OwnerSid, int[] Ports);
    private sealed record PortSnapshot(PortOwner[] Owners);

    // 本脚本只读系统端口与进程信息；终止由 C# 在用户确认及再次核验后完成。
    private const string QueryScript = """
        $ErrorActionPreference = 'Stop'
        [Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
        $requestedPorts = @($env:PROXY_MANAGER_QUERY_PORTS -split ',' | ForEach-Object { [int]$_ })
        $tcp = @(Get-NetTCPConnection -State Listen -ErrorAction Stop)
        $udp = @(Get-NetUDPEndpoint -ErrorAction Stop)
        $endpoints = @($tcp) + @($udp)
        $ownerIds = @($endpoints | Where-Object { $requestedPorts -contains [int]$_.LocalPort } | Select-Object -ExpandProperty OwningProcess -Unique)
        $owners = @()
        foreach ($ownerId in $ownerIds) {
            $image = ''; $command = ''; $sid = ''; $ticks = 0
            try {
                $meta = Get-CimInstance Win32_Process -Filter "ProcessId=$ownerId"
                if ($meta) {
                    $image = [string]$meta.ExecutablePath
                    $command = [string]$meta.CommandLine
                    $identity = Invoke-CimMethod -InputObject $meta -MethodName GetOwnerSid
                    if ($identity.ReturnValue -eq 0) { $sid = [string]$identity.Sid }
                    $proc = [Diagnostics.Process]::GetProcessById($ownerId)
                    try { $ticks = $proc.StartTime.ToUniversalTime().Ticks } finally { $proc.Dispose() }
                }
            } catch { }
            $ports = @($endpoints | Where-Object OwningProcess -eq $ownerId | Select-Object -ExpandProperty LocalPort -Unique | Sort-Object)
            $owners += @{Pid=[int]$ownerId; StartTicks=$ticks; ImagePath=$image; CommandLine=$command; OwnerSid=$sid; Ports=@($ports)}
        }
        @{Owners=@($owners)} | ConvertTo-Json -Depth 5 -Compress
        """;
}
