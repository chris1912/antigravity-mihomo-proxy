using System.IO;
using System.IO.Pipes;
using System.Text.Json;
using System.Windows;
using MessageBox = System.Windows.MessageBox;
using ProxyManager.Core;
using ProxyManager.V2.Ipc;

namespace ProxyManager.Desktop;

/// <summary>协调桌面、无界面后台实例与退出；Codex，2026-11-12。</summary>
public partial class App : System.Windows.Application
{
    // 管理器和 Antigravity 快捷方式共用 EXE 时仍保持独立任务栏身份；Codex。
    [System.Runtime.InteropServices.DllImport("shell32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int SetCurrentProcessExplicitAppUserModelID(string appId);

    private Mutex? _mutex;
    private PipeServer? _pipeServer;
    private ManagerCoordinator? _manager;
    private TrayController? _tray;
    private string _projectRoot = "";
    private bool _smokeTest;
    private bool _background;
    private bool _ownsMutex;
    /// <summary>由隐藏桌面宿主分支处理短命管理器无法持有的子进程输出；Codex，2026-11-14。</summary>
    private bool _launchHostMode;
    /// <summary>单次启动参数指定的实例和可选端口绑定；Codex，2026-11-14。</summary>
    private string? _launchInstanceId;
    private string? _launchBindingId;
    /// <summary>退出开始后禁止恢复主窗口；Codex，2026-11-12。</summary>
    private bool _exitStarted;
    /// <summary>重复退出请求共用同一清理任务；Codex，2026-11-12。</summary>
    private Task? _exitTask;

    /// <summary>初始化独立管理器、当前用户管道与桌面入口；Codex，2026-11-12。</summary>
    protected override async void OnStartup(StartupEventArgs e)
    {
        System.Runtime.InteropServices.Marshal.ThrowExceptionForHR(SetCurrentProcessExplicitAppUserModelID("ProxyManager.Desktop.Manager"));
        base.OnStartup(e);
        try
        {
            string? hostPipeName = ReadOptionValue(e.Args, ApplicationLaunchHost.HostArgument);
            if (hostPipeName is not null)
            {
                _launchHostMode = true;
                int hostExitCode = await ApplicationLaunchHost.RunAsync(hostPipeName);
                Shutdown(hostExitCode);
                return;
            }

            var args = e.Args.ToHashSet(StringComparer.OrdinalIgnoreCase);
            _background = args.Contains("--background");
            _smokeTest = args.Contains("--smoke-test");
            _launchInstanceId = ReadOptionValue(e.Args, "--launch-instance");
            _launchBindingId = ReadOptionValue(e.Args, "--binding");
            if (_launchBindingId is not null && _launchInstanceId is null)
            {
                throw new ArgumentException("--binding 只能与 --launch-instance 一起使用");
            }

            _projectRoot = ResolveProjectRoot(e.Args, _smokeTest);
            if (!_smokeTest)
            {
                var created = false;
                _mutex = new Mutex(true, IpcIdentity.GetMutexName(_projectRoot), out created);
                _ownsMutex = created;
                if (!created)
                {
                    if (_launchInstanceId is not null)
                    {
                        await LaunchThroughExistingManagerAsync(_projectRoot, _launchInstanceId, _launchBindingId);
                    }
                    else if (!_background)
                    {
                        await IpcClient.SendAsync(_projectRoot, "show", new { }, TimeSpan.FromSeconds(3));
                    }

                    Shutdown();
                    return;
                }
            }

            if (_smokeTest)
            {
                var smokeWindow = new MainWindow(null, _projectRoot, smokeTest: true);
                MainWindow = smokeWindow;
                smokeWindow.Show();
                smokeWindow.CloseAfterSmokeTest();
                return;
            }

            _manager = new ManagerCoordinator(_projectRoot);
            await _manager.InitializeAsync(CancellationToken.None);
            if (_launchInstanceId is not null)
            {
                InstanceProfile instance = _manager.Settings.Instances.SingleOrDefault(candidate => candidate.Id == _launchInstanceId)
                    ?? throw new InvalidOperationException("找不到要启动的实例：" + _launchInstanceId);
                string bindingId = _launchBindingId ?? instance.ActiveBindings.FirstOrDefault()?.Id
                    ?? throw new InvalidOperationException("所选实例没有可用端口绑定");
                int launchExitCode = await _manager.LaunchAsync(instance.Id, bindingId, [], CancellationToken.None);
                if (launchExitCode != 0)
                {
                    throw new InvalidOperationException("目标程序退出，代码：" + launchExitCode.ToString(System.Globalization.CultureInfo.InvariantCulture));
                }

                bool launchCleanupComplete = await ShutdownServicesAsync();
                if (launchCleanupComplete)
                {
                    Shutdown();
                }

                return;
            }

            _tray = new TrayController(this);
            var window = new MainWindow(_manager, _projectRoot, smokeTest: false);
            MainWindow = window;
            _pipeServer = new PipeServer(_manager, _projectRoot, ShowMainWindow, Dispatcher);
            _pipeServer.Start();
            if (_background)
            {
                return;
            }

            window.Show();
        }
        catch (Exception ex)
        {
            if (_launchHostMode || _background)
            {
                System.Diagnostics.Trace.WriteLine(SafeMessage(ex.Message));
            }
            else
            {
                MessageBox.Show(SafeMessage(ex.Message), "Proxy Manager V2", MessageBoxButton.OK, MessageBoxImage.Error);
            }

            bool cleaned = await ShutdownServicesAsync();
            if (cleaned)
            {
                Shutdown(1);
            }

            return;
        }
    }

    /// <summary>确定本次进程唯一允许管理的项目根目录；Codex，2026-11-12。</summary>
    private static string ResolveProjectRoot(string[] args, bool smokeTest)
    {
        string? explicitRoot = ReadOptionValue(args, "--project-root");
        string baseDirectory = Path.GetFullPath(AppContext.BaseDirectory);
        string? parentDirectory = Directory.GetParent(baseDirectory)?.FullName;
        string root = explicitRoot ?? (smokeTest
            ? Path.Combine(Path.GetTempPath(), "ProxyManagerV2-QA-" + Guid.NewGuid().ToString("N"))
            : File.Exists(Path.Combine(baseDirectory, "mihomo.exe")) ? baseDirectory
            : parentDirectory is not null && File.Exists(Path.Combine(parentDirectory, "mihomo.exe")) ? parentDirectory
            : Environment.CurrentDirectory);
        root = Path.GetFullPath(root);
        if (smokeTest && !Directory.Exists(root))
        {
            Directory.CreateDirectory(root);
        }

        if (!Directory.Exists(root))
        {
            throw new DirectoryNotFoundException($"项目目录不存在：{root}");
        }

        return root;
    }

    /// <summary>把快捷方式启动请求转交给已运行的管理器，并等待真实启动结果；Codex，2026-11-14。</summary>
    private static async Task LaunchThroughExistingManagerAsync(string projectRoot, string instanceId, string? bindingId)
    {
        string selectedBindingId = bindingId ?? await ResolveBindingFromStatusAsync(projectRoot, instanceId);
        IpcResponse response = await IpcClient.SendAsync(projectRoot, "launch",
            new { instanceId, bindingId = selectedBindingId, args = Array.Empty<string>() }, TimeSpan.FromMinutes(2));
        if (!response.Success)
        {
            throw new InvalidOperationException(response.Message);
        }

        if (response.Payload.TryGetProperty("exitCode", out JsonElement exitCode) && exitCode.TryGetInt32(out int code) && code != 0)
        {
            throw new InvalidOperationException("目标程序退出，代码：" + code.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        return;
    }

    /// <summary>未提供绑定 ID 时，从现有管理器的只读状态中取该实例首个绑定；Codex，2026-11-14。</summary>
    private static async Task<string> ResolveBindingFromStatusAsync(string projectRoot, string instanceId)
    {
        IpcResponse status = await IpcClient.SendAsync(projectRoot, "status", new { }, TimeSpan.FromSeconds(5));
        if (!status.Success || status.Payload.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidOperationException(status.Message);
        }

        foreach (JsonElement instance in status.Payload.EnumerateArray())
        {
            if (!instance.TryGetProperty("id", out JsonElement id) || !string.Equals(id.GetString(), instanceId, StringComparison.Ordinal))
            {
                continue;
            }

            if (instance.TryGetProperty("bindings", out JsonElement bindings) && bindings.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement binding in bindings.EnumerateArray())
                {
                    if (binding.TryGetProperty("assigned", out JsonElement assigned) && assigned.ValueKind == JsonValueKind.False) { continue; }
                    if (binding.TryGetProperty("id", out JsonElement bindingId) && !string.IsNullOrWhiteSpace(bindingId.GetString()))
                    {
                        return bindingId.GetString() ?? throw new InvalidOperationException("端口绑定 ID 无效");
                    }
                }
            }

            throw new InvalidOperationException("所选实例没有可用端口绑定");
        }

        throw new InvalidOperationException("找不到要启动的实例：" + instanceId);
    }

    /// <summary>读取 --name value 或 --name=value 形式的单值启动参数；Codex，2026-11-14。</summary>
    private static string? ReadOptionValue(string[] args, string name)
    {
        for (int index = 0; index < args.Length; index++)
        {
            if (args[index].StartsWith(name + "=", StringComparison.OrdinalIgnoreCase))
            {
                string inlineValue = args[index][(name.Length + 1)..];
                if (string.IsNullOrWhiteSpace(inlineValue))
                {
                    throw new ArgumentException(name + " 后必须提供值");
                }

                return inlineValue;
            }

            if (string.Equals(args[index], name, StringComparison.OrdinalIgnoreCase))
            {
                if (index + 1 >= args.Length || args[index + 1].StartsWith("--", StringComparison.Ordinal))
                {
                    throw new ArgumentException(name + " 后必须提供值");
                }

                return args[index + 1];
            }
        }

        return null;
    }

    public void ShowMainWindow()
    {
        if (_exitStarted || MainWindow is null)
        {
            return;
        }

        MainWindow.Show();
        MainWindow.WindowState = WindowState.Normal;
        MainWindow.Activate();
    }

    /// <summary>串行执行托盘退出，重复请求等待同一轮清理；Codex，2026-11-12。</summary>
    public Task ExitFromTrayAsync()
    {
        if (_exitTask is not null)
        {
            return _exitTask;
        }

        _exitStarted = true;
        _exitTask = ExitAndShutdownAsync();
        return _exitTask;
    }

    /// <summary>成功排空后才关闭托盘并退出；超时保留入口供用户重试；Codex，2026-11-12。</summary>
    private async Task ExitAndShutdownAsync()
    {
        await Task.Yield();
        if (await ShutdownServicesAsync())
        {
            Shutdown();
            return;
        }

        _exitTask = null;
        return;
    }

    /// <summary>等待窗口操作和管道客户端后释放协调器；Codex，2026-11-12。</summary>
    private async Task<bool> ShutdownServicesAsync()
    {
        _exitStarted = true;
        ProxyManager.Desktop.MainWindow? mainWindow = MainWindow as ProxyManager.Desktop.MainWindow;
        if (mainWindow is not null)
        {
            try
            {
                await mainWindow.CancelActiveOperationAsync();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Trace.WriteLine(SafeMessage(ex.Message));
                _tray?.ShowShutdownPending("主窗口操作仍在收尾，请稍后再次选择退出");
                return false;
            }
        }

        if (_pipeServer is not null)
        {
            try
            {
                await _pipeServer.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
                _pipeServer = null;
            }
            catch (TimeoutException)
            {
                System.Diagnostics.Trace.WriteLine("IPC 客户端仍在清理；请稍后再次选择退出");
                _tray?.ShowShutdownPending("后台请求仍在清理，请稍后再次选择退出");
                return false;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Trace.WriteLine(SafeMessage(ex.Message));
                _tray?.ShowShutdownPending("后台请求清理遇到错误，请稍后再次选择退出");
                return false;
            }
        }

        try
        {
            _manager?.Dispose();
            _manager = null;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.WriteLine(SafeMessage(ex.Message));
            _tray?.ShowShutdownPending("管理器清理遇到错误，请稍后再次选择退出");
            return false;
        }

        mainWindow?.AllowAppClose();
        DisposeTray();
        return true;
    }

    /// <summary>清空托盘引用并安全重复调用；Codex，2026-11-12。</summary>
    private void DisposeTray()
    {
        TrayController? tray = _tray;
        _tray = null;
        tray?.Dispose();
        return;
    }

    /// <summary>最终释放托盘和本进程持有的单实例锁；Codex，2026-11-12。</summary>
    protected override void OnExit(ExitEventArgs e)
    {
        DisposeTray();
        if (_ownsMutex)
        {
            _mutex?.ReleaseMutex();
            _ownsMutex = false;
        }

        _mutex?.Dispose();
        base.OnExit(e);
        return;
    }

    private static string SafeMessage(string value)
    {
        return IpcSafety.RedactText(value);
    }
}
