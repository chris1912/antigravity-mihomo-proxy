using System.Text.Json;
using System.Text.Json.Serialization;

namespace ProxyManager.Core;

/// <summary>V2 独立设置；Codex，2026-11-12。</summary>
public sealed class ManagerSettings
{
    public int SchemaVersion { get; set; } = 2;
    public List<InstanceProfile> Instances { get; set; } = [];
}

/// <summary>实例及其预览端口，不接管旧核心；Codex，2026-11-12。</summary>
public sealed class InstanceProfile
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "新实例";
    public string Kind { get; set; } = "general";
    public string SubscriptionUrl { get; set; } = "";
    public int ControllerPort { get; set; }
    public List<PortBinding> Bindings { get; set; } = [];
    // 仅隔离目录读取允许空选择组，业务配置始终排除闲置端口。Codex，2026-10-17。
    [JsonIgnore] internal bool CatalogOnly { get; set; }
    [JsonIgnore] internal IEnumerable<PortBinding> ActiveBindings => Bindings.Where(binding => CatalogOnly || binding.IsAssigned);
    public bool StrictNoDirect { get; set; }
    public string ExpectedExitIp { get; set; } = "";
    public LaunchProfile Launch { get; set; } = new();
    public string AppliedConfigPath { get; set; } = "";
    public bool NeedsReconcile { get; set; }
    public List<NodeInfo> CachedNodes { get; set; } = [];
}

/// <summary>单个监听器与出口选择；Codex，2026-11-12。</summary>
public sealed class PortBinding
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public int OriginalPort { get; set; }
    public int PreviewPort { get; set; }
    public string Node { get; set; } = "";
    public ChainSpec? Chain { get; set; }
    // 保留端口和稳定标识，链路缺任一订阅角色时整条链路闲置，禁止降级单跳。
    [JsonIgnore] internal bool IsAssigned => Chain is { Enabled: true } chain
        ? (chain.FrontMode != "subscription" || !string.IsNullOrWhiteSpace(chain.FrontNode))
            && (chain.LandingMode != "subscription" || !string.IsNullOrWhiteSpace(chain.LandingNode))
        : !string.IsNullOrWhiteSpace(Node);
    [JsonIgnore] public string GroupName => "PORT_" + Id;
    [JsonIgnore] public string InboundName => "IN_" + Id;
}

/// <summary>两跳链路，前置与落地独立；Codex，2026-11-12。</summary>
public sealed class ChainSpec
{
    public bool Enabled { get; set; }
    public string FrontMode { get; set; } = "subscription";
    public string FrontNode { get; set; } = "";
    public string FrontLocalProtocol { get; set; } = "socks5";
    public int FrontLocalPort { get; set; } = 7897;
    public string LandingMode { get; set; } = "custom";
    public string LandingSubscriptionUrl { get; set; } = "";
    public string LandingNode { get; set; } = "";
    public string LandingSpec { get; set; } = "";
}

/// <summary>仅项目内启动配置；Codex，2026-11-12。</summary>
public sealed class LaunchProfile
{
    public string ExecutablePath { get; set; } = "";
    public bool DisableQuic { get; set; } = true;
}

/// <summary>可缓存节点显示信息；Codex，2026-11-12。</summary>
public sealed record NodeInfo(string Name, string Type, float? Delay = null, string Status = "未测试")
{
    // 界面临时展示信息不写入设置，避免混淆绑定、基础延迟和业务探测；Codex，2026-11-12。
    [JsonIgnore] public string BindingStatus { get; init; } = "—";
    [JsonIgnore] public string NetworkStatus { get; init; } = "未测试";
    [JsonIgnore] public string BusinessStatus { get; init; } = "未测试";
    [JsonIgnore] public string ExitIp { get; init; } = "";
    [JsonIgnore] public string Region { get; init; } = "";
    [JsonIgnore] public string ProbeDetail { get; init; } = "";
    [JsonIgnore] public string DisplayDelay => Delay.HasValue ? Delay.Value.ToString("0", System.Globalization.CultureInfo.InvariantCulture) + " ms" : "—";
}
/// <summary>任务阶段，禁止包含订阅凭据；Codex，2026-11-12。</summary>
public sealed record OperationProgress(string OperationId, string Stage, string Message, float ElapsedMs = 0);
/// <summary>明确区分生效、部分重连及未知状态；Codex，2026-11-12。</summary>
public sealed record OperationResult(bool Success, string Status, string Message, int ClosedConnections = 0);
/// <summary>不可变订阅原文与响应元信息；Codex，2026-11-12。</summary>
public sealed record SubscriptionSnapshot(string Key, string ContentPath, DateTimeOffset DownloadedAt, string UserInfo = "");
/// <summary>统一 JSON 约定；Codex，2026-11-12。</summary>
public static class JsonDefaults
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    public static T Clone<T>(T value) where T : class
    {
        return JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(value, Options), Options) ?? throw new InvalidDataException("设置复制失败");
    }
}
