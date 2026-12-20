using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ProxyManager.Core;
using ProxyManager.Desktop;
using ProxyManager.V2.Ipc;

namespace ProxyManager.Tests;

/// <summary>沿真实 WPF 事件检查连续操作，不访问真实订阅或应用；Codex，2026-11-12。</summary>
[TestClass]
public sealed class WorkflowUiTests
{
    /// <summary>复现应用后切换曾被旧草稿阻断，并检查后续各操作都有结果；Codex，2026-11-12。</summary>
    [TestMethod]
    public async Task ApplyThenSwitchProbeStopAndSaveHaveVisibleResults()
    {
        await OnWindowAsync(async (window, manager, process, clients) =>
        {
            await ClickAsync(window, "Apply_Click");
            Assert.IsFalse(string.IsNullOrEmpty(manager.Settings.Instances[0].AppliedConfigPath), Status(window));
            PortBinding binding = (PortBinding)((DataGrid)window.FindName("BindingsGrid")).Items[0];
            ((DataGrid)window.FindName("BindingsGrid")).SelectedItem = binding;
            ((DataGrid)window.FindName("NodesGrid")).SelectedItem = ((DataGrid)window.FindName("NodesGrid")).Items[1];
            await ClickAsync(window, "Switch_Click");
            Assert.AreEqual("fixture-b", manager.Settings.Instances[0].Bindings[0].Node, Status(window));
            await ClickAsync(window, "Probe_Click", new Button());
            StringAssert.Contains(Status(window), "reachable");
            Assert.AreEqual("reachable", ((NodeInfo)((DataGrid)window.FindName("NodesGrid")).SelectedItem).Status);
            await ClickAsync(window, "Stop_Click");
            StringAssert.Contains(Status(window), "停止");
            StringAssert.Contains(((TextBlock)window.FindName("SelectedBindingSummary")).Text, "已停止");
            Assert.IsFalse(((DataGrid)window.FindName("NodesGrid")).Items.OfType<NodeInfo>().Any(node => node.BindingStatus.StartsWith("已绑定", StringComparison.Ordinal)), "停止后不能残留已绑定标签");
            ((TextBox)window.FindName("NameBox")).Text = "已修改名称";
            await ClickAsync(window, "Save_Click");
            StringAssert.Contains(Status(window), "保存");
            Assert.AreEqual("已修改名称", manager.Settings.Instances[0].Name);
            return;
        });
        return;
    }

    /// <summary>链式指派必须更新真正使用的选择组字段；Codex，2026-11-12。</summary>
    [TestMethod]
    public async Task AssigningAChainNodeUpdatesTheActualRole()
    {
        await OnWindowAsync(async (window, manager, process, clients) =>
        {
            PortBinding binding = (PortBinding)((DataGrid)window.FindName("BindingsGrid")).Items[0];
            binding.Chain = new ChainSpec { Enabled = true, FrontMode = "subscription", FrontNode = "fixture-a", LandingMode = "custom", LandingSpec = "socks5://127.0.0.1:1080" };
            ((DataGrid)window.FindName("BindingsGrid")).SelectedItem = binding;
            ((DataGrid)window.FindName("NodesGrid")).SelectedItem = ((DataGrid)window.FindName("NodesGrid")).Items[1];
            await ClickAsync(window, "AssignNode_Click");
            Assert.AreEqual("fixture-b", binding.Chain.FrontNode, "链路必须修改前置选择，而不是未使用的普通 Node");
            await ClickAsync(window, "Apply_Click");
            await ClickAsync(window, "Switch_Click");
            Assert.IsFalse(Status(window).Contains("未应用更改", StringComparison.Ordinal), Status(window));
            return;
        });
        return;
    }

