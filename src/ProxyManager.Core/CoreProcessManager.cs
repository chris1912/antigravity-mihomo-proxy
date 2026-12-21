using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

namespace ProxyManager.Core;

/// <summary>实例核心进程生命周期抽象，便于 coordinator 使用安全替身；Codex，2026-11-12。</summary>
public interface ICoreProcessManager
{
    /// <summary>V2 核心、清单与候选目录的根路径；Codex，2026-11-12。</summary>
    string RuntimeRoot { get; }
    /// <summary>获取安全实例 ID 对应的独立数据目录；Codex，2026-11-12。</summary>
    string GetInstanceDirectory(string instanceId);
    /// <summary>确保受控实例核心运行；Codex，2026-11-12。</summary>
    Task EnsureRunningAsync(InstanceProfile instance, string configPath, CancellationToken cancellationToken);
    /// <summary>仅停止身份核验通过的自有实例核心；Codex，2026-11-12。</summary>
    Task StopAsync(string instanceId, CancellationToken cancellationToken);
    /// <summary>确认或重建指定自有实例的运行状态；Codex，2026-11-12。</summary>
    Task ReconcileAsync(InstanceProfile instance, string configPath, CancellationToken cancellationToken);
    /// <summary>在独立候选目录启动临时验证核心；Codex，2026-11-12。</summary>
    Task StartIsolatedAsync(string runtimeId, string dataDirectory, string configPath, IReadOnlyCollection<int> ports, CancellationToken cancellationToken);
    /// <summary>停止身份核验通过的临时候选核心；Codex，2026-11-12。</summary>
    Task StopIsolatedAsync(string runtimeId, CancellationToken cancellationToken);
}

