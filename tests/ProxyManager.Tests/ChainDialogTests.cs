using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ProxyManager.Core;
using ProxyManager.Desktop;

namespace ProxyManager.Tests;

/// <summary>在 STA WPF Dispatcher 中检查两跳编辑的构造、联动与校验；Codex，2026-11-12。</summary>
[TestClass]
public sealed class ChainDialogTests
{
    /// <summary>构造期间选择事件不得访问未初始化控件；Codex，2026-11-12。</summary>
    [TestMethod]
    public async Task ConstructorInitializesControlsBeforeSelectionEvents()
    {
        DialogOutcome outcome = await ShowDialogAsync(new ChainSpec(), "https://example.invalid/main", _ => { });
        Assert.IsFalse(outcome.Accepted);
        Assert.IsFalse(outcome.FrontNodeEnabled);
        Assert.IsFalse(outcome.LandingNodeEnabled);
        return;
    }

    /// <summary>落地节点名与自定义配置在切换模式时各自保留；Codex，2026-11-12。</summary>
    [TestMethod]
    public async Task LandingFieldsRemainIndependentAcrossModeChanges()
    {
        ChainSpec initial = new()
        {
            Enabled = true,
            FrontNode = "front-node",
            LandingMode = "custom",
            LandingNode = "previous-landing",
            LandingSpec = "socks5://127.0.0.1:1080"
        };
        DialogOutcome outcome = await ShowDialogAsync(initial, "https://example.invalid/main", dialog =>
        {
            ComboBox mode = Control<ComboBox>(dialog, "LandingModeBox");
            TextBox node = Control<TextBox>(dialog, "LandingNodeBox");
            TextBox spec = Control<TextBox>(dialog, "LandingSpecBox");
            Assert.AreEqual("socks5://127.0.0.1:1080", spec.Text);
            Assert.AreEqual("previous-landing", node.Text);
            mode.SelectedIndex = 1;
            node.Text = "selected-landing";
            Assert.IsTrue(node.IsVisible);
            Assert.IsFalse(spec.IsVisible);
            mode.SelectedIndex = 0;
            Assert.AreEqual("socks5://127.0.0.1:1080", spec.Text);
            Assert.AreEqual("selected-landing", node.Text);
            ClickSave(dialog);
        });

        Assert.IsTrue(outcome.Accepted);
        Assert.AreEqual("socks5://127.0.0.1:1080", outcome.Result.LandingSpec);
        Assert.AreEqual("selected-landing", outcome.Result.LandingNode);
        return;
    }

    /// <summary>订阅前置模式不解析未使用的本地端口输入；Codex，2026-11-12。</summary>
    [TestMethod]
    public async Task UnusedLocalPortDoesNotBlockSubscriptionFrontSave()
    {
        ChainSpec initial = new()
        {
            Enabled = true,
            FrontMode = "subscription",
            FrontNode = "front-node",
            FrontLocalPort = 7897,
            LandingMode = "custom",
            LandingSpec = "socks5://127.0.0.1:1080"
        };
        DialogOutcome outcome = await ShowDialogAsync(initial, "https://example.invalid/main", dialog =>
        {
            Control<TextBox>(dialog, "FrontPortBox").Text = "not a port";
            ClickSave(dialog);
        });

        Assert.IsTrue(outcome.Accepted);
        Assert.AreEqual(7897, outcome.Result.FrontLocalPort);
        return;
    }

    /// <summary>未启用链路可暂存不完整字段且不解析未使用端口；Codex，2026-11-12。</summary>
    [TestMethod]
    public async Task DisabledChainAllowsIncompleteDraft()
    {
        ChainSpec initial = new() { Enabled = false, FrontMode = "local_port", FrontLocalPort = 7897 };
        DialogOutcome outcome = await ShowDialogAsync(initial, "", dialog =>
        {
            Assert.IsFalse(Control<GroupBox>(dialog, "FrontOptionsGroup").IsEnabled);
            Assert.IsFalse(Control<GroupBox>(dialog, "LandingOptionsGroup").IsEnabled);
            Control<TextBox>(dialog, "FrontPortBox").Text = "unused-invalid-value";
            ClickSave(dialog);
        });

        Assert.IsTrue(outcome.Accepted);
        Assert.IsFalse(outcome.Result.Enabled);
        Assert.AreEqual(7897, outcome.Result.FrontLocalPort);
        Assert.AreEqual(Visibility.Collapsed, outcome.ValidationVisibility);
        return;
    }

