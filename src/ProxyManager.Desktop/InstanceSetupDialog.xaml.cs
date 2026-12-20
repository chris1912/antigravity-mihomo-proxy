using System.Globalization;
using System.Windows;
using System.Windows.Controls;

namespace ProxyManager.Desktop;

/// <summary>新建模块或手动添加端口；不在弹窗中启动或结束进程；Codex，2026-11-13。</summary>
internal partial class InstanceSetupDialog : Window
{
    // 仅确认成功后供调用者提交，取消不会改变实例。
    internal string InstanceName { get; private set; } = "";
    internal string ModuleKind { get; private set; } = "general";
    internal int Port { get; private set; }
    private readonly bool _createInstance;

    /// <summary>添加端口时隐藏名称和模块选择，端口始终由用户输入。</summary>
    internal InstanceSetupDialog(bool createInstance, string suggestedName = "新实例")
    {
        InitializeComponent();
        _createInstance = createInstance;
        InstanceNameBox.Text = suggestedName;
        if (!createInstance)
        {
            Title = "添加代理端口";
            NameRow.Visibility = Visibility.Collapsed;
            KindRow.Visibility = Visibility.Collapsed;
            ConfirmButton.Content = "添加";
        }

        Loaded += (_, _) => { if (createInstance) { InstanceNameBox.Focus(); InstanceNameBox.SelectAll(); } else { PortBox.Focus(); } };
        return;
    }

    /// <summary>保留弹窗并内联报告无效输入，避免关窗后才提示失败。</summary>
    private void Confirm_Click(object sender, RoutedEventArgs e)
    {
        if (_createInstance && string.IsNullOrWhiteSpace(InstanceNameBox.Text))
        {
            ErrorText.Text = "请填写实例名称。"; InstanceNameBox.Focus(); return;
        }

        if (!int.TryParse(PortBox.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int port) || port is < 1 or > 65535)
        {
            ErrorText.Text = "请填写 1–65535 的代理端口，例如 7901。"; PortBox.Focus(); return;
        }

        InstanceName = InstanceNameBox.Text.Trim();
        ModuleKind = (KindBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "general";
        Port = port;
        DialogResult = true;
        return;
    }
}