/// <summary>在 runtime/v2 下启动和停止自己创建、且经过命令行核验的 Mihomo 进程；Codex，2026-11-12。</summary>
public sealed class CoreProcessManager : ICoreProcessManager
{
    /// <summary>查询 Windows 进程映像和基本信息所需权限；Codex，2026-11-12。</summary>
    private const uint QueryLimitedInformation = 0x1000;
    /// <summary>Windows 进程命令行查询信息类别；Codex，2026-11-12。</summary>
    private const int ProcessCommandLineInformation = 60;
    /// <summary>进程日志凭据替换规则；Codex，2026-11-12。</summary>
    private static readonly Regex SecretPattern = new("(?i)(token|authorization|password|secret|key)\\s*[:=]\\s*([^\\s,;]+)", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    /// <summary>进程日志 URL 替换规则；Codex，2026-11-12。</summary>
    private static readonly Regex UrlPattern = new("(?i)https?://[^\\s\\\"'<>]+", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    /// <summary>核心不得继承管理器代理环境的名称匹配；Codex，2026-11-12。</summary>
    private static readonly Regex ProxyEnvironmentPattern = new("^(?:http_proxy|https_proxy|all_proxy|no_proxy)$", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    /// <summary>串行写入多个实例核心日志，防止并发交错；Codex，2026-11-12。</summary>
    private static readonly SemaphoreSlim LogGate = new(1, 1);
    /// <summary>项目根目录，用于固定选择仓库内核心二进制；Codex，2026-11-12。</summary>
    private readonly string _projectRoot;
    /// <summary>按运行 ID 串行化进程启动和停止；Codex，2026-11-12。</summary>
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>持有运行核心句柄，保证托盘管理期间日志管道持续读取；Codex，2026-11-12。</summary>
    private readonly ConcurrentDictionary<string, Process> _runningProcesses = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>跟踪运行核心的两个异步日志读取任务；Codex，2026-11-12。</summary>
    private readonly ConcurrentDictionary<string, Task[]> _logPumps = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>创建指定项目的进程管理器；Codex，2026-11-12。</summary>
    public CoreProcessManager(string projectRoot)
    {
        _projectRoot = Path.GetFullPath(projectRoot);
        RuntimeRoot = Path.Combine(_projectRoot, "runtime", "v2");
        return;
    }

    /// <summary>V2 独立运行根目录；Codex，2026-11-12。</summary>
    public string RuntimeRoot { get; }

    /// <summary>仅在旧核心仍归本实例所有时捕获旧配置用于回滚。Codex，2026-10-17。</summary>
    internal bool HasRunningOwner(string instanceId)
    {
        ProcessManifest? manifest = ReadManifest(ValidateRuntimeId(instanceId));
        return manifest is not null && VerifyManifestOwner(manifest, allowReusedPidOnStart: true);
    }

    /// <summary>供界面只读核实清单归属，拒绝用命令行子串放行端口冲突；Codex，2026-11-14。</summary>
    public bool IsVerifiedOwner(string runtimeId, int processId)
    {
        try
        {
            ProcessManifest? manifest = ReadManifest(ValidateRuntimeId(runtimeId));
            return manifest is not null && manifest.ProcessId == processId && VerifyManifestOwner(manifest);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    /// <summary>获取经过实例 ID 校验的独立 -d 目录；Codex，2026-11-12。</summary>
    public string GetInstanceDirectory(string instanceId)
    {
        ValidateRuntimeId(instanceId);
        return Path.Combine(RuntimeRoot, "instances", instanceId);
    }

    /// <summary>确保实例有且仅有一份由本管理器证明归属的核心；Codex，2026-11-12。</summary>
    public async Task EnsureRunningAsync(InstanceProfile instance, string configPath, CancellationToken cancellationToken)
    {
        string id = ValidateRuntimeId(instance.Id);
        string dataDirectory = GetInstanceDirectory(id);
        string fullConfig = RequireConfigPath(configPath, dataDirectory);
        SemaphoreSlim instanceLock = _locks.GetOrAdd(id, static _ => new SemaphoreSlim(1, 1));
        await instanceLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ProcessManifest? manifest = ReadManifest(id);
            if (manifest is not null)
            {
                bool alive = VerifyManifestOwner(manifest, allowReusedPidOnStart: true);
                if (alive && manifest.ControllerPort == instance.ControllerPort && PathsEqual(manifest.DataDirectory, dataDirectory))
                {
                    return;
                }

                if (alive)
                {
                    await StopVerifiedAsync(manifest, cancellationToken).ConfigureAwait(false);
                }

                await DisposeTrackedProcessAsync(id).ConfigureAwait(false);
                DeleteManifest(id);
            }

            if (instance.ControllerPort is < 1 or > 65535)
            {
                throw new InvalidOperationException("V2 控制器端口无效");
            }

            await StartCoreAsync(id, dataDirectory, fullConfig, instance.ControllerPort, InstancePorts(instance), cancellationToken).ConfigureAwait(false);
            return;
        }
        finally
        {
            instanceLock.Release();
        }
    }

    /// <summary>只停止 PID、启动时刻、映像及参数均与本实例清单匹配的进程；Codex，2026-11-12。</summary>
    public async Task StopAsync(string instanceId, CancellationToken cancellationToken)
    {
        string id = ValidateRuntimeId(instanceId);
        SemaphoreSlim instanceLock = _locks.GetOrAdd(id, static _ => new SemaphoreSlim(1, 1));
        await instanceLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ProcessManifest? manifest = ReadManifest(id);
            if (manifest is null)
            {
                return;
            }

            if (VerifyManifestOwner(manifest))
            {
                await StopVerifiedAsync(manifest, cancellationToken).ConfigureAwait(false);
            }

            await DisposeTrackedProcessAsync(id).ConfigureAwait(false);
            DeleteManifest(id);
            return;
        }
        finally
        {
            instanceLock.Release();
        }
    }

    /// <summary>仅停止用户确认的 PID 和启动时刻所对应的实例核心；Codex，2026-12-06。</summary>
    internal async Task StopExpectedAsync(string instanceId, int expectedPid, long expectedStartTicks, CancellationToken cancellationToken)
    {
        string id = ValidateRuntimeId(instanceId);
        SemaphoreSlim instanceLock = _locks.GetOrAdd(id, static _ => new SemaphoreSlim(1, 1));
        await instanceLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ProcessManifest? manifest = ReadManifest(id);
            if (manifest is null || manifest.ProcessId != expectedPid || manifest.StartedAt.UtcDateTime.Ticks != expectedStartTicks || !VerifyManifestOwner(manifest))
            {
                throw new InvalidOperationException("自有核心身份已改变，未结束进程。");
            }
            await StopVerifiedAsync(manifest, cancellationToken).ConfigureAwait(false);
            try
            {
                using Process process = Process.GetProcessById(expectedPid);
                if (!process.HasExited && process.StartTime.ToUniversalTime().Ticks == expectedStartTicks)
                {
                    throw new InvalidOperationException("自有核心仍在运行，未继续应用。");
                }
            }
            catch (ArgumentException) { }
            await DisposeTrackedProcessAsync(id).ConfigureAwait(false);
            DeleteManifest(id);
            return;
        }
        finally
        {
            instanceLock.Release();
        }
    }

    /// <summary>通过核验后的自有进程重建或确认运行状态；Codex，2026-11-12。</summary>
    public async Task ReconcileAsync(InstanceProfile instance, string configPath, CancellationToken cancellationToken)
    {
        await EnsureRunningAsync(instance, configPath, cancellationToken).ConfigureAwait(false);
        return;
    }

    /// <summary>在 runtime/v2 子目录启动隔离候选核心；Codex，2026-11-12。</summary>
    public async Task StartIsolatedAsync(string runtimeId, string dataDirectory, string configPath, IReadOnlyCollection<int> ports, CancellationToken cancellationToken)
    {
        string id = ValidateRuntimeId(runtimeId);
        string fullDataDirectory = RequireUnderRuntime(dataDirectory);
        string expectedCandidateDirectory = Path.GetFullPath(Path.Combine(RuntimeRoot, "candidates", id));
        if (!PathsEqual(fullDataDirectory, expectedCandidateDirectory))
        {
            throw new InvalidOperationException("隔离核心数据目录必须与候选运行 ID 精确对应");
        }

        string fullConfig = RequireConfigPath(configPath, fullDataDirectory);
        SemaphoreSlim instanceLock = _locks.GetOrAdd(id, static _ => new SemaphoreSlim(1, 1));
        await instanceLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ProcessManifest? manifest = ReadManifest(id);
            if (manifest is not null)
            {
                if (VerifyManifestOwner(manifest))
                {
                    throw new InvalidOperationException("隔离核心 ID 已被自有运行进程占用");
                }

                await DisposeTrackedProcessAsync(id).ConfigureAwait(false);
                DeleteManifest(id);
            }

            await StartCoreAsync(id, fullDataDirectory, fullConfig, 0, ports, cancellationToken).ConfigureAwait(false);
            return;
        }
        finally
        {
            instanceLock.Release();
        }
    }

    /// <summary>停止指定隔离候选核心，不触碰任何身份无法证明的进程；Codex，2026-11-12。</summary>
    public async Task StopIsolatedAsync(string runtimeId, CancellationToken cancellationToken)
    {
        await StopAsync(runtimeId, cancellationToken).ConfigureAwait(false);
        return;
    }

    /// <summary>核对基线版本和端口后，以精确 -d/-f 参数启动单个核心；Codex，2026-11-12。</summary>
    private async Task StartCoreAsync(string runtimeId, string dataDirectory, string configPath, int controllerPort, IReadOnlyCollection<int> ports, CancellationToken cancellationToken)
    {
        string executable = Path.Combine(_projectRoot, "mihomo.exe");
        if (!File.Exists(executable) || !File.Exists(configPath))
        {
            throw new FileNotFoundException("V2 Mihomo 核心或生成配置不存在");
        }

        await VerifyBaselineVersionAsync(executable, cancellationToken).ConfigureAwait(false);
        ValidatePorts(ports, controllerPort);
        Directory.CreateDirectory(dataDirectory);
        string logsDirectory = Path.Combine(dataDirectory, "logs");
        Directory.CreateDirectory(logsDirectory);
        string logPath = Path.Combine(logsDirectory, "core.log");
        ProcessStartInfo startInfo = new(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = dataDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        ClearInheritedProxyEnvironment(startInfo);
        startInfo.ArgumentList.Add("-d");
        startInfo.ArgumentList.Add(dataDirectory);
        startInfo.ArgumentList.Add("-f");
        startInfo.ArgumentList.Add(configPath);
        Process process = new() { StartInfo = startInfo, EnableRaisingEvents = true };
        ProcessManifest? createdManifest = null;
        Task[] logPumps = [];
        bool started = false;
        try
        {
            if (!process.Start())
            {
                throw new InvalidOperationException("Mihomo 核心未能启动");
            }

            started = true;
            DateTimeOffset startedAt = process.StartTime.ToUniversalTime();
            ProcessManifest manifest = new(runtimeId, process.Id, startedAt, executable, dataDirectory, configPath, controllerPort);
            createdManifest = manifest;
            WriteManifest(manifest);
            logPumps = [PumpLogAsync(process.StandardOutput, logPath, CancellationToken.None), PumpLogAsync(process.StandardError, logPath, CancellationToken.None)];
            _runningProcesses[runtimeId] = process;
            _logPumps[runtimeId] = logPumps;
            await Task.Delay(TimeSpan.FromMilliseconds(200), cancellationToken).ConfigureAwait(false);
            if (process.HasExited)
            {
                DeleteManifest(runtimeId);
                throw new InvalidOperationException("Mihomo 核心启动后立即退出；请检查该实例日志");
            }

            return;
        }
        catch
        {
            if (started && !process.HasExited)
            {
                try
                {
                    process.Kill();
                    await process.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                    if (createdManifest is not null)
                    {
                        DeleteManifest(runtimeId);
                    }
                }
                catch (InvalidOperationException)
                {
                    // Process 可能已在清理期间退出。
                }
            }

            if (process.HasExited && createdManifest is not null)
            {
                DeleteManifest(runtimeId);
            }

            if (logPumps.Length > 0)
            {
                await DrainLogPumpsAsync(logPumps).ConfigureAwait(false);
            }

            _runningProcesses.TryRemove(runtimeId, out _);

            process.Dispose();
            throw;
        }
    }

    /// <summary>比较当前 PID 的启动时刻、映像和完整命令行；Codex，2026-11-12。</summary>
    private bool VerifyManifestOwner(ProcessManifest manifest, bool allowReusedPidOnStart = false)
    {
        Process process;
        try
        {
            process = Process.GetProcessById(manifest.ProcessId);
        }
        catch (ArgumentException)
        {
            return false;
        }

        using (process)
        {
            if (process.HasExited)
            {
                return false;
            }

            string imagePath = QueryImagePath(manifest.ProcessId) ?? throw new InvalidOperationException("无法证明进程映像；拒绝继续处理");
            DateTimeOffset startedAt;
            try
            {
                startedAt = process.StartTime.ToUniversalTime();
            }
            catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                throw new InvalidOperationException("无法证明进程启动时刻；拒绝继续处理", exception);
            }

            // Codex，2026-12-17：仅启动时允许忽略被其他程序复用的旧 PID，停止路径仍严格核验。
            if (allowReusedPidOnStart && startedAt > manifest.StartedAt && !PathsEqual(imagePath, manifest.ExecutablePath))
            {
                return false;
            }

            string commandLine = QueryCommandLine(manifest.ProcessId) ?? throw new InvalidOperationException("无法证明进程命令行；拒绝继续处理");
            if (startedAt != manifest.StartedAt || !PathsEqual(imagePath, manifest.ExecutablePath) || !ArgumentsMatch(commandLine, manifest.ExecutablePath, manifest.DataDirectory, manifest.ConfigPath))
            {
                throw new InvalidOperationException("进程身份与 V2 运行清单不一致；为保护外部进程，拒绝操作");
            }

            return true;
        }
    }

    /// <summary>身份复核后停止单个核心进程并等待日志管道结束；Codex，2026-11-12。</summary>
    private async Task StopVerifiedAsync(ProcessManifest manifest, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Process process = Process.GetProcessById(manifest.ProcessId);
        using (process)
        {
            if (!VerifyManifestOwner(manifest))
            {
                return;
            }

            try
            {
                process.Kill();
            }
            catch (InvalidOperationException) when (process.HasExited)
            {
                // 核心恰好在身份核验之后自行退出。
            }

            if (!process.HasExited)
            {
                await process.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }

            await DisposeTrackedProcessAsync(manifest.RuntimeId).ConfigureAwait(false);
            return;
        }
    }

    /// <summary>读取并约束清单路径属于请求实例或隔离候选；Codex，2026-11-12。</summary>
    private ProcessManifest? ReadManifest(string runtimeId)
    {
        string path = ManifestPath(runtimeId);
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            ProcessManifest manifest = JsonSerializer.Deserialize<ProcessManifest>(File.ReadAllText(path, Encoding.UTF8), JsonDefaults.Options) ?? throw new InvalidDataException("V2 运行清单为空");
            string instanceDirectory = GetInstanceDirectory(manifest.RuntimeId);
            string candidateDirectory = Path.Combine(RuntimeRoot, "candidates", manifest.RuntimeId);
            bool knownDataDirectory = PathsEqual(manifest.DataDirectory, instanceDirectory) || PathsEqual(manifest.DataDirectory, candidateDirectory);
            string expectedExecutable = Path.Combine(_projectRoot, "mihomo.exe");
            if (!string.Equals(manifest.RuntimeId, runtimeId, StringComparison.Ordinal) || manifest.ProcessId <= 0 || !PathsEqual(manifest.ExecutablePath, expectedExecutable) || !knownDataDirectory || !IsPathWithin(manifest.ConfigPath, manifest.DataDirectory))
            {
                throw new InvalidDataException("V2 运行清单不属于所请求实例或目录；拒绝处理进程");
            }

            return manifest;
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("V2 运行清单损坏；拒绝推断核心归属", exception);
        }
    }

