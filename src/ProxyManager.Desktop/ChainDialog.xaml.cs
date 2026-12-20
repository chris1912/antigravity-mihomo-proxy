using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using ProxyManager.Core;
using ComboBox = System.Windows.Controls.ComboBox;

namespace ProxyManager.Desktop;

/// <summary>编辑两跳前置与落地字段并在启用时校验必需项；Codex，2026-11-12。</summary>
public partial class ChainDialog : Window
{
    private readonly string _mainSubscriptionUrl;
    private bool _uiReady;

    /// <summary>当前链路编辑草稿，仅在验证通过后更新；Codex，2026-11-12。</summary>
    public ChainSpec Result { get; private set; } = new();

    /// <summary>初始化链路字段并延后处理控件联动，避免加载期事件访问未就绪控件；Codex，2026-11-12。</summary>
    public ChainDialog(ChainSpec? chain, string mainSubscriptionUrl)
    {
        InitializeComponent();
        _mainSubscriptionUrl = mainSubscriptionUrl?.Trim() ?? "";
        Result = JsonDefaults.Clone(chain ?? new ChainSpec());
        EnabledBox.IsChecked = Result.Enabled;
        FrontModeBox.SelectedIndex = Result.FrontMode == "local_port" ? 1 : 0;
        FrontNodeBox.Text = Result.FrontNode;
        FrontProtocolBox.SelectedIndex = Result.FrontLocalProtocol == "http" ? 1 : 0;
        FrontPortBox.Text = Result.FrontLocalPort.ToString(CultureInfo.InvariantCulture);
        LandingModeBox.SelectedIndex = Result.LandingMode == "subscription" ? 1 : 0;
        ReuseMainBox.IsChecked = !string.IsNullOrWhiteSpace(_mainSubscriptionUrl) && string.IsNullOrWhiteSpace(Result.LandingSubscriptionUrl);
        LandingUrlBox.Text = Result.LandingSubscriptionUrl;
        LandingNodeBox.Text = Result.LandingNode;
        LandingSpecBox.Text = Result.LandingSpec;
        _uiReady = true;
        FrontNodeBox.AddHandler(System.Windows.Controls.TextBox.TextChangedEvent, new TextChangedEventHandler(FormField_TextChanged));
        LandingNodeBox.AddHandler(System.Windows.Controls.TextBox.TextChangedEvent, new TextChangedEventHandler(FormField_TextChanged));
        UpdateEnabledFields();
        return;
    }

