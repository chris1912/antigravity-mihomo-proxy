using WinForms = System.Windows.Forms;

namespace ProxyManager.Desktop;

/// <summary>关闭窗口后保留后台管理器并提供托盘入口；Codex，2026-11-12。</summary>
internal sealed class TrayController : IDisposable
{
    private readonly WinForms.NotifyIcon _icon;
    /// <summary>持有从正式 EXE 提取的原创图标，退出时释放；Codex，2026-11-13。</summary>
    private readonly System.Drawing.Icon? _applicationIcon;
    /// <summary>保证托盘对象只释放一次；Codex，2026-11-12。</summary>
    private bool _disposed;

    public TrayController(App app)
    {
        var menu = new WinForms.ContextMenuStrip();
        menu.Items.Add("打开", null, (_, _) => app.ShowMainWindow());
        menu.Items.Add("退出", null, async (_, _) =>
        {
            try
            {
                await app.ExitFromTrayAsync();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Trace.WriteLine(ex.GetType().Name);
            }
        });
        _applicationIcon = System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath!);
        _icon = new WinForms.NotifyIcon
        {
            Icon = _applicationIcon ?? System.Drawing.SystemIcons.Application,
            Text = "Proxy Manager V2",
            ContextMenuStrip = menu,
            Visible = true
        };
        _icon.DoubleClick += (_, _) => app.ShowMainWindow();
    }

    /// <summary>用托盘提示仍在进行的退出清理；Codex，2026-11-12。</summary>
    public void ShowShutdownPending(string message)
    {
        if (_disposed)
        {
            return;
        }

        _icon.Text = "Proxy Manager V2 · 正在清理";
        _icon.ShowBalloonTip(4000, "Proxy Manager V2", message, WinForms.ToolTipIcon.Info);
        return;
    }

    /// <summary>隐藏并释放托盘图标，允许重复调用；Codex，2026-11-12。</summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _icon.Visible = false;
        _icon.Dispose();
        _applicationIcon?.Dispose();
        return;
    }
}