    private void WriteManifest(ProcessManifest manifest)
    {
        string path = ManifestPath(manifest.RuntimeId);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temporary = path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(manifest, JsonDefaults.Options), new UTF8Encoding(false));
        File.Move(temporary, path, true);
        return;
    }

    private void DeleteManifest(string runtimeId)
    {
        string path = ManifestPath(runtimeId);
        if (File.Exists(path))
        {
            File.Delete(path);
        }

        return;
    }

    private string ManifestPath(string runtimeId)
    {
        string id = ValidateRuntimeId(runtimeId);
        return Path.Combine(RuntimeRoot, "manifests", id + ".json");
    }

    private string RequireUnderRuntime(string path)
    {
        string fullPath = Path.GetFullPath(path);
        string prefix = Path.GetFullPath(RuntimeRoot) + Path.DirectorySeparatorChar;
        if (!fullPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("隔离运行目录必须位于 runtime/v2 内");
        }

        return fullPath;
    }

    private static string RequireConfigPath(string configPath, string dataDirectory)
    {
        if (!Path.IsPathFullyQualified(configPath) || !File.Exists(configPath) || !IsPathWithin(Path.GetFullPath(configPath), dataDirectory))
        {
            throw new FileNotFoundException("生成配置必须存在于对应 -d 数据目录内且使用绝对路径");
        }

        return Path.GetFullPath(configPath);
    }

    private static string ValidateRuntimeId(string runtimeId)
    {
        if (string.IsNullOrWhiteSpace(runtimeId) || !Regex.IsMatch(runtimeId, "^[A-Za-z0-9_-]{1,80}$", RegexOptions.CultureInvariant))
        {
            throw new ArgumentException("实例运行 ID 仅可包含字母、数字、下划线和连字符", nameof(runtimeId));
        }

        return runtimeId;
    }

    private static IReadOnlyCollection<int> InstancePorts(InstanceProfile instance)
    {
        return instance.ActiveBindings.Select(static binding => binding.PreviewPort).ToArray();
    }

    /// <summary>验证端口合法、互异且可绑定；冲突时不停止占用进程；Codex，2026-11-12。</summary>
    private static void ValidatePorts(IReadOnlyCollection<int> ports, int controllerPort)
    {
        HashSet<int> distinct = [];
        IEnumerable<int> allPorts = ports.Concat(controllerPort > 0 ? [controllerPort] : []);
        foreach (int port in allPorts)
        {
            if (port is < 1 or > 65535 || !distinct.Add(port))
            {
                throw new InvalidOperationException("V2 实例端口无效或重复");
            }

            try
            {
                using TcpListener listener = new(IPAddress.Loopback, port);
                listener.Start(1);
            }
            catch (SocketException exception)
            {
                throw new InvalidOperationException("V2 实例端口已被占用；不会停止其他进程", exception);
            }
        }

        return;
    }

    private static bool ArgumentsMatch(string commandLine, string executable, string dataDirectory, string configPath)
    {
        IReadOnlyList<string> arguments = ParseCommandLine(commandLine);
        if (arguments.Count != 5 || !PathsEqual(arguments[0], executable) || arguments[1] != "-d" || arguments[3] != "-f")
        {
            return false;
        }

        return PathsEqual(arguments[2], dataDirectory) && PathsEqual(arguments[4], configPath);
    }

    /// <summary>通过 Windows 原生参数解析保留进程命令行边界；Codex，2026-11-12。</summary>
    private static IReadOnlyList<string> ParseCommandLine(string commandLine)
    {
        IntPtr argv = CommandLineToArgvW(commandLine, out int argc);
        if (argv == IntPtr.Zero)
        {
            return [];
        }

        try
        {
            List<string> arguments = new(argc);
            for (int index = 0; index < argc; index++)
            {
                IntPtr argument = Marshal.ReadIntPtr(argv, index * IntPtr.Size);
                arguments.Add(Marshal.PtrToStringUni(argument) ?? "");
            }

            return arguments;
        }
        finally
        {
            _ = LocalFree(argv);
        }
    }

    /// <summary>通过 QueryFullProcessImageName 读取 PID 实际映像路径；Codex，2026-11-12。</summary>
    private static string? QueryImagePath(int processId)
    {
        using SafeProcessHandle handle = OpenProcess(QueryLimitedInformation, false, processId);
        if (handle.IsInvalid)
        {
            return null;
        }

        StringBuilder path = new(32768);
        uint length = (uint)path.Capacity;
        return QueryFullProcessImageName(handle, 0, path, ref length) ? path.ToString() : null;
    }

    /// <summary>查询 Windows 进程命令行；读取失败时不授予操作权；Codex，2026-11-12。</summary>
    private static string? QueryCommandLine(int processId)
    {
        using SafeProcessHandle handle = OpenProcess(QueryLimitedInformation, false, processId);
        if (handle.IsInvalid)
        {
            return null;
        }

        int status = NtQueryInformationProcess(handle, ProcessCommandLineInformation, IntPtr.Zero, 0, out uint required);
        if (required == 0)
        {
            return null;
        }

        IntPtr buffer = Marshal.AllocHGlobal(checked((int)required));
        try
        {
            status = NtQueryInformationProcess(handle, ProcessCommandLineInformation, buffer, required, out _);
            if (status < 0)
            {
                return null;
            }

            UnicodeString commandLine = Marshal.PtrToStructure<UnicodeString>(buffer);
            if (commandLine.Length == 0 || commandLine.Buffer == IntPtr.Zero)
            {
                return null;
            }

            return Marshal.PtrToStringUni(commandLine.Buffer, commandLine.Length / 2);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    /// <summary>持续读取核心 stdout/stderr，脱敏后追加到实例日志；Codex，2026-11-12。</summary>
    private static async Task PumpLogAsync(StreamReader reader, string logPath, CancellationToken cancellationToken)
    {
        await using FileStream output = new(logPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite, 4096, true);
        await using StreamWriter writer = new(output, new UTF8Encoding(false));
        while (!cancellationToken.IsCancellationRequested)
        {
            string? line;
            try
            {
                line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (IOException)
            {
                return;
            }

            if (line is null)
            {
                return;
            }

            string redacted = UrlPattern.Replace(SecretPattern.Replace(line, "$1=[REDACTED]"), "[URL]");
            await LogGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await writer.WriteLineAsync(redacted.AsMemory(), cancellationToken).ConfigureAwait(false);
                await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                LogGate.Release();
            }
        }

        return;
    }

    /// <summary>等待输出读取完成并释放本管理器持有的进程句柄；Codex，2026-11-12。</summary>
    private async Task DisposeTrackedProcessAsync(string runtimeId)
    {
        if (_logPumps.TryRemove(runtimeId, out Task[]? pumps))
        {
            await DrainLogPumpsAsync(pumps).ConfigureAwait(false);
        }

        if (_runningProcesses.TryRemove(runtimeId, out Process? process))
        {
            process.Dispose();
        }

        return;
    }

    /// <summary>在进程退出后等待异步输出落盘；读日志错误不改变进程归属；Codex，2026-11-12。</summary>
    private static async Task DrainLogPumpsAsync(Task[] pumps)
    {
        try
        {
            await Task.WhenAll(pumps).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // 日志读写错误不改变进程归属。
        }

        return;
    }

    private static void ClearInheritedProxyEnvironment(ProcessStartInfo startInfo)
    {
        foreach (string key in startInfo.Environment.Keys.Where(static key => ProxyEnvironmentPattern.IsMatch(key)).ToArray())
        {
            startInfo.Environment.Remove(key);
        }

        return;
    }

    /// <summary>通过只读 -v 子命令确认项目核心严格为 Mihomo v1.19.30；Codex，2026-11-12。</summary>
    private static async Task VerifyBaselineVersionAsync(string executable, CancellationToken cancellationToken)
    {
        ProcessStartInfo versionInfo = new(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        ClearInheritedProxyEnvironment(versionInfo);
        versionInfo.ArgumentList.Add("-v");
        using Process process = new() { StartInfo = versionInfo };
        if (!process.Start())
        {
            throw new InvalidOperationException("无法读取 Mihomo 核心版本");
        }

        Task<string> stdout = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        Task<string> stderr = process.StandardError.ReadToEndAsync(CancellationToken.None);
        try
        {
            await process.WaitForExitAsync(cancellationToken).WaitAsync(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            if (!process.HasExited)
            {
                try
                {
                    process.Kill();
                    await process.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                }
                catch (InvalidOperationException) when (process.HasExited)
                {
                    // 版本检查进程恰好退出。
                }
            }

            throw;
        }

        string output = await stdout.ConfigureAwait(false) + await stderr.ConfigureAwait(false);
        if (process.ExitCode != 0 || !output.Contains("v1.19.30", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("V2 仅允许使用项目内 Mihomo v1.19.30 核心");
        }

        return;
    }

    private static bool PathsEqual(string left, string right)
    {
        return string.Equals(Path.GetFullPath(left).TrimEnd(Path.DirectorySeparatorChar), Path.GetFullPath(right).TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsPathWithin(string path, string directory)
    {
        string prefix = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return Path.GetFullPath(path).StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct UnicodeString
    {
        public readonly ushort Length;
        public readonly ushort MaximumLength;
        public readonly IntPtr Buffer;
    }

    private sealed record ProcessManifest(string RuntimeId, int ProcessId, DateTimeOffset StartedAt, string ExecutablePath, string DataDirectory, string ConfigPath, int ControllerPort);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint desiredAccess, bool inheritHandle, int processId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageName(SafeProcessHandle process, int flags, StringBuilder executablePath, ref uint size);

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(SafeProcessHandle process, int processInformationClass, IntPtr processInformation, uint processInformationLength, out uint returnLength);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CommandLineToArgvW(string commandLine, out int argumentCount);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);
}
