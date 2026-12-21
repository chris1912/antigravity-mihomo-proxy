using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using YamlDotNet.RepresentationModel;

namespace ProxyManager.Core;

/// <summary>协调 V2 设置、快照、候选验证、核心运行和单实例选择；Codex，2026-11-12。</summary>
public sealed class ManagerCoordinator : IDisposable
{
    /// <summary>主订阅在 Mihomo 中的稳定 provider 名称；Codex，2026-11-12。</summary>
    private const string MainProvider = "subscription";
    /// <summary>隔离目录目录加载候选使用的预览端口范围；Codex，2026-11-12。</summary>
    private const int FirstPreviewPort = 17880;
    private const int LastPreviewPort = 17999;
    /// <summary>订阅加载和配置应用总预算；Codex，2026-11-12。</summary>
    private static readonly TimeSpan ApplyBudget = TimeSpan.FromSeconds(45);
    /// <summary>节点切换控制器操作总预算；Codex，2026-11-12。</summary>
    private static readonly TimeSpan SwitchBudget = TimeSpan.FromSeconds(5);
    /// <summary>固定出口独立检查预算；Codex，2026-11-12。</summary>
    private static readonly TimeSpan PinBudget = TimeSpan.FromSeconds(20);
    /// <summary>报告和错误中的 URL 脱敏规则；Codex，2026-11-12。</summary>
    private static readonly Regex UrlRedactor = new("(?i)https?://[^\\s\\\"'<>]+", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    /// <summary>报告和错误中的凭据脱敏规则；Codex，2026-11-12。</summary>
    private static readonly Regex SecretRedactor = new("(?i)(token|authorization|password|secret|key)\\s*[:=]\\s*([^\\s,;]+)", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    /// <summary>隔离 V2 设置和数据目录的存储；Codex，2026-11-12。</summary>
    private readonly SettingsStore _store;
    /// <summary>保留最后有效版本的订阅快照缓存；Codex，2026-11-12。</summary>
    private readonly SubscriptionCache _subscriptionCache;
    /// <summary>标记缓存是否由本协调器创建；Codex，2026-11-12。</summary>
    private readonly bool _ownsSubscriptionCache;
    /// <summary>只操作经过清单验证的 Mihomo 进程管理器；Codex，2026-11-12。</summary>
    private readonly ICoreProcessManager _processManager;
    /// <summary>注入可测试的控制器客户端工厂；Codex，2026-11-12。</summary>
    private readonly Func<string, int, string, IMihomoClient> _clientFactory;
    /// <summary>通过指定实例监听器读取实际出口 IP；Codex，2026-11-12。</summary>
    private readonly Func<int, CancellationToken, Task<string>> _exitIpProbe;
    /// <summary>提供单调计时和可控超时；Codex，2026-11-12。</summary>
    private readonly TimeProvider _timeProvider;
    /// <summary>启动指定本地程序的进程入口；Codex，2026-11-12。</summary>
    private readonly ApplicationLauncher _applicationLauncher;
    /// <summary>处理基本与隔离深度节点探测；Codex，2026-11-12。</summary>
    private readonly ProbeService _probeService;
    /// <summary>按实例串行化运行时变更；Codex，2026-11-12。</summary>
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _instanceLocks = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>重用每个控制器地址对应的授权客户端；Codex，2026-11-12。</summary>
    private readonly ConcurrentDictionary<string, IMihomoClient> _clients = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>保留最新待提交的实例端口切换请求；Codex，2026-11-12。</summary>
    private readonly ConcurrentDictionary<string, string> _pendingSwitches = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>序列化所有设置内存修改与磁盘提交；Codex，2026-11-12。</summary>
    private readonly SemaphoreSlim _settingsWriteGate = new(1, 1);
    /// <summary>标记设置是否已从存储初始化；Codex，2026-11-12。</summary>
    private bool _initialized;
    /// <summary>阻止释放后的协调器继续写入；Codex，2026-11-12。</summary>
    private bool _disposed;

    /// <summary>创建所有持久化数据都留在 runtime/v2 的运行协调器；可注入控制器和进程替身；Codex，2026-11-12。</summary>
    public ManagerCoordinator(
        string projectRoot,
        SettingsStore? settingsStore = null,
        SubscriptionCache? subscriptionCache = null,
        ICoreProcessManager? processManager = null,
        Func<string, int, string, IMihomoClient>? clientFactory = null,
        Func<int, CancellationToken, Task<string>>? exitIpProbe = null,
        TimeProvider? timeProvider = null,
        ApplicationLauncher? applicationLauncher = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
        _store = settingsStore ?? new SettingsStore(projectRoot);
        _ownsSubscriptionCache = subscriptionCache is null;
        _subscriptionCache = subscriptionCache ?? new SubscriptionCache(_store.DataRoot, timeProvider: _timeProvider);
        _processManager = processManager ?? new CoreProcessManager(projectRoot);
        _clientFactory = clientFactory ?? ((_, port, secret) => new MihomoClient("http://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture), secret, timeProvider: _timeProvider));
        _exitIpProbe = exitIpProbe ?? QueryExitIpAsync;
        _applicationLauncher = applicationLauncher ?? new ApplicationLauncher();
        _probeService = new ProbeService(_store.DataRoot, _subscriptionCache, _processManager, _clientFactory, exitIpProbe, timeProvider: _timeProvider);
        return;
    }

    /// <summary>当前设置对象供 UI 读取和编辑；Codex，2026-11-12。</summary>
    public ManagerSettings Settings { get; private set; } = new();

    /// <summary>加载或安全导入 V2 设置；Codex，2026-11-12。</summary>
    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        Settings = await _store.LoadAsync(cancellationToken).ConfigureAwait(false);
        _initialized = true;
        return;
    }

    /// <summary>通过单写入闸门持久化当前设置快照；Codex，2026-11-12。</summary>
    public async Task SaveAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        await _settingsWriteGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ManagerSettings snapshot = JsonDefaults.Clone(Settings);
            await _store.SaveAsync(snapshot, cancellationToken).ConfigureAwait(false);
            return;
        }
        finally
        {
            _settingsWriteGate.Release();
        }
    }

    /// <summary>在共享写闸门内编辑并验证设置，保存成功后只替换实际改动的实例；Codex，2026-11-12。</summary>
    public async Task EditSettingsAsync(Action<ManagerSettings> edit, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(edit);
        ThrowIfDisposed();
        await _settingsWriteGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ManagerSettings candidate = JsonDefaults.Clone(Settings);
            edit(candidate);
            SettingsStore.Validate(candidate);
            await _store.SaveAsync(candidate, cancellationToken).ConfigureAwait(false);
            Dictionary<string, InstanceProfile> currentById = Settings.Instances.ToDictionary(static instance => instance.Id, StringComparer.OrdinalIgnoreCase);
            List<InstanceProfile> reconciled = [];
            foreach (InstanceProfile proposed in candidate.Instances)
            {
                if (currentById.TryGetValue(proposed.Id, out InstanceProfile? current) && InstancesEqual(current, proposed))
                {
                    reconciled.Add(current);
                }
                else
                {
                    reconciled.Add(proposed);
                }
            }

            Settings.SchemaVersion = candidate.SchemaVersion;
            Settings.Instances = reconciled;
            _initialized = true;
            return;
        }
        finally
        {
            _settingsWriteGate.Release();
        }
    }

    /// <summary>用同一全局写闸门原子完成内存修改、设置克隆、持久化和失败恢复；Codex，2026-11-12。</summary>
    private async Task CommitSettingsChangeAsync(Action apply, Action rollback, CancellationToken cancellationToken, bool retainInMemoryOnFailure = false)
    {
        await _settingsWriteGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        bool changed = false;
        try
        {
            apply();
            changed = true;
            ManagerSettings snapshot = JsonDefaults.Clone(Settings);
            await _store.SaveAsync(snapshot, cancellationToken).ConfigureAwait(false);
            return;
        }
        catch
        {
            if (changed && !retainInMemoryOnFailure)
            {
                rollback();
            }

            throw;
        }
        finally
        {
            _settingsWriteGate.Release();
        }
    }

    /// <summary>只清除在已成功读取的对应订阅中消失的选择，端口与两跳配置原样保留。Codex，2026-10-17。</summary>
    internal static void ClearMissingSelections(InstanceProfile profile, List<NodeInfo> nodes)
    {
        var names = nodes.Select(node => node.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var binding in profile.Bindings)
        {
            if (binding.Chain is not { Enabled: true } chain)
            {
                if (!string.IsNullOrWhiteSpace(profile.SubscriptionUrl) && !names.Contains(binding.Node)) { binding.Node = ""; }
                continue;
            }
            if (chain.FrontMode == "subscription" && !names.Contains(chain.FrontNode)) { chain.FrontNode = ""; }
            if (chain.LandingMode == "subscription" && !names.Contains($"[{ConfigGenerator.LandingProvider(binding)}] {chain.LandingNode}"))
            {
                chain.LandingNode = "";
            }
        }
        return;
    }

    /// <summary>缓存仅用于决定是否重新读取，不能直接据此删除用户选择。Codex，2026-10-17。</summary>
    internal static bool HasMissingSelections(InstanceProfile profile)
    {
        var copy = JsonDefaults.Clone(profile);
        ClearMissingSelections(copy, profile.CachedNodes);
        return copy.ActiveBindings.Count() != profile.ActiveBindings.Count();
    }

    /// <summary>目录和端口选择在同一次设置写入中更新，写入失败还原原对象。Codex，2026-10-17。</summary>
    private async Task SaveCatalogAsync(InstanceProfile instance, List<NodeInfo> nodes, CancellationToken token)
    {
        if (nodes.Count == 0) { throw new InvalidDataException("订阅未返回节点，已保留原绑定。"); }
        var previous = instance.Bindings;
        var oldNodes = instance.CachedNodes;
        var edited = JsonDefaults.Clone(instance);
        ClearMissingSelections(edited, nodes);
        await CommitSettingsChangeAsync(
            () => { instance.Bindings = edited.Bindings; instance.CachedNodes = nodes; },
            () => { instance.Bindings = previous; instance.CachedNodes = oldNodes; }, token).ConfigureAwait(false);
        return;
    }

    internal static string IdleSummary(InstanceProfile instance)
    {
        var idle = instance.Bindings.Where(item => !item.IsAssigned).Select(item => item.PreviewPort).ToArray();
        return idle.Length == 0 ? "" : $"未指派端口 {string.Join("、", idle)} 将跳过监听。";
    }

    private static void RequireAssigned(PortBinding binding)
    {
        if (!binding.IsAssigned) { throw new InvalidOperationException($"端口 {binding.PreviewPort} 未指派，请选择节点并应用实例。"); }
        return;
    }

