using System.ComponentModel;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using ProxyManager.Core;

namespace ProxyManager.Desktop;

/// <summary>链路预览、订阅选择和可取消隔离预检；Codex，2026-11-13。</summary>
public partial class ChainDialog
{
    private int _port;
    private HashSet<int> _forbiddenPorts = [];
    private bool _validSnapshot;
    private string _testedSignature = "";
    private long _testedAt;
    private CancellationTokenSource? _operation;
    private bool _closeAfterOperation;
    private Func<ChainSpec, CancellationToken, Task<ProbeResult>>? _probe;
    private Func<string, CancellationToken, Task<string[]>>? _loadNodes;

    /// <summary>以当前端口的已绑定节点初始化第一跳，不能把 7900 自己作为上游。</summary>
    internal void ConfigureContext(InstanceProfile profile, PortBinding binding, string[] localPorts,
        Func<ChainSpec, CancellationToken, Task<ProbeResult>> probe, Func<string, CancellationToken, Task<string[]>> loadNodes)
    {
        _port = binding.PreviewPort;
        _forbiddenPorts = profile.Bindings.Select(item => item.PreviewPort).Append(profile.ControllerPort).ToHashSet();
        _probe = probe; _loadNodes = loadNodes;
        Title = $"链式代理配置 — 端口 {_port}";
        EnabledBox.Content = $"为端口 {_port} 启用两跳链式代理";
        string[] nodes = profile.CachedNodes.Select(item => item.Name).Where(name => !name.StartsWith("[", StringComparison.Ordinal)).ToArray();
        FrontNodeBox.ItemsSource = nodes;
        LandingNodeBox.ItemsSource = nodes;
        FrontNodeBox.Text = string.IsNullOrWhiteSpace(Result.FrontNode) ? binding.Node : Result.FrontNode;
        LandingNodeBox.Text = Result.LandingNode;
        if (binding.Chain is null) { FrontModeBox.SelectedIndex = 0; }
        LocalPortSuggestions.ItemsSource = localPorts;
        UpdateEnabledFields();
        return;
    }

    /// <summary>展示真实链路方向与当前绑定端口。</summary>
    private void UpdatePreview()
    {
        if (!_uiReady) { return; }
        string front = SelectedContent(FrontModeBox) == "local_port" ? $"{SelectedContent(FrontProtocolBox)}://127.0.0.1:{FrontPortBox.Text}" : FrontNodeBox.Text;
        string exit = SelectedContent(LandingModeBox) == "custom" ? "自建落地" : LandingNodeBox.Text;
        ChainPreview.Text = EnabledBox.IsChecked == true ? $"当前绑定端口 {_port}：本机 → {front} → {exit}" : $"当前绑定端口 {_port}：关闭链式代理，按原订阅节点出网。";
        return;
    }

