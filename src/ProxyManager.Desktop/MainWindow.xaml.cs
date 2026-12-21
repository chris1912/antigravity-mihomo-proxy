using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.NetworkInformation;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using ProxyManager.Core;
using ProxyManager.V2.Ipc;
using Application = System.Windows.Application;
using Brushes = System.Windows.Media.Brushes;
using Button = System.Windows.Controls.Button;
using MessageBox = System.Windows.MessageBox;
using OpenFileDialog = Microsoft.Win32.OpenFileDialog;
using TextBox = System.Windows.Controls.TextBox;

namespace ProxyManager.Desktop;

/// <summary>实例编辑器与异步操作工作台；Codex，2026-11-12。</summary>
public partial class MainWindow : Window
{
    private readonly ManagerCoordinator? _manager;
    private readonly bool _smokeTest;
    private readonly string _projectRoot;
    private readonly ObservableCollection<InstanceRow> _rows = [];
    private readonly DispatcherTimer? _smokeTimer;
    private readonly Stopwatch _initializationTimer;
    private InstanceProfile? _draft;
    private CancellationTokenSource? _activeOperation;
    private long _viewVersion;
    private bool _allowClose;
    private bool _busy;
    // 当前实例进程状态只采样一次供节点表复用，停止后不能沿用配置文件当作监听状态；Codex，2026-11-14。
    private readonly Dictionary<string, bool> _runningInstances = [];
    private DispatcherTimer? _runtimeStatusTimer;
    // ChatGPT 专用入口共用自动发现、连接报告和围栏服务；Codex，2026-11-13。
    private readonly ChatGptDesktopService _chatGptDesktop = new();
    // 已应用配置版本不可变，缓存实际监听器端口以识别待应用的端口修改；Codex，2026-11-12。
    private readonly Dictionary<string, Dictionary<string, int>> _appliedPortMaps = [];
    // 按实例与节点名保存窗口内探测展示，跨设置克隆回填且避免不同实例串线；Codex，2026-11-12。
    private readonly Dictionary<(string InstanceId, string NodeName), NodeInfo> _nodeDisplayStates = [];
    // 端口下拉框与折叠详情表共享选择；Codex，2026-11-12。
    private bool _syncingBindingSelection;
    // 等待取消后的清理完成，避免托盘退出中途丢弃后台变更；Codex，2026-11-12。
    private TaskCompletionSource<bool>? _operationCompletion;
    // 刷新实例列表时合并选择事件，保留同一实例的编辑上下文；Codex，2026-11-12。
    private bool _reloadingRows;
    // 退出开始后阻止“保存后应用”等连续流程再发起下一步；Codex，2026-11-12。
    private bool _closingForExit;
    // 标记取消提示，完成结果已经更新时不再覆盖；Codex，2026-11-12。
    private long _cancelFeedbackVersion;
    // 连接报告为非模态快照，可重复刷新而不阻塞主窗口；Codex，2026-11-12。
    private Window? _reportWindow;
    private TextBox? _reportText;
    // 区分完成结果与异步进度，防止旧提示看起来仍在执行；Codex，2026-11-12。
    private long _feedbackVersion;
    // 区分异步状态检查，避免切换实例后的旧结果覆盖当前界面；Codex，2026-12-06。
    private long _subscriptionSyncVersion;

    /// <summary>创建实例窗口；smoke 模式只装载内存合成数据；Codex，2026-11-12。</summary>
    public MainWindow(ManagerCoordinator? manager, string projectRoot, bool smokeTest)
    {
        _initializationTimer = Stopwatch.StartNew();
        InitializeComponent();
        _manager = manager;
        _smokeTest = smokeTest;
        _projectRoot = Path.GetFullPath(projectRoot);
        SubscriptionPoolGrid.ItemsSource = _poolEntries;
        SubscriptionBox.ItemsSource = _subscriptionChoices;
        InstancesList.ItemsSource = _rows;
        if (smokeTest)
        {
            var sample = new InstanceProfile { Id = "smoke-instance", Name = "演示实例", ControllerPort = 29090 };
            sample.Bindings.Add(new PortBinding { OriginalPort = 7890, PreviewPort = 17880, Node = "演示节点" });
            for (var index = 0; index < 1000; index++)
            {
                sample.CachedNodes.Add(new NodeInfo($"合成节点 {index + 1:D4}", "demo", (float)(index % 300), "仅界面演示"));
            }

            _rows.Add(Row(sample));
            LoadDraft(sample);
            InstancesList.SelectedIndex = 0;
            StatusText.Text = "Smoke test：合成数据，无磁盘配置或网络访问";
            _smokeTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            _smokeTimer.Tick += (_, _) =>
            {
                _smokeTimer.Stop();
                AllowAppClose();
                Close();
            };
        }
        else
        {
            ReloadRows(null);
            _runtimeStatusTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            _runtimeStatusTimer.Tick += (_, _) =>
            {
                if (_busy || _draft is null || !IsVisible) { return; }
                bool before = _runningInstances.GetValueOrDefault(_draft.Id);
                SampleInstanceRuntime(_draft.Id);
                if (before != _runningInstances.GetValueOrDefault(_draft.Id)) { RefreshNodeBindingStatuses(); UpdateBindingSummary(); _ = RefreshSubscriptionSyncStatusAsync(_draft.Id); }
            };
            _runtimeStatusTimer.Start();
            Closed += (_, _) => _runtimeStatusTimer.Stop();
        }

        SetBusy(false);
        Loaded += Window_Loaded;
        if (_smokeTest)
        {
            Closed += (_, _) => Application.Current.Shutdown(0);
        }
    }

    /// <summary>为无配置界面冒烟入口安排自动关闭；Codex，2026-11-12。</summary>
    public void CloseAfterSmokeTest()
    {
        _smokeTimer?.Start();
        return;
    }

    /// <summary>渲染 QA 截图并写入不含真实设置的 smoke 指标；Codex，2026-11-12。</summary>
    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        if (!_smokeTest)
        {
            await LoadSubscriptionPoolAsync();
            await DiscoverApplicationsAsync();
            return;
        }

        var pngPath = Path.Combine(_projectRoot, "runtime", "v2", "qa-smoke.png");
        var jsonPath = Path.Combine(_projectRoot, "runtime", "v2", "qa-smoke.json");
        float firstRenderMs = 0;
        try
        {
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Render);
            firstRenderMs = (float)_initializationTimer.Elapsed.TotalMilliseconds;
            var width = Math.Max(1, (int)ActualWidth);
            var height = Math.Max(1, (int)ActualHeight);
            var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(this);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            Directory.CreateDirectory(Path.GetDirectoryName(pngPath)!);
            await using (var file = File.Create(pngPath))
            {
                encoder.Save(file);
            }