    /// <summary>启用链路缺少当前模式必需字段时显示窗口内反馈；Codex，2026-11-12。</summary>
    [TestMethod]
    public async Task EnabledSubscriptionChainMaySaveBeforeChoosingNodes()
    {
        ChainSpec initial = new()
        {
            Enabled = true,
            FrontMode = "subscription",
            LandingMode = "subscription",
            LandingSubscriptionUrl = "https://example.invalid/landing"
        };
        DialogOutcome outcome = await ShowDialogAsync(initial, "", dialog =>
        {
            StringAssert.Contains(Control<TextBlock>(dialog, "SubscriptionHintText").Text, "目录加载后可再选择");
            ClickSave(dialog);
        });

        Assert.IsTrue(outcome.Accepted);
        Assert.AreEqual("", outcome.Result.FrontNode);
        Assert.AreEqual("", outcome.Result.LandingNode);
        Assert.AreEqual("https://example.invalid/landing", outcome.Result.LandingSubscriptionUrl);
        Assert.AreEqual(Visibility.Visible, outcome.SubscriptionHintVisibility);
        return;
    }

    /// <summary>启用订阅落地但没有主订阅或独立 URL 时显示阻断提示；Codex，2026-11-12。</summary>
    [TestMethod]
    public async Task EnabledSubscriptionChainRequiresSubscriptionUrl()
    {
        ChainSpec initial = new() { Enabled = true, LandingMode = "subscription" };
        DialogOutcome outcome = await ShowDialogAsync(initial, "", dialog =>
        {
            ClickSave(dialog);
            StringAssert.Contains(Control<TextBlock>(dialog, "ValidationText").Text, "主订阅地址或独立");
            Assert.IsNull(dialog.DialogResult);
        });

        Assert.IsFalse(outcome.Accepted);
        Assert.AreEqual(Visibility.Visible, outcome.ValidationVisibility);
        return;
    }

    /// <summary>勾选复用主订阅后清除失效的独立地址提示并保存；Codex，2026-11-12。</summary>
    [TestMethod]
    public async Task ReuseMainSubscriptionClearsResolvedUrlValidation()
    {
        ChainSpec initial = new()
        {
            Enabled = true,
            LandingMode = "subscription",
            LandingSubscriptionUrl = "not-a-url"
        };
        DialogOutcome outcome = await ShowDialogAsync(initial, "https://example.invalid/main", dialog =>
        {
            ClickSave(dialog);
            Assert.AreEqual(Visibility.Visible, Control<TextBlock>(dialog, "ValidationText").Visibility);
            Control<CheckBox>(dialog, "ReuseMainBox").IsChecked = true;
            Assert.AreEqual(Visibility.Collapsed, Control<TextBlock>(dialog, "ValidationText").Visibility);
            Assert.IsFalse(Control<TextBox>(dialog, "LandingUrlBox").IsEnabled);
            ClickSave(dialog);
        });

        Assert.IsTrue(outcome.Accepted);
        Assert.AreEqual("", outcome.Result.LandingSubscriptionUrl);
        return;
    }

    /// <summary>取消按钮关闭窗口且不应用未保存字段；Codex，2026-11-12。</summary>
    [TestMethod]
    public async Task CancelButtonDoesNotApplyEditedFields()
    {
        ChainSpec initial = new() { Enabled = true, FrontNode = "saved-front" };
        DialogOutcome outcome = await ShowDialogAsync(initial, "", dialog =>
        {
            Control<TextBox>(dialog, "FrontNodeBox").Text = "unsaved-front";
            InvokeButton(Control<Button>(dialog, "CancelButton"));
        });

        Assert.IsFalse(outcome.Accepted);
        Assert.IsFalse(outcome.DialogResult);
        Assert.AreEqual("saved-front", outcome.Result.FrontNode);
        return;
    }

    /// <summary>关闭窗口保留原草稿且不回报保存成功；Codex，2026-11-12。</summary>
    [TestMethod]
    public async Task ClosingWindowDoesNotApplyEditedFields()
    {
        ChainSpec initial = new() { Enabled = true, FrontNode = "saved-front" };
        DialogOutcome outcome = await ShowDialogAsync(initial, "", dialog =>
        {
            Control<TextBox>(dialog, "FrontNodeBox").Text = "unsaved-front";
            dialog.Close();
        });

        Assert.IsFalse(outcome.Accepted);
        Assert.IsFalse(outcome.DialogResult);
        Assert.AreEqual("saved-front", outcome.Result.FrontNode);
        return;
    }

