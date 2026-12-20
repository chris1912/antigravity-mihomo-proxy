using System.Collections.ObjectModel;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using ProxyManager.Core;
using Brushes = System.Windows.Media.Brushes;
using Control = System.Windows.Controls.Control;
using TextBox = System.Windows.Controls.TextBox;

namespace ProxyManager.Desktop;

/// <summary>常用订阅地址池：独立编辑、原子保存并提供地址下拉项；Codex，2026-11-13。</summary>
public partial class MainWindow
{
    // 编辑行与已保存的候选项分开，未保存内容不进入实例下拉框。
    private readonly ObservableCollection<PoolEntry> _poolEntries = [];
    private readonly ObservableCollection<PoolEntry> _subscriptionChoices = [];
    // 读取失败时保护原文件，避免空列表误覆盖损坏的存储。
    private bool _poolReady;
    // 主文件损坏时，下一次提交继续保留已验证的备份。
    private bool _poolRecoveredFromBackup;

    /// <summary>读取订阅池；损坏主文件只回退到有效备份，不改实例设置。</summary>
    private async Task LoadSubscriptionPoolAsync()
    {
        string path = Path.Combine(_projectRoot, "runtime", "v2", "subscription-pool.json");
        try
        {
            PoolDocument document;
            try
            {
                document = File.Exists(path) ? await ReadPoolFileAsync(path) : File.Exists(path + ".bak")
                    ? await ReadPoolFileAsync(path + ".bak") : new PoolDocument();
            }
            catch (Exception ex) when (ex is IOException or JsonException or InvalidDataException or UnauthorizedAccessException)
            {
                if (!File.Exists(path + ".bak")) { throw; }
                document = await ReadPoolFileAsync(path + ".bak");
                _poolRecoveredFromBackup = true;
                SubscriptionPoolStatus.Text = "订阅池主文件无法读取，已恢复有效备份；编辑后可保存。";
            }

            _poolEntries.Clear();
            foreach (PoolEntry entry in document.Entries) { _poolEntries.Add(new PoolEntry { Name = entry.Name, Url = entry.Url }); }
            UpdateSubscriptionChoices(document.Entries);
            _poolReady = true;
        }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidDataException or UnauthorizedAccessException)
        {
            SubscriptionPoolStatus.Text = "订阅池文件无法读取，已保护原文件并暂停保存；现有实例地址仍可手动使用。";
            SubscriptionPoolStatus.Foreground = Brushes.Firebrick;
            _poolReady = false;
        }

