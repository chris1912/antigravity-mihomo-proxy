using System.Diagnostics;
using System.Text.Json;
using ProxyManager.Desktop;
using ProxyManager.V2.Ipc;

namespace ProxyManager.Cli;

/// <summary>V2 命令行入口；Codex，2026-11-12。</summary>
internal static class Program
{
    private static readonly JsonSerializerOptions OutputJson = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    /// <summary>解析命令、确保后台管理器在线并返回真实操作退出码；Codex，2026-11-12。</summary>
    private static async Task<int> Main(string[] args)
    {
        try
        {
            var command = CliCommand.Parse(args);
            if (command.Name == "help")
            {
                Console.WriteLine(Usage());
                return 0;
            }

            await EnsureDesktopAsync(command.ProjectRoot);
            var response = await IpcClient.SendAsync(command.ProjectRoot, command.Name, command.Payload,
                command.Name == "launch" ? Timeout.InfiniteTimeSpan : TimeSpan.FromSeconds(45));
            Console.WriteLine(JsonSerializer.Serialize(response, OutputJson));
            if (!response.Success)
            {
                return 1;
            }

            if (command.Name == "launch" && response.Payload.TryGetProperty("exitCode", out var exitCode) && exitCode.TryGetInt32(out var code))
            {
                return code;
            }

            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(SafeMessage(ex.Message));
            return 2;
        }
    }

    /// <summary>检查 IPC 状态，并在需要时启动已构建的桌面后台管理器；Codex，2026-11-12。</summary>
    private static async Task EnsureDesktopAsync(string projectRoot)
    {
        try
        {
            var status = await IpcClient.SendAsync(projectRoot, "status", new { }, TimeSpan.FromSeconds(1));
            if (status.Version == IpcIdentity.ProtocolVersion)
            {
                return;
            }
        }
        catch (Exception)
        {
            // First request starts the project-local background owner below.
        }

        var desktop = FindDesktop(projectRoot);
        var start = new ProcessStartInfo
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden
        };
        if (desktop.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            start.FileName = desktop;
        }
        else
        {
            start.FileName = "dotnet";
            start.ArgumentList.Add(desktop);
        }

        start.ArgumentList.Add("--background");
        start.ArgumentList.Add("--project-root");
        start.ArgumentList.Add(projectRoot);
        _ = Process.Start(start) ?? throw new InvalidOperationException("无法启动 Proxy Manager V2 后台进程");

        var elapsed = Stopwatch.StartNew();
        Exception? lastError = null;
        while (elapsed.Elapsed < TimeSpan.FromSeconds(15))
        {
            try
            {
                var response = await IpcClient.SendAsync(projectRoot, "status", new { }, TimeSpan.FromMilliseconds(700));
                if (response.Version == IpcIdentity.ProtocolVersion)
                {
                    return;
                }
            }
            catch (Exception ex)
            {
                lastError = ex;
                await Task.Delay(250);
            }
        }

        throw new TimeoutException("后台管理器未能在 15 秒内启动；" + SafeMessage(lastError?.Message ?? "IPC 无响应"));
    }

    private static string FindDesktop(string projectRoot)
    {
        // 正式发布位置是唯一首选，禁止 CLI 抢先打开陈旧开发构建；Codex，2026-11-14。
        foreach (string published in new[] { Path.Combine(projectRoot, "MihomoProxyManager.exe"), Path.Combine(projectRoot, "app", "ProxyManager.Desktop.exe"), Path.Combine(projectRoot, "ProxyManager.Desktop.exe") })
        {
            if (File.Exists(published)) { return published; }
        }
        // 与 start-v2 使用同一优先级，避免更新后误启动旧 Debug 管理器；Codex，2026-11-12。
        foreach (var configuration in new[] { "Release", "Debug" })
        {
            var appHost = Path.Combine(projectRoot, "src", "ProxyManager.Desktop", "bin", configuration, "net10.0-windows", "ProxyManager.Desktop.exe");
            if (File.Exists(appHost))
            {
                return appHost;
            }

            var assembly = Path.ChangeExtension(appHost, ".dll");
            if (File.Exists(assembly))
            {
                return assembly;
            }
        }

        throw new FileNotFoundException("未找到已构建的 Desktop V2；请先运行 dotnet build src/ProxyManager.Desktop/ProxyManager.Desktop.csproj");
    }

    private static string Usage()
    {
        return "Proxy Manager V2 CLI\n" +
            "  status [--project-root PATH]\n" +
            "  start <instanceId> | stop <instanceId>\n" +
            "  load <instanceId> [--force] | refresh <instanceId>\n" +
            "  switch <instanceId> <bindingId> <node>\n" +
            "  probe <instanceId> <bindingId> <node> [--deep]\n" +
            "  launch <instanceId> <bindingId> [application args...]";
    }

    private static string SafeMessage(string value)
    {
        return IpcSafety.RedactText(value);
    }

    private sealed record CliCommand(string Name, string ProjectRoot, object Payload)
    {
        /// <summary>校验命令参数并构造协议负载；Codex，2026-11-12。</summary>
        public static CliCommand Parse(string[] rawArgs)
        {
            var tokens = rawArgs.ToList();
            var projectRoot = File.Exists(Path.Combine(AppContext.BaseDirectory, "mihomo.exe")) ? AppContext.BaseDirectory : Environment.CurrentDirectory;
            for (var index = 0; index < tokens.Count; index++)
            {
                if (tokens[index] == "--project-root")
                {
                    if (index + 1 >= tokens.Count)
                    {
                        throw new ArgumentException("--project-root 缺少目录参数");
                    }

                    projectRoot = tokens[index + 1];
                    tokens.RemoveRange(index, 2);
                    index--;
                }
                else if (tokens[index] == "--background")
                {
                    tokens.RemoveAt(index);
                    index--;
                }
            }

            projectRoot = Path.GetFullPath(projectRoot);
            if (!Directory.Exists(projectRoot))
            {
                throw new DirectoryNotFoundException("项目根目录不存在");
            }

            if (tokens.Count == 0 || tokens[0] is "--help" or "-h" or "help")
            {
                return new CliCommand("help", projectRoot, new { });
            }

            var name = tokens[0].ToLowerInvariant();
            var values = tokens.Skip(1).ToList();
            switch (name)
            {
                case "status" when values.Count == 0:
                    return new CliCommand(name, projectRoot, new { });
                case "start" or "stop" when values.Count == 1:
                    return new CliCommand(name, projectRoot, new { instanceId = values[0] });
                case "load" when values.Count == 1 || values.Count == 2 && values[1] == "--force":
                    return new CliCommand(name, projectRoot, new { instanceId = values[0], force = values.Count == 2 });
                case "refresh" when values.Count == 1:
                    return new CliCommand(name, projectRoot, new { instanceId = values[0] });
                case "switch" when values.Count == 3:
                    return new CliCommand(name, projectRoot, new { instanceId = values[0], bindingId = values[1], node = values[2] });
                case "probe" when values.Count == 3 || values.Count == 4 && values[3] == "--deep":
                    return new CliCommand(name, projectRoot, new { instanceId = values[0], bindingId = values[1], node = values[2], deep = values.Count == 4 });
                case "launch" when values.Count >= 2:
                    return new CliCommand(name, projectRoot, new { instanceId = values[0], bindingId = values[1], args = values.Skip(2).ToArray() });
                default:
                    throw new ArgumentException("命令或参数无效。\n" + Usage());
            }
        }
    }
}
