using System.IO;
using System.Windows;
using ProxyManager.Core;

namespace ProxyManager.Desktop;

public partial class MainWindow
{
    /// <summary>识别已安装应用并纠正旧 IDE 路径，保留订阅和端口设置；Codex。</summary>
    private async Task DiscoverApplicationsAsync()
    {
        if (_manager is null || _smokeTest || _busy) { return; }
        try
        {
            var paths = new Dictionary<string, string>();
            foreach (var instance in _manager.Settings.Instances.Where(item => item.Kind == "antigravity"))
            {
                try
                {
                    paths[instance.Id] = AntigravityDiscovery.ResolveExecutablePath(instance.Launch.ExecutablePath, instance.Name,
                        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles));
                }
                catch (FileNotFoundException) { paths[instance.Id] = ""; }
            }
            await CommitSettingsAsync(settings =>
            {
                foreach (var instance in settings.Instances.Where(item => paths.ContainsKey(item.Id)))
                {
                    instance.Launch.ExecutablePath = paths[instance.Id];
                }
            }, CancellationToken.None);
            if (_draft is not null && paths.TryGetValue(_draft.Id, out string? path))
            {
                _draft.Launch.ExecutablePath = path;
                ExecutableBox.Text = path;
                if (path.Length == 0) { SetFeedback("未找到 Antigravity App，请安装后重新识别。", true); }
            }
            try
            {
                var target = await _chatGptDesktop.ResolveAsync();
                ChatGptDiscoveryText.Text = "已识别 ChatGPT：" + target.ActualExePath;
            }
            catch (Exception) { ChatGptDiscoveryText.Text = "未识别到 ChatGPT，请安装后重新打开管理器。"; }
        }
        catch (Exception exception) { ShowError(exception); }
        return;
    }

    private async void DiscoverApplications_Click(object sender, RoutedEventArgs e)
    {
        await DiscoverApplicationsAsync();
        return;
    }

    /// <summary>快捷方式只传实例与绑定标识，复用管理器的端口校验和应用启动；Codex。</summary>
    private async void DesktopShortcut_Click(object sender, RoutedEventArgs e)
    {
        if (_draft?.Kind != "antigravity" || SelectedBinding is not PortBinding binding || _manager is null) { return; }
        try
        {
            await DiscoverApplicationsAsync();
            if (string.IsNullOrWhiteSpace(_draft.Launch.ExecutablePath)) { throw new InvalidOperationException("请先识别 Antigravity App。"); }
            var saved = _manager.Settings.Instances.Single(item => item.Id == _draft.Id);
            if (!saved.Bindings.Any(item => item.Id == binding.Id && item.PreviewPort == binding.PreviewPort))
            {
                throw new InvalidOperationException("端口尚未保存，请先应用实例再配置快捷方式。");
            }
            if (new[] { _projectRoot, _draft.Id, binding.Id }.Any(value => value.Contains('"') || value.Contains('\r') || value.Contains('\n')))
            {
                throw new InvalidOperationException("启动标识含无效字符。");
            }
            string executable = Path.Combine(_projectRoot, "MihomoProxyManager.exe");
            if (!File.Exists(executable)) { throw new FileNotFoundException("请先发布管理器正式程序，再配置快捷方式。"); }
            string shortcutPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "Antigravity.lnk");
            string backup = Path.Combine(_projectRoot, "runtime", "v2", "Antigravity.shortcut.backup");
            Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
            if (File.Exists(shortcutPath) && !File.Exists(backup)) { File.Copy(shortcutPath, backup); }
            dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell")!)!;
            try
            {
                dynamic shortcut = shell.CreateShortcut(shortcutPath);
                try
                {
                    shortcut.TargetPath = executable;
                    shortcut.Arguments = $"--project-root \"{_projectRoot}\" --launch-instance \"{_draft.Id}\" --binding \"{binding.Id}\"";
                    shortcut.WorkingDirectory = _projectRoot;
                    shortcut.IconLocation = _draft.Launch.ExecutablePath + ",0";
                    shortcut.Description = $"Antigravity App · 代理端口 {binding.PreviewPort}";
                    shortcut.Save();
                }
                finally { System.Runtime.InteropServices.Marshal.FinalReleaseComObject(shortcut); }
            }
            finally { System.Runtime.InteropServices.Marshal.FinalReleaseComObject(shell); }
            SetFeedback($"桌面 Antigravity 已绑定端口 {binding.PreviewPort}；请先应用实例，应用已运行时需正常退出后重新启动。");
        }
        catch (Exception exception) { ShowError(exception); }
        return;
    }

    /// <summary>只恢复本工具第一次保存的桌面入口，不停止应用；Codex。</summary>
    private void RestoreShortcut_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            string backup = Path.Combine(_projectRoot, "runtime", "v2", "Antigravity.shortcut.backup");
            if (!File.Exists(backup)) { throw new InvalidOperationException("没有可恢复的原快捷方式备份。"); }
            // 本地迁移前的快捷方式可能引用退休脚本；只在显式恢复时还原已备份文件。
            foreach (string name in new[] { "desktop-antigravity.ps1", "launch-antigravity.ps1" })
            {
                string retired = Path.Combine(_projectRoot, ".codex", "retired-launchers", name + ".backup");
                string original = Path.Combine(_projectRoot, name);
                if (File.Exists(retired) && !File.Exists(original)) { File.Copy(retired, original); }
            }
            File.Copy(backup, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "Antigravity.lnk"), true);
            SetFeedback("已恢复原桌面 Antigravity 快捷方式。");
        }
        catch (Exception exception) { ShowError(exception); }
        return;
    }
}
