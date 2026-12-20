using System.Diagnostics;

namespace ProxyManager.Core;

/// <summary>在当前实例监听器下启动程序并自动解析 ChatGPT 目标；Codex，2026-11-13。</summary>
public sealed class ApplicationLauncher
{
    private readonly ChatGptDesktopService _chatGptDesktopService = new(); // 本次启动时自动解析 ChatGPT 安装目标；Codex，2026-11-13。

    /// <summary>启动指定实例的程序；ChatGPT 自动发现路径并忽略手工参数；Codex，2026-11-13。</summary>
    public async Task<int> LaunchAsync(InstanceProfile instance, PortBinding binding, string[] args, CancellationToken cancellationToken, Action? onStarted = null)
    {
        ProcessStartInfo startInfo;
        string processImagePath;
        if (string.Equals(instance.Kind, "chatgpt", StringComparison.OrdinalIgnoreCase))
        {
            ChatGptTarget target = await _chatGptDesktopService.ResolveAsync(cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(target.ExecutablePath))
            {
                throw new FileNotFoundException("未找到 ChatGPT 桌面程序，请先安装 ChatGPT。");
            }

            string actualPath = string.IsNullOrWhiteSpace(target.ActualExePath) ? target.ExecutablePath : target.ActualExePath;
            if (!Path.IsPathFullyQualified(actualPath))
            {
                throw new InvalidOperationException("无法核实 ChatGPT 程序的实际映像路径");
            }

            startInfo = CreateStartInfo(instance, binding, [], target.ExecutablePath, instance.Launch.DisableQuic, actualPath);
            processImagePath = actualPath;
            // 独立 ChatGPT 不依赖 Codex 安装；集成版本才部署既有子进程模块。
            if (!string.IsNullOrWhiteSpace(target.CodexBinPath)) { CodexProxyShim.Install(target, binding.PreviewPort); }
        }
        else if (string.Equals(instance.Kind, "antigravity", StringComparison.OrdinalIgnoreCase))
        {
            string executablePath = AntigravityDiscovery.ResolveExecutablePath(
                instance.Launch.ExecutablePath,
                instance.Name,
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles));
            startInfo = CreateStartInfo(instance, binding, args, executablePath, instance.Launch.DisableQuic, executablePath);
            processImagePath = executablePath;
        }
        else
        {
            startInfo = CreateStartInfo(instance, binding, args);
            processImagePath = startInfo.FileName;
        }

        if (IsDesktopApplication(instance, startInfo.FileName))
        {
            string identityPath = string.IsNullOrWhiteSpace(processImagePath) ? startInfo.FileName : processImagePath;
            if (IsAlreadyRunning(identityPath))
            {
                string message = string.Equals(instance.Kind, "chatgpt", StringComparison.OrdinalIgnoreCase)
                    ? "ChatGPT 桌面程序已在运行；请先退出后再启动，以确保本次代理设置生效"
                    : "所配置的桌面程序已在运行；为避免重复实例，未启动第二份";
                throw new InvalidOperationException(message);
            }

            string hostExecutable = Environment.ProcessPath ?? throw new InvalidOperationException("无法定位桌面启动宿主");
            await ApplicationLaunchHost.LaunchAsync(startInfo, hostExecutable, cancellationToken).ConfigureAwait(false);
            onStarted?.Invoke();
            return 0;
        }