            var metrics = new { passed = true, uiInitialized = IsLoaded, instanceCount = _rows.Count, nodeCount = 1000,
                measurementStage = "constructor-start-to-first-render-priority", elapsedMs = firstRenderMs, screenshot = pngPath };
            await File.WriteAllTextAsync(jsonPath, JsonSerializer.Serialize(metrics, JsonDefaults.Options), new UTF8Encoding(false));
            Console.WriteLine(JsonSerializer.Serialize(metrics, JsonDefaults.Options));
            System.Diagnostics.Trace.WriteLine(JsonSerializer.Serialize(metrics, JsonDefaults.Options));
        }
        catch (Exception ex)
        {
            var metrics = new { passed = false, uiInitialized = IsLoaded, instanceCount = _rows.Count, nodeCount = 1000,
                measurementStage = "constructor-start-to-first-render-priority", elapsedMs = (float)_initializationTimer.Elapsed.TotalMilliseconds, error = SafeMessage(ex.Message) };
            Directory.CreateDirectory(Path.GetDirectoryName(jsonPath)!);
            await File.WriteAllTextAsync(jsonPath, JsonSerializer.Serialize(metrics, JsonDefaults.Options), new UTF8Encoding(false));
            Console.WriteLine(JsonSerializer.Serialize(metrics, JsonDefaults.Options));
            System.Diagnostics.Trace.WriteLine(JsonSerializer.Serialize(metrics, JsonDefaults.Options));
        }

        return;
    }

    public void AllowAppClose()
    {
        _allowClose = true;
        return;
    }

    /// <summary>退出前取消并等待当前操作释放锁和恢复资源，不停止业务核心；Codex，2026-11-12。</summary>
    internal Task CancelActiveOperationAsync()
    {
        _closingForExit = true;
        _viewVersion++;
        SetBusy(_busy);
        _activeOperation?.Cancel();
        return _operationCompletion?.Task ?? Task.CompletedTask;
    }

    private void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_allowClose || _smokeTest)
        {
            return;
        }

        e.Cancel = true;
        _reportWindow?.Close();
        Hide();
        return;
    }

    /// <summary>为新选中的实例创建独立草稿并更新视图版本；Codex，2026-11-12。</summary>
    private void InstancesList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_reloadingRows) { return; }
        ShowInstanceEditor();
        _viewVersion++;
        if (InstancesList.SelectedItem is not InstanceRow row || _manager is null)
        {
            if (_smokeTest && _rows.Count > 0 && _draft is null)
            {
                LoadDraft(new InstanceProfile
                {
                    Id = "smoke-instance", Name = "演示实例", ControllerPort = 29090,
                    Bindings = [new PortBinding { OriginalPort = 7890, PreviewPort = 17880, Node = "演示节点" }],
                    CachedNodes = Enumerable.Range(0, 1000)
                        .Select(index => new NodeInfo($"合成节点 {index + 1:D4}", "demo", (float)(index % 300), "仅界面演示")).ToList()
                });
            }
            else if (!_smokeTest)
            {
                _draft = null;
                NameBox.Clear();
                ControllerPortBox.Clear();
                SubscriptionBox.Text = "";
                ExpectedIpBox.Clear();
                ExecutableBox.Clear();
                ArgumentsBox.Clear();
                BindingSelector.ItemsSource = null;
                BindingSelector.SelectedItem = null;
                BindingsGrid.ItemsSource = null;
                BindingsGrid.SelectedItem = null;
                NodesGrid.ItemsSource = null;
                SelectedBindingSummary.Text = "请选择代理端口。";
                _subscriptionSyncVersion++;
                SubscriptionSyncText.Text = "订阅状态未核实";
                SetBusy(_busy);
                SetFeedback("尚未选择实例，请点击“＋ 新建”创建实例。");
            }

            return;
        }

        var profile = _manager.Settings.Instances.FirstOrDefault(item => item.Id == row.Id);
        if (profile is not null)
        {
            LoadDraft(JsonDefaults.Clone(profile));
            SetBusy(_busy);
        }

        return;
    }

    /// <summary>同步最新运行字段，同时保留用户选中的端口、节点及启动参数；Codex，2026-11-12。</summary>
    private void LoadDraft(InstanceProfile profile)
    {
        RememberNodeDisplay(_draft);
        string? bindingId = SelectedBinding?.Id;
        string[] selectedNodes = _draft?.Id == profile.Id
            ? NodesGrid.SelectedItems.OfType<NodeInfo>().Select(item => item.Name).ToArray()
            : [];
        string arguments = _draft?.Id == profile.Id ? ArgumentsBox.Text : "";
        _draft = profile;
        SampleInstanceRuntime(profile.Id);
        RestoreAndDecorateNodeRows(profile);
        NameBox.Text = profile.Name;
        ControllerPortBox.Text = profile.ControllerPort.ToString(CultureInfo.InvariantCulture);
        SubscriptionBox.Text = profile.SubscriptionUrl;
        ExpectedIpBox.Text = profile.ExpectedExitIp;
        StrictNoDirectBox.IsChecked = profile.StrictNoDirect;
        StrictNoDirectBox.IsEnabled = profile.Kind != "chatgpt";
        DisableQuicBox.IsChecked = profile.Launch.DisableQuic;
        ExecutableBox.Text = profile.Launch.ExecutablePath;
        ArgumentsBox.Text = arguments;
        _syncingBindingSelection = true;
        try
        {
            BindingSelector.ItemsSource = profile.Bindings;
            BindingsGrid.ItemsSource = profile.Bindings;
            PortBinding? selectedBinding = profile.Bindings.FirstOrDefault(item => item.Id == bindingId) ?? profile.Bindings.FirstOrDefault();
            BindingSelector.SelectedItem = selectedBinding;
            BindingsGrid.SelectedItem = selectedBinding;
        }
        finally
        {
            _syncingBindingSelection = false;
        }

        NodesGrid.ItemsSource = profile.CachedNodes;
        foreach (string nodeName in selectedNodes)
        {
            NodeInfo? selectedNode = profile.CachedNodes.FirstOrDefault(item => item.Name == nodeName);
            if (selectedNode is not null) { NodesGrid.SelectedItems.Add(selectedNode); }
        }

        UpdateBindingSummary();
        SetBusinessProbeLabels(profile.Kind);
        ChatGptPanel.Visibility = profile.Kind == "chatgpt" ? Visibility.Visible : Visibility.Collapsed;
        GenericLaunchPanel.Visibility = profile.Kind == "chatgpt" ? Visibility.Collapsed : Visibility.Visible;
        _ = RefreshSubscriptionSyncStatusAsync(profile.Id);
        return;
    }

    /// <summary>跨设置克隆保留探测结果，并重算节点与端口的展示状态；Codex，2026-11-12。</summary>
    private void RestoreAndDecorateNodeRows(InstanceProfile profile)
    {
        for (int index = 0; index < profile.CachedNodes.Count; index++)
        {
            NodeInfo node = profile.CachedNodes[index];
            if (_nodeDisplayStates.TryGetValue((profile.Id, node.Name), out NodeInfo? display))
            {
                node = node with
                {
                    Delay = display.Delay,
                    Status = display.Status,
                    NetworkStatus = display.NetworkStatus,
                    BusinessStatus = display.BusinessStatus,
                    ExitIp = display.ExitIp,
                    Region = display.Region,
                    ProbeDetail = display.ProbeDetail
                };
            }

            node = node with { BindingStatus = GetBindingStatus(profile, node.Name) };
            profile.CachedNodes[index] = node;
            _nodeDisplayStates[(profile.Id, node.Name)] = node;
        }

        return;
    }

    /// <summary>记录当前草稿节点的探测展示，避免切换实例后状态串线；Codex，2026-11-12。</summary>
    private void RememberNodeDisplay(InstanceProfile? profile)
    {
        if (profile is null) { return; }
        foreach (NodeInfo node in profile.CachedNodes)
        {
            _nodeDisplayStates[(profile.Id, node.Name)] = node;
        }

        return;
    }

    /// <summary>统一刷新实例列表并处理无实例的编辑状态；Codex，2026-11-12。</summary>
    private void ReloadRows(string? selectId)
    {
        _reloadingRows = true;
        _rows.Clear();
        foreach (var profile in _manager?.Settings.Instances ?? [])
        {
            _rows.Add(Row(profile));
        }

        var selected = _rows.FirstOrDefault(row => row.Id == selectId);
        InstancesList.SelectedItem = selected ?? _rows.FirstOrDefault();
        _reloadingRows = false;
        InstancesList_SelectionChanged(InstancesList, new SelectionChangedEventArgs(System.Windows.Controls.Primitives.Selector.SelectionChangedEvent, Array.Empty<object>(), Array.Empty<object>()));
        return;
    }

    private static InstanceRow Row(InstanceProfile profile)
    {
        string kind = profile.Kind == "chatgpt" ? "ChatGPT 模组" : profile.Kind == "antigravity" ? "Antigravity App 模组" : "普通模组";
        return new InstanceRow(profile.Id, profile.Name, $"{kind} · {profile.Bindings.Count} 个端口");
    }

    // 两个端口选择控件兼容旧详情表与主界面的快捷选择；Codex，2026-11-12。
    private PortBinding? SelectedBinding => BindingSelector.SelectedItem as PortBinding ?? BindingsGrid.SelectedItem as PortBinding;

    /// <summary>同步代理端口下拉框与折叠详情表的选择；Codex，2026-11-12。</summary>
    private void SetSelectedBinding(PortBinding? binding)
    {
        _syncingBindingSelection = true;
        try
        {
            BindingSelector.SelectedItem = binding;
            BindingsGrid.SelectedItem = binding;
        }
        finally
        {
            _syncingBindingSelection = false;
        }

        UpdateBindingSummary();
        return;
    }

    /// <summary>从主下拉框切换当前代理端口；Codex，2026-11-12。</summary>
    private void BindingSelector_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_syncingBindingSelection) { SetSelectedBinding(BindingSelector.SelectedItem as PortBinding); }
        return;
    }

    /// <summary>同步兼容端口详情表的选择到主操作区；Codex，2026-11-12。</summary>
    private void BindingGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_syncingBindingSelection) { SetSelectedBinding(BindingsGrid.SelectedItem as PortBinding); }
        return;
    }

    /// <summary>更新当前代理端口、节点与草稿/已生效状态提示；Codex，2026-11-12。</summary>
    private void UpdateBindingSummary()
    {
        PortBinding? binding = SelectedBinding;
        ChatGptStartButton.Content = binding is null ? "保存并启动 ChatGPT" : $"保存并启动 ChatGPT（走{binding.PreviewPort}）";
        IdlePortsText.Text = _draft is null ? "" : ManagerCoordinator.IdleSummary(_draft);
        AssignIdleButton.IsEnabled = _draft?.Bindings.Any(item => !item.IsAssigned && item.Chain is not { Enabled: true }) == true;
        LocalLaunchButton.IsEnabled = ChatGptStartButton.IsEnabled = DesktopShortcutButton.IsEnabled = binding?.IsAssigned == true;
        LocalLaunchButton.Content = _draft?.Kind == "antigravity" ? $"启动 Antigravity App · {binding?.PreviewPort}" : $"本地启动 · {binding?.PreviewPort}";
        DesktopShortcutButton.Visibility = _draft?.Kind == "antigravity" ? Visibility.Visible : Visibility.Collapsed;
        AntigravityShortcutPanel.Visibility = DesktopShortcutButton.Visibility;
        if (binding is null)
        {
            SelectedBindingSummary.Text = "请选择代理端口。";
            SelectedBindingSummary.ToolTip = "代理端口是本实例实际监听端口；迁移源端口只在端口详情中核对。";
            return;
        }

        string state = _draft is not null && !_runningInstances.GetValueOrDefault(_draft.Id) ? "已停止 · 草稿" : IsBindingApplied(binding) ? "监听中 · 配置已应用" : "草稿 / 待应用";
        string node = DraftSelection(binding);
        if (binding.Chain is { Enabled: true } chain)
        {
            string front = chain.FrontMode == "local_port" ? $"{chain.FrontLocalProtocol} 本地:{chain.FrontLocalPort}" : chain.FrontNode;
            string landing = chain.LandingMode == "subscription" ? chain.LandingNode : string.IsNullOrEmpty(chain.LandingNode) ? "自定义落地" : chain.LandingNode;
            node = front + " → " + landing;
        }
        if (!binding.IsAssigned)
        {
            bool previousListener = _draft is not null && _runningInstances.GetValueOrDefault(_draft.Id) && AppliedPortMatches(_draft, binding);
            state = previousListener ? "未指派 · 旧配置仍在运行" : "闲置 · 未指派";
        }
        SelectedBindingSummary.Text = string.IsNullOrWhiteSpace(node) ? state : $"{state} · {node}";
        SelectedBindingSummary.ToolTip = $"代理端口 {binding.PreviewPort}，{state}。{node}";
        return;
    }

    /// <summary>判断当前草稿端口是否与已应用配置相同；Codex，2026-11-12。</summary>
    private bool IsBindingApplied(PortBinding binding)
    {
        InstanceProfile? saved = _manager?.Settings.Instances.FirstOrDefault(item => item.Id == _draft?.Id);
        PortBinding? savedBinding = saved?.Bindings.FirstOrDefault(item => item.Id == binding.Id);
        return binding.IsAssigned && saved is not null && _runningInstances.GetValueOrDefault(saved.Id) && !string.IsNullOrWhiteSpace(saved.AppliedConfigPath) && !saved.NeedsReconcile
            && AppliedPortMatches(saved, binding)
            && savedBinding is not null && SameBindingExceptSelection(savedBinding, binding)
            && string.Equals(DraftSelection(savedBinding), DraftSelection(binding), StringComparison.Ordinal);
    }

    /// <summary>端口设置修改后只有实际生成配置也匹配才显示已生效；Codex，2026-11-12。</summary>
    private bool AppliedPortMatches(InstanceProfile profile, PortBinding binding)
    {
        string path = profile.AppliedConfigPath;
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) { return false; }
        if (!_appliedPortMaps.TryGetValue(path, out Dictionary<string, int>? ports))
        {
            ports = [];
            try
            {
                var yaml = new YamlDotNet.RepresentationModel.YamlStream();
                using var reader = new StreamReader(path, Encoding.UTF8);
                yaml.Load(reader);
                if (yaml.Documents[0].RootNode is YamlDotNet.RepresentationModel.YamlMappingNode root && root.Children.TryGetValue(new YamlDotNet.RepresentationModel.YamlScalarNode("listeners"), out var listeners) && listeners is YamlDotNet.RepresentationModel.YamlSequenceNode sequence)
                {
                    foreach (var item in sequence.Children.OfType<YamlDotNet.RepresentationModel.YamlMappingNode>())
                    {
                        if (item.Children.TryGetValue(new YamlDotNet.RepresentationModel.YamlScalarNode("name"), out var name) && item.Children.TryGetValue(new YamlDotNet.RepresentationModel.YamlScalarNode("port"), out var port) && int.TryParse(port.ToString(), out int value)) { ports[name.ToString()] = value; }
                    }
                }
            }
            catch (Exception failure) when (failure is IOException or YamlDotNet.Core.YamlException or InvalidOperationException) { return false; }
            _appliedPortMaps[path] = ports;
        }
        return ports.TryGetValue(binding.InboundName, out int actual) && actual == binding.PreviewPort;
    }

    /// <summary>比较端口结构时忽略单跳与链路的节点选择；Codex，2026-11-12。</summary>
    private static bool SameBindingExceptSelection(PortBinding left, PortBinding right)
    {
        PortBinding leftCopy = JsonDefaults.Clone(left);
        PortBinding rightCopy = JsonDefaults.Clone(right);
        leftCopy.Node = "";
        rightCopy.Node = "";
        if (leftCopy.Chain is { } leftChain) { leftChain.FrontNode = ""; leftChain.LandingNode = ""; }
        if (rightCopy.Chain is { } rightChain) { rightChain.FrontNode = ""; rightChain.LandingNode = ""; }
        return JsonSerializer.Serialize(leftCopy, JsonDefaults.Options) == JsonSerializer.Serialize(rightCopy, JsonDefaults.Options);
    }

    /// <summary>按实例类型设置业务探测按钮与结果列标题；Codex，2026-11-12。</summary>
    private void SetBusinessProbeLabels(string kind)
    {
        string service = kind == "chatgpt" ? "ChatGPT" : "Gemini";
        BusinessProbeButton.Content = $"测 {service}（选中）";
        BusinessProbeAllButton.Content = $"测 {service}（全部）";
        NodesGrid.Columns[^1].Header = $"{service} 状态 / 出口 IP / 地区";
        BusinessProbeButton.ToolTip = $"通过隔离端口检查 {service} 服务端点；端点可达但要求认证时会标明待认证，不表示完整登录业务已验证。";
        BusinessProbeAllButton.ToolTip = $"顺序检查所有节点的 {service} 服务端点和出口；可取消，认证要求会单独标明。";
        return;
    }

    /// <summary>根据绑定状态为主表行应用浅色标记；Codex，2026-11-12。</summary>
    private void NodesGrid_LoadingRow(object sender, DataGridRowEventArgs e)
    {
        if (e.Row.Item is not NodeInfo node) { return; }
        e.Row.Background = node.BindingStatus.Contains("已绑定", StringComparison.Ordinal) ? Brushes.Honeydew
            : node.BindingStatus.Contains("草稿", StringComparison.Ordinal) ? Brushes.LemonChiffon : Brushes.White;
        return;
    }

    /// <summary>为节点列生成当前有效绑定与草稿端口状态；Codex，2026-11-12。</summary>
    private string GetBindingStatus(InstanceProfile profile, string nodeName)
    {
        List<string> labels = [];
        InstanceProfile? saved = _manager?.Settings.Instances.FirstOrDefault(item => item.Id == profile.Id);
        bool hasAppliedConfig = saved is not null && _runningInstances.GetValueOrDefault(profile.Id) && !string.IsNullOrWhiteSpace(saved.AppliedConfigPath) && !saved.NeedsReconcile;
        if (hasAppliedConfig)
        {
            foreach (PortBinding savedBinding in saved!.Bindings)
            {
                if (!savedBinding.IsAssigned || !AppliedPortMatches(saved, savedBinding)) { continue; }
                foreach (string role in BindingRoles(savedBinding, nodeName))
                {
                    labels.Add($"已绑定 {savedBinding.PreviewPort} · {role}");
                }
            }
        }

        foreach (PortBinding draftBinding in profile.Bindings)
        {
            PortBinding? savedBinding = saved?.Bindings.FirstOrDefault(item => item.Id == draftBinding.Id);
            bool appliedBinding = hasAppliedConfig && savedBinding?.IsAssigned == true && AppliedPortMatches(saved!, draftBinding) && SameBindingExceptSelection(savedBinding, draftBinding);
            foreach (string role in BindingRoles(draftBinding, nodeName))
            {
                bool alreadyApplied = appliedBinding && BindingRoles(savedBinding!, nodeName).Contains(role, StringComparer.Ordinal);
                if (!alreadyApplied) { labels.Add($"草稿 {draftBinding.PreviewPort} · {role}"); }
            }
        }

        return labels.Count == 0 ? "未绑定" : string.Join("；", labels.Distinct(StringComparer.Ordinal));
    }

    /// <summary>列出节点对应的单跳、前置或订阅落地角色；Codex，2026-11-12。</summary>
    private static IEnumerable<string> BindingRoles(PortBinding binding, string nodeName)
    {
        if (binding.Chain is not { Enabled: true } chain)
        {
            if (string.Equals(binding.Node, nodeName, StringComparison.Ordinal)) { return ["出口"]; }
            return [];
        }

        List<string> roles = [];
        if (chain.FrontMode == "subscription" && string.Equals(chain.FrontNode, nodeName, StringComparison.Ordinal)) { roles.Add("前置"); }
        string landing = "[" + ConfigGenerator.LandingProvider(binding) + "] " + chain.LandingNode;
        if (chain.LandingMode == "subscription" && string.Equals(landing, nodeName, StringComparison.Ordinal)) { roles.Add("落地"); }
        return roles;
    }

    /// <summary>刷新主表的端口绑定标签与行颜色；Codex，2026-11-12。</summary>
    private void RefreshNodeBindingStatuses()
    {
        if (_draft is null) { return; }
        for (int index = 0; index < _draft.CachedNodes.Count; index++)
        {
            NodeInfo node = _draft.CachedNodes[index];
            NodeInfo updated = node with { BindingStatus = GetBindingStatus(_draft, node.Name) };
            _draft.CachedNodes[index] = updated;
            _nodeDisplayStates[(_draft.Id, updated.Name)] = updated;
        }

        NodesGrid.Items.Refresh();
        return;
    }

    /// <summary>避开已配置端口和当前 TCP/UDP 监听端口；Codex，2026-11-12。</summary>
    private static int FirstFreePort(IEnumerable<int> usedPorts, int first, int last, string label)
    {
        var used = usedPorts.ToHashSet();
        foreach (var endpoint in IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners())
        {
            used.Add(endpoint.Port);
        }

        foreach (var endpoint in IPGlobalProperties.GetIPGlobalProperties().GetActiveUdpListeners())
        {
            used.Add(endpoint.Port);
        }

        for (var port = first; port <= last; port++)
        {
            if (!used.Contains(port))
            {
                return port;
            }
        }

        throw new InvalidOperationException($"没有剩余的{label}");
    }

    private string CurrentId()
    {
        return (InstancesList.SelectedItem as InstanceRow)?.Id ?? "";
    }

    /// <summary>选择模块并手动填写首个端口，检查冲突后创建；Codex，2026-11-13。</summary>
    private async void AddInstance_Click(object sender, RoutedEventArgs e)
    {
        if (_manager is null || _busy)
        {
            return;
        }

        var dialog = new InstanceSetupDialog(true, $"新实例 {_manager.Settings.Instances.Count + 1}") { Owner = this };
        if (dialog.ShowDialog() != true) { SetFeedback("已取消新建实例。"); return; }
        if (!await EnsurePortAvailableAsync(dialog.Port, null)) { return; }
        var newId = "";
        await RunOperationAsync(async (_, token) =>
        {
            var profile = new InstanceProfile { Name = dialog.InstanceName, Kind = dialog.ModuleKind, StrictNoDirect = dialog.ModuleKind == "chatgpt" };
            await CommitSettingsAsync(settings =>
            {
                profile.ControllerPort = FirstFreePort(settings.Instances.Select(item => item.ControllerPort)
                    .Concat(settings.Instances.SelectMany(item => item.Bindings).Select(item => item.PreviewPort)).Append(dialog.Port), 29090, 29199, "控制端口");
                profile.Bindings.Add(new PortBinding { OriginalPort = dialog.Port, PreviewPort = dialog.Port });
                settings.Instances.Add(JsonDefaults.Clone(profile));
            }, token);
            newId = profile.Id;
            return;
        }, lockInstance: false, completed: () => { ReloadRows(newId); SetFeedback($"已新建{(dialog.ModuleKind == "chatgpt" ? "ChatGPT" : "普通")}模组，代理端口 {dialog.Port}；请选择订阅并加载。"); });
    }

    /// <summary>在实例锁内停止当前实例并移除设置；不清理其运行目录；Codex，2026-11-12。</summary>
    private async void DeleteInstance_Click(object sender, RoutedEventArgs e)
    {
        if (_manager is null || _busy || _draft is null)
        {
            return;
        }

        var id = _draft.Id;
        if (MessageBox.Show(this, $"删除实例“{_draft.Name}”及其设置？", "确认删除", MessageBoxButton.YesNoCancel, MessageBoxImage.Warning) != MessageBoxResult.Yes)
        {
            SetFeedback("已取消删除，实例设置未改变。");
            return;
        }

        await RunOperationAsync(async (_, token) =>
        {
            await _manager.StopInstanceAsync(id, token);
            await CommitSettingsAsync(settings => settings.Instances.RemoveAll(item => item.Id == id), token);
            return;
        }, completed: () => { ReloadRows(null); SetFeedback("实例已删除，可以选择其他实例或新建实例。"); });
    }

    /// <summary>手输代理端口，确认处理冲突后加入草稿；Codex，2026-11-13。</summary>
    private async void AddBinding_Click(object sender, RoutedEventArgs e)
    {
        if (_draft is null || _busy)
        {
            return;
        }

        try
        {
            InstanceProfile draft = _draft;
            var dialog = new InstanceSetupDialog(false) { Owner = this };
            if (dialog.ShowDialog() != true) { SetFeedback("已取消添加端口。"); return; }
            if (!await EnsurePortAvailableAsync(dialog.Port, draft.Id)) { return; }
            if (_draft != draft) { SetFeedback("实例已改变，请在当前实例中重新添加端口。", true); return; }
            _draft.Bindings.Add(new PortBinding { OriginalPort = dialog.Port, PreviewPort = dialog.Port });
            BindingsGrid.Items.Refresh();
            BindingsGrid.SelectedItem = _draft.Bindings[^1];
            BindingSelector.Items.Refresh();
            RefreshNodeBindingStatuses();
            SetFeedback("已添加端口到草稿，点击“应用实例”后开始监听。");
        }
        catch (Exception ex) { ShowError(ex); }
        return;
    }

    private void DeleteBinding_Click(object sender, RoutedEventArgs e)
    {
        if (_draft is null || _busy || BindingsGrid.SelectedItem is not PortBinding binding)
        {
            if (!_busy) { SetFeedback("请先选择要删除的端口。", true); }
            return;
        }

        _draft.Bindings.Remove(binding);
        BindingsGrid.Items.Refresh();
        BindingsGrid.SelectedItem = _draft.Bindings.FirstOrDefault();
        BindingSelector.Items.Refresh();
        RefreshNodeBindingStatuses();
        SetFeedback("端口已从草稿移除，点击“应用实例”后更新运行监听。");
        return;
    }

    /// <summary>解除单跳绑定只修改草稿，避免直接中断已有连接。Codex，2026-10-17。</summary>
    private void Unassign_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || SelectedBinding is not PortBinding binding) { return; }
        if (binding.Chain is { Enabled: true }) { SetFeedback("请先在两跳链路中关闭该链路。", true); return; }
        binding.Node = "";
        RefreshAssignments($"端口 {binding.PreviewPort} 已解除指派。点击应用实例更新监听。");
        return;
    }

    /// <summary>批量指派仅覆盖闲置单跳端口，不改写两跳出口。Codex，2026-10-17。</summary>
    private void AssignIdle_Click(object sender, RoutedEventArgs e)
    {
        if (_draft is null || _busy) { return; }
        if (NodesGrid.SelectedItems.Count != 1 || NodesGrid.SelectedItem is not NodeInfo node ||
            node.Name.StartsWith("[LANDING_", StringComparison.Ordinal))
        {
            SetFeedback("请只选择一个主订阅节点。", true);
            return;
        }
        var idle = _draft.Bindings.Where(item => !item.IsAssigned && item.Chain is not { Enabled: true }).ToArray();
        foreach (var binding in idle) { binding.Node = node.Name; }
        RefreshAssignments($"已指派 {idle.Length} 个闲置单跳端口，点击应用实例生效。");
        return;
    }

    private void RefreshAssignments(string message)
    {
        BindingsGrid.Items.Refresh();
        RefreshNodeBindingStatuses();
        UpdateBindingSummary();
        SetFeedback(message);
        return;
    }

    /// <summary>将所选节点赋给对应链路角色，并明确首次应用与即时切换的区别；Codex，2026-11-12。</summary>
    private void AssignNode_Click(object sender, RoutedEventArgs e)
    {
        if (BindingsGrid.SelectedItem is not PortBinding binding || NodesGrid.SelectedItem is not NodeInfo node || _busy)
        {
            SetFeedback("先选择一个代理端口和一个缓存节点。", true);
            return;
        }

        if (!AssignDraftNode(binding, node.Name)) { return; }
        BindingsGrid.Items.Refresh();
        RefreshNodeBindingStatuses();
        UpdateBindingSummary();
        bool applied = !string.IsNullOrEmpty(_manager?.Settings.Instances.FirstOrDefault(item => item.Id == _draft?.Id)?.AppliedConfigPath);
        SetFeedback(applied ? $"已在草稿中选择：{node.Name}；点击“切换所选端口”即时切换，或“应用实例”应用配置。" : $"已在草稿中选择：{node.Name}；首次使用请点击“应用实例”。");
        return;
    }

    /// <summary>编辑链路草稿，不直接改写正在运行的设置；Codex，2026-11-12。</summary>
    private async void EditChain_Click(object sender, RoutedEventArgs e)
    {
        if (_draft is null || BindingsGrid.SelectedItem is not PortBinding binding || _busy)
        {
            SetFeedback("先选择需要配置两跳链路的端口。", true);
            return;
        }

        InstanceProfile candidate = JsonDefaults.Clone(_draft);
        candidate.SubscriptionUrl = SubscriptionBox.Text.Trim();
        var context = new ChainProbeContext(_projectRoot, candidate, binding);
        var dialog = new ChainDialog(binding.Chain, candidate.SubscriptionUrl) { Owner = this };
        dialog.ConfigureContext(candidate, binding, ChainProbeContext.Suggestions(_manager!.Settings, candidate), context.ProbeAsync, context.LoadNodesAsync);
        if (dialog.ShowDialog() == true)
        {
            binding.Chain = dialog.Result;
            RefreshNodeBindingStatuses();
            UpdateBindingSummary();
            if (!await ConfirmApplyPortConflictsAsync()) { return; }
            await RunOperationAsync(async (progress, token) =>
            {
                OperationResult result = await _manager.ApplyInstanceAsync(candidate.Id, progress, token);
                ShowOperationResult(result);
            });
        }
        else { SetFeedback("已取消链路编辑，端口草稿未改变。"); }

        return;
    }

    /// <summary>提交完整实例草稿，由 Core 校验后保存；Codex，2026-11-12。</summary>
    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        if (_draft is null || _manager is null)
        {
            return;
        }

        try
        {
            CopyEditorsIntoDraft();
            var id = _draft.Id;
            var editedProfile = JsonDefaults.Clone(_draft);
            await RunOperationAsync(async (_, token) =>
            {
                await CommitSettingsAsync(settings =>
                {
                    var index = settings.Instances.FindIndex(item => item.Id == id);
                    if (index < 0)
                    {
                        throw new InvalidOperationException("实例已删除，请重新选择");
                    }

                    settings.Instances[index] = MergeDraft(editedProfile, settings.Instances[index]);
                }, token);
                return;
            }, completed: () => { ReloadRows(id); SetFeedback("设置已保存；运行配置尚未更新，请按需点击“应用实例”。"); });
        }
        catch (Exception ex)
        {
            ShowError(ex);
        }
    }

    /// <summary>复用本项目已导入的主订阅地址，不读取其他部署；Codex，2026-11-12。</summary>
    private void ReuseSubscription_Click(object sender, RoutedEventArgs e)
    {
        string? subscription = _manager?.Settings.Instances.FirstOrDefault(item => item.Id == "main")?.SubscriptionUrl;
        if (string.IsNullOrWhiteSpace(subscription)) { SetFeedback("主实例尚未设置订阅，请先保存主实例订阅。", true); return; }
        SubscriptionBox.Text = subscription;
        SetFeedback("已填入主订阅地址，点击“加载订阅”读取节点；尚未改变运行配置。");
        return;
    }

    private async void LoadCached_Click(object sender, RoutedEventArgs e)
    {
        await LoadSubscriptionAsync(force: false);
    }

    private async void ForceLoad_Click(object sender, RoutedEventArgs e)
    {
        await LoadSubscriptionAsync(force: true);
    }

    /// <summary>先保存当前编辑再选择读取缓存或强制刷新订阅；Codex，2026-11-12。</summary>
    private async Task LoadSubscriptionAsync(bool force)
    {
        if (_manager is null)
        {
            StatusText.Text = "演示窗口不连接运行时";
            return;
        }

        if (!await SaveDraftBeforeOperationAsync())
        {
            return;
        }

        var id = CurrentId();
        _subscriptionSyncVersion++;
        SubscriptionSyncText.Text = "订阅状态未核实";
        SubscriptionStatusText.Text = force ? "正在刷新并应用订阅，请稍候…" : "正在加载订阅，首次加载需要下载，请稍候…";
        await RunOperationAsync(async (progress, token) =>
        {
            var result = force
                ? await _manager.RefreshAndApplySubscriptionAsync(id, progress, token)
                : await _manager.LoadSubscriptionAsync(id, false, progress, token);
            ShowOperationResult(result);
            if (result.Success || result.Status == "NeedsAssignment")
            {
                // 查看时目录可能新于业务核心，刷新应用成功后则使用本次快照的目录。
                var current = _manager.Settings.Instances.First(item => item.Id == id);
                if (id == CurrentId()) { LoadDraft(JsonDefaults.Clone(current)); }
                if (result.Status == "AppliedWithCacheWarning") { _subscriptionSyncVersion++; SubscriptionSyncText.Text = "订阅状态未核实"; }
            }

            return;
        });
        return;
    }

    private async void Apply_Click(object sender, RoutedEventArgs e)
    {
        if (!await ConfirmApplyPortConflictsAsync(promptOwned: true)) { return; }

        var id = CurrentId();
        await RunOperationAsync(async (progress, token) =>
        {
            var result = await _manager!.ApplyInstanceAsync(id, progress, token);
            ShowOperationResult(result);
            if ((result.Success || result.Status == "NeedsAssignment") && id == CurrentId()) { LoadDraft(JsonDefaults.Clone(_manager.Settings.Instances.First(item => item.Id == id))); }
            if ((!result.Success || result.Status == "AppliedWithCacheWarning") && id == CurrentId()) { _subscriptionSyncVersion++; SubscriptionSyncText.Text = "订阅状态未核实"; }
            return;
        });
    }

    /// <summary>按运行状态和订阅原文比较更新独立提示；Codex，2026-12-06。</summary>
    private async Task RefreshSubscriptionSyncStatusAsync(string id)
    {
        long version = ++_subscriptionSyncVersion;
        if (_manager is null || _smokeTest || !_runningInstances.GetValueOrDefault(id))
        {
            SubscriptionSyncText.Text = "实例未运行，订阅状态未核实";
            return;
        }
        SubscriptionSyncText.Text = "正在核实订阅状态…";
        string status;
        try
        {
            InstanceProfile instance = _manager.Settings.Instances.First(item => item.Id == id);
            int[] ports = instance.ActiveBindings.Select(binding => binding.PreviewPort).Append(instance.ControllerPort).Distinct().ToArray();
            var owners = await PortConflictInspector.QueryManyAsync(ports, CancellationToken.None);
            if (ports.Any(port => !owners.TryGetValue(port, out var occupants) || !occupants.Any(owner => IsExpectedManagedCore(owner, instance))))
            {
                status = "订阅状态未核实";
            }
            else { status = await _manager.GetSubscriptionSyncStatusAsync(id); }
        }
        catch (Exception) { status = "订阅状态未核实"; }
        if (version != _subscriptionSyncVersion || _draft?.Id != id || _closingForExit) { return; }
        SubscriptionSyncText.Text = status;
        return;
    }

    /// <summary>仅提交当前端口的节点选择，结构变化先要求应用，成功后同步草稿；Codex，2026-11-12。</summary>
    private async void Switch_Click(object sender, RoutedEventArgs e)
    {
        if (_draft is null || BindingsGrid.SelectedItem is not PortBinding binding || _manager is null)
        {
            SetFeedback("请先选择要切换节点的代理端口。", true);
            return;
        }

        try
        {
            CopyEditorsIntoDraft();
        }
        catch (Exception ex)
        {
            ShowError(ex);
            return;
        }

        if (!binding.IsAssigned || !_manager.Settings.Instances.Single(item => item.Id == _draft.Id).ActiveBindings.Any(item => item.Id == binding.Id))
        {
            SetFeedback("该端口尚未启用，请先指派节点并应用实例。", true);
            return;
        }
        if (!IsOnlySelectedNodeChanged(_draft, binding.Id))
        {
            SetFeedback("端口、订阅或链路结构有未应用更改，请先点击“应用实例”，再切换节点。", true);
            return;
        }

        var node = NodesGrid.SelectedItem is NodeInfo selected ? selected.Name : DraftSelection(binding);
        var id = _draft.Id;
        await RunOperationAsync(async (progress, token) =>
        {
            var result = await _manager.SwitchPortAsync(id, binding.Id, node, progress, token);
            ShowOperationResult(result);
            if (result.Success && _draft is not null)
            {
                LoadDraft(JsonDefaults.Clone(_manager.Settings.Instances.First(item => item.Id == id)));
            }

            return;
        });
    }

    /// <summary>执行基础或链路/出口探测，保留用户配置的出口 IP 固定值；Codex，2026-11-12。</summary>
    private async void Probe_Click(object sender, RoutedEventArgs e)
    {
        if (_draft is null || _manager is null || SelectedBinding is not PortBinding binding)
        {
            SetFeedback("请先选择代理端口与要测试的节点。", true);
            return;
        }
        string tag = (sender as Button)?.Tag?.ToString() ?? "basic-selected";
        bool deep = tag == "deep" || tag.StartsWith("business") || tag.StartsWith("exit");
        string? service = tag.StartsWith("exit") ? "exit" : deep ? (_draft.Kind == "chatgpt" ? "chatgpt" : "gemini") : null;
        try { CopyEditorsIntoDraft(); }
        catch (Exception ex) { ShowError(ex); return; }
        if (!IsOnlySelectedNodeChanged(_draft, binding.Id))
        {
            SetFeedback("订阅或链路有未保存的更改，请先保存设置并加载订阅，再测试。", true);
            return;
        }
        string[] names = tag.EndsWith("-all") ? _draft.CachedNodes.Select(item => item.Name).ToArray()
            : NodesGrid.SelectedItems.OfType<NodeInfo>().Select(item => item.Name).ToArray();
        if (names.Length == 0) { SetFeedback("请在节点表中选择一个或多个节点。", true); return; }
        string id = _draft.Id;
        await RunOperationAsync(async (progress, token) =>
        {
            int completed = 0;
            foreach (string name in names)
            {
                token.ThrowIfCancellationRequested();
                SetFeedback($"正在测试 {completed + 1}/{names.Length} · {name}");
                ProbeResult result = await _manager.ProbeAsync(id, binding.Id, name, deep, progress, token, service);
                token.ThrowIfCancellationRequested();
                if (_draft is null || id != CurrentId()) { return; }
                int index = _draft.CachedNodes.FindIndex(item => item.Name == name);
                if (index >= 0)
                {
                    NodeInfo previous = _draft.CachedNodes[index];
                    string label = ProbeStatusLabel(result.Status);
                    NodeInfo updated = deep ? previous with
                    {
                        BusinessStatus = (service == "exit" ? "链路/出口：" : service == "gemini" ? "Gemini：" : "ChatGPT：") + label,
                        ExitIp = result.ExitIp, Region = string.IsNullOrEmpty(result.Region) ? "地区未识别" : result.Region,
                        ProbeDetail = result.Message
                    } : previous with { Delay = result.Delay, Status = result.Status, NetworkStatus = label, ProbeDetail = result.Message };
                    _draft.CachedNodes[index] = updated;
                    _nodeDisplayStates[(id, name)] = updated;
                    NodesGrid.Items.Refresh();
                    NodesGrid.SelectedItem = updated;
                }
                completed++;
                SetFeedback($"已测试 {completed}/{names.Length} · {ProbeStatusLabel(result.Status)} · {result.Status} · {result.Message}", result.Status is not ("reachable" or "auth_required"));
            }
            return;
        });
        return;
    }

    /// <summary>把探测状态翻译为可区分的界面结果；Codex，2026-11-12。</summary>
    private static string ProbeStatusLabel(string status)
    {
        return status switch
        {
            "reachable" => "可达", "auth_required" => "可达·待认证", "geo_error" => "地区受限",
            "controller_error" => "控制器异常", "node_not_found" => "节点未加载", "timeout" => "超时",
            "server_error" => "服务异常", "pin_mismatch" => "出口锁定不匹配", "network_error" => "连接失败",
            "provider_error" => "订阅未就绪", _ => "探测失败"
        };
    }

    /// <summary>只锁定已应用的真实出口，草稿未提交或查询失败时不覆盖旧值；Codex，2026-11-12。</summary>
    private async void LockCurrentIp_Click(object sender, RoutedEventArgs e)
    {
        if (_draft is null || _manager is null || SelectedBinding is not PortBinding binding)
        {
            SetFeedback("请先选择已应用的实例与代理端口。", true);
            return;
        }
        try
        {
            CopyEditorsIntoDraft();
            InstanceProfile? saved = _manager.Settings.Instances.FirstOrDefault(item => item.Id == _draft.Id);
            InstanceProfile edited = JsonDefaults.Clone(_draft);
            if (saved is not null) { edited.CachedNodes = saved.CachedNodes; }
            if (saved is null || JsonSerializer.Serialize(saved, JsonDefaults.Options) != JsonSerializer.Serialize(edited, JsonDefaults.Options))
            {
                SetFeedback("存在未保存的设置，请先保存并应用实例，再锁定当前出口。", true);
                return;
            }
            string id = _draft.Id;
            await RunOperationAsync(async (_, token) =>
            {
                string ip = await _manager.LockCurrentExitIpAsync(id, binding.Id, token);
                ExpectedIpBox.Text = ip;
                _draft.ExpectedExitIp = ip;
                SetFeedback("已锁定本实例当前实际出口：" + ip + "；后续切换和应用将核对该 IP。");
                return;
            });
        }
        catch (Exception ex) { ShowError(ex); }
        return;
    }

    private async void Stop_Click(object sender, RoutedEventArgs e)
    {
        if (_manager is null)
        {
            return;
        }

        var id = CurrentId();
        await RunOperationAsync(async (_, token) =>
        {
            await _manager.StopInstanceAsync(id, token);
            SampleInstanceRuntime(id);
            if (_runningInstances.GetValueOrDefault(id)) { throw new InvalidOperationException("实例进程仍在运行，停止结果未确认。"); }
            if (id == CurrentId()) { RefreshNodeBindingStatuses(); UpdateBindingSummary(); }
            SetFeedback("本实例核心已停止，其他实例不受影响。");
            return;
        });
    }

    private async void Reconcile_Click(object sender, RoutedEventArgs e)
    {
        if (_manager is null)
        {
            return;
        }

        var id = CurrentId();
        await RunOperationAsync(async (_, token) =>
        {
            await _manager.ReconcileAsync(id, token);
            if (id == CurrentId()) { LoadDraft(JsonDefaults.Clone(_manager.Settings.Instances.First(item => item.Id == id))); }
            SetFeedback("已核对并恢复本实例配置，节点与运行状态已确认。");
            return;
        });
    }

    /// <summary>生成只读连接快照，显示后立即结束忙碌状态；Codex，2026-11-12。</summary>
    private async void Report_Click(object sender, RoutedEventArgs e)
    {
        if (_manager is null)
        {
            return;
        }

        var id = CurrentId();
        string report = "";
        await RunOperationAsync(async (_, token) =>
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
            budget.CancelAfter(TimeSpan.FromSeconds(5));
            report = await _manager.GetConnectionReportAsync(id, budget.Token);
            token.ThrowIfCancellationRequested();
            if (budget.IsCancellationRequested) { throw new TimeoutException("读取连接报告超过 5 秒，请检查实例控制器后重试。"); }
            return;
        }, completed: () =>
        {
            if (IsVisible) { ShowReport(report); }
            SetFeedback(IsVisible ? "连接报告已生成；这是当前快照，可以继续操作主窗口或关闭报告。" : "连接报告已读取；重新打开主窗口后可点击“连接报告”查看最新快照。");
        });
    }

    /// <summary>保存应用路径后仅按用户点击启动本实例程序，并显示退出码；Codex，2026-11-12。</summary>
    private async void Launch_Click(object sender, RoutedEventArgs e)
    {
        if (_draft is null || _manager is null || BindingsGrid.SelectedItem is not PortBinding binding)
        {
            SetFeedback("请先选择实例和要用于启动程序的代理端口。", true);
            return;
        }

        try
        {
            CopyEditorsIntoDraft();
            var id = _draft.Id;
            var args = ParseArguments(ArgumentsBox.Text);
            var launch = JsonDefaults.Clone(_draft.Launch);
            var saved = JsonDefaults.Clone(_manager.Settings.Instances.First(item => item.Id == id));
            saved.Launch = launch;
            var edited = JsonDefaults.Clone(_draft);
            edited.AppliedConfigPath = saved.AppliedConfigPath;
            edited.CachedNodes = saved.CachedNodes;
            edited.NeedsReconcile = saved.NeedsReconcile;
            if (JsonSerializer.Serialize(edited, JsonDefaults.Options) != JsonSerializer.Serialize(saved, JsonDefaults.Options))
            {
                SetFeedback("代理设置有未应用更改，请先点击“应用实例”，再启动程序。", true);
                return;
            }
            int? exitCode = null;
            await RunOperationAsync(async (_, token) =>
            {
                await CommitSettingsAsync(settings => settings.Instances.First(item => item.Id == id).Launch = launch, token);
                exitCode = await _manager.LaunchAsync(id, binding.Id, args, token);
                return;
            }, completed: () => SetFeedback(saved.Kind is "antigravity" or "chatgpt" ? "程序已启动；代理参数已传给本次进程。" : $"命令行程序已退出，代码：{exitCode}"));
        }
        catch (Exception ex)
        {
            ShowError(ex);
        }
    }

    /// <summary>ChatGPT 使用当前实例选中的端口，路径和参数自动处理；Codex，2026-11-13。</summary>
    private async void ChatGptStart_Click(object sender, RoutedEventArgs e)
    {
        if (_manager is null || _draft?.Kind != "chatgpt") { return; }
        PortBinding? binding = SelectedBinding;
        if (binding is null) { SetFeedback("请先选择 ChatGPT 实例的代理端口。", true); return; }
        SetSelectedBinding(binding);
        if (!await ConfirmApplyPortConflictsAsync()) { return; }
        string id = CurrentId();
        await RunOperationAsync(async (progress, token) =>
        {
            // 先确认安装目标存在，再应用代理配置，失败不会误报已经启动；Codex，2026-11-13。
            ChatGptTarget target = await _chatGptDesktop.ResolveAsync(token);
            if (string.IsNullOrWhiteSpace(target.ExecutablePath) || !File.Exists(target.ExecutablePath))
            {
                throw new FileNotFoundException("未发现已安装的 ChatGPT 桌面程序，请先安装后重试，无需填写路径。");
            }
            OperationResult applied = await _manager.ApplyInstanceAsync(id, progress, token);
            ShowOperationResult(applied);
            if (!applied.Success) { return; }
            await _manager.LaunchAsync(id, binding.Id, [], token);
            LoadDraft(JsonDefaults.Clone(_manager.Settings.Instances.First(item => item.Id == id)));
            SetFeedback($"ChatGPT 已按 127.0.0.1:{binding.PreviewPort} 启动；请点击实时连接核验检查实际子进程流量。");
            return;
        });
        return;
    }

    /// <summary>独立读取 ChatGPT 进程树连接，不把 Mihomo 连接数冒充子进程核验；Codex，2026-11-13。</summary>
    private async void ChatGptConnections_Click(object sender, RoutedEventArgs e)
    {
        if (_draft?.Kind != "chatgpt") { return; }
        if (SelectedBinding is not PortBinding binding) { SetFeedback("请先选择要核验的代理端口。", true); return; }
        string report = "";
        await RunOperationAsync(async (_, token) =>
        {
            report = await _chatGptDesktop.GetConnectionsReportAsync(binding.PreviewPort, token);
            return;
        }, completed: () => { if (IsVisible) { ShowReport(report); } SetFeedback("ChatGPT 子进程连接快照已生成，请查看核验结果。"); });
        return;
    }

    /// <summary>明确确认后才重启 ChatGPT 到系统代理；验收不实际执行此操作；Codex，2026-11-13。</summary>
    private async void ChatGptSystemProxy_Click(object sender, RoutedEventArgs e)
    {
        if (_draft?.Kind != "chatgpt" || _busy) { return; }
        if (MessageBox.Show(this, "此操作会关闭已定位的 ChatGPT 及其子进程，再通过本机系统代理端口重新启动，当前 ChatGPT/Codex 会话可能中断。是否继续？", "切回系统代理", MessageBoxButton.YesNoCancel, MessageBoxImage.Warning) != MessageBoxResult.Yes)
        {
            SetFeedback("已取消切回系统代理。"); return;
        }
        await RunOperationAsync(async (_, token) =>
        {
            await _chatGptDesktop.RestartWithSystemProxyAsync(token);
            SetFeedback("ChatGPT 已切回本机系统代理；未改写 Windows 系统代理设置或全局快捷方式。");
            return;
        });
        return;
    }

    /// <summary>先读取实际围栏状态，确认后仅修改 V2 自有防火墙规则；Codex，2026-11-13。</summary>
    private async void ChatGptGuard_Click(object sender, RoutedEventArgs e)
    {
        if (_draft?.Kind != "chatgpt" || _busy) { return; }
        bool enabled = false;
        bool read = false;
        await RunOperationAsync(async (_, token) => { enabled = await _chatGptDesktop.GetFirewallGuardAsync(token); read = true; return; });
        if (!read) { return; }
        ChatGptGuardButton.Content = enabled ? "防串端口围栏：开" : "防串端口围栏：关";
        string action = enabled ? "关闭" : "开启";
        if (MessageBox.Show(this, action + " V2 的 ChatGPT 防串端口围栏？开启后阻止已定位程序连接 TCP 7897/7898，需要管理员权限；不会修改参考部署的围栏。", "防串端口围栏", MessageBoxButton.YesNoCancel, MessageBoxImage.Warning) != MessageBoxResult.Yes)
        {
            SetFeedback("已核对实际围栏状态，未修改规则。"); return;
        }
        await RunOperationAsync(async (_, token) =>
        {
            await _chatGptDesktop.SetFirewallGuardAsync(!enabled, token);
            bool actual = await _chatGptDesktop.GetFirewallGuardAsync(token);
            if (actual != !enabled) { throw new InvalidOperationException("围栏设置与读回不一致，请检查权限和规则"); }
            ChatGptGuardButton.Content = actual ? "防串端口围栏：开" : "防串端口围栏：关";
            SetFeedback(actual ? "V2 防串端口围栏已启用；仅阻止 TCP 7897/7898，不代表阻断全部公网直连。" : "V2 防串端口围栏已关闭。");
            return;
        });
        return;
    }

    /// <summary>选择启动程序并明确反馈取消，不更改已有路径；Codex，2026-11-12。</summary>
    private void Browse_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { CheckFileExists = true, Title = "选择要由本实例启动的程序" };
        if (dialog.ShowDialog(this) == true)
        {
            if (_draft?.Kind == "antigravity" && dialog.FileName.Contains("Antigravity IDE", StringComparison.OrdinalIgnoreCase))
            {
                SetFeedback("此模组只支持 Antigravity App，请选择 Antigravity.exe。", true);
                return;
            }
            ExecutableBox.Text = dialog.FileName;
            SetFeedback("已选择程序路径；点击“本地启动”启动程序。");
        }
        else { SetFeedback("已取消选择程序，原路径未改变。"); }

        return;
    }

    /// <summary>立即反馈取消请求，等待当前操作自行安全收尾；Codex，2026-11-12。</summary>
    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        if (_activeOperation is not null)
        {
            SetFeedback("正在取消并清理，请稍候；已提交的变更将按实际结果报告。");
            _cancelFeedbackVersion = _feedbackVersion;
            CancelButton.IsEnabled = false;
            _activeOperation.Cancel();
        }
        return;
    }

    /// <summary>保存草稿成功后才继续依赖该设置的运行操作；Codex，2026-11-12。</summary>
    private async Task<bool> SaveDraftBeforeOperationAsync()
    {
        if (_manager is null || _draft is null)
        {
            return false;
        }

        try
        {
            CopyEditorsIntoDraft();
            var id = _draft.Id;
            var editedProfile = JsonDefaults.Clone(_draft);
            var saved = false;
            await RunOperationAsync(async (_, token) =>
            {
                await CommitSettingsAsync(settings =>
                {
                    var index = settings.Instances.FindIndex(item => item.Id == id);
                    if (index < 0)
                    {
                        throw new InvalidOperationException("实例已删除，请重新选择");
                    }

                    settings.Instances[index] = MergeDraft(editedProfile, settings.Instances[index]);
                }, token);
                token.ThrowIfCancellationRequested();
                saved = true;
                return;
            });
            return saved && !_closingForExit;
        }
        catch (Exception ex)
        {
            ShowError(ex);
            return false;
        }
    }

    /// <summary>将文本编辑器与端口表格值复制到独立实例草稿；Codex，2026-11-12。</summary>
    private void CopyEditorsIntoDraft()
    {
        if (_draft is null)
        {
            throw new InvalidOperationException("请先选择实例");
        }

        if (!int.TryParse(ControllerPortBox.Text, NumberStyles.None, CultureInfo.InvariantCulture, out var controllerPort))
        {
            throw new InvalidDataException("控制端口必须是整数");
        }

        if (!BindingsGrid.CommitEdit(DataGridEditingUnit.Cell, true) || !BindingsGrid.CommitEdit(DataGridEditingUnit.Row, true))
        {
            throw new InvalidDataException("端口表格包含无效输入，请修正标红单元格后重试。");
        }

        _draft.Name = NameBox.Text.Trim();
        _draft.ControllerPort = controllerPort;
        _draft.SubscriptionUrl = SubscriptionBox.Text.Trim();
        _draft.ExpectedExitIp = ExpectedIpBox.Text.Trim();
        _draft.StrictNoDirect = _draft.Kind == "chatgpt" || StrictNoDirectBox.IsChecked == true;
        _draft.Launch.DisableQuic = DisableQuicBox.IsChecked == true;
        _draft.Launch.ExecutablePath = ExecutableBox.Text.Trim();
        if (_draft.Kind == "antigravity" && _draft.Launch.ExecutablePath.Contains("Antigravity IDE", StringComparison.OrdinalIgnoreCase))
        {
            _draft.Launch.ExecutablePath = AntigravityDiscovery.ResolveExecutablePath(null, _draft.Name,
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles));
            ExecutableBox.Text = _draft.Launch.ExecutablePath;
        }
        return;
    }

    /// <summary>在 UI 写闸门与 Core 共享设置闸门内提交克隆变更；Codex，2026-11-12。</summary>
    private async Task CommitSettingsAsync(Action<ManagerSettings> mutate, CancellationToken cancellationToken)
    {
        await InstanceLockRegistry.SettingsLock.WaitAsync(cancellationToken);
        try
        {
            await _manager!.EditSettingsAsync(mutate, cancellationToken);
        }
        finally
        {
            InstanceLockRegistry.SettingsLock.Release();
        }

        return;
    }

    /// <summary>运行一个可取消操作，并丢弃切换实例后的旧进度与结果；Codex，2026-11-12。</summary>
    private async Task RunOperationAsync(Func<IProgress<OperationProgress>?, CancellationToken, Task> action,
        bool lockInstance = true, Action? completed = null)
    {
        if (_busy || _closingForExit)
        {
            return;
        }

        var id = CurrentId();
        var version = _viewVersion;
        var gate = lockInstance && !string.IsNullOrEmpty(id) ? InstanceLockRegistry.ForInstance(id) : null;
        var gateAcquired = false;
        var cancellation = new CancellationTokenSource();
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _operationCompletion = completion;
        bool finished = false;
        bool succeeded = false;
        bool cancellationRequested = false;
        _activeOperation = cancellation;
        SetFeedback("正在处理，请稍候；需要中止时点击“取消操作”。");
        long feedbackVersion = _feedbackVersion;
        SetBusy(true);
        var progress = new Progress<OperationProgress>(value =>
        {
            _ = Dispatcher.InvokeAsync(() =>
            {
                if (!finished && version == _viewVersion && _feedbackVersion == feedbackVersion)
                {
                    StatusText.Text = $"{value.Stage} · {value.Message}";
                    SubscriptionStatusText.Text = value.Message;
                    ProgressBar.IsIndeterminate = true;
                }
            });
        });

        try
        {
            if (gate is not null)
            {
                await gate.WaitAsync(cancellation.Token);
                gateAcquired = true;
            }

            await action(progress, cancellation.Token);
            finished = true;
            succeeded = true;
        }
        catch (OperationCanceledException)
        {
            if (version == _viewVersion)
            {
                SetFeedback("操作已取消，可重试。", true);
            }
        }
        catch (Exception ex)
        {
            if (version == _viewVersion)
            {
                ShowError(ex);
            }
        }
        finally
        {
            finished = true;
            if (gate is not null && gateAcquired)
            {
                gate.Release();
            }

            _activeOperation = null;
            cancellationRequested = cancellation.IsCancellationRequested;
            cancellation.Dispose();
            SetBusy(false);
            ProgressBar.IsIndeterminate = false;
            _operationCompletion = null;
            completion.TrySetResult(true);
        }

        // 弹窗与完成回调只能在忙碌标记和实例锁释放后执行；Codex，2026-11-12。
        if (succeeded && version == _viewVersion)
        {
            try
            {
                completed?.Invoke();
                if (_feedbackVersion == feedbackVersion) { SetFeedback("操作完成。"); }
                else if (cancellationRequested && _feedbackVersion == _cancelFeedbackVersion)
                {
                    SetFeedback("操作已结束；取消未在完成前生效，请按当前结果核对。");
                }
            }
            catch (Exception ex) { ShowError(ex); }
        }

        return;
    }

    private async Task RefreshNodesAsync(string id, CancellationToken cancellationToken)
    {
        if (_manager is null)
        {
            return;
        }

        var nodes = await _manager.GetNodesAsync(id);
        cancellationToken.ThrowIfCancellationRequested();
        if (id == CurrentId())
        {
            NodesGrid.ItemsSource = nodes;
            if (_draft is not null)
            {
                _draft.CachedNodes = nodes;
            }
        }

        return;
    }

    /// <summary>按操作、退出与实例选择状态统一控制按钮可用性；Codex，2026-11-12。</summary>
    private void SetBusy(bool busy)
    {
        _busy = busy;
        InstancesList.IsEnabled = !busy && !_closingForExit;
        EditorPanel.IsEnabled = !busy && !_closingForExit && !_smokeTest && _draft is not null;
        InstancesPanel.IsEnabled = !busy && !_closingForExit && !_smokeTest;
        SubscriptionPoolPanel.IsEnabled = !busy && !_closingForExit && !_smokeTest;
        CancelButton.IsEnabled = busy && !_closingForExit;
        ProgressBar.IsIndeterminate = busy;
        return;
    }

    private void ShowError(Exception ex)
    {
        SetFeedback("操作失败：" + ex.Message, true);
        return;
    }

    private void ShowOperationResult(OperationResult result)
    {
        SetFeedback($"{result.Status} · {result.Message}", !result.Success);
        return;
    }

    /// <summary>在按钮附近和底栏显示同一份反馈，不用模态报错阻塞后续操作；Codex，2026-11-12。</summary>
    private void SetFeedback(string message, bool isError = false)
    {
        _feedbackVersion++;
        string safe = IpcSafety.RedactText(message);
        StatusText.Text = safe;
        SubscriptionStatusText.Text = safe;
        SubscriptionStatusText.Foreground = isError ? System.Windows.Media.Brushes.Firebrick : System.Windows.Media.Brushes.DarkGreen;
        return;
    }

    /// <summary>草稿只覆盖用户字段，禁止旧 UI 草稿清空新的运行版本和锁定状态；Codex，2026-11-12。</summary>
    private static InstanceProfile MergeDraft(InstanceProfile draft, InstanceProfile current)
    {
        InstanceProfile result = JsonDefaults.Clone(draft);
        result.AppliedConfigPath = current.AppliedConfigPath;
        result.NeedsReconcile = current.NeedsReconcile;
        result.CachedNodes = current.CachedNodes;
        return result;
    }

    /// <summary>根据节点来源选择真实的单跳、前置或落地角色；Codex，2026-11-12。</summary>
    private bool AssignDraftNode(PortBinding binding, string node)
    {
        if (binding.Chain is not { Enabled: true } chain)
        {
            if (node.StartsWith("[LANDING_", StringComparison.Ordinal)) { SetFeedback("单跳端口请选择主订阅节点。", true); return false; }
            binding.Node = node;
            return true;
        }
        string prefix = "[" + ConfigGenerator.LandingProvider(binding) + "] ";
        if (chain.LandingMode == "subscription" && node.StartsWith(prefix, StringComparison.Ordinal)) { chain.LandingNode = node[prefix.Length..]; return true; }
        if (chain.FrontMode == "subscription") { chain.FrontNode = node; return true; }
        if (chain.LandingMode == "subscription") { chain.LandingNode = node; return true; }
        SetFeedback("该端口使用本地前置与自定义落地，请通过“两跳链路”修改出口。", true);
        return false;
    }

    /// <summary>返回当前链路对应的实际选择，不读取未使用的普通 Node 字段；Codex，2026-11-12。</summary>
    private static string DraftSelection(PortBinding binding)
    {
        if (binding.Chain is not { Enabled: true } chain) { return binding.Node; }
        return chain.FrontMode == "subscription" ? chain.FrontNode : chain.LandingMode == "subscription" ? "[" + ConfigGenerator.LandingProvider(binding) + "] " + chain.LandingNode : "__KEEP_SELECTION__";
    }

    /// <summary>只允许对当前已应用配置临时探测或切换一个节点；Codex，2026-11-12。</summary>
    private bool IsOnlySelectedNodeChanged(InstanceProfile draft, string bindingId)
    {
        var saved = _manager?.Settings.Instances.FirstOrDefault(item => item.Id == draft.Id);
        if (saved is null)
        {
            return false;
        }

        var savedCopy = JsonDefaults.Clone(saved);
        var draftCopy = JsonDefaults.Clone(draft);
        var savedBinding = savedCopy.Bindings.FirstOrDefault(item => item.Id == bindingId);
        var draftBinding = draftCopy.Bindings.FirstOrDefault(item => item.Id == bindingId);
        if (savedBinding is null || draftBinding is null)
        {
            return false;
        }

        savedBinding.Node = "__selected_node__";
        draftBinding.Node = "__selected_node__";
        if (savedBinding.Chain is { Enabled: true } savedChain && draftBinding.Chain is { Enabled: true } draftChain)
        {
            string target = NodesGrid.SelectedItem is NodeInfo selected ? selected.Name : DraftSelection(draftBinding);
            bool landing = savedChain.LandingMode == "subscription" && (savedChain.FrontMode == "local_port" || target.StartsWith("[" + ConfigGenerator.LandingProvider(savedBinding) + "] ", StringComparison.Ordinal));
            if (landing) { savedChain.LandingNode = draftChain.LandingNode; }
            else { savedChain.FrontNode = draftChain.FrontNode; }
        }
        draftCopy.AppliedConfigPath = savedCopy.AppliedConfigPath;
        draftCopy.NeedsReconcile = savedCopy.NeedsReconcile;
        savedCopy.CachedNodes = [];
        draftCopy.CachedNodes = [];
        return JsonSerializer.Serialize(savedCopy, JsonDefaults.Options) == JsonSerializer.Serialize(draftCopy, JsonDefaults.Options);
    }

    /// <summary>以非模态窗口显示报告，重复点击更新同一窗口，不持有操作锁等待关闭；Codex，2026-11-12。</summary>
    private void ShowReport(string report)
    {
        if (_reportWindow is not null && _reportText is not null)
        {
            _reportText.Text = IpcSafety.RedactReport(report);
            _reportWindow.WindowState = WindowState.Normal;
            _reportWindow.Activate();
            return;
        }

        var window = new Window { Owner = this, Title = "连接报告", Width = 760, Height = 520, MinWidth = 480, MinHeight = 320, Background = System.Windows.Media.Brushes.White };
        var panel = new DockPanel { Margin = new Thickness(12) };
        var close = new Button { Content = "关闭报告", HorizontalAlignment = System.Windows.HorizontalAlignment.Right, Padding = new Thickness(14, 6, 14, 6), Margin = new Thickness(0, 8, 0, 0) };
        close.Click += (_, _) => window.Close();
        DockPanel.SetDock(close, Dock.Bottom);
        panel.Children.Add(close);
        var hint = new TextBlock { Text = "只读状态快照，不是测速，也不会切换节点。连接数为 0 表示此刻没有确认归属的活动连接；重新点击主窗口的“连接报告”可更新。", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10) };
        DockPanel.SetDock(hint, Dock.Top);
        panel.Children.Add(hint);
        var text = new TextBox { Text = IpcSafety.RedactReport(report), IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.NoWrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto };
        panel.Children.Add(text);
        window.Content = panel;
        _reportWindow = window;
        _reportText = text;
        window.Closed += (_, _) => { _reportWindow = null; _reportText = null; };
        window.Show();
        return;
    }

    private static string[] ParseArguments(string text)
    {
        return Regex.Matches(text, "\\\"([^\\\"]*)\\\"|'([^']*)'|(\\S+)")
            .Select(match => match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Success ? match.Groups[2].Value : match.Groups[3].Value)
            .ToArray();
    }

    private static string SafeMessage(string value)
    {
        return IpcSafety.RedactText(value);
    }

    private sealed record InstanceRow(string Id, string Name, string Summary);
}
