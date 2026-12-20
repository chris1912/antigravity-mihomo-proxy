using System.IO;
using System.Net;
using System.Reflection;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ProxyManager.Core;
using ProxyManager.Desktop;

namespace ProxyManager.Tests;

/// <summary>沿真实 WPF 加载事件验证节点回显；Codex，2026-11-12。</summary>
[TestClass]
public sealed class SubscriptionUiTests
{
    [TestMethod]
    public async Task LoadButtonDisplaysDownloadedNodes()
    {
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
            dispatcher.InvokeAsync(async () =>
            {
                string root = Path.Combine(Path.GetTempPath(), "proxy-v2-ui-load-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(root);
                var download = new FixtureDownload();
                using var http = new HttpClient(download);
                using var cache = new SubscriptionCache(Path.Combine(root, "runtime", "v2"), http);
                using var manager = new ManagerCoordinator(root, subscriptionCache: cache);
                MainWindow? window = null;
                Exception? failure = null;
                try
                {
                    string binary = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../mihomo.exe"));
                    File.Copy(binary, Path.Combine(root, "mihomo.exe"));
                    await manager.InitializeAsync();
                    manager.Settings.Instances[0].Bindings[0].Node = "retired-node-from-previous-subscription";
                    await manager.SaveAsync();
                    window = new MainWindow(manager, root, false);
                    ((ComboBox)window.FindName("SubscriptionBox")).Text = "https://example.invalid/fixture";
                    MethodInfo load = typeof(MainWindow).GetMethod("LoadSubscriptionAsync", BindingFlags.Instance | BindingFlags.NonPublic) ?? throw new MissingMethodException();
                    await (Task)(load.Invoke(window, [false]) ?? throw new InvalidOperationException());
                    var nodes = ((DataGrid)window.FindName("NodesGrid")).Items.Count;
                    string status = ((TextBlock)window.FindName("StatusText")).Text;
                    Assert.IsTrue(nodes > 0, "加载完成后节点为空；状态=" + status);
                    Assert.IsTrue(manager.Settings.Instances[0].CachedNodes.Count > 0);
                    Assert.IsTrue(string.IsNullOrEmpty(manager.Settings.Instances[0].AppliedConfigPath), "加载订阅不能应用业务核心");
                    Assert.AreEqual(1, download.Calls);
                    await (Task)load.Invoke(window, [true])!;
                    Assert.AreEqual(2, download.Calls, "强制刷新必须重新下载");
                    Assert.IsTrue(((DataGrid)window.FindName("NodesGrid")).Items.Count > 0);
                    StringAssert.Contains(((TextBlock)window.FindName("SubscriptionStatusText")).Text, "已加载");
                    download.Fail = true;
                    await (Task)load.Invoke(window, [true])!;
                    Assert.IsFalse(((TextBlock)window.FindName("SubscriptionStatusText")).Text.Contains("已加载", StringComparison.Ordinal));
                    Assert.IsTrue(((DataGrid)window.FindName("NodesGrid")).Items.Count > 0, "刷新失败仍保留此前列表");
                    await manager.StopInstanceAsync(manager.Settings.Instances[0].Id);
                }
                catch (Exception error) { failure = error; }
                finally
                {
                    window?.AllowAppClose();
                    window?.Close();
                    manager.Dispose();
                    cache.Dispose();
                    for (int attempt = 0; attempt < 10; attempt++)
                    {
                        try
                        {
                            if (!Path.GetFullPath(root).StartsWith(Path.Combine(Path.GetTempPath(), "proxy-v2-ui-load-"), StringComparison.OrdinalIgnoreCase)) { throw new InvalidOperationException("临时目录越界"); }
                            Directory.Delete(root, true);
                            break;
                        }
                        catch (IOException) when (attempt < 9) { await Task.Delay(100); }
                        catch (UnauthorizedAccessException) when (attempt < 9) { await Task.Delay(100); }
                    }
                    if (failure is not null) { done.TrySetException(failure); } else { done.TrySetResult(true); }
                    dispatcher.BeginInvokeShutdown(DispatcherPriority.Background);
                }
            });
            Dispatcher.Run();
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await done.Task.WaitAsync(TimeSpan.FromSeconds(60));
        thread.Join(3000);
        return;
    }

    private sealed class FixtureDownload : HttpMessageHandler
    {
        public int Calls;
        public bool Fail;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Calls++;
            return Task.FromResult(new HttpResponseMessage(Fail ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK) { Content = new StringContent("{\"proxies\":[{\"name\":\"fixture-node\",\"type\":\"direct\"}]}", Encoding.UTF8) });
        }
    }
}
