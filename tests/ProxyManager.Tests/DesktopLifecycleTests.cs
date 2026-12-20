using System.Diagnostics;
using System.Reflection;
using System.Windows.Threading;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ProxyManager.Core;
using ProxyManager.Desktop;
using ProxyManager.V2.Ipc;
using WinForms = System.Windows.Forms;

namespace ProxyManager.Tests;

/// <summary>验证桌面管道退出时等待活动请求收尾；Codex，2026-11-12。</summary>
[TestClass]
[DoNotParallelize]
public sealed class DesktopLifecycleTests
{
    /// <summary>子进程环境标记，避免隔离回归递归启动自身；Codex，2026-11-12。</summary>
    private const string TrayChildMarker = "PROXYMANAGER_TRAY_LIFECYCLE_CHILD";

    /// <summary>管道退出必须等待正在 UI Dispatcher 中执行的 show 请求，并允许重复释放；Codex，2026-11-12。</summary>
    [TestMethod]
    public async Task PipeServerDisposeDrainsActiveShowRequestAndCanRepeat()
    {
        string root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "proxy-v2-lifecycle-" + Guid.NewGuid().ToString("N")));
        Directory.CreateDirectory(root);
        using ManualResetEventSlim showStarted = new();
        using ManualResetEventSlim releaseShow = new();
        TaskCompletionSource<Dispatcher> dispatcherReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Thread dispatcherThread = new(() =>
        {
            dispatcherReady.TrySetResult(Dispatcher.CurrentDispatcher);
            Dispatcher.Run();
        });
        dispatcherThread.SetApartmentState(ApartmentState.STA);
        dispatcherThread.IsBackground = true;
        dispatcherThread.Start();
        Dispatcher dispatcher = await dispatcherReady.Task.WaitAsync(TimeSpan.FromSeconds(10));
        ManagerCoordinator manager = new(root);
        IAsyncDisposable? server = null;
        Task<IpcResponse>? request = null;
        Task? disposal = null;
        try
        {
            server = CreatePipeServer(manager, root, () =>
            {
                showStarted.Set();
                releaseShow.Wait();
                return;
            }, dispatcher);
            server.GetType().GetMethod("Start", BindingFlags.Instance | BindingFlags.Public)!.Invoke(server, null);
            request = IpcClient.SendAsync(root, "show", new { }, TimeSpan.FromSeconds(20));
            Assert.IsTrue(showStarted.Wait(TimeSpan.FromSeconds(10)), "show 请求没有进入 UI Dispatcher");
            disposal = server.DisposeAsync().AsTask();
            await Task.Delay(TimeSpan.FromMilliseconds(100));
            Assert.IsFalse(disposal.IsCompleted, "管道释放应等待仍在执行的 show 请求");
            releaseShow.Set();
            await disposal.WaitAsync(TimeSpan.FromSeconds(10));
            await server.DisposeAsync();
            await request.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            releaseShow.Set();
            if (server is not null)
            {
                if (disposal is null)
                {
                    await server.DisposeAsync();
                }
                else
                {
                    await disposal.WaitAsync(TimeSpan.FromSeconds(10));
                }
            }

            if (request is not null)
            {
                await request.WaitAsync(TimeSpan.FromSeconds(10));
            }

            manager.Dispose();
            dispatcher.BeginInvokeShutdown(DispatcherPriority.Background);
            Assert.IsTrue(dispatcherThread.Join(TimeSpan.FromSeconds(10)), "测试 Dispatcher 未退出");
            string tempRoot = Path.GetFullPath(Path.GetTempPath());
            Assert.IsTrue(root.StartsWith(tempRoot, StringComparison.OrdinalIgnoreCase), "测试目录越界");
            Directory.Delete(root, true);
        }

        return;
    }

    /// <summary>隔离进程运行真实 App.Run 并检查托盘隐藏、恢复和重复退出；Codex，2026-11-12。</summary>
    [TestMethod]
    public async Task TrayCloseRestoreAndRepeatedExitCompletesInIsolatedAppProcess()
    {
        if (Environment.GetEnvironmentVariable(TrayChildMarker) == "1")
        {
            await RunTrayChildScenarioAsync();
            return;
        }

        string root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "proxy-v2-tray-lifecycle-" + Guid.NewGuid().ToString("N")));
        Directory.CreateDirectory(root);
        string executable = Path.Combine(AppContext.BaseDirectory, "ProxyManager.Tests.exe");
        try
        {
            Assert.IsTrue(File.Exists(executable), "MTP 测试 apphost 不存在");
            var start = new ProcessStartInfo(executable) { UseShellExecute = false, WorkingDirectory = root, RedirectStandardOutput = true, RedirectStandardError = true };
            start.ArgumentList.Add("--filter");
            start.ArgumentList.Add("FullyQualifiedName~ProxyManager.Tests.DesktopLifecycleTests.TrayCloseRestoreAndRepeatedExitCompletesInIsolatedAppProcess");
            start.Environment[TrayChildMarker] = "1";
            using Process child = Process.Start(start) ?? throw new InvalidOperationException("隔离桌面回归进程未创建");
            Task<string> output = child.StandardOutput.ReadToEndAsync();
            Task<string> error = child.StandardError.ReadToEndAsync();
            using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(45));
            try
            {
                await child.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                child.Kill(true);
                await child.WaitForExitAsync();
                throw new TimeoutException("隔离桌面回归进程超过 45 秒未退出");
            }

            Assert.AreEqual(0, child.ExitCode, $"隔离桌面回归失败。stdout: {await output}{Environment.NewLine}stderr: {await error}");
        }
        finally
        {
            string tempRoot = Path.GetFullPath(Path.GetTempPath());
            Assert.IsTrue(root.StartsWith(tempRoot, StringComparison.OrdinalIgnoreCase), "测试目录越界");
            Directory.Delete(root, true);
        }

        return;
    }

    /// <summary>在 STA 消息循环内用真实托盘菜单驱动窗口到退出；Codex，2026-11-12。</summary>
    private static async Task RunTrayChildScenarioAsync()
    {
        TaskCompletionSource<Exception?> outcome = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Thread uiThread = new(() =>
        {
            try
            {
                Environment.CurrentDirectory = Path.GetFullPath(Environment.CurrentDirectory);
                App app = new();
                app.InitializeComponent(); // 使用真实启动生成器加载主题与显式退出模式；Codex，2026-11-14。
                DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(100) };
                timer.Tick += (_, _) =>
                {
                    if (app.MainWindow is not MainWindow window || typeof(App).GetField("_tray", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(app) is null)
                    {
                        return;
                    }

                    timer.Stop();
                    try
                    {
                        WinForms.ContextMenuStrip menu = ReadTrayMenu(app);
                        Assert.AreEqual(2, menu.Items.Count, "托盘应含打开和退出菜单项");
                        Assert.AreEqual("打开", menu.Items[0].Text);
                        Assert.AreEqual("退出", menu.Items[1].Text);
                        Assert.IsTrue(window.IsVisible, "启动后主窗口应显示");
                        window.Close();
                        Assert.IsFalse(window.IsVisible, "关闭主窗口应收起至托盘");
                        menu.Items[0].PerformClick();
                        Assert.IsTrue(window.IsVisible, "托盘打开应恢复主窗口");
                        window.Close();
                        Assert.IsFalse(window.IsVisible, "再次关闭主窗口应继续留在托盘");
                        menu.Items[1].PerformClick();
                        menu.Items[1].PerformClick();
                    }
                    catch (Exception ex)
                    {
                        outcome.TrySetResult(ex);
                        app.Shutdown(2);
                    }
                };
                app.Startup += (_, _) => timer.Start();
                int exitCode = app.Run();
                outcome.TrySetResult(exitCode == 0 ? null : new InvalidOperationException($"App.Run exit code: {exitCode}"));
            }
            catch (Exception ex)
            {
                outcome.TrySetResult(ex);
            }
        });
        uiThread.SetApartmentState(ApartmentState.STA);
        uiThread.IsBackground = true;
        uiThread.Start();
        Exception? failure = await outcome.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.IsTrue(uiThread.Join(TimeSpan.FromSeconds(10)), "真实 App.Run Dispatcher 未退出");
        Assert.IsNull(failure, failure?.ToString());
        return;
    }

    /// <summary>读取托盘控制器持有的菜单，驱动与用户一致的菜单项；Codex，2026-11-12。</summary>
    private static WinForms.ContextMenuStrip ReadTrayMenu(App app)
    {
        object tray = typeof(App).GetField("_tray", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(app)
            ?? throw new InvalidOperationException("托盘控制器未创建");
        WinForms.NotifyIcon icon = tray.GetType().GetField("_icon", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(tray) as WinForms.NotifyIcon
            ?? throw new InvalidOperationException("托盘图标未创建");
        return icon.ContextMenuStrip ?? throw new InvalidOperationException("托盘菜单未创建");
    }

    /// <summary>通过反射构造桌面内部管道类型，避免为测试扩大程序集公开 API；Codex，2026-11-12。</summary>
    private static IAsyncDisposable CreatePipeServer(ManagerCoordinator manager, string root, Action showWindow, Dispatcher dispatcher)
    {
        Type type = typeof(MainWindow).Assembly.GetType("ProxyManager.Desktop.PipeServer", true)!;
        object instance = Activator.CreateInstance(type, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            binder: null, args: [manager, root, showWindow, dispatcher], culture: null)
            ?? throw new InvalidOperationException("无法创建 PipeServer 测试实例");
        return instance as IAsyncDisposable ?? throw new InvalidCastException("PipeServer 未实现 IAsyncDisposable");
    }
}