    /// <summary>新实例无需额外猜测添加端口即可先加载节点目录；Codex，2026-11-12。</summary>
    [TestMethod]
    public async Task FreshInstanceHasASelectedPortAndCanLoadItsCatalog()
    {
        await OnWindowAsync(async (window, manager, process, clients) =>
        {
            await ClickAsync(window, "AddInstance_Click");
            InstanceProfile created = manager.Settings.Instances[^1];
            Assert.AreEqual(1, created.Bindings.Count);
            Assert.IsNotNull(((DataGrid)window.FindName("BindingsGrid")).SelectedItem);
            ((ComboBox)window.FindName("SubscriptionBox")).Text = "https://example.invalid/new-sub";
            MethodInfo load = typeof(MainWindow).GetMethod("LoadSubscriptionAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
            await (Task)load.Invoke(window, [false])!;
            Assert.AreEqual(2, ((DataGrid)window.FindName("NodesGrid")).Items.Count, Status(window));
            Assert.IsTrue(string.IsNullOrEmpty(manager.Settings.Instances[^1].AppliedConfigPath));
            List<NodeInfo> catalog = await manager.GetNodesAsync(created.Id);
            Assert.AreEqual(2, catalog.Count);
            return;
        });
        return;
    }

    /// <summary>缺少选择或输入错误不能静默返回或弹出阻塞测试的模态框；Codex，2026-11-12。</summary>
    [TestMethod]
    public async Task InvalidApplyAndMissingSelectionShowInlineErrors()
    {
        await OnWindowAsync(async (window, manager, process, clients) =>
        {
            ((TextBox)window.FindName("ControllerPortBox")).Text = "not-a-port";
            await ClickAsync(window, "Apply_Click");
            StringAssert.Contains(Status(window), "整数");
            ((TextBox)window.FindName("ControllerPortBox")).Text = manager.Settings.Instances[0].ControllerPort.ToString();
            ((DataGrid)window.FindName("BindingsGrid")).SelectedItem = null;
            await ClickAsync(window, "Switch_Click");
            StringAssert.Contains(Status(window), "选择");
            return;
        });
        return;
    }

    /// <summary>以真实核心验证策略组拓扑增删，不请求任何远端业务服务；Codex，2026-11-12。</summary>
    [TestMethod]
    public async Task ActualPinnedCoreFollowsWpfApplySwitchAndTwoHopEvents()
    {
        await OnWindowAsync(async (window, manager, process, clients) =>
        {
            await ClickAsync(window, "Apply_Click");
            Assert.IsFalse(string.IsNullOrEmpty(manager.Settings.Instances[0].AppliedConfigPath), Status(window));
            ((DataGrid)window.FindName("NodesGrid")).SelectedItem = ((DataGrid)window.FindName("NodesGrid")).Items[1];
            await ClickAsync(window, "Switch_Click");
            Assert.AreEqual("fixture-b", manager.Settings.Instances[0].Bindings[0].Node, Status(window));
            StringAssert.Contains(await manager.GetConnectionReportAsync(manager.Settings.Instances[0].Id), "fixture-b");
            PortBinding draft = (PortBinding)((DataGrid)window.FindName("BindingsGrid")).SelectedItem;
            draft.Chain = new ChainSpec { Enabled = true, FrontMode = "subscription", FrontNode = "fixture-b", LandingMode = "custom", LandingSpec = "socks5://127.0.0.1:1080" };
            await ClickAsync(window, "Apply_Click");
            StringAssert.Contains(Status(window), "Applied");
            InstanceProfile current = manager.Settings.Instances[0];
            string yaml = await File.ReadAllTextAsync(current.AppliedConfigPath);
            StringAssert.Contains(yaml, "dialer-proxy:");
            Assert.IsTrue(current.Bindings[0].Chain!.Enabled);
            draft = (PortBinding)((DataGrid)window.FindName("BindingsGrid")).SelectedItem;
            draft.Chain!.LandingMode = "subscription";
            draft.Chain.LandingNode = "fixture-a";
            await ClickAsync(window, "Apply_Click");
            StringAssert.Contains(Status(window), "Applied");
            MethodInfo load = typeof(MainWindow).GetMethod("LoadSubscriptionAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
            await (Task)load.Invoke(window, [false])!;
            draft = (PortBinding)((DataGrid)window.FindName("BindingsGrid")).SelectedItem;
            string landing = "[" + ConfigGenerator.LandingProvider(draft) + "] fixture-b";
            ((DataGrid)window.FindName("NodesGrid")).SelectedItem = ((DataGrid)window.FindName("NodesGrid")).Items.OfType<NodeInfo>().Single(item => item.Name == landing);
            await ClickAsync(window, "Switch_Click");
            Assert.AreEqual("fixture-b", manager.Settings.Instances[0].Bindings[0].Chain!.LandingNode, Status(window));
            draft = (PortBinding)((DataGrid)window.FindName("BindingsGrid")).SelectedItem;
            draft.Chain!.FrontMode = "local_port";
            draft.Chain.FrontLocalPort = 1087;
            draft.Chain.LandingMode = "custom";
            draft.Chain.LandingNode = "";
            await ClickAsync(window, "Apply_Click");
            StringAssert.Contains(Status(window), "Applied");
            draft = (PortBinding)((DataGrid)window.FindName("BindingsGrid")).SelectedItem;
            draft.Chain!.Enabled = false;
            await ClickAsync(window, "Apply_Click");
            StringAssert.Contains(Status(window), "Applied");
            await ClickAsync(window, "AddBinding_Click");
            ((PortBinding)((DataGrid)window.FindName("BindingsGrid")).SelectedItem).Node = "fixture-a";
            await ClickAsync(window, "Apply_Click");
            Assert.AreEqual(2, manager.Settings.Instances[0].Bindings.Count, Status(window));
            StringAssert.Contains(Status(window), "Applied");
            await ClickAsync(window, "DeleteBinding_Click");
            await ClickAsync(window, "Apply_Click");
            Assert.AreEqual(1, manager.Settings.Instances[0].Bindings.Count, Status(window));
            StringAssert.Contains(Status(window), "Applied");
            await ClickAsync(window, "Stop_Click");
            StringAssert.Contains(Status(window), "停止");
            return;
        }, realCore: true);
        return;
    }

    /// <summary>界面布局暂时繁忙时，CLI 状态请求不能等待界面消息泵；Codex，2026-11-12。</summary>
    [TestMethod]
    public async Task PipeStatusRemainsResponsiveWhileUiThreadIsBusy()
    {
        await OnWindowAsync(async (window, manager, process, clients) =>
        {
            string root = Path.GetDirectoryName(Path.GetDirectoryName(process.RuntimeRoot))!;
            Type serverType = typeof(MainWindow).Assembly.GetType("ProxyManager.Desktop.PipeServer", true)!;
            object server = Activator.CreateInstance(serverType, [manager, root, new Action(() => { })])!;
            serverType.GetMethod("Start")!.Invoke(server, null);
            try
            {
                Task<IpcResponse> response = Task.Run(() => IpcClient.SendAsync(root, "status", new { }, TimeSpan.FromSeconds(3)));
                // 有意模拟 UI 线程繁忙，状态服务必须在后台响应，不能依赖 Dispatcher。
                Assert.IsTrue(response.Wait(TimeSpan.FromSeconds(2)), "IPC 被 UI 线程阻塞，CLI 会误判后台未运行");
                Assert.IsTrue((await response).Success);
            }
            finally { await ((IAsyncDisposable)server).DisposeAsync(); }
            return;
        });
        return;
    }

    /// <summary>报告已生成时主窗口必须结束忙碌状态，而非等待用户关闭报告；Codex，2026-11-12。</summary>
    [TestMethod]
    public async Task ConnectionReportDoesNotKeepMainWindowBusyUntilClosed()
    {
        await OnWindowAsync(async (window, manager, process, clients) =>
        {
            window.Show();
            var observed = new TaskCompletionSource<(bool Busy, bool EditorEnabled)>(TaskCreationOptions.RunContinuationsAsynchronously);
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
            int ticks = 0;
            timer.Tick += (_, _) =>
            {
                Window? report = window.OwnedWindows.Cast<Window>().FirstOrDefault(item => item.Title == "连接报告");
                if (report is not null)
                {
                    bool busy = (bool)typeof(MainWindow).GetField("_busy", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(window)!;
                    bool enabled = ((FrameworkElement)window.FindName("EditorPanel")).IsEnabled;
                    timer.Stop();
                    observed.TrySetResult((busy, enabled));
                    report.Close();
                }
                else if (++ticks >= 60)
                {
                    timer.Stop();
                    observed.TrySetException(new TimeoutException("连接报告未显示"));
                }
            };
            timer.Start();
            try
            {
                await ClickAsync(window, "Report_Click");
                var state = await observed.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.IsFalse(state.Busy, "报告内容已显示，主窗口仍显示正在处理，直到报告关闭才结束");
                Assert.IsTrue(state.EditorEnabled, "只读报告不应禁用主窗口编辑区");
                StringAssert.Contains(Status(window), "报告");
            }
            finally { timer.Stop(); }
            return;
        });
        return;
    }

    /// <summary>重复生成报告复用同一窗口，关闭按钮正常生效；Codex，2026-11-12。</summary>
    [TestMethod]
    public async Task ConnectionReportRefreshesOneWindowAndHasWorkingCloseButton()
    {
        await OnWindowAsync(async (window, manager, process, clients) =>
        {
            window.Show();
            await ClickAsync(window, "Report_Click");
            Window report = window.OwnedWindows.Cast<Window>().Single(item => item.Title == "连接报告");
            await ClickAsync(window, "Report_Click");
            Assert.AreSame(report, window.OwnedWindows.Cast<Window>().Single(item => item.Title == "连接报告"));
            var panel = (DockPanel)report.Content;
            Button close = panel.Children.OfType<Button>().Single(item => item.Content.ToString() == "关闭报告");
            close.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.IsFalse(report.IsVisible);
            Assert.IsTrue(((FrameworkElement)window.FindName("EditorPanel")).IsEnabled);
            return;
        });
        return;
    }

    /// <summary>取消读取后不能再弹出成功报告，按钮和进度必须复原；Codex，2026-11-12。</summary>
    [TestMethod]
    public async Task CancelPendingReportRestoresControlsWithoutOpeningReport()
    {
        await OnWindowAsync(async (window, manager, process, clients) =>
        {
            window.Show();
            var client = clients.GetOrAdd(manager.Settings.Instances[0].Id, _ => new FakeClient());
            client.BlockVersion = true;
            Task pending = ClickAsync(window, "Report_Click");
            await client.VersionStarted.Task;
            Assert.IsTrue(((Button)window.FindName("CancelButton")).IsEnabled);
            await ClickAsync(window, "Cancel_Click");
            await pending;
            Assert.AreEqual(0, window.OwnedWindows.Count, "取消不能生成一个读取已取消的成功弹窗");
            Assert.IsTrue(((FrameworkElement)window.FindName("EditorPanel")).IsEnabled);
            Assert.IsFalse(((Button)window.FindName("CancelButton")).IsEnabled);
            Assert.IsFalse(((System.Windows.Controls.ProgressBar)window.FindName("ProgressBar")).IsIndeterminate);
            StringAssert.Contains(Status(window), "取消");
            client.BlockVersion = false;
            await ClickAsync(window, "Report_Click");
            Assert.AreEqual(1, window.OwnedWindows.Count, "取消后应能重新生成报告");
            return;
        });
        return;
    }

    /// <summary>隐藏主窗口时同时收起报告，托盘重新打开后仍能重新生成；Codex，2026-11-12。</summary>
    [TestMethod]
    public async Task ClosingMainWindowAlsoClosesItsReportWithoutEndingManager()
    {
        await OnWindowAsync(async (window, manager, process, clients) =>
        {
            window.Show();
            await ClickAsync(window, "Report_Click");
            Window report = window.OwnedWindows.Cast<Window>().Single();
            window.Close();
            Assert.IsFalse(window.IsVisible);
            Assert.IsFalse(report.IsVisible, "主窗口收起后报告仍留在桌面");
            window.Show();
            await ClickAsync(window, "Report_Click");
            Assert.IsTrue(window.OwnedWindows.Cast<Window>().Single().IsVisible);
            return;
        });
        return;
    }

    /// <summary>无实例时清除旧草稿并禁用编辑，但仍允许新建实例；Codex，2026-11-12。</summary>
    [TestMethod]
    public async Task EmptyInstanceListClearsEditorAndCanCreateAgain()
    {
        await OnWindowAsync(async (window, manager, process, clients) =>
        {
            manager.Settings.Instances.Clear();
            typeof(MainWindow).GetMethod("ReloadRows", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, [null]);
            Assert.AreEqual("", ((ComboBox)window.FindName("SubscriptionBox")).Text, "删除最后实例后留下了旧订阅");
            Assert.AreEqual(0, ((DataGrid)window.FindName("BindingsGrid")).Items.Count);
            Assert.IsFalse(((FrameworkElement)window.FindName("EditorPanel")).IsEnabled);
            Assert.IsTrue(((FrameworkElement)window.FindName("InstancesPanel")).IsEnabled);
            await ClickAsync(window, "AddInstance_Click");
            Assert.IsTrue(((FrameworkElement)window.FindName("EditorPanel")).IsEnabled);
            Assert.AreEqual(1, ((DataGrid)window.FindName("BindingsGrid")).Items.Count);
            return;
        });
        return;
    }

    /// <summary>端口分配耗尽应显示错误，不能让同步按钮异常退出；Codex，2026-11-12。</summary>
    [TestMethod]
    public async Task ManualPortOutsidePreviewPoolCanBeAdded()
    {
        await OnWindowAsync(async (window, manager, process, clients) =>
        {
            var bindings = (List<PortBinding>)((DataGrid)window.FindName("BindingsGrid")).ItemsSource;
            bindings.Clear();
            for (int port = 17880; port <= 17999; port++) { bindings.Add(new PortBinding { PreviewPort = port }); }
            await ClickAsync(window, "AddBinding_Click");
            StringAssert.Contains(Status(window), "已添加端口");
            Assert.AreEqual(121, bindings.Count);
            return;
        });
        return;
    }

    /// <summary>表格内无效数字必须阻止保存，不能悄悄保存编辑前的值；Codex，2026-11-12。</summary>
    [TestMethod]
    public async Task InvalidPortCellPreventsSavingOldValueAsSuccess()
    {
        await OnWindowAsync(async (window, manager, process, clients) =>
        {
            window.Show();
            var grid = (DataGrid)window.FindName("BindingsGrid");
            ((Expander)grid.Parent).IsExpanded = true;
            window.UpdateLayout();
            grid.CurrentCell = new DataGridCellInfo(grid.Items[0], grid.Columns[1]);
            Assert.IsTrue(grid.BeginEdit());
            window.UpdateLayout();
            var editor = FindVisual<TextBox>(grid) ?? throw new InvalidOperationException("未找到端口编辑单元格");
            editor.Text = "bad-port";
            editor.GetBindingExpression(TextBox.TextProperty)!.UpdateSource();
            Assert.IsTrue(Validation.GetHasError(editor));
            ((TextBox)window.FindName("NameBox")).Text = "不应保存此名称";
            string previous = manager.Settings.Instances[0].Name;
            await ClickAsync(window, "Save_Click");
            Assert.AreEqual(previous, manager.Settings.Instances[0].Name, "存在无效单元格仍显示保存成功");
            StringAssert.Contains(Status(window), "端口表格");
            grid.CancelEdit();
            return;
        });
        return;
    }

    /// <summary>真实删除确认的否/是路径分别保留设置和清空最后一个实例；Codex，2026-11-12。</summary>
    [TestMethod]
    public async Task DeleteConfirmationCancelThenAcceptRestoresUsableEmptyState()
    {
        await OnWindowAsync(async (window, manager, process, clients) =>
        {
            string id = manager.Settings.Instances[0].Id;
            manager.Settings.Instances.RemoveAll(profile => profile.Id != id);
            typeof(MainWindow).GetMethod("ReloadRows", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, [id]);
            window.Show();
            await InvokeNativeDialogAsync(window, "DeleteInstance_Click", "确认删除", null);
            Assert.AreEqual(1, manager.Settings.Instances.Count);
            await InvokeNativeDialogAsync(window, "DeleteInstance_Click", "确认删除", 7);
            Assert.AreEqual(1, manager.Settings.Instances.Count);
            Assert.IsTrue(((FrameworkElement)window.FindName("EditorPanel")).IsEnabled);
            await InvokeNativeDialogAsync(window, "DeleteInstance_Click", "确认删除", 6);
            Assert.AreEqual(0, manager.Settings.Instances.Count);
            Assert.IsFalse(((FrameworkElement)window.FindName("EditorPanel")).IsEnabled);
            Assert.IsTrue(((FrameworkElement)window.FindName("InstancesPanel")).IsEnabled);
            await ClickAsync(window, "AddInstance_Click");
            Assert.AreEqual(1, manager.Settings.Instances.Count);
            return;
        });
        return;
    }

    /// <summary>取消系统程序选择窗口后路径不变且主窗口可继续操作；Codex，2026-11-12。</summary>
    [TestMethod]
    public async Task BrowseCancelKeepsPathAndReturnsToMainWindow()
    {
        await OnWindowAsync(async (window, manager, process, clients) =>
        {
            window.Show();
            var path = (TextBox)window.FindName("ExecutableBox");
            path.Text = "original-path";
            await InvokeNativeDialogAsync(window, "Browse_Click", "选择要由本实例启动的程序", null);
            Assert.AreEqual("original-path", path.Text);
            Assert.IsTrue(window.IsEnabled);
            StringAssert.Contains(Status(window), "取消选择");
            return;
        });
        return;
    }

    /// <summary>通过主窗口入口打开链路弹窗，取消不改草稿，保存后立即返回可操作状态；Codex，2026-11-12。</summary>
    [TestMethod]
    public async Task ChainDialogOpenedFromMainWindowCanCancelAndSave()
    {
        await OnWindowAsync(async (window, manager, process, clients) =>
        {
            window.Show();
            var binding = (PortBinding)((DataGrid)window.FindName("BindingsGrid")).SelectedItem;
            string original = System.Text.Json.JsonSerializer.Serialize(binding.Chain, JsonDefaults.Options);
            await InvokeChainDialogAsync(window, dialog =>
            {
                ((ComboBox)dialog.FindName("FrontNodeBox")).Text = "unsaved-node";
                dialog.Close();
                return;
            });
            Assert.AreEqual(original, System.Text.Json.JsonSerializer.Serialize(binding.Chain, JsonDefaults.Options));
            StringAssert.Contains(Status(window), "取消链路");
            await InvokeChainDialogAsync(window, dialog =>
            {
                ((CheckBox)dialog.FindName("EnabledBox")).IsChecked = false;
                ((Button)dialog.FindName("SaveButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                return;
            });
            Assert.IsNotNull(binding.Chain);
            Assert.IsFalse(binding.Chain.Enabled);
            StringAssert.Contains(Status(window), "Applied");
            Assert.IsTrue(window.IsEnabled);
            Assert.IsTrue(((FrameworkElement)window.FindName("EditorPanel")).IsEnabled);
            return;
        });
        return;
    }

    /// <summary>在实际模态消息循环中操作属于当前测试窗口的链路弹窗；Codex，2026-11-12。</summary>
    private static async Task InvokeChainDialogAsync(MainWindow window, Action<ChainDialog> action)
    {
        Exception? error = null;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(30) };
        timer.Tick += (_, _) =>
        {
            ChainDialog? dialog = window.OwnedWindows.OfType<ChainDialog>().FirstOrDefault();
            if (dialog is null) { return; }
            timer.Stop();
            try { action(dialog); }
            catch (Exception failure) { error = failure; dialog.Close(); }
            return;
        };
        timer.Start();
        try { await ClickAsync(window, "EditChain_Click"); }
        finally { timer.Stop(); }
        if (error is not null) { throw error; }
        return;
    }

    /// <summary>读取期间收起窗口不应在后台完成后重新弹出报告；Codex，2026-11-12。</summary>
    [TestMethod]
    public async Task ReportCompletingAfterMainWindowHiddenDoesNotReopenWindows()
    {
        await OnWindowAsync(async (window, manager, process, clients) =>
        {
            window.Show();
            var client = clients.GetOrAdd(manager.Settings.Instances[0].Id, _ => new FakeClient());
            client.VersionRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Task pending = ClickAsync(window, "Report_Click");
            await client.VersionStarted.Task;
            window.Close();
            client.VersionRelease.TrySetResult(true);
            await pending;
            Assert.IsFalse(window.IsVisible);
            Assert.AreEqual(0, window.OwnedWindows.Count);
            window.Show();
            Assert.IsTrue(((FrameworkElement)window.FindName("EditorPanel")).IsEnabled);
            return;
        });
        return;
    }

    /// <summary>整体读取预算限制多个控制器请求累计等待，超时后可继续操作；Codex，2026-11-12。</summary>
    [TestMethod]
    public async Task ReportDeadlineShowsTimeoutAndClearsBusyState()
    {
        await OnWindowAsync(async (window, manager, process, clients) =>
        {
            var client = clients.GetOrAdd(manager.Settings.Instances[0].Id, _ => new FakeClient());
            client.BlockVersion = true;
            await ClickAsync(window, "Report_Click");
            StringAssert.Contains(Status(window), "超过 5 秒");
            Assert.IsTrue(((FrameworkElement)window.FindName("EditorPanel")).IsEnabled);
            Assert.IsFalse(((Button)window.FindName("CancelButton")).IsEnabled);
            return;
        });
        return;
    }

    /// <summary>取消晚于提交时也必须结束取消中提示，不能留下假忙碌状态；Codex，2026-11-12。</summary>
    [TestMethod]
    public async Task LateCancellationDoesNotLeaveCancellingMessageAfterCompletion()
    {
        await OnWindowAsync(async (window, manager, process, clients) =>
        {
            var released = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Func<IProgress<OperationProgress>?, CancellationToken, Task> action = async (_, _) => { await released.Task; return; };
            MethodInfo run = typeof(MainWindow).GetMethod("RunOperationAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
            Task pending = (Task)run.Invoke(window, [action, true, null])!;
            await ClickAsync(window, "Cancel_Click");
            released.TrySetResult(true);
            await pending;
            Assert.IsFalse(Status(window).Contains("正在取消", StringComparison.Ordinal), Status(window));
            StringAssert.Contains(Status(window), "操作已结束");
            Assert.IsFalse(((Button)window.FindName("CancelButton")).IsEnabled);
            return;
        });
        return;
    }

    /// <summary>退出钩子必须等待操作清理，并防止完成回调重新打开窗口；Codex，2026-11-12。</summary>
    [TestMethod]
    public async Task ShutdownCancellationWaitsForUiOperationCleanup()
    {
        await OnWindowAsync(async (window, manager, process, clients) =>
        {
            window.Show();
            var client = clients.GetOrAdd(manager.Settings.Instances[0].Id, _ => new FakeClient());
            client.BlockVersion = true;
            Task pending = ClickAsync(window, "Report_Click");
            await client.VersionStarted.Task;
            var cancel = typeof(MainWindow).GetMethod("CancelActiveOperationAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
            await (Task)cancel.Invoke(window, null)!;
            await pending;
            Assert.IsFalse((bool)typeof(MainWindow).GetField("_busy", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window)!);
            Assert.AreEqual(0, window.OwnedWindows.Count);
            bool restarted = false;
            Func<IProgress<OperationProgress>?, CancellationToken, Task> next = (_, _) => { restarted = true; return Task.CompletedTask; };
            var run = typeof(MainWindow).GetMethod("RunOperationAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
            await (Task)run.Invoke(window, [next, true, null])!;
            Assert.IsFalse(restarted, "退出期间不应发起连续流程的下一步");
            return;
        });
        return;
    }

    /// <summary>真实核心下核对配置并启动无副作用的隔离命令，检查退出码和错误提示；Codex，2026-11-12。</summary>
    [TestMethod]
    public async Task ReconcileAndLocalLaunchReturnActualResults()
    {
        await OnWindowAsync(async (window, manager, process, clients) =>
        {
            manager.Settings.Instances[0].Kind = "general";
            typeof(MainWindow).GetMethod("ReloadRows", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, [null]);
            await ClickAsync(window, "Apply_Click");
            StringAssert.Contains(Status(window), "Applied");
            await ClickAsync(window, "Reconcile_Click");
            StringAssert.Contains(Status(window), "已核对");
            ((TextBox)window.FindName("ExecutableBox")).Text = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe");
            ((TextBox)window.FindName("ArgumentsBox")).Text = "-NoProfile -NonInteractive -Command \"exit 7\"";
            await ClickAsync(window, "Launch_Click");
            StringAssert.Contains(Status(window), "代码：7");
            Assert.IsTrue(((FrameworkElement)window.FindName("EditorPanel")).IsEnabled);
            ((TextBox)window.FindName("ExecutableBox")).Text = Path.Combine(process.RuntimeRoot, "missing.exe");
            await ClickAsync(window, "Launch_Click");
            StringAssert.Contains(Status(window), "操作失败");
            ((DataGrid)window.FindName("BindingsGrid")).SelectedItem = null;
            await ClickAsync(window, "Launch_Click");
            StringAssert.Contains(Status(window), "代理端口");
            return;
        }, realCore: true);
        return;
    }

    /// <summary>仅向当前隔离 STA 线程的指定原生弹窗发送确认/关闭消息；Codex，2026-11-12。</summary>
    private static async Task InvokeNativeDialogAsync(MainWindow window, string handler, string title, int? command)
    {
        uint thread = GetCurrentThreadId();
        Task closer = Task.Run(async () =>
        {
            for (int attempt = 0; attempt < 100; attempt++)
            {
                nint dialog = 0;
                EnumThreadWindows(thread, (handle, _) =>
                {
                    var text = new StringBuilder(256);
                    GetWindowText(handle, text, text.Capacity);
                    if (text.ToString() == title) { dialog = handle; return false; }
                    return true;
                }, 0);
                if (dialog != 0)
                {
                    PostMessage(dialog, command.HasValue ? 0x111u : 0x10u, command ?? 0, 0);
                    if (!command.HasValue && title == "确认删除")
                    {
                        for (int closeAttempt = 0; closeAttempt < 20 && IsWindow(dialog); closeAttempt++) { await Task.Delay(50); }
                        if (IsWindow(dialog))
                        {
                            PostMessage(dialog, 0x111u, 7, 0);
                            throw new InvalidOperationException("原生弹窗关闭按钮未能关闭窗口：" + title);
                        }
                    }
                    // 系统文件选择器异步初始化，使用取消命令，避免把 Shell 初始化延迟误判为应用错误；Codex，2026-11-12。
                    else if (!command.HasValue) { PostMessage(dialog, 0x111u, 2, 0); }
                    return;
                }
                await Task.Delay(50);
            }
            throw new TimeoutException("未找到隔离测试线程的原生弹窗：" + title);
        });
        await ClickAsync(window, handler);
        await closer;
        return;
    }

    // 原生模态窗口不暴露 WPF 控件，仅按隔离线程和准确标题定位；Codex，2026-11-12。
    private delegate bool EnumWindowCallback(nint window, nint parameter);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] private static extern bool EnumThreadWindows(uint thread, EnumWindowCallback callback, nint parameter);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(nint window, StringBuilder text, int capacity);
    [DllImport("user32.dll")] private static extern bool PostMessage(nint window, uint message, nint wParam, nint lParam);
    [DllImport("user32.dll")] private static extern bool IsWindow(nint window);

    /// <summary>定位真实编辑模板里的控件；Codex，2026-11-12。</summary>
    private static T? FindVisual<T>(DependencyObject parent) where T : DependencyObject
    {
        for (int index = 0; index < System.Windows.Media.VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            DependencyObject child = System.Windows.Media.VisualTreeHelper.GetChild(parent, index);
            if (child is T match) { return match; }
            if (FindVisual<T>(child) is T descendant) { return descendant; }
        }
        return null;
    }

    /// <summary>加载后可批量测速，出口探测保持基础延迟，设置刷新保留结果；Codex，2026-11-12。</summary>
    [TestMethod]
    public async Task UnifiedNodeTableKeepsBasicAndExitResultsSeparate()
    {
        await OnWindowAsync(async (window, manager, process, clients) =>
        {
            await ClickAsync(window, "Probe_Click", new Button { Tag = "basic-all" });
            var grid = (DataGrid)window.FindName("NodesGrid");
            Assert.AreEqual(2, grid.Items.OfType<NodeInfo>().Count(item => item.Delay == 1f && item.NetworkStatus == "可达"), Status(window));
            grid.SelectedItem = grid.Items[0];
            await ClickAsync(window, "Probe_Click", new Button { Tag = "exit-selected" });
            NodeInfo node = grid.Items.OfType<NodeInfo>().First();
            Assert.AreEqual(1f, node.Delay);
            Assert.AreEqual("203.0.113.5", node.ExitIp, Status(window));
            StringAssert.Contains(node.BusinessStatus, "链路/出口");
            await ClickAsync(window, "Save_Click");
            node = grid.Items.OfType<NodeInfo>().First();
            Assert.AreEqual("203.0.113.5", node.ExitIp);
            Assert.AreEqual(1f, node.Delay);
            Assert.IsTrue(grid.Columns[0].Width.IsAbsolute);
            Assert.AreEqual(5, grid.Columns.Count);
            return;
        });
        return;
    }

    /// <summary>原版安全开关可保存往返，锁定按钮使用真实当前端口查询并立即保存；Codex，2026-11-12。</summary>
    [TestMethod]
    public async Task SafetySwitchesAndCurrentExitLockHaveWorkingUiEntries()
    {
        await OnWindowAsync(async (window, manager, process, clients) =>
        {
            ((CheckBox)window.FindName("StrictNoDirectBox")).IsChecked = true;
            ((CheckBox)window.FindName("DisableQuicBox")).IsChecked = false;
            await ClickAsync(window, "Save_Click");
            Assert.IsTrue(manager.Settings.Instances[0].StrictNoDirect);
            Assert.IsFalse(manager.Settings.Instances[0].Launch.DisableQuic);
            Assert.IsTrue(((CheckBox)window.FindName("StrictNoDirectBox")).IsChecked);
            await ClickAsync(window, "Apply_Click");
            await ClickAsync(window, "LockCurrentIp_Click");
            StringAssert.Contains(Status(window), "已锁定");
            Assert.AreEqual("203.0.113.5", manager.Settings.Instances[0].ExpectedExitIp);
            Assert.AreEqual("203.0.113.5", ((TextBox)window.FindName("ExpectedIpBox")).Text);
            manager.Settings.Instances[0].Bindings.Add(new PortBinding { Node = "fixture-a", PreviewPort = 17998 });
            typeof(MainWindow).GetMethod("ReloadRows", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, [null]);
            await ClickAsync(window, "LockCurrentIp_Click");
            StringAssert.Contains(Status(window), "操作失败");
            Assert.AreEqual("203.0.113.5", manager.Settings.Instances[0].ExpectedExitIp, "配置失配时不得清空或覆盖原锁定");
            ((ListBox)window.FindName("InstancesList")).SelectedIndex = 1;
            Assert.IsFalse(((CheckBox)window.FindName("StrictNoDirectBox")).IsEnabled);
            Assert.IsTrue(((CheckBox)window.FindName("StrictNoDirectBox")).IsChecked);
            await ClickAsync(window, "ReuseSubscription_Click");
            Assert.AreEqual(manager.Settings.Instances[0].SubscriptionUrl, ((ComboBox)window.FindName("SubscriptionBox")).Text);
            return;
        });
        return;
    }

    /// <summary>多端口出口不一致时锁定失败，原 IP 不被覆盖；Codex，2026-11-12。</summary>
    [TestMethod]
    public async Task DifferentCurrentExitsDoNotReplaceExistingIpLock()
    {
        int queries = 0;
        await OnWindowAsync(async (window, manager, process, clients) =>
        {
            await ClickAsync(window, "AddBinding_Click");
            ((PortBinding)((DataGrid)window.FindName("BindingsGrid")).SelectedItem).Node = "fixture-a";
            await ClickAsync(window, "Apply_Click");
            manager.Settings.Instances[0].ExpectedExitIp = "203.0.113.77";
            typeof(MainWindow).GetMethod("ReloadRows", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, [null]);
            await ClickAsync(window, "LockCurrentIp_Click");
            StringAssert.Contains(Status(window), "出口不一致");
            Assert.AreEqual("203.0.113.77", manager.Settings.Instances[0].ExpectedExitIp);
            Assert.AreEqual(2, queries);
            return;
        }, exitProbe: (_, _) => Task.FromResult(Interlocked.Increment(ref queries) == 1 ? "203.0.113.1" : "203.0.113.2"));
        return;
    }

    /// <summary>ChatGPT 专用面板替代手填路径，切换普通实例后恢复通用启动；Codex，2026-11-13。</summary>
    [TestMethod]
    public async Task ChatGptHasDedicatedButtonsAndDoesNotRequestLaunchPath()
    {
        await OnWindowAsync(async (window, manager, process, clients) =>
        {
            manager.Settings.Instances.Single(item => item.Kind == "chatgpt").Bindings[0].PreviewPort = 7900;
            var list = (ListBox)window.FindName("InstancesList");
            list.SelectedIndex = manager.Settings.Instances.FindIndex(item => item.Kind == "chatgpt");
            var panel = (StackPanel)window.FindName("ChatGptPanel");
            Assert.AreEqual(Visibility.Visible, panel.Visibility);
            Assert.AreEqual(Visibility.Collapsed, ((Expander)window.FindName("GenericLaunchPanel")).Visibility);
            var buttons = ((WrapPanel)panel.Children[1]).Children.OfType<Button>().ToArray();
            Assert.AreEqual(5, buttons.Length);
            StringAssert.Contains(buttons[^1].Content.ToString()!, "走7900");
            window.Show();
            window.UpdateLayout();
            string screenshot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../.codex/sol-luna-runs/2026-11-13-chatgpt/chatgpt-fixture-ui.png"));
            Directory.CreateDirectory(Path.GetDirectoryName(screenshot)!);
            var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap((int)window.ActualWidth, (int)window.ActualHeight, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
            bitmap.Render(window);
            var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
            encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
            using (var output = File.Create(screenshot)) { encoder.Save(output); }
            await InvokeNativeDialogAsync(window, "ChatGptSystemProxy_Click", "切回系统代理", 7);
            StringAssert.Contains(Status(window), "已取消切回");
            Assert.IsFalse(((Button)window.FindName("CancelButton")).IsEnabled);
            manager.Settings.Instances.Single(item => item.Kind == "chatgpt").Bindings[0].PreviewPort = 17990;
            typeof(MainWindow).GetMethod("ReloadRows", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, ["chatgpt"]);
            await ClickAsync(window, "ChatGptStart_Click");
            StringAssert.Contains(Status(window), "需要代理端口 7900");
            list.SelectedIndex = 0;
            Assert.AreEqual(Visibility.Collapsed, panel.Visibility);
            Assert.AreEqual(Visibility.Visible, ((Expander)window.FindName("GenericLaunchPanel")).Visibility);
            return;
        });
        return;
    }

    /// <summary>在独立 STA 消息循环内执行完整事件，并保证销毁测试窗口；Codex，2026-11-12。</summary>
    private static async Task OnWindowAsync(Func<MainWindow, ManagerCoordinator, FakeProcesses, ConcurrentDictionary<string, FakeClient>, Task> action, bool realCore = false, Func<int, CancellationToken, Task<string>>? exitProbe = null)
    {
        var result = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
            dispatcher.InvokeAsync(async () =>
            {
                string root = Path.Combine(Path.GetTempPath(), "proxy-v2-workflow-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(root);
                MainWindow? window = null;
                try
                {
                    using var http = new HttpClient(new DownloadHandler());
                    using var cache = new SubscriptionCache(Path.Combine(root, "runtime", "v2"), http);
                    var process = new FakeProcesses(root);
                    var clients = new ConcurrentDictionary<string, FakeClient>();
                    if (realCore)
                    {
                        string binary = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../mihomo.exe"));
                        File.Copy(binary, Path.Combine(root, "mihomo.exe"));
                    }
                    using var manager = realCore ? new ManagerCoordinator(root, subscriptionCache: cache) : new ManagerCoordinator(root, subscriptionCache: cache, processManager: process,
                        clientFactory: (id, _, _) => clients.GetOrAdd(id, _ => new FakeClient()), exitIpProbe: exitProbe ?? ((_, _) => Task.FromResult("203.0.113.5")));
                    await manager.InitializeAsync();
                    manager.Settings.Instances[0].SubscriptionUrl = "https://example.invalid/sub";
                    manager.Settings.Instances[0].Bindings[0].Node = "fixture-a";
                    manager.Settings.Instances[0].CachedNodes = [new("fixture-a", "Socks5"), new("fixture-b", "Socks5")];
                    window = new MainWindow(manager, root, false);
                    try { await action(window, manager, process, clients); }
                    finally
                    {
                        if (realCore)
                        {
                            foreach (InstanceProfile profile in manager.Settings.Instances) { await manager.StopInstanceAsync(profile.Id); }
                        }
                    }
                    result.TrySetResult(true);
                }
                catch (Exception failure) { result.TrySetException(failure); }
                finally
                {
                    window?.AllowAppClose(); window?.Close();
                    if (!Path.GetFullPath(root).StartsWith(Path.Combine(Path.GetTempPath(), "proxy-v2-workflow-"), StringComparison.OrdinalIgnoreCase)) { throw new InvalidOperationException("测试目录越界"); }
                    for (int attempt = 0; ; attempt++)
                    {
                        try { Directory.Delete(root, true); break; }
                        catch (Exception failure) when (attempt < 10 && failure is IOException or UnauthorizedAccessException) { await Task.Delay(100); }
                    }
                    dispatcher.BeginInvokeShutdown(DispatcherPriority.Background);
                }
            });
            Dispatcher.Run();
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        await result.Task.WaitAsync(TimeSpan.FromSeconds(30));
        thread.Join(3000);
        return;
    }

    /// <summary>调用实际按钮事件并等待它的异步操作，而非仅检查按钮存在；Codex，2026-11-12。</summary>
    private static async Task ClickAsync(MainWindow window, string handler, object? sender = null)
    {
        // 通过真实新建弹窗填写临时空闲端口，适配现行手输流程；Codex，2026-11-14。
        DispatcherTimer? setupTimer = null;
        if (handler is "AddInstance_Click" or "AddBinding_Click")
        {
            setupTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(30) };
            setupTimer.Tick += (_, _) =>
            {
                Window? dialog = window.OwnedWindows.Cast<Window>().FirstOrDefault(item => item.GetType().Name == "InstanceSetupDialog");
                if (dialog is null) { return; }
                setupTimer.Stop();
                var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
                listener.Start();
                int port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
                listener.Stop();
                ((TextBox)dialog.FindName("PortBox")).Text = port.ToString(System.Globalization.CultureInfo.InvariantCulture);
                ((Button)dialog.FindName("ConfirmButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                return;
            };
            setupTimer.Start();
        }
        MethodInfo method = typeof(MainWindow).GetMethod(handler, BindingFlags.NonPublic | BindingFlags.Instance) ?? throw new MissingMethodException(handler);
        SynchronizationContext previous = SynchronizationContext.Current ?? throw new InvalidOperationException("测试缺少 WPF 消息上下文");
        var tracking = new EventContext(previous);
        SynchronizationContext.SetSynchronizationContext(tracking);
        try { method.Invoke(window, [sender ?? window, new RoutedEventArgs()]); }
        finally { setupTimer?.Stop(); SynchronizationContext.SetSynchronizationContext(previous); }
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        if (tracking.Started) { await tracking.Completed.Task.WaitAsync(timeout.Token); }
        await Dispatcher.Yield(DispatcherPriority.Background);
        return;
    }

    /// <summary>等待 async-void 事件真实完成，避免把保存与应用之间的空隙误当作结束；Codex，2026-11-12。</summary>
    private sealed class EventContext(SynchronizationContext inner) : SynchronizationContext
    {
        private int pending;
        public bool Started;
        public TaskCompletionSource<bool> Completed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override void OperationStarted() { Started = true; Interlocked.Increment(ref pending); return; }
        public override void OperationCompleted() { if (Interlocked.Decrement(ref pending) == 0) { Completed.TrySetResult(true); } return; }
        public override void Post(SendOrPostCallback callback, object? state) { inner.Post(callback, state); return; }
        public override void Send(SendOrPostCallback callback, object? state) { inner.Send(callback, state); return; }
        public override SynchronizationContext CreateCopy() { return this; }
    }

    private static string Status(MainWindow window) { return ((TextBlock)window.FindName("SubscriptionStatusText")).Text + " | " + ((TextBlock)window.FindName("StatusText")).Text; }

    /// <summary>用本地订阅内容替代真实网络下载；Codex，2026-11-12。</summary>
    private sealed class DownloadHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent("proxies: [{name: fixture-a, type: socks5, server: 127.0.0.1, port: 1080}, {name: fixture-b, type: socks5, server: 127.0.0.1, port: 1080}]") });
        }
    }

    /// <summary>仅用于 UI 状态测试的进程边界替身；真实核心另有闭环场景；Codex，2026-11-12。</summary>
    private sealed class FakeProcesses(string root) : ICoreProcessManager
    {
        public string RuntimeRoot => Path.Combine(root, "runtime", "v2");
        public string GetInstanceDirectory(string id) { return Path.Combine(RuntimeRoot, "instances", id); }
        public Task EnsureRunningAsync(InstanceProfile instance, string path, CancellationToken token) { return Task.CompletedTask; }
        public Task StopAsync(string id, CancellationToken token) { return Task.CompletedTask; }
        public Task ReconcileAsync(InstanceProfile instance, string path, CancellationToken token) { return Task.CompletedTask; }
        public Task StartIsolatedAsync(string id, string dir, string path, IReadOnlyCollection<int> ports, CancellationToken token) { return Task.CompletedTask; }
        public Task StopIsolatedAsync(string id, CancellationToken token) { return Task.CompletedTask; }
    }

    /// <summary>保存选择状态与探测结果，保证事件检查跨越控制器边界；Codex，2026-11-12。</summary>
    private sealed class FakeClient : IMihomoClient
    {
        private readonly Dictionary<string, string> selections = [];
        // 可取消的慢控制器，用于实际按钮的取消回归；Codex，2026-11-12。
        public bool BlockVersion;
        public TaskCompletionSource<bool> VersionStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool>? VersionRelease;
        public Task ApplyConfigAsync(string path, CancellationToken token, TimeSpan? budget = null) { return Task.CompletedTask; }
        public Task<string?> GetSelectionAsync(string group, CancellationToken token) { return Task.FromResult<string?>(selections.GetValueOrDefault(group, "fixture-a")); }
        public Task SetSelectionAsync(string group, string node, CancellationToken token) { selections[group] = node; return Task.CompletedTask; }
        public Task<IReadOnlyList<MihomoConnection>> GetConnectionsAsync(CancellationToken token) { return Task.FromResult<IReadOnlyList<MihomoConnection>>([]); }
        public Task CloseConnectionAsync(string id, CancellationToken token) { return Task.CompletedTask; }
        public Task<IReadOnlyList<NodeInfo>> GetNodesAsync(CancellationToken token) { return Task.FromResult<IReadOnlyList<NodeInfo>>([new("fixture-a", "Socks5"), new("fixture-b", "Socks5")]); }
        public Task<IReadOnlyList<NodeInfo>> GetProviderNodesAsync(string provider, CancellationToken token) { return GetNodesAsync(token); }
        public Task<MihomoDelayResult> ProbeNodeAsync(string node, string url, CancellationToken token) { return Task.FromResult(new MihomoDelayResult("reachable", "本地模拟端点", 1)); }
        public async Task<string> GetVersionAsync(CancellationToken token)
        {
            VersionStarted.TrySetResult(true);
            if (VersionRelease is not null) { await VersionRelease.Task.WaitAsync(token); }
            if (BlockVersion) { await Task.Delay(Timeout.Infinite, token); }
            return "v1.19.30";
        }
        public void Dispose() { return; }
    }
}
