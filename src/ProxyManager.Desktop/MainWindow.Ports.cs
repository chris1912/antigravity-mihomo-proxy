using System.IO;
using System.Security.Principal;
using System.Windows;
using System.Windows.Controls;
using ProxyManager.Core;
using Button = System.Windows.Controls.Button;
using MessageBox = System.Windows.MessageBox;
using Orientation = System.Windows.Controls.Orientation;

namespace ProxyManager.Desktop;

/// <summary>手动端口输入与经用户确认的冲突处理；Codex，2026-11-13。</summary>
public partial class MainWindow
{
    /// <summary>应用前确认自有核心或外部占用者，停止前复核身份；Codex，2026-12-06。</summary>
    private async Task<bool> ConfirmApplyPortConflictsAsync(bool promptOwned = false)
    {
        if (_draft is null || _manager is null || _busy) { return false; }
        try { CopyEditorsIntoDraft(); }
        catch (Exception ex) { ShowError(ex); return false; }
        // 旧版本可能已缓存新订阅，却仍保留旧选择。先用真实目录核对，再决定哪些端口需要接管。
        InstanceProfile savedProfile = _manager.Settings.Instances.Single(item => item.Id == _draft.Id);
        if (_draft.SubscriptionUrl != savedProfile.SubscriptionUrl || ManagerCoordinator.HasMissingSelections(_draft))
        {
            string requestedId = _draft.Id;
            if (!await SaveDraftBeforeOperationAsync()) { return false; }
            bool loaded = false;
            await RunOperationAsync(async (progress, token) =>
            {
                var result = await _manager.LoadSubscriptionAsync(requestedId, false, progress, token);
                ShowOperationResult(result);
                if (!result.Success || requestedId != CurrentId()) { return; }
                LoadDraft(JsonDefaults.Clone(_manager.Settings.Instances.Single(item => item.Id == requestedId)));
                loaded = true;
                return;
            });
            if (!loaded || _draft?.Id != requestedId) { return false; }
        }
        InstanceProfile profile = JsonDefaults.Clone(_draft);
        try
        {
            ManagerSettings settings = JsonDefaults.Clone(_manager.Settings);
            settings.Instances.RemoveAll(item => item.Id == profile.Id);
            settings.Instances.Add(profile);
            SettingsStore.Validate(settings);
            if (!profile.ActiveBindings.Any())
            {
                throw new InvalidOperationException("没有可启用的端口，请至少指派一个节点。原监听保持不变。");
            }
        }
        catch (Exception ex) { ShowError(ex); return false; }
        Dictionary<int, (PortConflictInspector.PortOwner Owner, int Port)> conflicts = [];
        Dictionary<int, (PortConflictInspector.PortOwner Owner, int Port)> owned = [];
        bool inspected = false;
        await RunOperationAsync(async (_, token) =>
        {
            var allOwners = await QueryApplyPortConflictsAsync(profile, token, includeOwned: promptOwned);
            foreach (var entry in allOwners)
            {
                if (promptOwned && IsExpectedManagedCore(entry.Value.Owner, profile)) { owned.Add(entry.Key, entry.Value); }
                else { conflicts.Add(entry.Key, entry.Value); }
            }
            inspected = true;
            return;
        }, lockInstance: false);
        if (!inspected) { return false; }
        if (!await SaveDraftBeforeOperationAsync()) { return false; }

        bool restartOwned = false;
        if (owned.Count > 0)
        {
            if (owned.Count != 1) { SetFeedback("自有核心身份不唯一，未结束任何进程。", true); return false; }
            var existing = owned.Values.Single();
            MessageBoxResult choice = ShowOwnedCoreChoice(profile.Name, existing.Owner);
            if (choice == MessageBoxResult.Cancel) { SetFeedback("已取消应用，未关闭自有核心。"); return false; }
            restartOwned = choice == MessageBoxResult.Yes;
        }
        if (conflicts.Count == 0 && !restartOwned) { return true; }

        OperationResult? validation = null;
        bool validated = false;
        await RunOperationAsync(async (_, token) =>
        {
            validation = await _manager.ValidateProfileForApplyAsync(profile, cancellationToken: token);
            validated = true;
            return;
        }, lockInstance: false);
        if (!validated || validation is null) { return false; }
        if (!validation.Success)
        {
            SetFeedback(validation.Message, true);
            return false;
        }

        int takeoverRounds = 0;
        bool releasedEarlierOwner = false;
        while (conflicts.Count > 0)
        {
            if (takeoverRounds >= 3)
            {
                string latest = string.Join("、", conflicts.Values.Select(item => $"PID {item.Owner.Pid} / 端口 {item.Port}"));
                SetFeedback($"占用者连续重新启动，已停止自动接管；当前仍由 {latest} 占用，请检查后重试。", true);
                return false;
            }
            foreach (var item in conflicts.Values)
            {
                string? reason = PortConflictInspector.ProtectionReason(item.Owner, _projectRoot);
                if (reason is not null && !PortConflictInspector.IsReferenceDeployment(item.Owner))
                {
                    SetFeedback($"端口 {item.Port} / PID {item.Owner.Pid} 无法关闭：{reason}", true);
                    return false;
                }
            }

            string details = string.Join("\n\n", conflicts.Values.Select(item =>
                $"{(PortConflictInspector.IsReferenceDeployment(item.Owner) ? "【原 Antigravity 部署】" : "【外部占用者】")}\nPID {item.Owner.Pid}：{item.Owner.ImagePath}\n全部监听端口：{string.Join(", ", item.Owner.Ports)}"));
            string earlierEffect = releasedEarlierOwner ? "此前已确认的占用者已退出，不会自动恢复。\n\n" : "";
            if (MessageBox.Show(this, $"应用“{profile.Name}”发现端口冲突：\n\n{details}\n\n{earlierEffect}确认后结束上述整个进程，中断其全部端口和连接，再由本实例重新监听。\n取消则不结束本轮列出的进程，并停止本次应用。\n\n确认关闭占用者并应用？", "应用实例：端口冲突", MessageBoxButton.YesNoCancel, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
            {
                SetFeedback(releasedEarlierOwner ? "已取消本次应用；本轮占用者未关闭，此前确认退出的进程不会自动恢复。" : "已取消应用，未关闭占用者。");
                return false;
            }

            bool released = false;
            await RunOperationAsync(async (_, token) =>
            {
                foreach (var item in conflicts.Values)
                {
                    await PortConflictInspector.ReleaseAsync(item.Owner, item.Port, _projectRoot, token, confirmedDeploymentTakeover: true);
                    releasedEarlierOwner = true;
                }

                // ReleaseAsync 最多等待五秒；再有界等待端口表刷新，并返回新 PID 供重新确认。
                conflicts = await WaitForApplyPortConflictsAsync(profile, token);
                released = true;
                return;
            }, lockInstance: false);
            if (!released) { return false; }
            if (conflicts.Count > 0) { takeoverRounds++; }
        }

        if (restartOwned)
        {
            bool stopped = false;
            var confirmed = owned.Values.Single();
            await RunOperationAsync(async (_, token) =>
            {
                PortConflictInspector.PortOwner? current = (await PortConflictInspector.QueryAsync(confirmed.Port, token)).FirstOrDefault(owner => owner.Pid == confirmed.Owner.Pid);
                using WindowsIdentity identity = WindowsIdentity.GetCurrent();
                int[] requested = profile.ActiveBindings.Select(binding => binding.PreviewPort).Append(profile.ControllerPort).Distinct().ToArray();
                if (current is null || current.Pid <= 4 || current.Pid == Environment.ProcessId || current.StartTicks <= 0 ||
                    !string.Equals(current.OwnerSid, identity.User?.Value, StringComparison.Ordinal) || current.StartTicks != confirmed.Owner.StartTicks ||
                    !string.Equals(current.ImagePath, confirmed.Owner.ImagePath, StringComparison.OrdinalIgnoreCase) ||
                    current.CommandLine != confirmed.Owner.CommandLine || current.OwnerSid != confirmed.Owner.OwnerSid ||
                    !current.Ports.Intersect(requested).Order().SequenceEqual(confirmed.Owner.Ports.Intersect(requested).Order()) || !IsExpectedManagedCore(current, profile))
                {
                    throw new InvalidOperationException("自有核心身份或监听端口已改变，未结束进程，请重新检查。");
                }
                await _manager.StopConfirmedInstanceAsync(profile.Id, confirmed.Owner.Pid, confirmed.Owner.StartTicks, token);
                if (requested.Any(PortConflictInspector.IsListening)) { throw new InvalidOperationException("目标端口仍被监听，未继续应用；请重新检查占用者。"); }
                stopped = true;
                return;
            });
            if (!stopped) { return false; }
            if (_draft?.Id == profile.Id) { _subscriptionSyncVersion++; SubscriptionSyncText.Text = "实例未运行，订阅状态未核实"; }
        }

        return true;
    }

    /// <summary>以明确的三个操作名展示自有核心占用和中断范围；Codex，2026-12-06。</summary>
    private MessageBoxResult ShowOwnedCoreChoice(string instanceName, PortConflictInspector.PortOwner owner)
    {
        MessageBoxResult choice = MessageBoxResult.Cancel;
        Window dialog = new()
        {
            Title = "应用实例：自有核心正在运行", Owner = this, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Width = 680, SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false
        };
        StackPanel content = new() { Margin = new Thickness(20) };
        TextBlock detail = new()
        {
            Text = $"实例“{instanceName}”的核心仍在监听。\n\nPID {owner.Pid}：{owner.ImagePath}\n全部监听端口：{string.Join(", ", owner.Ports)}\n\n结束并重新运行会中断该进程的所有端口和连接。",
            TextWrapping = TextWrapping.Wrap
        };
        content.Children.Add(new ScrollViewer { Content = detail, MaxHeight = 300, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        StackPanel actions = new() { Orientation = Orientation.Horizontal, HorizontalAlignment = System.Windows.HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
        Button reuse = new() { Content = "复用", MinWidth = 90, Margin = new Thickness(4, 0, 4, 0) };
        Button restart = new() { Content = "结束并重新运行", MinWidth = 130, Margin = new Thickness(4, 0, 4, 0) };
        Button cancel = new() { Content = "取消", MinWidth = 90, Margin = new Thickness(4, 0, 0, 0), IsCancel = true, IsDefault = true };
        reuse.Click += (_, _) => { choice = MessageBoxResult.No; dialog.DialogResult = true; };
        restart.Click += (_, _) => { choice = MessageBoxResult.Yes; dialog.DialogResult = true; };
        actions.Children.Add(reuse); actions.Children.Add(restart); actions.Children.Add(cancel);
        content.Children.Add(actions);
        dialog.Content = content;
        _ = dialog.ShowDialog();
        return choice;
    }

    /// <summary>收集目标配置端口的外部占用者，并按 PID 去重；Codex，2026-11-14。</summary>
    private async Task<Dictionary<int, (PortConflictInspector.PortOwner Owner, int Port)>> QueryApplyPortConflictsAsync(InstanceProfile profile, CancellationToken token, bool includeOwned = false)
    {
        Dictionary<int, (PortConflictInspector.PortOwner Owner, int Port)> conflicts = [];
        int[] requested = profile.ActiveBindings.Select(binding => binding.PreviewPort).Append(profile.ControllerPort).Distinct().ToArray();
        Dictionary<int, PortConflictInspector.PortOwner[]> ownersByPort = await PortConflictInspector.QueryManyAsync(requested, token);
        foreach ((int port, PortConflictInspector.PortOwner[] owners) in ownersByPort)
        {
            foreach (PortConflictInspector.PortOwner owner in owners)
            {
                if (includeOwned || !IsExpectedManagedCore(owner, profile)) { conflicts.TryAdd(owner.Pid, (owner, port)); }
            }
        }

        return conflicts;
    }

    /// <summary>最多等待六秒刷新退出 PID 的端口表；新占用者返回给界面重新确认；Codex，2026-11-14。</summary>
    private async Task<Dictionary<int, (PortConflictInspector.PortOwner Owner, int Port)>> WaitForApplyPortConflictsAsync(InstanceProfile profile, CancellationToken token)
    {
        long deadline = Environment.TickCount64 + 6000;
        while (true)
        {
            long remaining = deadline - Environment.TickCount64;
            if (remaining <= 0) { throw new TimeoutException("端口仍被监听，但六秒内无法核实新的占用者；没有结束未确认的进程。"); }
            using CancellationTokenSource attempt = CancellationTokenSource.CreateLinkedTokenSource(token);
            attempt.CancelAfter(TimeSpan.FromMilliseconds(remaining));
            try
            {
                return await QueryApplyPortConflictsAsync(profile, attempt.Token);
            }
            catch (InvalidOperationException exception) when (exception.Message == "端口仍被占用，但无法核实占用者；请改用其他端口。")
            {
                await Task.Delay(200, token);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                throw new TimeoutException("端口仍被监听，但六秒内无法核实新的占用者；没有结束未确认的进程。");
            }
        }
    }

    /// <summary>检查配置和系统占用；只有确认后的停止与转移成功才允许继续添加。</summary>
    private async Task<bool> EnsurePortAvailableAsync(int port, string? targetInstanceId)
    {
        if (_manager is null || _busy) { return false; }
        if (_manager.Settings.Instances.Any(instance => instance.ControllerPort == port))
        {
            SetFeedback("该端口已用作控制端口，请填写其他代理端口。", true); return false;
        }

        if (_draft is not null && _draft.Id == targetInstanceId && _draft.Bindings.Any(binding => binding.PreviewPort == port))
        {
            SetFeedback("当前实例已经有这个代理端口，请直接从下拉框选择，不需要重复添加。", true); return false;
        }

        InstanceProfile? previous = _manager.Settings.Instances.FirstOrDefault(instance => instance.Id != targetInstanceId
            && instance.Bindings.Any(binding => binding.PreviewPort == port));
        PortConflictInspector.PortOwner[] owners = [];
        bool inspected = false;
        await RunOperationAsync(async (_, token) => { owners = await PortConflictInspector.QueryAsync(port, token); inspected = true; }, lockInstance: false);
        if (!inspected) { return false; }
        if (owners.Length == 0 && previous is null) { return true; }

        foreach (PortConflictInspector.PortOwner owner in owners)
        {
            string? reason = PortConflictInspector.ProtectionReason(owner, _projectRoot);
            if (reason is not null && !IsExpectedManagedCore(owner, previous))
            {
                MessageBox.Show(this, $"端口 {port} 被 PID {owner.Pid} 占用。\n{owner.ImagePath}\n\n{reason}\n请使用其他端口。", "受保护的端口占用", MessageBoxButton.OK, MessageBoxImage.Warning);
                SetFeedback("端口占用者受到保护，未结束任何进程。", true);
                return false;
            }
        }

        string details = string.Join("\n\n", owners.Select(owner => $"PID {owner.Pid}\n程序：{owner.ImagePath}\n该进程监听的端口：{string.Join(", ", owner.Ports)}"));
        string transfer = previous is null ? "" : $"该端口已配置在实例“{previous.Name}”中。继续会停止该实例的整个核心（影响它的全部端口），并移除该端口的原绑定。\n\n";
        string consequence = owners.Length == 0 ? "" : "关闭占用者会结束上面列出的整个进程，并中断它的其他端口和连接。\n\n";
        if (MessageBox.Show(this, $"代理端口 {port} 存在冲突。\n\n{transfer}{details}\n\n{consequence}确认释放此端口并继续？", "确认释放冲突端口", MessageBoxButton.YesNoCancel, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
        {
            SetFeedback("已取消释放端口，配置和进程未改变。"); return false;
        }

        bool released = false;
        await RunOperationAsync(async (_, token) =>
        {
            // 自有核心继续使用已有 PID/启动时刻/映像/参数/清单核验，不能走通用结束分支。
            if (previous is not null) { await _manager.StopInstanceAsync(previous.Id, token); }
            foreach (PortConflictInspector.PortOwner owner in owners)
            {
                if (!IsExpectedManagedCore(owner, previous)) { await PortConflictInspector.ReleaseAsync(owner, port, _projectRoot, token); }
            }

            if (PortConflictInspector.IsListening(port)) { throw new InvalidOperationException("端口仍被占用，未添加；请重新检测占用者。"); }
            if (previous is not null)
            {
                await CommitSettingsAsync(settings => settings.Instances.First(instance => instance.Id == previous.Id).Bindings.RemoveAll(binding => binding.PreviewPort == port), token);
                _appliedPortMaps.Remove(previous.Id);
            }

            released = true;
        }, lockInstance: false);
        return released;
    }

    /// <summary>识别配置所指实例的核心候选；最终停止仍由 CoreProcessManager 严格核验。</summary>
    private bool IsExpectedManagedCore(PortConflictInspector.PortOwner owner, InstanceProfile? instance)
    {
        if (instance is null || !string.Equals(owner.ImagePath, Path.Combine(_projectRoot, "mihomo.exe"), StringComparison.OrdinalIgnoreCase)) { return false; }
        return new CoreProcessManager(_projectRoot).IsVerifiedOwner(instance.Id, owner.Pid);
    }
}