    /// <summary>前置模式改变时只刷新字段启用状态；Codex，2026-11-12。</summary>
    private void FrontMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        ClearValidation();
        UpdateEnabledFields();
        return;
    }

    /// <summary>落地模式改变时显示独立的节点名或 YAML 输入；Codex，2026-11-12。</summary>
    private void LandingMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        ClearValidation();
        UpdateEnabledFields();
        return;
    }

    /// <summary>链路启用状态改变时联动整组编辑字段；Codex，2026-11-12。</summary>
    private void Enabled_Changed(object sender, RoutedEventArgs e)
    {
        ClearValidation();
        UpdateEnabledFields();
        return;
    }

    /// <summary>复用主订阅选项改变时清除旧提示并更新地址输入状态；Codex，2026-11-12。</summary>
    private void ReuseMain_Changed(object sender, RoutedEventArgs e)
    {
        if (_uiReady && ReuseMainBox.IsChecked == true) { LandingNodeBox.ItemsSource = FrontNodeBox.ItemsSource; }
        ClearValidation();
        UpdateEnabledFields();
        return;
    }

    /// <summary>字段编辑后清除旧提示；Codex，2026-11-12。</summary>
    private void FormField_TextChanged(object sender, TextChangedEventArgs e)
    {
        ClearValidation();
        UpdateEnabledFields();
        return;
    }

    /// <summary>按启用状态和模式设置控件可用性与落地输入可见性；Codex，2026-11-12。</summary>
    private void UpdateEnabledFields()
    {
        if (!_uiReady)
        {
            return;
        }

        bool enabled = EnabledBox.IsChecked == true;
        FrontOptionsGroup.IsEnabled = enabled;
        LandingOptionsGroup.IsEnabled = enabled;
        bool isLocal = SelectedContent(FrontModeBox) == "local_port";
        LocalPortSuggestions.IsEnabled = enabled && isLocal;
        FrontNodeBox.IsEnabled = enabled && !isLocal;
        FrontProtocolBox.IsEnabled = enabled && isLocal;
        FrontPortBox.IsEnabled = enabled && isLocal;
        bool landingSubscription = SelectedContent(LandingModeBox) == "subscription";
        ReuseMainBox.IsEnabled = enabled && landingSubscription;
        LandingUrlBox.IsEnabled = enabled && landingSubscription && ReuseMainBox.IsChecked != true;
        LandingNodeBox.Visibility = landingSubscription ? Visibility.Visible : Visibility.Collapsed;
        LandingSpecBox.Visibility = landingSubscription ? Visibility.Collapsed : Visibility.Visible;
        LandingNodeBox.IsEnabled = enabled && landingSubscription;
        LoadLandingButton.IsEnabled = enabled && landingSubscription && ReuseMainBox.IsChecked != true;
        LandingSpecBox.IsEnabled = enabled && !landingSubscription;
        ReuseMainBox.ToolTip = string.IsNullOrWhiteSpace(_mainSubscriptionUrl) ? "当前实例尚无主订阅地址；请填写独立订阅地址" : "复用当前实例主订阅地址";
        bool missingSubscriptionNode = enabled &&
            (!isLocal && string.IsNullOrWhiteSpace(FrontNodeBox.Text) ||
             landingSubscription && string.IsNullOrWhiteSpace(LandingNodeBox.Text));
        SubscriptionHintText.Visibility = missingSubscriptionNode ? Visibility.Visible : Visibility.Collapsed;
        UpdatePreview();
        return;
    }

    /// <summary>只在当前启用字段有效时更新结果；错误通过窗口内提示呈现；Codex，2026-11-12。</summary>
    private void Save_Click(object sender, RoutedEventArgs e)
    {
        _validSnapshot = false;
        ValidationText.Text = "";
        ValidationText.Visibility = Visibility.Collapsed;
        bool enabled = EnabledBox.IsChecked == true;
        string? frontMode = SelectedContent(FrontModeBox);
        string? landingMode = SelectedContent(LandingModeBox);
        if (frontMode is null || landingMode is null)
        {
            ShowValidation("请选择前置和落地模式。");
            return;
        }

        int localPort = Result.FrontLocalPort;
        string localProtocol = SelectedContent(FrontProtocolBox) ?? Result.FrontLocalProtocol;
        string frontNode = FrontNodeBox.Text.Trim();
        string landingNode = LandingNodeBox.Text.Trim();
        string landingSpec = LandingSpecBox.Text.Trim();
        string landingUrl = ReuseMainBox.IsChecked == true ? _mainSubscriptionUrl : LandingUrlBox.Text.Trim();

        if (enabled && frontMode == "local_port")
        {
            if (!int.TryParse(FrontPortBox.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out localPort) || localPort is < 1 or > 65535)
            {
                ShowValidation("本地前置端口必须是 1 到 65535 之间的整数。");
                return;
            }

            if (localProtocol is not ("socks5" or "http"))
            {
                ShowValidation("请选择有效的本地前置协议。");
                return;
            }
        }

        if (enabled && landingMode == "subscription")
        {
            if (!IsHttpUrl(landingUrl))
            {
                ShowValidation("请提供有效的主订阅地址或独立 HTTP/HTTPS 落地订阅地址。");
                return;
            }
        }

        if (enabled && frontMode == "local_port" && _forbiddenPorts.Contains(localPort)) { ShowValidation("不能使用本核心自己的代理或控制端口作为第一跳，否则会回环。"); return; }
        if (enabled && frontMode == "subscription" && (string.IsNullOrWhiteSpace(frontNode) || !IsHttpUrl(_mainSubscriptionUrl))) { ShowValidation("请先选择当前端口的前置订阅节点，并确认主订阅地址有效。"); return; }
        if (enabled && landingMode == "subscription" && string.IsNullOrWhiteSpace(landingNode)) { ShowValidation("请选择落地订阅节点。"); return; }
        if (enabled && frontMode == "subscription" && landingMode == "subscription" && landingUrl == _mainSubscriptionUrl && frontNode == landingNode) { ShowValidation("前置和落地不能选择同一个订阅节点。"); return; }

        if (enabled && landingMode == "custom")
        {
            if (string.IsNullOrWhiteSpace(landingSpec))
            {
                ShowValidation("请输入落地节点 URI、YAML 或 host:port:user:pass。");
                return;
            }

            try
            {
                _ = LandingNodeParser.Parse(landingSpec, "EXIT_VALIDATION", "FRONT_VALIDATION");
            }
            catch (Exception)
            {
                ShowValidation("自定义落地节点格式无效，请检查 URI 或单节点 YAML。");
                return;
            }
        }

        ChainSpec updated = JsonDefaults.Clone(Result);
        updated.Enabled = enabled;
        updated.FrontMode = frontMode;
        updated.LandingMode = landingMode;
        updated.FrontNode = frontNode;
        updated.FrontLocalProtocol = localProtocol;
        if (enabled && frontMode == "local_port")
        {
            updated.FrontLocalPort = localPort;
        }
        else if (int.TryParse(FrontPortBox.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int unusedPort) && unusedPort is >= 1 and <= 65535)
        {
            updated.FrontLocalPort = unusedPort;
        }

        updated.LandingNode = landingNode;
        updated.LandingSpec = landingSpec;
        updated.LandingSubscriptionUrl = ReuseMainBox.IsChecked == true ? "" : LandingUrlBox.Text.Trim();

        Result = updated;
        _validSnapshot = true;
        return;
    }

    /// <summary>读取组合框选项文本；Codex，2026-11-12。</summary>
    private static string? SelectedContent(ComboBox comboBox)
    {
        return (comboBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? (comboBox.SelectedItem as ComboBoxItem)?.Content?.ToString();
    }

    /// <summary>检查绝对 HTTP 或 HTTPS 订阅地址；Codex，2026-11-12。</summary>
    private static bool IsHttpUrl(string value)
    {
        return Uri.TryCreate(value, UriKind.Absolute, out Uri? uri) && uri.Scheme is "http" or "https";
    }

    /// <summary>显示非模态输入错误提示；Codex，2026-11-12。</summary>
    private void ShowValidation(string message)
    {
        ValidationText.Text = message;
        ValidationText.Visibility = Visibility.Visible;
        return;
    }

    /// <summary>清除已解决的输入错误提示；Codex，2026-11-12。</summary>
    private void ClearValidation()
    {
        if (!_uiReady)
        {
            return;
        }

        ValidationText.Text = "";
        _testedSignature = "";
        ValidationText.Visibility = Visibility.Collapsed;
        return;
    }
}