    /// <summary>仅切换落地模式后清除失效提示并保存；Codex，2026-11-12。</summary>
    [TestMethod]
    public async Task LandingModeChangeClearsResolvedValidation()
    {
        ChainSpec initial = new()
        {
            Enabled = true,
            LandingMode = "subscription",
            LandingSpec = "socks5://127.0.0.1:1080"
        };
        DialogOutcome outcome = await ShowDialogAsync(initial, "", dialog =>
        {
            ClickSave(dialog);
            Assert.AreEqual(Visibility.Visible, Control<TextBlock>(dialog, "ValidationText").Visibility);
            Control<ComboBox>(dialog, "LandingModeBox").SelectedIndex = 0;
            Assert.AreEqual(Visibility.Collapsed, Control<TextBlock>(dialog, "ValidationText").Visibility);
            ClickSave(dialog);
        });

        Assert.IsTrue(outcome.Accepted);
        Assert.AreEqual("socks5://127.0.0.1:1080", outcome.Result.LandingSpec);
        Assert.AreEqual(Visibility.Collapsed, outcome.ValidationVisibility);
        return;
    }

    /// <summary>切换前置模式后清除不再适用的本地端口提示；Codex，2026-11-12。</summary>
    [TestMethod]
    public async Task FrontModeChangeClearsResolvedValidation()
    {
        ChainSpec initial = new()
        {
            Enabled = true,
            FrontMode = "local_port",
            FrontLocalPort = 7897,
            FrontNode = "front-node",
            LandingMode = "custom",
            LandingSpec = "socks5://127.0.0.1:1080"
        };
        DialogOutcome outcome = await ShowDialogAsync(initial, "", dialog =>
        {
            Control<TextBox>(dialog, "FrontPortBox").Text = "invalid";
            ClickSave(dialog);
            Assert.AreEqual(Visibility.Visible, Control<TextBlock>(dialog, "ValidationText").Visibility);
            Control<ComboBox>(dialog, "FrontModeBox").SelectedIndex = 0;
            Assert.AreEqual(Visibility.Collapsed, Control<TextBlock>(dialog, "ValidationText").Visibility);
            ClickSave(dialog);
        });

        Assert.IsTrue(outcome.Accepted);
        Assert.AreEqual("subscription", outcome.Result.FrontMode);
        Assert.AreEqual(Visibility.Collapsed, outcome.ValidationVisibility);
        return;
    }

    /// <summary>关闭链路后清除不再适用的必填项提示并保存草稿；Codex，2026-11-12。</summary>
    [TestMethod]
    public async Task DisablingChainClearsResolvedValidation()
    {
        ChainSpec initial = new()
        {
            Enabled = true,
            LandingMode = "subscription",
            LandingSpec = "socks5://127.0.0.1:1080"
        };
        DialogOutcome outcome = await ShowDialogAsync(initial, "", dialog =>
        {
            ClickSave(dialog);
            Assert.AreEqual(Visibility.Visible, Control<TextBlock>(dialog, "ValidationText").Visibility);
            Control<CheckBox>(dialog, "EnabledBox").IsChecked = false;
            Assert.AreEqual(Visibility.Collapsed, Control<TextBlock>(dialog, "ValidationText").Visibility);
            ClickSave(dialog);
        });

        Assert.IsTrue(outcome.Accepted);
        Assert.IsFalse(outcome.Result.Enabled);
        Assert.AreEqual("socks5://127.0.0.1:1080", outcome.Result.LandingSpec);
        return;
    }