    /// <summary>读取订阅目录，不应用业务端口或要求旧节点仍存在；Codex，2026-11-12。</summary>
    public async Task<OperationResult> LoadSubscriptionAsync(string instanceId, bool forceRefresh, IProgress<OperationProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        return await ProcessSubscriptionAsync(instanceId, forceRefresh, false, progress, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>共享下载与候选验证，仅明确应用时才改变业务核心；Codex，2026-11-12。</summary>
    private async Task<OperationResult> ProcessSubscriptionAsync(string instanceId, bool forceRefresh, bool apply, IProgress<OperationProgress>? progress, CancellationToken cancellationToken)
    {
        string operationId = Guid.NewGuid().ToString("N");
        long started = _timeProvider.GetTimestamp();
        using CancellationTokenSource timeout = new(ApplyBudget, _timeProvider);
        using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        SemaphoreSlim instanceLock = GetInstanceLock(instanceId);
        try
        {
            await instanceLock.WaitAsync(linked.Token).ConfigureAwait(false);
            try
            {
                InstanceProfile instance = GetInstance(instanceId);
                RequireMutable(instance);
                if (apply && !forceRefresh)
                {
                    ValidateSelectionsForApply(instance);
                }

                Report(progress, operationId, "snapshot", forceRefresh ? "正在直接刷新订阅快照" : "正在读取已缓存订阅快照", started);
                IReadOnlyDictionary<string, SubscriptionSnapshot> snapshots = await LoadSnapshotsAsync(instance, forceRefresh, linked.Token).ConfigureAwait(false);
                if (apply) { return await ApplySnapshotsAsync(instance, snapshots, progress, operationId, started, linked.Token, cancellationToken, timeout.Token, forceRefresh).ConfigureAwait(false); }
                try
                {
                    List<NodeInfo> nodes = await ValidateCandidateAsync(instance, snapshots, progress, operationId, started, linked.Token, catalogOnly: true).ConfigureAwait(false);
                    if (nodes.Count == 0) { throw new InvalidDataException("订阅没有返回可选择的节点，请检查订阅格式"); }
                    await SaveCatalogAsync(instance, nodes, linked.Token).ConfigureAwait(false);
                    await PromoteSnapshotsAsync(snapshots, linked.Token).ConfigureAwait(false);
                    return new OperationResult(true, "Loaded", $"已加载 {nodes.Count} 个节点。{IdleSummary(instance)}请指派节点后应用实例。");
                }
                catch
                {
                    await RejectSnapshotsAsync(snapshots).ConfigureAwait(false);
                    throw;
                }
            }
            finally
            {
                instanceLock.Release();
            }
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            return new OperationResult(false, "Timeout", "订阅操作超时（超过 45 秒），请检查网络连接或节点状态");
        }
        catch (OperationCanceledException) when (!linked.IsCancellationRequested)
        {
            return new OperationResult(false, "Timeout", "订阅内部请求超时，请稍后重试");
        }
        catch (OperationCanceledException)
        {
            return new OperationResult(false, "Cancelled", "订阅操作已取消");
        }
        catch (Exception exception)
        {
            return new OperationResult(false, "Failed", SafeFailureMessage(exception));
        }
    }

    /// <summary>使用当前缓存快照验证并应用实例配置；Codex，2026-11-12。</summary>
    public async Task<OperationResult> ApplyInstanceAsync(string instanceId, IProgress<OperationProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        return await ProcessSubscriptionAsync(instanceId, false, true, progress, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>在同一实例锁内强制刷新并应用同一份快照；Codex，2026-12-06。</summary>
    internal async Task<OperationResult> RefreshAndApplySubscriptionAsync(string instanceId, IProgress<OperationProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        return await ProcessSubscriptionAsync(instanceId, true, true, progress, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>比较缓存与已应用原文并只读核验控制器，不访问业务网站；Codex，2026-12-06。</summary>
    internal async Task<string> GetSubscriptionSyncStatusAsync(string instanceId, CancellationToken cancellationToken = default)
    {
        SemaphoreSlim gate = GetInstanceLock(instanceId);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            InstanceProfile instance = GetInstance(instanceId);
            if (instance.NeedsReconcile || string.IsNullOrWhiteSpace(instance.AppliedConfigPath) || !File.Exists(instance.AppliedConfigPath)) { return "订阅状态未核实"; }
            IReadOnlyList<string> urls = RequiredSubscriptionUrls(instance, activeOnly: true);
            if (urls.Count == 0) { return "订阅状态未核实"; }
            Dictionary<string, SubscriptionSnapshot> snapshots = new(StringComparer.Ordinal);
            foreach (string url in urls)
            {
                SubscriptionSnapshot? snapshot = await _subscriptionCache.ReadCurrentSnapshotAsync(url, cancellationToken).ConfigureAwait(false);
                if (snapshot is null) { return "订阅状态未核实"; }
                snapshots[url] = snapshot;
            }
            string secretPath = Path.Combine(_store.GetInstanceDirectory(instance.Id), "controller.secret");
            string secret = (await File.ReadAllTextAsync(secretPath, Encoding.UTF8, cancellationToken).ConfigureAwait(false)).Trim();
            if (Convert.FromBase64String(secret).Length < 32 || !ConfigGenerator.MatchesAppliedConfig(instance, secret)) { return "订阅状态未核实"; }
            IMihomoClient client = GetClient(instance.Id, instance.ControllerPort, secret);
            await VerifyControllerVersionAsync(client, cancellationToken).ConfigureAwait(false);
            await VerifyProvidersAsync(client, instance, cancellationToken).ConfigureAwait(false);
            await VerifyCurrentSelectionsAsync(client, instance, cancellationToken).ConfigureAwait(false);
            bool currentMatches = SnapshotContentsMatch(instance, snapshots);
            Dictionary<string, SubscriptionSnapshot> pending = new(snapshots, StringComparer.Ordinal);
            bool hasPending = false;
            foreach (string url in urls)
            {
                SubscriptionSnapshot? snapshot = await _subscriptionCache.ReadPendingSnapshotAsync(url, cancellationToken).ConfigureAwait(false);
                if (snapshot is not null) { pending[url] = snapshot; hasPending = true; }
            }
            if (hasPending && (!currentMatches || !SnapshotContentsMatch(instance, pending))) { return "订阅状态未核实"; }
            return currentMatches ? "新订阅已应用" : "有新订阅，当前端口仍使用旧版";
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return "订阅状态未核实";
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>接管外部端口前完整验证候选，失败时原占用者继续运行；Codex，2026-11-14。</summary>
    public async Task<OperationResult> ValidateProfileForApplyAsync(InstanceProfile profile, IProgress<OperationProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        using CancellationTokenSource timeout = new(ApplyBudget, _timeProvider);
        using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        IReadOnlyDictionary<string, SubscriptionSnapshot>? snapshots = null;
        SemaphoreSlim gate = GetInstanceLock(profile.Id);
        bool entered = false;
        try
        {
            await gate.WaitAsync(linked.Token).ConfigureAwait(false);
            entered = true;
            InstanceProfile candidate = JsonDefaults.Clone(profile);
            RequireMutable(candidate);
            ValidateSelectionsForApply(candidate);
            snapshots = await LoadSnapshotsAsync(candidate, false, linked.Token).ConfigureAwait(false);
            if (snapshots.Count > 0 && (!AppliedSnapshotsMatch(candidate, snapshots) || HasMissingSelections(candidate)))
            {
                var nodes = await ValidateCandidateAsync(candidate, snapshots, progress, Guid.NewGuid().ToString("N"), _timeProvider.GetTimestamp(), linked.Token, catalogOnly: true).ConfigureAwait(false);
                var requested = candidate.ActiveBindings.Select(item => item.Id).ToArray();
                ClearMissingSelections(candidate, nodes);
                if (!requested.SequenceEqual(candidate.ActiveBindings.Select(item => item.Id)))
                {
                    throw new InvalidDataException(IdleSummary(candidate) + "请先加载订阅更新绑定，再应用实例。");
                }
            }
            _ = await ValidateCandidateAsync(candidate, snapshots, progress, Guid.NewGuid().ToString("N"), _timeProvider.GetTimestamp(), linked.Token).ConfigureAwait(false);
            await PromoteSnapshotsAsync(snapshots, linked.Token).ConfigureAwait(false);
            return new OperationResult(true, "Validated", "候选配置已验证；尚未停止占用者或改变业务监听");
        }
        catch (OperationCanceledException)
        {
            if (snapshots is not null) { await RejectSnapshotsAsync(snapshots).ConfigureAwait(false); }
            return new OperationResult(false, cancellationToken.IsCancellationRequested ? "Cancelled" : "Timeout", "接管前验证已取消或超时，原进程保持运行");
        }
        catch (Exception exception)
        {
            if (snapshots is not null) { await RejectSnapshotsAsync(snapshots).ConfigureAwait(false); }
            return new OperationResult(false, "Failed", "接管前验证失败，未关闭占用者：" + SafeFailureMessage(exception));
        }
        finally
        {
            if (entered) { gate.Release(); }
        }
    }

    /// <summary>无配置重载地切换一个绑定，并在提交前确认读回和固定出口；Codex，2026-11-12。</summary>
    public async Task<OperationResult> SwitchPortAsync(string instanceId, string bindingId, string node, IProgress<OperationProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        InstanceProfile initialInstance;
        try
        {
            initialInstance = GetInstance(instanceId);
        }
        catch (Exception exception)
        {
            return new OperationResult(false, "Failed", SafeFailureMessage(exception));
        }

        string operationId = Guid.NewGuid().ToString("N");
        long started = _timeProvider.GetTimestamp();
        bool requiresPinCandidate = !string.IsNullOrWhiteSpace(initialInstance.ExpectedExitIp);
        TimeSpan operationBudget = requiresPinCandidate ? SwitchBudget + PinBudget : SwitchBudget;
        using CancellationTokenSource operationTimeout = new(operationBudget, _timeProvider);
        using CancellationTokenSource operationLinked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, operationTimeout.Token);
        string pendingKey = instanceId + ":" + bindingId;
        _pendingSwitches[pendingKey] = operationId;
        SemaphoreSlim instanceLock = GetInstanceLock(instanceId);
        bool entered = false;
        try
        {
            await instanceLock.WaitAsync(operationLinked.Token).ConfigureAwait(false);
            entered = true;
            InstanceProfile instance = GetInstance(instanceId);
            RequireMutable(instance);
            if (requiresPinCandidate != !string.IsNullOrWhiteSpace(instance.ExpectedExitIp))
            {
                return new OperationResult(false, "SettingsChanged", "固定出口设置在排队期间发生变化，请重试切换");
            }

            PortBinding binding = FindBinding(instance, bindingId);
            RequireAssigned(binding);
            if (string.IsNullOrWhiteSpace(instance.AppliedConfigPath) || !File.Exists(instance.AppliedConfigPath))
            {
                return new OperationResult(false, "NotApplied", "先应用一次经过验证的实例配置");
            }

            (string groupName, string selection, Func<string> readStored, Action<string> writeStored) = ResolveSwitch(instance, binding, node);
            if (requiresPinCandidate)
            {
                using CancellationTokenSource pinTimeout = new(PinBudget, _timeProvider);
                using CancellationTokenSource pinLinked = CancellationTokenSource.CreateLinkedTokenSource(operationLinked.Token, pinTimeout.Token);
                Report(progress, operationId, "pin-candidate", "正在隔离验证目标节点固定出口", started);
                IReadOnlyDictionary<string, SubscriptionSnapshot> snapshots = ReadAppliedProviderSnapshots(instance);
                InstanceProfile desired = JsonDefaults.Clone(instance);
                PortBinding desiredBinding = FindBinding(desired, binding.Id);
                var candidateSwitch = ResolveSwitch(desired, desiredBinding, node);
                candidateSwitch.WriteStored(node);
                try
                {
                    ProbeResult candidate = await _probeService.ProbeAsync(desired, desiredBinding, "__KEEP_SELECTION__", true, snapshots, GetInstanceSecret(instance.Id), pinLinked.Token, service: "exit").ConfigureAwait(false);
                    bool exitWasVerified = candidate.Status is "reachable" or "auth_required";
                    if (!exitWasVerified || !string.Equals(candidate.ExitIp, instance.ExpectedExitIp.Trim(), StringComparison.Ordinal))
                    {
                        string reason = string.Equals(candidate.Status, "timeout", StringComparison.Ordinal)
                            ? "目标节点固定出口校验超时，业务选择保持不变"
                            : "目标节点的隔离出口未通过固定 IP 核对；业务选择保持不变";
                        string status = string.Equals(candidate.Status, "timeout", StringComparison.Ordinal) ? "Timeout" : "PinMismatch";
                        return new OperationResult(false, status, reason);
                    }
                }
                catch (OperationCanceledException) when (!operationLinked.IsCancellationRequested)
                {
                    return new OperationResult(false, "Timeout", "目标节点固定出口校验超时，业务选择保持不变");
                }
            }

            IMihomoClient client = GetClient(instance.Id, instance.ControllerPort, GetInstanceSecret(instance.Id));
            Report(progress, operationId, "read-selection", "正在读取当前节点选择", started);
            string? oldSelection = await client.GetSelectionAsync(groupName, operationLinked.Token).ConfigureAwait(false);
            if (oldSelection is null)
            {
                if (!ClaimPendingSwitch(pendingKey, operationId))
                {
                    return new OperationResult(false, "Superseded", "更新的节点切换请求已取代此请求");
                }

                await MarkNeedsReconcileAsync(instance).ConfigureAwait(false);
                return new OperationResult(false, "NeedsReconcile", "控制器未能确认该选择组");
            }

            string oldStored = readStored();
            if (!ClaimPendingSwitch(pendingKey, operationId))
            {
                return new OperationResult(false, "Superseded", "更新的节点切换请求已取代此请求");
            }

            TimeSpan remainingSwitchBudget = requiresPinCandidate ? SwitchBudget : SwitchBudget - _timeProvider.GetElapsedTime(started);
            if (remainingSwitchBudget <= TimeSpan.Zero)
            {
                return new OperationResult(false, "Timeout", "节点切换超过五秒预算");
            }

            using CancellationTokenSource switchTimeout = new(remainingSwitchBudget, _timeProvider);
            using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(operationLinked.Token, switchTimeout.Token);
            bool changed = !string.Equals(oldSelection, selection, StringComparison.Ordinal);
            bool changeAttempted = false;
            try
            {
                if (changed)
                {
                    changeAttempted = true;
                    Report(progress, operationId, "set-selection", "正在切换指定端口的节点", started);
                    await client.SetSelectionAsync(groupName, selection, linked.Token).ConfigureAwait(false);
                    string? actual = await client.GetSelectionAsync(groupName, linked.Token).ConfigureAwait(false);
                    if (!string.Equals(actual, selection, StringComparison.Ordinal))
                    {
                        throw new InvalidDataException("控制器未确认新的节点选择");
                    }
                }

                await CommitSettingsChangeAsync(() => writeStored(node), () => writeStored(oldStored), linked.Token).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                bool restored = !changeAttempted || await RestoreSelectionAsync(client, groupName, oldSelection).ConfigureAwait(false);
                if (!restored)
                {
                    await MarkNeedsReconcileAsync(instance).ConfigureAwait(false);
                    return new OperationResult(false, "NeedsReconcile", "节点切换失败，旧选择未能读回确认");
                }

                return new OperationResult(false, exception is PinMismatchException ? "PinMismatch" : "Failed", exception is PinMismatchException ? "目标出口与固定 IP 不匹配，已恢复旧选择" : "节点切换未完成，已恢复旧选择");
            }

            if (!changed)
            {
                return new OperationResult(true, "Unchanged", "节点选择未变化；已确认控制器读回");
            }

            Report(progress, operationId, "close-connections", "正在清理明确属于该入站的旧连接", started);
            return await CloseBindingConnectionsAsync(client, binding, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (operationTimeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            return new OperationResult(false, "Timeout", "端口节点切换操作超时");
        }
        catch (OperationCanceledException) when (!operationLinked.IsCancellationRequested)
        {
            return new OperationResult(false, "Timeout", "端口切换内部请求超时");
        }
        catch (OperationCanceledException)
        {
            return new OperationResult(false, "Cancelled", "端口切换已取消");
        }
        catch (Exception exception)
        {
            return new OperationResult(false, "Failed", SafeFailureMessage(exception));
        }
        finally
        {
            if (entered)
            {
                instanceLock.Release();
            }

            RemovePendingSwitch(pendingKey, operationId);
        }
    }

    /// <summary>执行不切换业务选择的节点探测；业务模式由独立临时核心运行；Codex，2026-11-12。</summary>
    public async Task<ProbeResult> ProbeAsync(string instanceId, string bindingId, string node, bool deep, IProgress<OperationProgress>? progress = null, CancellationToken cancellationToken = default, string? service = null)
    {
        long started = _timeProvider.GetTimestamp();
        bool businessProbe = deep || service is not null;
        TimeSpan operationBudget = businessProbe ? PinBudget : TimeSpan.FromSeconds(12);
        using CancellationTokenSource timeout = new(operationBudget, _timeProvider);
        using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        SemaphoreSlim instanceLock = GetInstanceLock(instanceId);
        bool entered = false;
        try
        {
            await instanceLock.WaitAsync(linked.Token).ConfigureAwait(false);
            entered = true;
            InstanceProfile instance = GetInstance(instanceId);
            RequireMutable(instance);
            PortBinding binding = FindBinding(instance, bindingId);
            // 诊断只能运行隔离候选，不得因历史配置存在而拉起业务核心撞占用端口；Codex，2026-11-14。
            instance = JsonDefaults.Clone(instance);
            binding = instance.Bindings.First(item => item.Id == bindingId);
            instance.AppliedConfigPath = "";
            Report(progress, Guid.NewGuid().ToString("N"), businessProbe ? "deep-probe" : "probe", businessProbe ? "正在隔离核心中验证业务端点" : "正在探测节点延迟", started);
            IReadOnlyDictionary<string, SubscriptionSnapshot> snapshots = await LoadSnapshotsAsync(instance, false, linked.Token).ConfigureAwait(false);
            return await _probeService.ProbeAsync(instance, binding, node, deep, snapshots, "", linked.Token, service).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return new ProbeResult("timeout", "节点探测超时或已取消", null, "");
        }
        catch (Exception exception)
        {
            return new ProbeResult("probe_error", SafeFailureMessage(exception), null, "");
        }
        finally
        {
            if (entered)
            {
                instanceLock.Release();
            }
        }
    }

    /// <summary>停止 V2 自有核心，不修改其他设置或进程；Codex，2026-11-12。</summary>
    public async Task StopInstanceAsync(string instanceId, CancellationToken cancellationToken = default)
    {
        SemaphoreSlim instanceLock = GetInstanceLock(instanceId);
        await instanceLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _ = GetInstance(instanceId);
            await _processManager.StopAsync(instanceId, cancellationToken).ConfigureAwait(false);
            return;
        }
        finally
        {
            instanceLock.Release();
        }
    }

    /// <summary>停止用户确认且仍与运行清单一致的自有核心；Codex，2026-12-06。</summary>
    internal async Task StopConfirmedInstanceAsync(string instanceId, int expectedPid, long expectedStartTicks, CancellationToken cancellationToken)
    {
        SemaphoreSlim gate = GetInstanceLock(instanceId);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _ = GetInstance(instanceId);
            if (_processManager is not CoreProcessManager core) { throw new InvalidOperationException("无法核实自有核心，未结束进程。"); }
            await core.StopExpectedAsync(instanceId, expectedPid, expectedStartTicks, cancellationToken).ConfigureAwait(false);
            return;
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>恢复自有核心并逐组确认持久选择；只有完全读回后才解除写锁；Codex，2026-11-12。</summary>
    public async Task ReconcileAsync(string instanceId, CancellationToken cancellationToken = default)
    {
        long started = _timeProvider.GetTimestamp();
        using CancellationTokenSource timeout = new(ApplyBudget, _timeProvider);
        using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        SemaphoreSlim instanceLock = GetInstanceLock(instanceId);
        await instanceLock.WaitAsync(linked.Token).ConfigureAwait(false);
        InstanceProfile? instance = null;
        bool productionTouched = false;
        try
        {
            instance = GetInstance(instanceId);
            if (string.IsNullOrWhiteSpace(instance.AppliedConfigPath) || !File.Exists(instance.AppliedConfigPath))
            {
                throw new InvalidOperationException("没有可供恢复的已验证配置");
            }

            VerifyAppliedConfigMatches(instance);
            IReadOnlyDictionary<string, SubscriptionSnapshot> snapshots = ReadAppliedProviderSnapshots(instance);
            _ = await ValidateCandidateAsync(instance, snapshots, null, Guid.NewGuid().ToString("N"), started, linked.Token).ConfigureAwait(false);
            await _processManager.ReconcileAsync(instance, instance.AppliedConfigPath, linked.Token).ConfigureAwait(false);
            productionTouched = true;
            IMihomoClient client = GetClient(instance.Id, instance.ControllerPort, GetInstanceSecret(instance.Id));
            await VerifyControllerVersionAsync(client, linked.Token).ConfigureAwait(false);
            await client.ApplyConfigAsync(instance.AppliedConfigPath, linked.Token, RemainingBudget(ApplyBudget, started)).ConfigureAwait(false);
            await VerifyProvidersAsync(client, instance, linked.Token).ConfigureAwait(false);
            await VerifyAndApplySelectionsAsync(client, instance, linked.Token).ConfigureAwait(false);
            await VerifyExpectedExitIpsAsync(instance, linked.Token).ConfigureAwait(false);
            await CommitSettingsChangeAsync(() => instance.NeedsReconcile = false, () => instance.NeedsReconcile = true, linked.Token).ConfigureAwait(false);
            return;
        }
        catch (PinMismatchException)
        {
            bool stopped = false;
            if (productionTouched && instance is not null)
            {
                try
                {
                    using CancellationTokenSource stopTimeout = new(TimeSpan.FromSeconds(5), _timeProvider);
                    await _processManager.StopAsync(instance.Id, stopTimeout.Token).ConfigureAwait(false);
                    stopped = true;
                }
                catch (Exception)
                {
                    // 状态仍锁定；不尝试触碰身份无法确认的进程。
                }
            }

            if (instance is not null)
            {
                await MarkNeedsReconcileAsync(instance).ConfigureAwait(false);
            }

            throw new InvalidOperationException(stopped ? "固定出口核对失败；自有核心已停止，实例仍锁定写操作" : "固定出口核对失败；核心停止状态未能确认，实例仍锁定写操作");
        }
        catch
        {
            if (productionTouched && instance is not null)
            {
                await MarkNeedsReconcileAsync(instance).ConfigureAwait(false);
            }

            throw new InvalidOperationException("V2 核心恢复未完成；实例仍锁定写操作");
        }
        finally
        {
            instanceLock.Release();
        }
    }

    /// <summary>优先读取最新已加载目录，避免尚未重载的旧核心覆盖新订阅；没有目录时才读取 provider；Codex，2026-11-12。</summary>
    public async Task<List<NodeInfo>> GetNodesAsync(string instanceId, CancellationToken cancellationToken = default)
    {
        SemaphoreSlim instanceLock = GetInstanceLock(instanceId);
        await instanceLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            InstanceProfile instance = GetInstance(instanceId);
            if (instance.CachedNodes.Count > 0) { return instance.CachedNodes.ToList(); }
            if (string.IsNullOrWhiteSpace(instance.AppliedConfigPath) || !File.Exists(instance.AppliedConfigPath))
            {
                return instance.CachedNodes.ToList();
            }

            IMihomoClient client = GetClient(instance.Id, instance.ControllerPort, GetInstanceSecret(instance.Id));
            List<NodeInfo> nodes = await ReadAvailableNodesAsync(client, instance, cancellationToken).ConfigureAwait(false);
            List<NodeInfo> previousNodes = instance.CachedNodes;
            try
            {
                await CommitSettingsChangeAsync(() => instance.CachedNodes = nodes, () => instance.CachedNodes = previousNodes, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // 节点结果仍可返回；缓存持久化失败不改变运行核心。
            }

            return nodes;
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return GetInstance(instanceId).CachedNodes.ToList();
        }
        finally
        {
            instanceLock.Release();
        }
    }

    /// <summary>生成不含订阅地址、控制密钥或连接 ID 的实例状态报告；Codex，2026-11-12。</summary>
    public async Task<string> GetConnectionReportAsync(string instanceId, CancellationToken cancellationToken = default)
    {
        SemaphoreSlim instanceLock = GetInstanceLock(instanceId);
        bool entered = false;
        try
        {
            await instanceLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            entered = true;
            InstanceProfile instance = GetInstance(instanceId);
            IMihomoClient client = GetClient(instance.Id, instance.ControllerPort, GetInstanceSecret(instance.Id));
            string version = await client.GetVersionAsync(cancellationToken).ConfigureAwait(false);
            IReadOnlyList<MihomoConnection> connections = await client.GetConnectionsAsync(cancellationToken).ConfigureAwait(false);
            StringBuilder report = new();
            report.AppendLine("V2 实例连接状态");
            report.Append("实例: ").AppendLine(SafeLine(instance.Name));
            report.Append("核心: ").AppendLine(SafeLine(version));
            report.Append("控制器端口: ").AppendLine(instance.ControllerPort.ToString(CultureInfo.InvariantCulture));
            report.Append("固定出口: ").AppendLine(string.IsNullOrWhiteSpace(instance.ExpectedExitIp) ? "未设置" : SafeLine(instance.ExpectedExitIp));
            foreach (PortBinding binding in instance.Bindings)
            {
                if (!binding.IsAssigned)
                {
                    report.AppendLine($"端口 {binding.PreviewPort} 未指派，应用时跳过。");
                    continue;
                }
                string? selected = await client.GetSelectionAsync(binding.GroupName, cancellationToken).ConfigureAwait(false);
                int owned = connections.Count(connection => MihomoClient.IsOwnedConnection(connection, binding));
                report.Append("127.0.0.1:").Append(binding.PreviewPort.ToString(CultureInfo.InvariantCulture)).Append(" -> ").Append(SafeLine(selected ?? "未读回"));
                report.Append(" | 明确归属连接: ").AppendLine(owned.ToString(CultureInfo.InvariantCulture));
            }

            string result = report.ToString();
            return UrlRedactor.Replace(SecretRedactor.Replace(result, "$1=[REDACTED]"), "[URL]");
        }
        catch (OperationCanceledException)
        {
            return "V2 实例连接状态\n读取已取消";
        }
        catch (Exception)
        {
            return "V2 实例连接状态\n控制器暂不可读；报告未包含订阅凭据";
        }
        finally
        {
            if (entered)
            {
                instanceLock.Release();
            }
        }
    }

    /// <summary>按配置启动目标程序；固定出口检查完成后立即释放实例锁；Codex，2026-11-12。</summary>
    public async Task<int> LaunchAsync(string instanceId, string bindingId, string[] args, CancellationToken cancellationToken = default)
    {
        SemaphoreSlim instanceLock = GetInstanceLock(instanceId);
        await instanceLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        bool releasedByLauncher = false;
        try
        {
            InstanceProfile instance = GetInstance(instanceId);
            RequireMutable(instance);
            PortBinding binding = FindBinding(instance, bindingId);
            RequireAssigned(binding);
            if (string.IsNullOrWhiteSpace(instance.AppliedConfigPath) || !File.Exists(instance.AppliedConfigPath))
            {
                throw new InvalidOperationException("先应用一次经过验证的实例配置");
            }

            VerifyAppliedConfigMatches(instance);
            await _processManager.EnsureRunningAsync(instance, instance.AppliedConfigPath, cancellationToken).ConfigureAwait(false);
            IMihomoClient client = GetClient(instance.Id, instance.ControllerPort, GetInstanceSecret(instance.Id));
            await VerifyControllerVersionAsync(client, cancellationToken).ConfigureAwait(false);
            await VerifyProvidersAsync(client, instance, cancellationToken).ConfigureAwait(false);
            await VerifyCurrentSelectionsAsync(client, instance, cancellationToken).ConfigureAwait(false);
            await VerifyPreviewListenersAsync(instance, cancellationToken).ConfigureAwait(false);
            await EnsurePinnedExitAsync(instance, binding, cancellationToken).ConfigureAwait(false);
            int exitCode = await _applicationLauncher.LaunchAsync(instance, binding, args, cancellationToken, () =>
            {
                instanceLock.Release();
                releasedByLauncher = true;
            }).ConfigureAwait(false);
            return exitCode;
        }
        finally
        {
            if (!releasedByLauncher)
            {
                instanceLock.Release();
            }
        }
    }

    /// <summary>验证候选配置、应用生产配置并提交快照和设置；任何失败都尝试精确回滚；Codex，2026-11-12。</summary>
    private async Task<OperationResult> ApplySnapshotsAsync(InstanceProfile instance, IReadOnlyDictionary<string, SubscriptionSnapshot> snapshots, IProgress<OperationProgress>? progress, string operationId, long started, CancellationToken cancellationToken, CancellationToken callerCancellationToken, CancellationToken timeoutToken, bool refreshCatalog)
    {
        try
        {
            InstanceProfile stored = instance;
            bool sameSources = AppliedSnapshotsMatch(instance, snapshots);
            bool catalogUpdated = (!sameSources || refreshCatalog || HasMissingSelections(instance)) && snapshots.Count > 0;
            if (catalogUpdated)
            {
                // 只以本次快照的实际解析结果解除失效绑定，不能凭上次缓存猜测。Codex，2026-10-17。
                var catalog = await ValidateCandidateAsync(instance, snapshots, progress, operationId, started, cancellationToken, catalogOnly: true).ConfigureAwait(false);
                // 应用期间先编辑副本，配置验证失败时不把中间状态写回持久设置。
                if (catalog.Count == 0) { throw new InvalidDataException("订阅未返回节点，已保留原绑定。"); }
                instance = JsonDefaults.Clone(stored);
                ClearMissingSelections(instance, catalog);
                instance.CachedNodes = catalog;
                if (!instance.ActiveBindings.Any())
                {
                    await SaveCatalogAsync(stored, catalog, cancellationToken).ConfigureAwait(false);
                    await PromoteSnapshotsAsync(snapshots, cancellationToken).ConfigureAwait(false);
                    return new OperationResult(false, "NeedsAssignment", "已加载新订阅，所有端口均未指派。请选择节点后再应用，原监听保持不变。");
                }
            }
            bool unchanged = sameSources && ConfigGenerator.MatchesAppliedConfig(instance, GetInstanceSecret(instance.Id));
            if (unchanged)
            {
                Report(progress, operationId, "verify-current", "配置结构未变化，正在核对运行状态", started);
                await _processManager.EnsureRunningAsync(instance, instance.AppliedConfigPath, cancellationToken).ConfigureAwait(false);
                IMihomoClient existingClient = GetClient(instance.Id, instance.ControllerPort, GetInstanceSecret(instance.Id));
                await VerifyControllerVersionAsync(existingClient, cancellationToken).ConfigureAwait(false);
                await VerifyProvidersAsync(existingClient, instance, cancellationToken).ConfigureAwait(false);
                bool selectionsApplied = true;
                try
                {
                    await VerifyAndApplySelectionsAsync(existingClient, instance, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception failure) when (!cancellationToken.IsCancellationRequested && failure is HttpRequestException or InvalidDataException)
                {
                    // 订阅刷新后若新选中的节点尚未写入当前 generation，回退到重建候选配置；Codex，2026-11-13。
                    selectionsApplied = false;
                }

                if (selectionsApplied)
                {
                    await VerifyExpectedExitIpsAsync(instance, cancellationToken).ConfigureAwait(false);
                    if (catalogUpdated)
                    {
                        await SaveCatalogAsync(stored, instance.CachedNodes, cancellationToken).ConfigureAwait(false);
                    }
                    await PromoteSnapshotsAsync(snapshots, cancellationToken).ConfigureAwait(false);
                    TryDeleteLegacyFingerprint(Path.Combine(_store.GetInstanceDirectory(instance.Id), "applied.sha256"));
                    return new OperationResult(true, "Unchanged", "核心和选择组已读回确认。" + IdleSummary(instance));
                }
            }

            Report(progress, operationId, "candidate-config", "正在生成隔离候选配置", started);
            _ = await ValidateCandidateAsync(instance, snapshots, progress, operationId, started, cancellationToken).ConfigureAwait(false);
            string oldConfigPath = instance.AppliedConfigPath;
            // 停止后直接启动新配置，避免旧配置短暂重新占用已经闲置的端口。
            if (_processManager is CoreProcessManager core && !core.HasRunningOwner(instance.Id)) { oldConfigPath = ""; }
            ConfigTopology? oldTopology = !string.IsNullOrWhiteSpace(oldConfigPath) && File.Exists(oldConfigPath)
                ? ReadConfigTopology(oldConfigPath)
                : null;
            string productionConfigPath = ConfigGenerator.Generate(instance, _store.GetInstanceDirectory(instance.Id), GetInstanceSecret(instance.Id), snapshots);
            if (!File.Exists(productionConfigPath))
            {
                throw new FileNotFoundException("生产配置生成失败");
            }

            string newConfigPath = productionConfigPath;
            IMihomoClient? client = null;
            Dictionary<string, string?> oldSelections = [];
            bool oldStateCaptured = false;
            bool productionStarted = false;
            bool newConfigAttempted = false;
            try
            {
                string initialConfig = !string.IsNullOrWhiteSpace(oldConfigPath) && File.Exists(oldConfigPath) && ConfigUsesControllerPort(oldConfigPath, instance.ControllerPort)
                    ? oldConfigPath
                    : newConfigPath;
                newConfigAttempted = !string.Equals(initialConfig, oldConfigPath, StringComparison.OrdinalIgnoreCase);
                await _processManager.EnsureRunningAsync(instance, initialConfig, cancellationToken).ConfigureAwait(false);
                productionStarted = true;
                client = GetClient(instance.Id, instance.ControllerPort, GetInstanceSecret(instance.Id));
                await VerifyControllerVersionAsync(client, cancellationToken).ConfigureAwait(false);
                if (oldTopology is not null && string.Equals(initialConfig, oldConfigPath, StringComparison.OrdinalIgnoreCase))
                {
                    oldSelections = await CaptureSelectionsAsync(client, oldTopology.GroupNames, cancellationToken).ConfigureAwait(false);
                    oldStateCaptured = true;
                }

                Report(progress, operationId, "apply-config", "正在加载已验证的不可变配置", started);
                newConfigAttempted = true;
                await client.ApplyConfigAsync(newConfigPath, cancellationToken, RemainingBudget(ApplyBudget, started)).ConfigureAwait(false);
                await VerifyProvidersAsync(client, instance, cancellationToken).ConfigureAwait(false);
                await VerifyAndApplySelectionsAsync(client, instance, cancellationToken).ConfigureAwait(false);
                await VerifyExpectedExitIpsAsync(instance, cancellationToken).ConfigureAwait(false);
                string previousPath = stored.AppliedConfigPath;
                var previousNodes = stored.CachedNodes;
                var previousBindings = stored.Bindings;
                await CommitSettingsChangeAsync(
                    () => { stored.AppliedConfigPath = newConfigPath; stored.Bindings = instance.Bindings; stored.CachedNodes = instance.CachedNodes; },
                    () => { stored.AppliedConfigPath = previousPath; stored.Bindings = previousBindings; stored.CachedNodes = previousNodes; },
                    cancellationToken).ConfigureAwait(false);
            }
            catch (Exception failure)
            {
                bool recovered = await TryRollbackConfigurationAsync(instance, client, oldConfigPath, oldTopology, oldSelections, oldStateCaptured, productionStarted, newConfigAttempted).ConfigureAwait(false);
                if (!recovered)
                {
                    await MarkNeedsReconcileAsync(stored).ConfigureAwait(false);
                    await RejectSnapshotsAsync(snapshots).ConfigureAwait(false);
                    return new OperationResult(false, "NeedsReconcile", "配置应用状态未知；已锁定后续写操作。失败原因：" + SafeFailureMessage(failure));
                }

                await RejectSnapshotsAsync(snapshots).ConfigureAwait(false);
                return new OperationResult(false, "RolledBack", "新配置未完成验证或保存；旧配置与选择已恢复。失败原因：" + SafeFailureMessage(failure));
            }

            bool cacheWarning = false;
            try
            {
                await PromoteSnapshotsAsync(snapshots, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception)
            {
                cacheWarning = true;
            }

            TryDeleteLegacyFingerprint(Path.Combine(_store.GetInstanceDirectory(instance.Id), "applied.sha256"));
            Report(progress, operationId, "complete", cacheWarning ? "核心已应用，缓存索引更新待重试" : "实例配置已应用并读回确认", started);
            return new OperationResult(true, cacheWarning ? "AppliedWithCacheWarning" : "Applied", (cacheWarning ? "配置已生效，快照索引暂未写入。" : "配置已验证并应用。") + IdleSummary(instance));
        }
        catch (OperationCanceledException) when (timeoutToken.IsCancellationRequested && !callerCancellationToken.IsCancellationRequested)
        {
            await RejectSnapshotsAsync(snapshots).ConfigureAwait(false);
            return new OperationResult(false, "Timeout", "实例配置操作超时（超过 45 秒），请检查订阅连接或当前节点链路");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            await RejectSnapshotsAsync(snapshots).ConfigureAwait(false);
            return new OperationResult(false, "Timeout", "实例配置内部请求超时，请检查当前节点或代理链路");
        }
        catch (OperationCanceledException)
        {
            await RejectSnapshotsAsync(snapshots).ConfigureAwait(false);
            return new OperationResult(false, "Cancelled", "实例配置操作已取消");
        }
        catch (Exception exception)
        {
            await RejectSnapshotsAsync(snapshots).ConfigureAwait(false);
            return new OperationResult(false, "Failed", SafeFailureMessage(exception));
        }
    }

    /// <summary>生成隔离目录和端口的候选配置，确认核心版本、provider、选择及出口；Codex，2026-11-12。</summary>
    private async Task<List<NodeInfo>> ValidateCandidateAsync(InstanceProfile source, IReadOnlyDictionary<string, SubscriptionSnapshot> snapshots, IProgress<OperationProgress>? progress, string operationId, long started, CancellationToken cancellationToken, bool catalogOnly = false)
    {
        string candidateId = "candidate-" + Guid.NewGuid().ToString("N");
        string candidateDirectory = Path.Combine(_processManager.RuntimeRoot, "candidates", candidateId);
        InstanceProfile candidate = CreateCandidateProfile(source, candidateId, catalogOnly);
        if (catalogOnly)
        {
            candidate.CatalogOnly = true;
            EnsureCatalogBinding(candidate);
            foreach (PortBinding binding in candidate.Bindings)
            {
                binding.Node = "";
                if (binding.Chain is { Enabled: true } chain) { chain.FrontNode = ""; chain.LandingNode = ""; }
            }
        }
        string secret = NewSecret();
        string configPath = ConfigGenerator.Generate(candidate, candidateDirectory, secret, snapshots);
        bool startedCore = false;
        try
        {
            await _processManager.StartIsolatedAsync(candidateId, candidateDirectory, configPath, CandidatePorts(candidate), cancellationToken).ConfigureAwait(false);
            startedCore = true;
            using IMihomoClient client = _clientFactory(candidateId, candidate.ControllerPort, secret);
            await VerifyControllerVersionAsync(client, cancellationToken).ConfigureAwait(false);
            Report(progress, operationId, "verify-provider", "正在读取候选核心中的订阅节点", started);
            await VerifyProvidersAsync(client, candidate, cancellationToken).ConfigureAwait(false);
            await VerifyAndApplySelectionsAsync(client, candidate, cancellationToken).ConfigureAwait(false);
            if (!catalogOnly) { await VerifyExpectedExitIpsAsync(candidate, cancellationToken).ConfigureAwait(false); }
            return await ReadAvailableNodesAsync(client, candidate, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (startedCore)
            {
                using CancellationTokenSource cleanup = new(TimeSpan.FromSeconds(5));
                await _processManager.StopIsolatedAsync(candidateId, cleanup.Token).ConfigureAwait(false);
            }
        }
    }

    /// <summary>为单实例克隆分配项目端口池内唯一候选端口；前置本地跳板仍指向原端口；Codex，2026-11-12。</summary>
    private InstanceProfile CreateCandidateProfile(InstanceProfile source, string candidateId, bool catalogOnly)
    {
        InstanceProfile candidate = JsonDefaults.Clone(source);
        if (!catalogOnly) { candidate.Bindings.RemoveAll(binding => !binding.IsAssigned); }
        candidate.Id = candidateId;
        candidate.AppliedConfigPath = "";
        candidate.NeedsReconcile = false;
        candidate.CachedNodes = [];
        HashSet<int> reserved = [];
        foreach (InstanceProfile profile in Settings.Instances)
        {
            reserved.Add(profile.ControllerPort);
            foreach (PortBinding binding in profile.Bindings)
            {
                reserved.Add(binding.PreviewPort);
                if (binding.Chain is { Enabled: true, FrontMode: "local_port" } chain)
                {
                    reserved.Add(chain.FrontLocalPort);
                }
            }
        }

        candidate.ControllerPort = FindFreePort(29090, 29199, reserved);
        foreach (PortBinding binding in candidate.Bindings)
        {
            binding.PreviewPort = FindFreePort(17880, 17999, reserved);
        }

        return candidate;
    }

    /// <summary>目录加载时为零端口实例临时增加候选监听器，不写回用户配置；Codex，2026-11-12。</summary>
    private void EnsureCatalogBinding(InstanceProfile candidate)
    {
        if (candidate.Bindings.Count > 0)
        {
            return;
        }

        HashSet<int> reserved = Settings.Instances
            .SelectMany(static instance => instance.Bindings.Select(static binding => binding.PreviewPort))
            .Concat(Settings.Instances.SelectMany(static instance => instance.Bindings
                .Where(static binding => binding.Chain is { Enabled: true, FrontMode: "local_port" })
                .Select(static binding => binding.Chain!.FrontLocalPort)))
            .Append(candidate.ControllerPort)
            .ToHashSet();
        int previewPort = FindFreePort(FirstPreviewPort, LastPreviewPort, reserved);
        candidate.Bindings.Add(new PortBinding
        {
            Id = "catalog",
            OriginalPort = 1,
            PreviewPort = previewPort
        });
        return;
    }

    /// <summary>确认核心版本、provider 节点非空并逐个写入和读回已保存选择；Codex，2026-11-12。</summary>
    private async Task VerifyControllerVersionAsync(IMihomoClient client, CancellationToken cancellationToken)
    {
        string version = await WaitForControllerAsync(client, cancellationToken).ConfigureAwait(false);
        if (!string.Equals(version, "v1.19.30", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("运行核心版本不符合 V2 固定基线");
        }

        return;
    }

    /// <summary>等待刚启动的本机控制器就绪，单次 HTTP 请求仍有独立两秒上限；Codex，2026-11-12。</summary>
    private async Task<string> WaitForControllerAsync(IMihomoClient client, CancellationToken cancellationToken)
    {
        long began = _timeProvider.GetTimestamp();
        Exception? lastFailure = null;
        while (_timeProvider.GetElapsedTime(began) < TimeSpan.FromSeconds(15))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return await client.GetVersionAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException exception)
            {
                lastFailure = exception;
            }
            catch (IOException exception)
            {
                lastFailure = exception;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(150), cancellationToken).ConfigureAwait(false);
        }

        throw new TimeoutException("本机 Mihomo 控制器未在等待预算内就绪", lastFailure);
    }

    /// <summary>确认所有配置必需的 file provider 已有非空节点；Codex，2026-11-12。</summary>
    private static async Task VerifyProvidersAsync(IMihomoClient client, InstanceProfile instance, CancellationToken cancellationToken)
    {
        await VerifyProvidersAsync(client, RequiredProviders(instance), cancellationToken).ConfigureAwait(false);
        return;
    }

    /// <summary>在共享三秒预算内等待 file provider 初始化，继承外层操作取消与截止时间；Codex，2026-11-12。</summary>
    private static async Task VerifyProvidersAsync(IMihomoClient client, IReadOnlyCollection<string> providers, CancellationToken cancellationToken)
    {
        using var readiness = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        readiness.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            foreach (string provider in providers)
            {
                while (true)
                {
                    IReadOnlyList<NodeInfo> nodes = await client.GetProviderNodesAsync(provider, readiness.Token).ConfigureAwait(false);
                    if (nodes.Count > 0) { break; }
                    await Task.Delay(TimeSpan.FromMilliseconds(100), readiness.Token).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("Mihomo provider 等待 3 秒后读回仍为空或未就绪");
        }

        return;
    }

    /// <summary>应用每个非空保存选择并确认控制器读回，空组也必须存在；Codex，2026-11-12。</summary>
    private static async Task VerifyAndApplySelectionsAsync(IMihomoClient client, InstanceProfile instance, CancellationToken cancellationToken)
    {
        foreach (string group in RequiredGroups(instance))
        {
            string? existing = await client.GetSelectionAsync(group, cancellationToken).ConfigureAwait(false);
            if (existing is null)
            {
                throw new InvalidDataException("命名选择组未出现在控制器中");
            }
        }

        IDictionary<string, string> selections = ConfigGenerator.GetSelections(instance);
        foreach ((string group, string expected) in selections)
        {
            await client.SetSelectionAsync(group, expected, cancellationToken).ConfigureAwait(false);
            string? actual = await client.GetSelectionAsync(group, cancellationToken).ConfigureAwait(false);
            if (!string.Equals(actual, expected, StringComparison.Ordinal))
            {
                throw new InvalidDataException("Mihomo 选择组未读回保存节点");
            }
        }

        return;
    }

    /// <summary>要求实时选择组严格等于持久设置，启动程序前不自行改写运行选择；Codex，2026-11-12。</summary>
    private static async Task VerifyCurrentSelectionsAsync(IMihomoClient client, InstanceProfile instance, CancellationToken cancellationToken)
    {
        foreach (string group in RequiredGroups(instance))
        {
            if (await client.GetSelectionAsync(group, cancellationToken).ConfigureAwait(false) is null)
            {
                throw new InvalidOperationException("运行选择组未能确认；请先重新协调实例");
            }
        }

        IDictionary<string, string> expectedSelections = ConfigGenerator.GetSelections(instance);
        foreach ((string group, string expected) in expectedSelections)
        {
            string? actual = await client.GetSelectionAsync(group, cancellationToken).ConfigureAwait(false);
            if (!string.Equals(actual, expected, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("运行节点选择与已保存设置不一致；请先重新协调实例");
            }
        }

        return;
    }

    /// <summary>校验当前设置仍对应已应用 generation 的结构，不比较订阅文件哈希；Codex，2026-11-13。</summary>
    private void VerifyAppliedConfigMatches(InstanceProfile instance)
    {
        if (!ConfigGenerator.MatchesAppliedConfig(instance, GetInstanceSecret(instance.Id)))
        {
            throw new InvalidOperationException("持久设置与已应用配置不一致；请先重新应用实例");
        }

        return;
    }

    /// <summary>通过本地 TCP 握手确认生成的 mixed listener 可达；Codex，2026-11-12。</summary>
    private static async Task VerifyPreviewListenersAsync(InstanceProfile instance, CancellationToken cancellationToken)
    {
        foreach (PortBinding binding in instance.ActiveBindings)
        {
            using TcpClient probe = new();
            try
            {
                await probe.ConnectAsync(IPAddress.Loopback, binding.PreviewPort, cancellationToken).ConfigureAwait(false);
            }
            catch (SocketException exception)
            {
                throw new InvalidOperationException("V2 预览监听器不可达", exception);
            }
        }

        return;
    }

    /// <summary>读取应用前可恢复的选择组快照；缺失值会使恢复判定失败；Codex，2026-11-12。</summary>
    private static async Task<Dictionary<string, string?>> CaptureSelectionsAsync(IMihomoClient client, IReadOnlyCollection<string> groupNames, CancellationToken cancellationToken)
    {
        Dictionary<string, string?> selections = new(StringComparer.Ordinal);
        foreach (string group in groupNames)
        {
            selections[group] = await client.GetSelectionAsync(group, cancellationToken).ConfigureAwait(false);
        }

        return selections;
    }

    /// <summary>读取已应用 generation 中实际配置的 selector/provider 拓扑；Codex，2026-11-12。</summary>
    private static ConfigTopology ReadConfigTopology(string configPath)
    {
        YamlStream yaml = new();
        using StreamReader reader = new(configPath, Encoding.UTF8);
        yaml.Load(reader);
        if (yaml.Documents.Count != 1 || yaml.Documents[0].RootNode is not YamlMappingNode root)
        {
            throw new InvalidDataException("旧 generation 配置结构无效，无法安全捕获回滚状态");
        }

        List<string> groups = [];
        if (root.Children.TryGetValue(new YamlScalarNode("proxy-groups"), out YamlNode? groupNode))
        {
            if (groupNode is not YamlSequenceNode groupSequence)
            {
                throw new InvalidDataException("旧 generation selector 列表结构无效");
            }

            foreach (YamlNode item in groupSequence.Children)
            {
                if (item is not YamlMappingNode group ||
                    !group.Children.TryGetValue(new YamlScalarNode("name"), out YamlNode? nameNode) ||
                    nameNode is not YamlScalarNode { Value.Length: > 0 } name)
                {
                    throw new InvalidDataException("旧 generation selector 名称缺失");
                }

                groups.Add(name.Value!);
            }
        }

        List<string> providers = [];
        if (root.Children.TryGetValue(new YamlScalarNode("proxy-providers"), out YamlNode? providerNode))
        {
            if (providerNode is not YamlMappingNode providerMapping)
            {
                throw new InvalidDataException("旧 generation provider 列表结构无效");
            }

            foreach (YamlNode key in providerMapping.Children.Keys)
            {
                if (key is not YamlScalarNode { Value.Length: > 0 } providerName)
                {
                    throw new InvalidDataException("旧 generation provider 名称缺失");
                }

                providers.Add(providerName.Value!);
            }
        }

        return new ConfigTopology(groups, providers);
    }

    /// <summary>恢复旧配置路径和选择组，并逐项读回确认；不能确认时报告未知状态；Codex，2026-11-12。</summary>
    private async Task<bool> TryRollbackConfigurationAsync(InstanceProfile instance, IMihomoClient? client, string oldConfigPath, ConfigTopology? oldTopology, IReadOnlyDictionary<string, string?> oldSelections, bool oldStateCaptured, bool productionStarted, bool newConfigAttempted)
    {
        using CancellationTokenSource rollback = new(TimeSpan.FromSeconds(5));
        try
        {
            if (string.IsNullOrWhiteSpace(oldConfigPath) || !File.Exists(oldConfigPath))
            {
                if (productionStarted)
                {
                    await _processManager.StopAsync(instance.Id, rollback.Token).ConfigureAwait(false);
                }

                return true;
            }

            if (!newConfigAttempted)
            {
                return true;
            }

            if (oldTopology is null || !oldStateCaptured || oldSelections.Count != oldTopology.GroupNames.Count)
            {
                return false;
            }

            IMihomoClient currentClient = client ?? GetClient(instance.Id, instance.ControllerPort, GetInstanceSecret(instance.Id));
            await currentClient.ApplyConfigAsync(oldConfigPath, rollback.Token, TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            await VerifyProvidersAsync(currentClient, oldTopology.ProviderNames, rollback.Token).ConfigureAwait(false);
            foreach ((string group, string? selection) in oldSelections)
            {
                if (selection is null)
                {
                    return false;
                }

                await currentClient.SetSelectionAsync(group, selection, rollback.Token).ConfigureAwait(false);
                string? actual = await currentClient.GetSelectionAsync(group, rollback.Token).ConfigureAwait(false);
                if (!string.Equals(actual, selection, StringComparison.Ordinal))
                {
                    return false;
                }
            }

            await VerifyExpectedExitIpsAsync(instance, rollback.Token).ConfigureAwait(false);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>读取已应用实例的真实当前出口，全部端口一致后原子保存锁定值；Codex，2026-11-12。</summary>
    public async Task<string> LockCurrentExitIpAsync(string instanceId, string bindingId, CancellationToken cancellationToken = default)
    {
        using CancellationTokenSource timeout = new(PinBudget, _timeProvider);
        using CancellationTokenSource budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        SemaphoreSlim gate = GetInstanceLock(instanceId);
        try
        {
            await gate.WaitAsync(budget.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("锁定当前出口 IP 等待超时", exception);
        }

        try
        {
            InstanceProfile instance = GetInstance(instanceId);
            RequireMutable(instance);
            PortBinding selected = FindBinding(instance, bindingId);
            RequireAssigned(selected);
            if (string.IsNullOrWhiteSpace(instance.AppliedConfigPath)) { throw new InvalidOperationException("请先应用实例，再锁定实际出口"); }
            VerifyAppliedConfigMatches(instance);
            IMihomoClient client = GetClient(instance.Id, instance.ControllerPort, GetInstanceSecret(instance.Id));
            await VerifyControllerVersionAsync(client, budget.Token).ConfigureAwait(false);
            await VerifyCurrentSelectionsAsync(client, instance, budget.Token).ConfigureAwait(false);
            string actual = await _exitIpProbe(selected.PreviewPort, budget.Token).ConfigureAwait(false);
            if (!IPAddress.TryParse(actual.Trim(), out IPAddress? address)) { throw new InvalidDataException("当前出口查询未返回有效 IP，原锁定值保留"); }
            foreach (PortBinding binding in instance.ActiveBindings.Where(item => item.Id != selected.Id))
            {
                string other = await _exitIpProbe(binding.PreviewPort, budget.Token).ConfigureAwait(false);
                if (!IPAddress.TryParse(other.Trim(), out IPAddress? otherAddress) || !address.Equals(otherAddress))
                {
                    throw new InvalidOperationException("本实例采用统一出口锁定，但各端口出口不一致；请拆分实例后分别锁定，原值保留");
                }
            }
            string previous = instance.ExpectedExitIp;
            await CommitSettingsChangeAsync(() => instance.ExpectedExitIp = address.ToString(), () => instance.ExpectedExitIp = previous, budget.Token).ConfigureAwait(false);
            return address.ToString();
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("锁定当前出口 IP 查询超时，请检查当前节点或链式代理连接", exception);
        }
        finally { gate.Release(); }
    }

    /// <summary>确认所有设置固定出口的监听器都实际返回同一 IP；Codex，2026-11-12。</summary>
    private async Task VerifyExpectedExitIpsAsync(InstanceProfile instance, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(instance.ExpectedExitIp))
        {
            return;
        }

        using CancellationTokenSource timeout = new(PinBudget, _timeProvider);
        using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        string expected = instance.ExpectedExitIp.Trim();
        if (!IPAddress.TryParse(expected, out IPAddress? expectedAddress))
        {
            throw new InvalidDataException("固定出口 IP 格式无效");
        }

        try
        {
            foreach (PortBinding binding in instance.ActiveBindings)
            {
                string actual = await _exitIpProbe(binding.PreviewPort, linked.Token).ConfigureAwait(false);
                if (!IPAddress.TryParse(actual, out IPAddress? actualAddress) || !expectedAddress.Equals(actualAddress))
                {
                    throw new PinMismatchException();
                }
            }
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("固定出口 IP 校验超时，请检查当前节点或链式代理连接", exception);
        }

        return;
    }

    /// <summary>验证单个绑定的固定出口；探测失败和 IP 不匹配都拒绝选择变更；Codex，2026-11-12。</summary>
    private async Task EnsurePinnedExitAsync(InstanceProfile instance, PortBinding binding, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(instance.ExpectedExitIp))
        {
            return;
        }

        using CancellationTokenSource timeout = new(PinBudget, _timeProvider);
        using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        if (!IPAddress.TryParse(instance.ExpectedExitIp.Trim(), out IPAddress? expectedAddress))
        {
            throw new InvalidDataException("固定出口 IP 格式无效");
        }

        try
        {
            string actual = await _exitIpProbe(binding.PreviewPort, linked.Token).ConfigureAwait(false);
            if (!IPAddress.TryParse(actual, out IPAddress? actualAddress) || !expectedAddress.Equals(actualAddress))
            {
                throw new PinMismatchException();
            }
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("固定出口 IP 校验超时，请检查当前节点或链式代理连接", exception);
        }

        return;
    }

    /// <summary>按入站名称和端口双匹配后逐条删除；模糊记录绝不猜测 ID；Codex，2026-11-12。</summary>
    private static async Task<OperationResult> CloseBindingConnectionsAsync(IMihomoClient client, PortBinding binding, CancellationToken cancellationToken)
    {
        int closed = 0;
        bool warning = false;
        try
        {
            IReadOnlyList<MihomoConnection> connections = await client.GetConnectionsAsync(cancellationToken).ConfigureAwait(false);
            foreach (MihomoConnection connection in connections)
            {
                if (MihomoClient.IsOwnedConnection(connection, binding))
                {
                    try
                    {
                        await client.CloseConnectionAsync(connection.Id, cancellationToken).ConfigureAwait(false);
                        closed++;
                    }
                    catch (Exception)
                    {
                        warning = true;
                    }

                    continue;
                }

                if (connection.InboundPort is null || connection.InboundName is null || connection.InboundPort == binding.PreviewPort || string.Equals(connection.InboundName, binding.InboundName, StringComparison.Ordinal))
                {
                    warning = true;
                }
            }
        }
        catch (Exception)
        {
            warning = true;
        }

        return warning
            ? new OperationResult(true, "AppliedWithReconnectWarning", "节点已切换；部分连接归属不明确或无法关闭，请让应用重连", closed)
            : new OperationResult(true, "Applied", "节点已读回确认；仅关闭了明确归属的旧连接", closed);
    }

    /// <summary>对选择失败执行独立五秒旧值回滚并读回确认；Codex，2026-11-12。</summary>
    private static async Task<bool> RestoreSelectionAsync(IMihomoClient client, string groupName, string oldSelection)
    {
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(5));
        try
        {
            await client.SetSelectionAsync(groupName, oldSelection, timeout.Token).ConfigureAwait(false);
            string? actual = await client.GetSelectionAsync(groupName, timeout.Token).ConfigureAwait(false);
            return string.Equals(actual, oldSelection, StringComparison.Ordinal);
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>结构相同也核对订阅原文，避免同名节点换地址后仍使用旧快照；Codex，2026-11-14。</summary>
    private bool AppliedSnapshotsMatch(InstanceProfile instance, IReadOnlyDictionary<string, SubscriptionSnapshot> desired)
    {
        if (string.IsNullOrWhiteSpace(instance.AppliedConfigPath) || !File.Exists(instance.AppliedConfigPath)) { return false; }
        try
        {
            return SnapshotContentsMatch(instance, desired);
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>区分快照内容不同与无法读取，避免状态核验失败时误报旧版；Codex，2026-12-06。</summary>
    private static bool SnapshotContentsMatch(InstanceProfile instance, IReadOnlyDictionary<string, SubscriptionSnapshot> desired)
    {
        IReadOnlyDictionary<string, SubscriptionSnapshot> current = ReadAppliedProviderSnapshots(instance);
        if (current.Count != desired.Count) { return false; }
        foreach ((string url, SubscriptionSnapshot snapshot) in desired)
        {
            if (!current.TryGetValue(url, out SubscriptionSnapshot? active)) { return false; }
            using FileStream activeFile = File.OpenRead(active.ContentPath);
            using FileStream desiredFile = File.OpenRead(snapshot.ContentPath);
            if (!SHA256.HashData(activeFile).AsSpan().SequenceEqual(SHA256.HashData(desiredFile))) { return false; }
        }
        return true;
    }

    /// <summary>对失败快照移除 pending 指针，不删除不可变字节或最后有效版本；Codex，2026-11-12。</summary>
    private async Task RejectSnapshotsAsync(IReadOnlyDictionary<string, SubscriptionSnapshot> snapshots)
    {
        foreach (SubscriptionSnapshot snapshot in snapshots.Values.DistinctBy(static item => item.Key))
        {
            try
            {
                await _subscriptionCache.RejectAsync(snapshot, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // 保留缓存原件；此处不输出可能含订阅地址的异常。
            }
        }

        return;
    }

    /// <summary>仅提升被实际核心解析并在控制器确认的快照；Codex，2026-11-12。</summary>
    private async Task PromoteSnapshotsAsync(IReadOnlyDictionary<string, SubscriptionSnapshot> snapshots, CancellationToken cancellationToken)
    {
        foreach (SubscriptionSnapshot snapshot in snapshots.Values.DistinctBy(static item => item.Key))
        {
            await _subscriptionCache.PromoteAsync(snapshot, cancellationToken).ConfigureAwait(false);
        }

        return;
    }

    /// <summary>收集必须存在的主订阅和落地订阅快照；字典键保留原 URL 供生成器匹配；Codex，2026-11-12。</summary>
    private async Task<IReadOnlyDictionary<string, SubscriptionSnapshot>> LoadSnapshotsAsync(InstanceProfile instance, bool forceRefresh, CancellationToken cancellationToken)
    {
        Dictionary<string, SubscriptionSnapshot> snapshots = new(StringComparer.Ordinal);
        try
        {
            foreach (string url in RequiredSubscriptionUrls(instance))
            {
                SubscriptionSnapshot snapshot = await _subscriptionCache.GetAsync(url, forceRefresh, cancellationToken).ConfigureAwait(false);
                snapshots[url] = snapshot;
            }

            return snapshots;
        }
        catch
        {
            await RejectSnapshotsAsync(snapshots).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>从当前不可变 generation 读取已应用订阅原文副本，不发起网络请求；Codex，2026-11-12。</summary>
    private static IReadOnlyDictionary<string, SubscriptionSnapshot> ReadAppliedProviderSnapshots(InstanceProfile instance)
    {
        Dictionary<string, SubscriptionSnapshot> snapshots = new(StringComparer.Ordinal);
        string generationDirectory = Path.GetDirectoryName(instance.AppliedConfigPath) ?? throw new InvalidDataException("已应用配置目录无效");
        string providerDirectory = Path.Combine(generationDirectory, "providers");
        foreach (string url in RequiredSubscriptionUrls(instance, activeOnly: true))
        {
            string providerName;
            if (string.Equals(url, instance.SubscriptionUrl, StringComparison.Ordinal))
            {
                providerName = MainProvider;
            }
            else
            {
                PortBinding binding = instance.ActiveBindings.FirstOrDefault(candidate => candidate.Chain is { Enabled: true, LandingMode: "subscription" } chain &&
                    string.Equals(string.IsNullOrWhiteSpace(chain.LandingSubscriptionUrl) ? instance.SubscriptionUrl : chain.LandingSubscriptionUrl, url, StringComparison.Ordinal))
                    ?? throw new InvalidDataException("当前 generation 缺少所需订阅提供器");
                providerName = ConfigGenerator.LandingProvider(binding);
            }

            string contentPath = Path.Combine(providerDirectory, providerName + ".yaml");
            if (!File.Exists(contentPath))
            {
                throw new FileNotFoundException("当前 generation 的订阅原文副本不存在");
            }

            snapshots[url] = new SubscriptionSnapshot("", contentPath, File.GetLastWriteTimeUtc(contentPath));
        }

        return snapshots;
    }

    /// <summary>清理历史遗留的状态哈希文件，避免旧机制残留误导；Codex，2026-11-13。</summary>
    private static void TryDeleteLegacyFingerprint(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception)
        {
            // 忽略只读或并发删除异常，已不再使用 applied.sha256。
        }

        return;
    }

    /// <summary>读取主订阅与启用订阅落地模式实际使用的 URL 集合；Codex，2026-11-12。</summary>
    private static IReadOnlyList<string> RequiredSubscriptionUrls(InstanceProfile instance, bool activeOnly = false)
    {
        HashSet<string> urls = new(StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(instance.SubscriptionUrl))
        {
            urls.Add(instance.SubscriptionUrl);
        }

        foreach (PortBinding binding in (activeOnly ? instance.ActiveBindings : instance.Bindings))
        {
            if (binding.Chain is { Enabled: true, LandingMode: "subscription" } chain)
            {
                string url = string.IsNullOrWhiteSpace(chain.LandingSubscriptionUrl) ? instance.SubscriptionUrl : chain.LandingSubscriptionUrl;
                if (!string.IsNullOrWhiteSpace(url))
                {
                    urls.Add(url);
                }
            }
        }

        return urls.ToArray();
    }

    /// <summary>按配置枚举所有订阅 provider 名称；Codex，2026-11-12。</summary>
    private static IReadOnlyList<string> RequiredProviders(InstanceProfile instance)
    {
        HashSet<string> providers = new(StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(instance.SubscriptionUrl))
        {
            providers.Add(MainProvider);
        }

        foreach (PortBinding binding in instance.ActiveBindings)
        {
            if (binding.Chain is { Enabled: true, LandingMode: "subscription" })
            {
                providers.Add(ConfigGenerator.LandingProvider(binding));
            }
        }

        return providers.ToArray();
    }

    /// <summary>枚举实例的端口选择组及订阅前置组；Codex，2026-11-12。</summary>
    private static IReadOnlyList<string> RequiredGroups(InstanceProfile instance)
    {
        HashSet<string> groups = new(StringComparer.Ordinal);
        foreach (PortBinding binding in instance.ActiveBindings)
        {
            groups.Add(binding.GroupName);
            if (binding.Chain is { Enabled: true, FrontMode: "subscription" })
            {
                groups.Add(ConfigGenerator.FrontGroup(binding));
            }
        }

        return groups.ToArray();
    }

    /// <summary>至少一个端口具备完整出口才能应用，其他端口只保留草稿。Codex，2026-10-17。</summary>
    private static void ValidateSelectionsForApply(InstanceProfile instance)
    {
        if (instance.ActiveBindings.Any()) { return; }
        if (instance.Bindings.Count == 0) { throw new InvalidDataException("请先添加端口并指派节点。"); }
        foreach (PortBinding binding in instance.Bindings)
        {
            if (binding.Chain is not { Enabled: true } chain)
            {
                if (string.IsNullOrWhiteSpace(binding.Node))
                {
                    throw new InvalidDataException("尚未选择出口节点，请至少指派一个端口。" + IdleSummary(instance));
                }

                continue;
            }

            if (chain.FrontMode == "subscription" && string.IsNullOrWhiteSpace(chain.FrontNode))
            {
                throw new InvalidDataException("端口 " + binding.PreviewPort.ToString(CultureInfo.InvariantCulture) + " 尚未选择订阅前置节点");
            }

            if (chain.LandingMode == "subscription" && string.IsNullOrWhiteSpace(chain.LandingNode))
            {
                throw new InvalidDataException("端口 " + binding.PreviewPort.ToString(CultureInfo.InvariantCulture) + " 尚未选择订阅落地节点");
            }
        }

        return;
    }

    /// <summary>刷新主 provider 和落地 provider 的节点列表，不触发订阅缓存请求；Codex，2026-11-12。</summary>
    private static async Task<List<NodeInfo>> ReadAvailableNodesAsync(IMihomoClient client, InstanceProfile instance, CancellationToken cancellationToken)
    {
        List<NodeInfo> nodes = [];
        foreach (string provider in RequiredProviders(instance))
        {
            IReadOnlyList<NodeInfo> providerNodes = await client.GetProviderNodesAsync(provider, cancellationToken).ConfigureAwait(false);
            if (string.Equals(provider, MainProvider, StringComparison.Ordinal))
            {
                nodes.AddRange(providerNodes);
            }
            else
            {
                string prefix = "[" + provider + "] ";
                nodes.AddRange(providerNodes.Select(node => node with { Name = node.Name.StartsWith(prefix, StringComparison.Ordinal) ? node.Name : prefix + node.Name }));
            }
        }

        return nodes;
    }

    /// <summary>将指定节点映射到业务端口、订阅前置或订阅落地选择组；Codex，2026-11-12。</summary>
    private static (string GroupName, string Selection, Func<string> ReadStored, Action<string> WriteStored) ResolveSwitch(InstanceProfile instance, PortBinding binding, string node)
    {
        if (string.IsNullOrWhiteSpace(node))
        {
            throw new ArgumentException("节点名称不能为空", nameof(node));
        }

        ChainSpec? chain = binding.Chain;
        if (chain is not { Enabled: true })
        {
            return (binding.GroupName, node, () => binding.Node, value => binding.Node = value);
        }

        string landingPrefix = "[" + ConfigGenerator.LandingProvider(binding) + "] ";
        if (chain.LandingMode == "subscription" && node.StartsWith(landingPrefix, StringComparison.Ordinal))
        {
            string landingNode = node[landingPrefix.Length..];
            return (binding.GroupName, node, () => chain.LandingNode, value => chain.LandingNode = value == node ? landingNode : value);
        }

        if (chain.FrontMode == "subscription")
        {
            return (ConfigGenerator.FrontGroup(binding), node, () => chain.FrontNode, value => chain.FrontNode = value);
        }

        if (chain.LandingMode == "subscription")
        {
            string selection = landingPrefix + node;
            return (binding.GroupName, selection, () => chain.LandingNode, value => chain.LandingNode = value == selection ? node : value);
        }

        throw new InvalidOperationException("当前链路没有可切换的订阅节点选择组");
    }

    /// <summary>在有限范围内寻找当前未占用端口；候选实例不会复用已配置端口；Codex，2026-11-12。</summary>
    private static int FindFreePort(int first, int last, HashSet<int> reserved)
    {
        for (int port = first; port <= last; port++)
        {
            if (reserved.Contains(port))
            {
                continue;
            }

            try
            {
                using TcpListener listener = new(IPAddress.Loopback, port);
                listener.Start(1);
                reserved.Add(port);
                return port;
            }
            catch (SocketException)
            {
                reserved.Add(port);
            }
        }

        throw new InvalidOperationException("候选验证没有可用端口");
    }

    /// <summary>列出所有候选核心实际会绑定的 controller 和 mixed listener；Codex，2026-11-12。</summary>
    private static IReadOnlyCollection<int> CandidatePorts(InstanceProfile candidate)
    {
        return candidate.ActiveBindings.Select(static binding => binding.PreviewPort).Append(candidate.ControllerPort).ToArray();
    }

    /// <summary>确认旧 generation 控制器端口与当前设置一致，决定重启时使用新配置；Codex，2026-11-12。</summary>
    private static bool ConfigUsesControllerPort(string configPath, int controllerPort)
    {
        string yaml = File.ReadAllText(configPath, Encoding.UTF8);
        Match match = Regex.Match(yaml, "(?m)^\\s*external-controller:\\s*['\\\"]?127\\.0\\.0\\.1:(\\d+)");
        return match.Success && int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int savedPort) && savedPort == controllerPort;
    }

    /// <summary>通过本地代理监听器查询当前出口 IP；冷链路超时转为 TimeoutException 并重试一次；Codex，2026-11-13。</summary>
    internal static async Task<string> QueryExitIpAsync(int port, CancellationToken cancellationToken)
    {
        Exception? lastFailure = null;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            using SocketsHttpHandler handler = new()
            {
                UseProxy = true,
                Proxy = new WebProxy("http://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture)),
                ConnectTimeout = TimeSpan.FromSeconds(5)
            };
            using HttpClient client = new(handler) { Timeout = TimeSpan.FromSeconds(8) };
            try
            {
                using HttpResponseMessage response = await client.GetAsync("https://api.ipify.org", cancellationToken).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                return (await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false)).Trim();
            }
            catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
            {
                lastFailure = new TimeoutException("通过代理端口查询出口 IP 超时（8 秒）", exception);
            }
            catch (HttpRequestException exception) when (!cancellationToken.IsCancellationRequested && attempt == 0)
            {
                lastFailure = exception;
            }

            if (attempt == 0)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(200), cancellationToken).ConfigureAwait(false);
            }
        }

        throw lastFailure ?? new TimeoutException("通过代理端口查询出口 IP 超时");
    }

    private TimeSpan RemainingBudget(TimeSpan budget, long started)
    {
        float remainingMs = (float)budget.TotalMilliseconds - (float)_timeProvider.GetElapsedTime(started).TotalMilliseconds;
        return TimeSpan.FromMilliseconds(Math.Max(1f, remainingMs));
    }

    private void Report(IProgress<OperationProgress>? progress, string operationId, string stage, string message, long started)
    {
        if (progress is not null)
        {
            float elapsedMs = (float)_timeProvider.GetElapsedTime(started).TotalMilliseconds;
            progress.Report(new OperationProgress(operationId, stage, message, elapsedMs));
        }

        return;
    }

    private SemaphoreSlim GetInstanceLock(string instanceId)
    {
        ValidateInstanceId(instanceId);
        return _instanceLocks.GetOrAdd(instanceId, static _ => new SemaphoreSlim(1, 1));
    }

    private bool ClaimPendingSwitch(string key, string operationId)
    {
        return ((ICollection<KeyValuePair<string, string>>)_pendingSwitches).Remove(new KeyValuePair<string, string>(key, operationId));
    }

    private void RemovePendingSwitch(string key, string operationId)
    {
        _ = ((ICollection<KeyValuePair<string, string>>)_pendingSwitches).Remove(new KeyValuePair<string, string>(key, operationId));
        return;
    }

    private static bool InstancesEqual(InstanceProfile left, InstanceProfile right)
    {
        return string.Equals(JsonSerializer.Serialize(left, JsonDefaults.Options), JsonSerializer.Serialize(right, JsonDefaults.Options), StringComparison.Ordinal);
    }

    private InstanceProfile GetInstance(string instanceId)
    {
        if (!_initialized)
        {
            throw new InvalidOperationException("请先初始化 V2 管理器");
        }

        return Settings.Instances.FirstOrDefault(instance => string.Equals(instance.Id, instanceId, StringComparison.OrdinalIgnoreCase))
            ?? throw new KeyNotFoundException("指定实例不存在");
    }

    private IMihomoClient GetClient(string instanceId, int port, string secret)
    {
        string cacheKey = instanceId + ":" + port.ToString(CultureInfo.InvariantCulture);
        return _clients.GetOrAdd(cacheKey, _ => _clientFactory(instanceId, port, secret));
    }

    /// <summary>读取或创建只存于实例运行目录的 controller secret；Codex，2026-11-12。</summary>
    private string GetInstanceSecret(string instanceId)
    {
        string instanceDirectory = _store.GetInstanceDirectory(instanceId);
        Directory.CreateDirectory(instanceDirectory);
        string secretPath = Path.Combine(instanceDirectory, "controller.secret");
        if (File.Exists(secretPath))
        {
            string existing = File.ReadAllText(secretPath, Encoding.UTF8).Trim();
            try
            {
                if (Convert.FromBase64String(existing).Length >= 32)
                {
                    return existing;
                }
            }
            catch (FormatException)
            {
                throw new InvalidDataException("实例控制密钥损坏；拒绝生成替代密钥");
            }

            throw new InvalidDataException("实例控制密钥长度无效；拒绝生成替代密钥");
        }

        string secret = NewSecret();
        string temporary = secretPath + ".tmp";
        File.WriteAllText(temporary, secret, new UTF8Encoding(false));
        File.Move(temporary, secretPath);
        return secret;
    }

    private static string NewSecret()
    {
        return Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
    }

    /// <summary>持久化未知恢复状态并在持久化失败时保留进程内写锁；Codex，2026-11-12。</summary>
    private async Task MarkNeedsReconcileAsync(InstanceProfile instance)
    {
        try
        {
            using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(5), _timeProvider);
            await CommitSettingsChangeAsync(() => instance.NeedsReconcile = true, () => instance.NeedsReconcile = true, timeout.Token, true).ConfigureAwait(false);
        }
        catch (Exception)
        {
            await _settingsWriteGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                instance.NeedsReconcile = true;
            }
            finally
            {
                _settingsWriteGate.Release();
            }
        }

        return;
    }

    private static void RequireMutable(InstanceProfile instance)
    {
        if (instance.NeedsReconcile)
        {
            throw new InvalidOperationException("实例需要先完成核心恢复；当前写操作已锁定");
        }

        return;
    }

    private static PortBinding FindBinding(InstanceProfile instance, string bindingId)
    {
        return instance.Bindings.FirstOrDefault(binding => string.Equals(binding.Id, bindingId, StringComparison.OrdinalIgnoreCase))
            ?? throw new KeyNotFoundException("指定端口绑定不存在");
    }

    private static void ValidateInstanceId(string instanceId)
    {
        if (string.IsNullOrWhiteSpace(instanceId) || instanceId.Any(character => !(char.IsAsciiLetterOrDigit(character) || character is '_' or '-')))
        {
            throw new ArgumentException("实例 ID 不安全", nameof(instanceId));
        }

        return;
    }

    /// <summary>显示具体失败原因，同时移除凭据和订阅地址；Codex，2026-11-12。</summary>
    private static string SafeFailureMessage(Exception exception)
    {
        return exception switch
        {
            PinMismatchException => "固定出口检查未通过",
            _ => SafeLine(exception.Message)
        };
    }

    /// <summary>压平并脱敏可显示消息，限制为短摘要；Codex，2026-11-12。</summary>
    private static string SafeLine(string value)
    {
        string line = value.Replace('\r', ' ').Replace('\n', ' ');
        string sanitized = UrlRedactor.Replace(SecretRedactor.Replace(line, "$1=[REDACTED]"), "[URL]");
        return sanitized.Length <= 240 ? sanitized : sanitized[..240];
    }

    private void ThrowIfDisposed()
    {
        if (_disposed)
        {
            throw new ObjectDisposedException(nameof(ManagerCoordinator));
        }

        return;
    }

    /// <summary>释放客户端和本类创建的缓存，不停止持续运行的 V2 核心；Codex，2026-11-12。</summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        foreach (IMihomoClient client in _clients.Values)
        {
            client.Dispose();
        }

        _clients.Clear();
        if (_ownsSubscriptionCache)
        {
            _subscriptionCache.Dispose();
        }

        return;
    }

    /// <summary>已应用 generation 中的 selector 与 provider 名称；Codex，2026-11-12。</summary>
    private sealed record ConfigTopology(IReadOnlyList<string> GroupNames, IReadOnlyList<string> ProviderNames);

    private sealed class PinMismatchException() : Exception("固定出口检查未通过");
}