        Process process = new() { StartInfo = startInfo, EnableRaisingEvents = true };
        using (process)
        {
            if (!process.Start())
            {
                throw new InvalidOperationException("无法启动所配置的程序");
            }

            onStarted?.Invoke();

            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            return process.ExitCode;
        }
    }

    /// <summary>构造仅对本次进程生效的代理环境和桌面 Chromium 参数；Codex，2026-11-13。</summary>
    public static ProcessStartInfo CreateStartInfo(InstanceProfile instance, PortBinding binding, string[] args)
    {
        return CreateStartInfo(instance, binding, args, instance.Launch.ExecutablePath, instance.Launch.DisableQuic, instance.Launch.ExecutablePath);
    }

    /// <summary>使用本次自动解析的路径和禁用 QUIC 设置，不修改保存的实例；Codex，2026-11-13。</summary>
    private static ProcessStartInfo CreateStartInfo(InstanceProfile instance, PortBinding binding, string[] args, string configuredPath, bool disableQuic, string processImagePath)
    {
        if (!Path.IsPathFullyQualified(configuredPath) || !File.Exists(configuredPath))
        {
            throw new FileNotFoundException("启动程序必须是存在的绝对路径");
        }

        if (binding.PreviewPort is < 1 or > 65535 || !instance.Bindings.Any(candidate => candidate.Id == binding.Id && candidate.PreviewPort == binding.PreviewPort))
        {
            throw new InvalidOperationException("端口绑定不属于所选实例");
        }

        string executable = Path.GetFullPath(configuredPath);
        ProcessStartInfo startInfo = new(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(executable) ?? Environment.CurrentDirectory
        };
        foreach (string argument in args)
        {
            startInfo.ArgumentList.Add(argument);
        }

        string proxyAddress = "http://127.0.0.1:" + binding.PreviewPort.ToString(System.Globalization.CultureInfo.InvariantCulture);
        startInfo.Environment["HTTP_PROXY"] = proxyAddress;
        startInfo.Environment["HTTPS_PROXY"] = proxyAddress;
        startInfo.Environment["ALL_PROXY"] = proxyAddress;
        startInfo.Environment["http_proxy"] = proxyAddress;
        startInfo.Environment["https_proxy"] = proxyAddress;
        startInfo.Environment["all_proxy"] = proxyAddress;
        startInfo.Environment["NO_PROXY"] = "localhost,127.0.0.1,::1";
        startInfo.Environment["no_proxy"] = "localhost,127.0.0.1,::1";
        // 新版 Node 的环境代理需要显式启用；不写全局环境，不向旧 Node 强塞不支持的启动参数。
        startInfo.Environment["NODE_USE_ENV_PROXY"] = "1";

        if (IsDesktopApplication(instance, executable))
        {
            RemoveChromiumOverride(startInfo.ArgumentList, "--proxy-server");
            RemoveChromiumOverride(startInfo.ArgumentList, "--proxy-bypass-list");
            // 显式直连参数优先于代理参数，必须拒绝冲突，避免界面显示的端口不生效。
            if (args.Any(argument => argument.Split('=')[0].Equals("--no-proxy-server", StringComparison.OrdinalIgnoreCase)
                || argument.Split('=')[0].Equals("--proxy-pac-url", StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidOperationException("启动参数不能包含直连或 PAC 覆盖，请删除冲突参数。");
            }
            startInfo.ArgumentList.Add("--proxy-server=" + proxyAddress);
            // Antigravity 的本地界面/语言服务必须绕过代理；ChatGPT 保留既有独立策略；Codex，2026-11-14。
            bool antigravity = instance.Kind == "antigravity" || Path.GetFileName(executable).Contains("antigravity", StringComparison.OrdinalIgnoreCase);
            startInfo.ArgumentList.Add(antigravity ? "--proxy-bypass-list=localhost;127.0.0.1;[::1]" : "--proxy-bypass-list=<-loopback>");
            foreach (string name in startInfo.Environment.Keys.Where(name => name.StartsWith("VSCODE_", StringComparison.OrdinalIgnoreCase) || name == "ELECTRON_RUN_AS_NODE").ToArray()) { startInfo.Environment.Remove(name); }
            if (disableQuic)
            {
                // 清除冲突的布尔开关，禁止用户参数覆盖本次禁用选项；Codex，2026-11-12。
                for (int index = startInfo.ArgumentList.Count - 1; index >= 0; index--)
                {
                    string flag = startInfo.ArgumentList[index].Split('=')[0];
                    if (flag.Equals("--enable-quic", StringComparison.OrdinalIgnoreCase) || flag.Equals("--disable-quic", StringComparison.OrdinalIgnoreCase)) { startInfo.ArgumentList.RemoveAt(index); }
                }
                startInfo.ArgumentList.Add("--disable-quic");
            }
        }

        return startInfo;
    }

    private static bool IsDesktopApplication(InstanceProfile instance, string executable)
    {
        string fileName = Path.GetFileNameWithoutExtension(executable);
        bool desktopKind = string.Equals(instance.Kind, "antigravity", StringComparison.OrdinalIgnoreCase) || string.Equals(instance.Kind, "chatgpt", StringComparison.OrdinalIgnoreCase);
        bool desktopName = fileName.Contains("antigravity", StringComparison.OrdinalIgnoreCase) || fileName.Contains("chatgpt", StringComparison.OrdinalIgnoreCase);
        return (desktopKind || desktopName) && !fileName.Contains("agy", StringComparison.OrdinalIgnoreCase) && !fileName.Contains("codex", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>按完整映像路径拒绝重复桌面启动；身份不清时不猜测；Codex，2026-11-12。</summary>
    private static bool IsAlreadyRunning(string executable)
    {
        string expectedPath = Path.GetFullPath(executable);
        foreach (Process candidate in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(executable)))
        {
            using (candidate)
            {
                try
                {
                    string? imagePath = candidate.MainModule?.FileName;
                    if (imagePath is not null
                        && string.Equals(Path.GetFullPath(imagePath), expectedPath, StringComparison.OrdinalIgnoreCase)
                        && !IsKnownSidecar(candidate.Id))
                    {
                        return true;
                    }
                }
                catch (InvalidOperationException) when (candidate.HasExited)
                {
                    // 同名程序已在核验前退出。
                }
                catch (System.ComponentModel.Win32Exception exception)
                {
                    throw new InvalidOperationException("无法核实同名桌面程序是否已运行；未启动第二份", exception);
                }
            }
        }

        return false;
    }

    /// <summary>只排除命令行明确标识的 Electron 或语言服务子进程；读取失败时仍视为占用；Codex，2026-11-14。</summary>
    private static bool IsKnownSidecar(int processId)
    {
        string? commandLine = QueryCommandLine(processId);
        if (commandLine is null)
        {
            return false;
        }

        IReadOnlyList<string> arguments = ParseCommandLine(commandLine);
        for (int index = 1; index < arguments.Count; index++)
        {
            string argument = arguments[index];
            if (argument.StartsWith("--type=", StringComparison.OrdinalIgnoreCase)
                && IsKnownElectronChildType(argument[7..]))
            {
                return true;
            }

            if (string.Equals(argument, "--type", StringComparison.OrdinalIgnoreCase)
                && index + 1 < arguments.Count
                && IsKnownElectronChildType(arguments[index + 1]))
            {
                return true;
            }

            if (argument.StartsWith("--utility-sub-type=", StringComparison.OrdinalIgnoreCase)
                || argument.StartsWith("--import=", StringComparison.OrdinalIgnoreCase) && argument.Contains("server", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if ((string.Equals(argument, "--import", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(argument, "--server", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(argument, "--language-server", StringComparison.OrdinalIgnoreCase))
                && (string.Equals(argument, "--server", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(argument, "--language-server", StringComparison.OrdinalIgnoreCase)
                    || index + 1 < arguments.Count && arguments[index + 1].Contains("server", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>认可常见 Electron 子进程类型，不把未知类型误判为可忽略进程；Codex，2026-11-14。</summary>
    private static bool IsKnownElectronChildType(string value)
    {
        return value.Equals("renderer", StringComparison.OrdinalIgnoreCase)
            || value.Equals("gpu-process", StringComparison.OrdinalIgnoreCase)
            || value.Equals("utility", StringComparison.OrdinalIgnoreCase)
            || value.Equals("utility-process", StringComparison.OrdinalIgnoreCase)
            || value.Equals("zygote", StringComparison.OrdinalIgnoreCase)
            || value.Equals("crashpad-handler", StringComparison.OrdinalIgnoreCase)
            || value.Equals("broker", StringComparison.OrdinalIgnoreCase)
            || value.Equals("ppapi-broker", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>按 Windows 参数解析器读取进程参数，避免子进程边界判断受空格影响；Codex，2026-11-14。</summary>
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
                IntPtr argument = System.Runtime.InteropServices.Marshal.ReadIntPtr(argv, index * IntPtr.Size);
                arguments.Add(System.Runtime.InteropServices.Marshal.PtrToStringUni(argument) ?? "");
            }

            return arguments;
        }
        finally
        {
            _ = LocalFree(argv);
        }
    }

    /// <summary>通过 Windows 原生接口只读目标进程命令行；Codex，2026-11-14。</summary>
    private static string? QueryCommandLine(int processId)
    {
        using Microsoft.Win32.SafeHandles.SafeProcessHandle handle = OpenProcess(0x1000, false, processId);
        if (handle.IsInvalid)
        {
            return null;
        }

        _ = NtQueryInformationProcess(handle, 60, IntPtr.Zero, 0, out uint required);
        if (required == 0)
        {
            return null;
        }

        IntPtr buffer = System.Runtime.InteropServices.Marshal.AllocHGlobal(checked((int)required));
        try
        {
            int status = NtQueryInformationProcess(handle, 60, buffer, required, out _);
            if (status < 0)
            {
                return null;
            }

            UnicodeString commandLine = System.Runtime.InteropServices.Marshal.PtrToStructure<UnicodeString>(buffer);
            if (commandLine.Length == 0 || commandLine.Buffer == IntPtr.Zero)
            {
                return null;
            }

            return System.Runtime.InteropServices.Marshal.PtrToStringUni(commandLine.Buffer, commandLine.Length / 2);
        }
        finally
        {
            System.Runtime.InteropServices.Marshal.FreeHGlobal(buffer);
        }
    }

    private static void RemoveChromiumOverride(IList<string> arguments, string flag)
    {
        for (int index = arguments.Count - 1; index >= 0; index--)
        {
            if (arguments[index].StartsWith(flag + "=", StringComparison.OrdinalIgnoreCase) || string.Equals(arguments[index], flag, StringComparison.OrdinalIgnoreCase))
            {
                bool separateValue = string.Equals(arguments[index], flag, StringComparison.OrdinalIgnoreCase);
                arguments.RemoveAt(index);
                if (separateValue && index < arguments.Count && !arguments[index].StartsWith("--", StringComparison.Ordinal))
                {
                    arguments.RemoveAt(index);
                }
            }
        }

        return;
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private readonly struct UnicodeString
    {
        public readonly ushort Length;
        public readonly ushort MaximumLength;
        public readonly IntPtr Buffer;
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    private static extern Microsoft.Win32.SafeHandles.SafeProcessHandle OpenProcess(uint desiredAccess, bool inheritHandle, int processId);

    [System.Runtime.InteropServices.DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(Microsoft.Win32.SafeHandles.SafeProcessHandle process, int processInformationClass, IntPtr processInformation, uint processInformationLength, out uint returnLength);

    [System.Runtime.InteropServices.DllImport("shell32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CommandLineToArgvW(string commandLine, out int argumentCount);

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);
}