    /// <summary>填入其他本地代理端口，仍允许用户手填任意合法端口。</summary>
    private void SuggestedPort_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_uiReady && LocalPortSuggestions.SelectedItem is string label)
        {
            FrontPortBox.Text = label.Split(' ')[0];
            FrontModeBox.SelectedIndex = 1;
        }
        return;
    }

    /// <summary>独立格式检查不关闭窗口，不在错误中回显凭据。</summary>
    private void ValidateFormat_Click(object sender, RoutedEventArgs e)
    {
        Save_Click(sender, e);
        if (_validSnapshot) { ValidationText.Text = "格式校验通过；尚未验证网络连通性，请实测链式出口 IP。"; ValidationText.Visibility = Visibility.Visible; }
        return;
    }

    /// <summary>加载独立落地订阅候选项，不刷新正在使用的实例。</summary>
    private async void LoadLanding_Click(object sender, RoutedEventArgs e)
    {
        if (_operation is not null || _loadNodes is null) { return; }
        if (!IsHttpUrl(LandingUrlBox.Text.Trim())) { ShowValidation("请填写有效的独立 HTTP/HTTPS 落地订阅地址。"); return; }
        await ExecuteAsync(async token =>
        {
            string[] nodes = await _loadNodes(LandingUrlBox.Text.Trim(), token);
            LandingNodeBox.ItemsSource = nodes;
            LandingNodeBox.SelectedIndex = nodes.Length > 0 ? 0 : -1;
            ShowValidation($"已加载 {nodes.Length} 个落地节点，请选择后实测。");
        });
        return;
    }

    /// <summary>隔离预检失败不保存、不改变业务核心。</summary>
    private async void TestChain_Click(object sender, RoutedEventArgs e)
    {
        if (_operation is not null) { return; }
        await TestCurrentAsync();
        return;
    }

    /// <summary>保存时确保当前字段经过成功预检，修改字段或超过两分钟必须重测。</summary>
    private async void SaveAndUse_Click(object sender, RoutedEventArgs e)
    {
        if (_operation is not null) { return; }
        Save_Click(sender, e);
        if (!_validSnapshot) { return; }
        if (Result.Enabled && (_testedSignature != JsonSerializer.Serialize(Result) || Environment.TickCount64 - _testedAt > 120000))
        {
            if (!await TestCurrentAsync() || _closeAfterOperation) { return; }
        }
        DialogResult = true;
        return;
    }

    /// <summary>使用不可变候选进行出口查询；开始复测时先废弃上次通过记录；Codex，2026-11-14。</summary>
    private async Task<bool> TestCurrentAsync()
    {
        _testedSignature = "";
        _testedAt = 0;
        Save_Click(this, new RoutedEventArgs());
        if (!_validSnapshot) { return false; }
        if (!Result.Enabled) { ShowValidation("请先启用链式代理再实测。"); return false; }
        if (_probe is null) { ShowValidation("未配置隔离检测入口，请从实例端口打开此窗口。"); return false; }
        ChainSpec candidate = JsonDefaults.Clone(Result);
        bool passed = false;
        await ExecuteAsync(async token =>
        {
            ProbeResult result = await _probe(candidate, token);
            passed = result.Status == "reachable" && !string.IsNullOrWhiteSpace(result.ExitIp);
            if (passed) { _testedSignature = JsonSerializer.Serialize(candidate); _testedAt = Environment.TickCount64; }
            ShowValidation(passed ? $"链路连通，出口 IP：{result.ExitIp} {result.Region}。可保存并应用。" : $"检测未通过（{result.Status}）：{ProxyManager.V2.Ipc.IpcSafety.RedactText(result.Message)}");
        });
        return passed;
    }

    /// <summary>检测期间禁用编辑和保存，取消和关闭均等待隔离核心清理后再退窗。</summary>
    private async Task ExecuteAsync(Func<CancellationToken, Task> action)
    {
        _operation = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        ConfigurationPanel.IsEnabled = false; SaveButton.IsEnabled = false; TestButton.IsEnabled = false;
        ShowValidation("正在隔离检测 / 加载，请稍候；可点击取消。");
        try { await action(_operation.Token); }
        catch (OperationCanceledException) { ShowValidation("操作已取消或超时，运行配置未改变。"); }
        catch (Exception ex) { ShowValidation("操作失败：" + ProxyManager.V2.Ipc.IpcSafety.RedactText(ex.Message)); }
        finally
        {
            _operation.Dispose(); _operation = null;
            ConfigurationPanel.IsEnabled = true; SaveButton.IsEnabled = true; TestButton.IsEnabled = true;
            if (_closeAfterOperation) { DialogResult = false; }
        }
        return;
    }

    /// <summary>取消编辑不提交任何链路草稿。</summary>
    private void Cancel_Click(object sender, RoutedEventArgs e) { Close(); return; }

    /// <summary>右上角关闭和取消使用相同清理路径。</summary>
    private void Dialog_Closing(object? sender, CancelEventArgs e)
    {
        if (_operation is not null) { e.Cancel = true; _closeAfterOperation = true; _operation.Cancel(); ShowValidation("正在取消并清理隔离核心，请稍候。"); }
        return;
    }
}