        return;
    }

    /// <summary>验证文件版本和地址，错误信息只含行号而不含订阅密钥。</summary>
    private static async Task<PoolDocument> ReadPoolFileAsync(string path)
    {
        await using FileStream stream = File.OpenRead(path);
        PoolDocument? document = await JsonSerializer.DeserializeAsync<PoolDocument>(stream, JsonDefaults.Options);
        if (document is null || document.Version != 1 || document.Entries is null)
        {
            throw new InvalidDataException("订阅池版本或格式无效。");
        }

        document.Entries = NormalizePoolEntries(document.Entries);
        return document;
    }

    /// <summary>切换到右侧订阅池，保留尚未保存的实例表单。</summary>
    private void OpenSubscriptionPool_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || _closingForExit) { return; }
        EditorPanel.Visibility = Visibility.Collapsed;
        SubscriptionPoolPanel.Visibility = Visibility.Visible;
        SubscriptionPoolNavButton.SetResourceReference(Control.BackgroundProperty, "AccentBrush");
        SubscriptionPoolNavButton.SetResourceReference(Control.ForegroundProperty, "OnAccentBrush");
        return;
    }

    /// <summary>返回原实例草稿，不重新加载或下载订阅。</summary>
    private void CloseSubscriptionPool_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || _closingForExit) { return; }
        ShowInstanceEditor();
        return;
    }

    /// <summary>点击当前已选中的实例也能返回，避免只有切换到另一实例才响应。</summary>
    private void InstancesList_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (!_busy && !_closingForExit && e.OriginalSource is DependencyObject source
            && ItemsControl.ContainerFromElement(InstancesList, source) is ListBoxItem)
        {
            ShowInstanceEditor();
        }

        return;
    }

    /// <summary>恢复实例页面与导航按钮外观，不覆盖表单草稿。</summary>
    private void ShowInstanceEditor()
    {
        SubscriptionPoolPanel.Visibility = Visibility.Collapsed;
        EditorPanel.Visibility = Visibility.Visible;
        SubscriptionPoolNavButton.ClearValue(Control.BackgroundProperty);
        SubscriptionPoolNavButton.ClearValue(Control.ForegroundProperty);
        return;
    }

    /// <summary>新增可编辑行，不立即写盘。</summary>
    private void AddPoolEntry_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) { return; }
        if (!_poolReady) { SetFeedback("订阅池尚未成功读取，请先处理池文件读取错误。", true); return; }
        var entry = new PoolEntry();
        _poolEntries.Add(entry);
        SubscriptionPoolGrid.SelectedItem = entry;
        SubscriptionPoolGrid.ScrollIntoView(entry);
        SubscriptionPoolGrid.CurrentCell = new DataGridCellInfo(entry, SubscriptionPoolGrid.Columns[0]);
        SubscriptionPoolGrid.UpdateLayout();
        if (SubscriptionPoolGrid.Columns[0].GetCellContent(entry) is ContentPresenter presenter)
        {
            presenter.ApplyTemplate();
            if (presenter.ContentTemplate?.FindName("PoolNameInput", presenter) is TextBox input) { input.Focus(); }
        }
        SubscriptionPoolStatus.Text = "填写名称和订阅地址后，点击“保存订阅池”。";
        return;
    }

    /// <summary>删除仅影响池中草稿，不清空已指派给实例的地址。</summary>
    private void DeletePoolEntries_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) { return; }
        if (!_poolReady) { SetFeedback("订阅池尚未成功读取，请先处理池文件读取错误。", true); return; }
        PoolEntry[] selected = SubscriptionPoolGrid.SelectedItems.OfType<PoolEntry>().ToArray();
        if (selected.Length == 0) { SubscriptionPoolStatus.Text = "请先选择要删除的订阅。"; return; }
        SubscriptionPoolGrid.CancelEdit(DataGridEditingUnit.Cell);
        SubscriptionPoolGrid.CancelEdit(DataGridEditingUnit.Row);
        foreach (PoolEntry entry in selected) { _poolEntries.Remove(entry); }
        SubscriptionPoolStatus.Text = "已从编辑列表移除，点击“保存订阅池”后生效；实例已有地址保持不变。";
        return;
    }

    /// <summary>验证并原子保存，成功后才更新所有实例可用的下拉候选项。</summary>
    private async void SaveSubscriptionPool_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || _closingForExit) { return; }
        if (!_poolReady) { SetFeedback("订阅池尚未成功读取，不能覆盖原文件。", true); return; }
        if (!SubscriptionPoolGrid.CommitEdit(DataGridEditingUnit.Cell, true)
            || !SubscriptionPoolGrid.CommitEdit(DataGridEditingUnit.Row, true))
        {
            SubscriptionPoolStatus.Text = "请先完成当前行的编辑。";
            return;
        }

        List<PoolEntry> entries;
        try { entries = NormalizePoolEntries(_poolEntries); }
        catch (InvalidDataException ex) { SubscriptionPoolStatus.Text = ex.Message; SetFeedback(ex.Message, true); return; }
        await RunOperationAsync(async (_, token) =>
        {
            await SavePoolFileAsync(entries, token);
            UpdateSubscriptionChoices(entries);
            _poolEntries.Clear();
            foreach (PoolEntry entry in entries) { _poolEntries.Add(new PoolEntry { Name = entry.Name, Url = entry.Url }); }
        }, lockInstance: false, completed: () =>
        {
            SubscriptionPoolStatus.Foreground = (System.Windows.Media.Brush)FindResource("MutedBrush");
            SubscriptionPoolStatus.Text = $"已保存 {entries.Count} 条订阅；返回实例后可在订阅地址下拉选择。";
            SetFeedback("订阅池已保存，未修改实例地址或运行中的节点。");
        });
        return;
    }

    /// <summary>只接受 HTTP(S) 完整地址，去重时保留路径与查询参数的大小写。</summary>
    private static List<PoolEntry> NormalizePoolEntries(IEnumerable<PoolEntry> source)
    {
        var result = new List<PoolEntry>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        int index = 0;
        foreach (PoolEntry entry in source)
        {
            index++;
            if (entry is null) { throw new InvalidDataException($"第 {index} 行格式无效。"); }
            string name = entry.Name?.Trim() ?? "";
            string url = entry.Url?.Trim() ?? "";
            if (name.Length == 0 && url.Length == 0) { continue; }
            if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) || uri.Scheme is not ("http" or "https") || string.IsNullOrEmpty(uri.Host))
            {
                throw new InvalidDataException($"第 {index} 行请填写完整的 HTTP 或 HTTPS 订阅地址。");
            }

            if (seen.Add(url)) { result.Add(new PoolEntry { Name = name.Length == 0 ? $"订阅 {index}" : name, Url = url }); }
        }

        return result;
    }

    /// <summary>刷新候选项时保留当前输入，避免保存池或异步读取覆盖实例地址。</summary>
    private void UpdateSubscriptionChoices(IEnumerable<PoolEntry> entries)
    {
        string current = SubscriptionBox.Text;
        _subscriptionChoices.Clear();
        foreach (PoolEntry entry in entries) { _subscriptionChoices.Add(new PoolEntry { Name = entry.Name, Url = entry.Url }); }
        SubscriptionBox.Text = current;
        return;
    }

    /// <summary>明确把选中项的原始 URL 写入地址草稿，不触发下载或应用。</summary>
    private void SubscriptionChoice_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (e.AddedItems.OfType<PoolEntry>().FirstOrDefault() is PoolEntry entry)
        {
            SubscriptionBox.Text = entry.Url;
        }

        return;
    }

    /// <summary>同目录临时文件写入后提交；取消或失败保留上次有效文件。</summary>
    private async Task SavePoolFileAsync(List<PoolEntry> entries, CancellationToken token)
    {
        string folder = Path.Combine(_projectRoot, "runtime", "v2");
        Directory.CreateDirectory(folder);
        string path = Path.Combine(folder, "subscription-pool.json");
        string temporary = Path.Combine(folder, "subscription-pool-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            string json = JsonSerializer.Serialize(new PoolDocument { Entries = entries }, JsonDefaults.Options);
            await File.WriteAllTextAsync(temporary, json, new UTF8Encoding(false), token);
            token.ThrowIfCancellationRequested();
            if (File.Exists(path)) { File.Replace(temporary, path, _poolRecoveredFromBackup ? null : path + ".bak", true); }
            else { File.Move(temporary, path); }
            _poolRecoveredFromBackup = false;
        }
        finally
        {
            if (Path.GetDirectoryName(temporary) == folder && File.Exists(temporary)) { File.Delete(temporary); }
        }

        return;
    }

    /// <summary>仅保存池的名称和地址，不更改 V2 实例设置格式。</summary>
    private sealed class PoolDocument
    {
        // 独立文件版本，避免把不兼容内容当作空池保存。
        public int Version { get; set; } = 1;
        // 地址集合与界面编辑行分开序列化。
        public List<PoolEntry> Entries { get; set; } = [];
        /// <summary>供 JSON 构造器创建本地文档。</summary>
        public PoolDocument() { return; }
    }

    /// <summary>名称用于下拉展示，地址原样用于现有订阅加载流程。</summary>
    private sealed class PoolEntry
    {
        // 用户自定义的可读名称。
        public string Name { get; set; } = "";
        // 含查询参数的订阅原地址，仅保存在本地运行目录。
        public string Url { get; set; } = "";
        /// <summary>供表格编辑和 JSON 反序列化创建地址行。</summary>
        public PoolEntry() { return; }
    }
}