    /// <summary>活动的本地前置端口无效时保留窗口并允许修正；Codex，2026-11-12。</summary>
    [TestMethod]
    public async Task InvalidActiveLocalPortShowsFeedbackThenSavesCorrection()
    {
        ChainSpec initial = new()
        {
            Enabled = true,
            FrontMode = "local_port",
            FrontLocalPort = 7897,
            LandingMode = "custom",
            LandingSpec = "socks5://127.0.0.1:1080"
        };
        DialogOutcome outcome = await ShowDialogAsync(initial, "", dialog =>
        {
            TextBox port = Control<TextBox>(dialog, "FrontPortBox");
            port.Text = "invalid";
            ClickSave(dialog);
            StringAssert.Contains(Control<TextBlock>(dialog, "ValidationText").Text, "1 到 65535");
            Assert.IsNull(dialog.DialogResult);
            port.Text = "1080";
            ClickSave(dialog);
        });

        Assert.IsTrue(outcome.Accepted);
        Assert.AreEqual(1080, outcome.Result.FrontLocalPort);
        Assert.AreEqual(Visibility.Collapsed, outcome.ValidationVisibility);
        return;
    }

    /// <summary>打开模态窗口并在其 Dispatcher 上执行控件交互；Codex，2026-11-12。</summary>
    private static async Task<DialogOutcome> ShowDialogAsync(ChainSpec initial, string mainSubscriptionUrl, Action<ChainDialog> interact)
    {
        return await OnStaAsync(() =>
        {
            ChainDialog dialog = new(initial, mainSubscriptionUrl);
            Exception? interactionFailure = null;
            DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(30) };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                try
                {
                    interact(dialog);
                }
                catch (Exception exception)
                {
                    interactionFailure = exception;
                }

                if (dialog.IsVisible)
                {
                    dialog.Close();
                }
            };
            timer.Start();
            bool? accepted = dialog.ShowDialog();
            if (interactionFailure is not null)
            {
                throw new InvalidOperationException("链路窗口交互断言失败", interactionFailure);
            }

            TextBlock validation = Control<TextBlock>(dialog, "ValidationText");
            TextBlock subscriptionHint = Control<TextBlock>(dialog, "SubscriptionHintText");
            return new DialogOutcome(accepted, dialog.DialogResult, JsonDefaults.Clone(dialog.Result), validation.Text, validation.Visibility,
                Control<TextBox>(dialog, "FrontNodeBox").IsEnabled, Control<TextBox>(dialog, "LandingNodeBox").IsEnabled,
                subscriptionHint.Text, subscriptionHint.Visibility);
        });
    }

    /// <summary>在专用 STA 线程中运行带 WPF 消息泵的同步操作；Codex，2026-11-12。</summary>
    private static async Task<T> OnStaAsync<T>(Func<T> action)
    {
        TaskCompletionSource<T> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Thread thread = new(() =>
        {
            Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
            _ = dispatcher.InvokeAsync(() =>
            {
                try
                {
                    completion.TrySetResult(action());
                }
                catch (Exception exception)
                {
                    completion.TrySetException(exception);
                }
                finally
                {
                    dispatcher.BeginInvokeShutdown(DispatcherPriority.Background);
                }
            });
            Dispatcher.Run();
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        T result = await completion.Task.WaitAsync(TimeSpan.FromSeconds(20));
        thread.Join(TimeSpan.FromSeconds(3));
        return result;
    }

    /// <summary>读取命名控件并在缺失时显式失败；Codex，2026-11-12。</summary>
    private static T Control<T>(ChainDialog dialog, string name) where T : FrameworkElement
    {
        return dialog.FindName(name) as T ?? throw new InvalidOperationException("缺少控件：" + name);
    }

    /// <summary>触发窗口的保存按钮路由事件；Codex，2026-11-12。</summary>
    private static void ClickSave(ChainDialog dialog)
    {
        Control<Button>(dialog, "SaveButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        return;
    }

    /// <summary>通过 WPF 按钮自动化模式触发真实按钮单击；Codex，2026-11-12。</summary>
    private static void InvokeButton(Button button)
    {
        AutomationPeer? peer = UIElementAutomationPeer.CreatePeerForElement(button);
        if (peer?.GetPattern(PatternInterface.Invoke) is not IInvokeProvider invokeProvider)
        {
            throw new InvalidOperationException("按钮未提供 Invoke 自动化模式");
        }

        invokeProvider.Invoke();
        return;
    }

    /// <summary>模态窗口结果与可见校验状态；Codex，2026-11-12。</summary>
    private sealed record DialogOutcome(bool? Accepted, bool? DialogResult, ChainSpec Result, string ValidationText, Visibility ValidationVisibility, bool FrontNodeEnabled, bool LandingNodeEnabled, string SubscriptionHintText, Visibility SubscriptionHintVisibility);
}
