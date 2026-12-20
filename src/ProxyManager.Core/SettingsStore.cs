using System.Net.NetworkInformation;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ProxyManager.Core;

/// <summary>隔离 V2 设置并安全导入旧配置；Codex，2026-11-12。</summary>
public sealed class SettingsStore
{
    private const int FirstPreviewPort = 17880;
    private const int LastPreviewPort = 17999;
    private const int FirstControllerPort = 29090;
    private const int LastControllerPort = 29199;
    private static readonly Regex SafeIdPattern = new("^[A-Za-z0-9][A-Za-z0-9_-]{0,63}$", RegexOptions.CultureInvariant);
    private readonly string _projectRoot;
    private readonly SemaphoreSlim _writeGate = new(1, 1);

    /// <summary>项目级 V2 数据目录；Codex，2026-11-12。</summary>
    public string DataRoot { get; }

    /// <summary>创建指向项目 runtime/v2 的设置存储；Codex，2026-11-12。</summary>
    public SettingsStore(string projectRoot)
    {
        if (string.IsNullOrWhiteSpace(projectRoot))
        {
            throw new ArgumentException("项目目录不能为空", nameof(projectRoot));
        }

        _projectRoot = Path.GetFullPath(projectRoot);
        DataRoot = Path.Combine(_projectRoot, "runtime", "v2");
    }

    /// <summary>读取 V2 设置，优先使用主文件，再回退有效备份或只读导入旧设置；Codex，2026-11-12。</summary>
    public async Task<ManagerSettings> LoadAsync(CancellationToken cancellationToken = default)
    {
        string settingsPath = Path.Combine(DataRoot, "settings.json");
        string backupPath = settingsPath + ".bak";
        if (File.Exists(settingsPath))
        {
            try
            {
                ManagerSettings current = await ReadAndValidateAsync(settingsPath, cancellationToken).ConfigureAwait(false);
                return current;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception) when (IsSettingsReadFailure(exception))
            {
                if (File.Exists(backupPath))
                {
                    try
                    {
                        ManagerSettings backup = await ReadAndValidateAsync(backupPath, cancellationToken).ConfigureAwait(false);
                        return backup;
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception backupException) when (IsSettingsReadFailure(backupException))
                    {
                        throw new InvalidDataException("V2 设置及其备份均无效", backupException);
                    }
                }

                throw new InvalidDataException("V2 设置无效且没有有效备份", exception);
            }
        }

        if (File.Exists(backupPath))
        {
            try
            {
                ManagerSettings backup = await ReadAndValidateAsync(backupPath, cancellationToken).ConfigureAwait(false);
                return backup;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception) when (IsSettingsReadFailure(exception))
            {
                throw new InvalidDataException("V2 设置备份无效", exception);
            }
        }

        ManagerSettings imported = await ImportLegacyAsync(cancellationToken).ConfigureAwait(false);
        await SaveAsync(imported, cancellationToken).ConfigureAwait(false);
        return imported;
    }

    /// <summary>验证并原子写入 V2 设置，只有有效主文件才会替换备份；Codex，2026-11-12。</summary>
    public async Task SaveAsync(ManagerSettings settings, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        Validate(settings);
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        string? temporaryPath = null;
        try
        {
            Directory.CreateDirectory(DataRoot);
            string settingsPath = Path.Combine(DataRoot, "settings.json");
            string backupPath = settingsPath + ".bak";
            temporaryPath = settingsPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            string json = JsonSerializer.Serialize(settings, JsonDefaults.Options);
            await File.WriteAllTextAsync(temporaryPath, json, new UTF8Encoding(false), cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();

            if (!File.Exists(settingsPath))
            {
                File.Move(temporaryPath, settingsPath);
                temporaryPath = null;
                return;
            }

            bool currentIsValid = await IsValidSettingsFileAsync(settingsPath, cancellationToken).ConfigureAwait(false);
            if (currentIsValid)
            {
                File.Replace(temporaryPath, settingsPath, backupPath, true);
            }
            else
            {
                File.Move(temporaryPath, settingsPath, true);
            }

            temporaryPath = null;
            return;
        }
        finally
        {
            if (temporaryPath is not null && File.Exists(temporaryPath))
            {
                File.Delete(temporaryPath);
            }

            _writeGate.Release();
        }
    }

    /// <summary>生成经过 ID 校验的实例目录绝对路径；Codex，2026-11-12。</summary>
    public string GetInstanceDirectory(string id)
    {
        ValidateSafeId(id, "实例 ID");
        return Path.GetFullPath(Path.Combine(DataRoot, "instances", id));
    }

    /// <summary>读取、克隆并验证一个 V2 JSON 文件；Codex，2026-11-12。</summary>
    private static async Task<ManagerSettings> ReadAndValidateAsync(string path, CancellationToken cancellationToken)
    {
        string json = await File.ReadAllTextAsync(path, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
        ManagerSettings settings = JsonSerializer.Deserialize<ManagerSettings>(json, JsonDefaults.Options)
            ?? throw new InvalidDataException("设置文件为空");
        Validate(settings);
        return JsonDefaults.Clone(settings);
    }

    /// <summary>判断当前设置文件是否完整有效；Codex，2026-11-12。</summary>
    private static async Task<bool> IsValidSettingsFileAsync(string path, CancellationToken cancellationToken)
    {
        try
        {
            _ = await ReadAndValidateAsync(path, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (IsSettingsReadFailure(exception))
        {
            return false;
        }
    }

    /// <summary>仅从旧设置的已知字段导入主实例及自定义实例，并保留原始字节备份；Codex，2026-11-12。</summary>
    private async Task<ManagerSettings> ImportLegacyAsync(CancellationToken cancellationToken)
    {
        string legacyPath = Path.Combine(_projectRoot, "config", "settings.json");
        if (!File.Exists(legacyPath))
        {
            return CreateDefaultSettings();
        }

        byte[] originalBytes = await File.ReadAllBytesAsync(legacyPath, cancellationToken).ConfigureAwait(false);
        string backupDirectory = Path.Combine(DataRoot, "imported");
        string originalBackupPath = Path.Combine(backupDirectory, "settings.json.original");
        Directory.CreateDirectory(backupDirectory);
        if (!File.Exists(originalBackupPath))
        {
            string temporaryBackupPath = originalBackupPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                await File.WriteAllBytesAsync(temporaryBackupPath, originalBytes, cancellationToken).ConfigureAwait(false);
                try
                {
                    File.Move(temporaryBackupPath, originalBackupPath);
                }
                catch (IOException) when (File.Exists(originalBackupPath))
                {
                    // 并发导入时保留先完成的原始字节备份；Codex，2026-11-12。
                }
            }
            finally
            {
                if (File.Exists(temporaryBackupPath))
                {
                    File.Delete(temporaryBackupPath);
                }
            }
        }

        using JsonDocument document = JsonDocument.Parse(originalBytes);
        JsonElement root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidDataException("旧设置格式无效");
        }

        HashSet<int> listeningPorts = GetListeningPorts();
        HashSet<int> usedPreviewPorts = [];
        HashSet<int> usedControllerPorts = [];
        HashSet<string> usedIds = new(StringComparer.OrdinalIgnoreCase);
        ManagerSettings settings = new();
        InstanceProfile main = new()
        {
            Id = ClaimId("main", usedIds),
            Name = "Antigravity",
            Kind = "antigravity",
            SubscriptionUrl = ReadString(root, "subscriptionUrl"),
            Launch = new LaunchProfile { ExecutablePath = ReadString(root, "antigravityPath"), DisableQuic = ReadBoolean(root, "disableQuic", true) },
            ExpectedExitIp = ReadString(root, "expectedExitIp"),
            ControllerPort = AllocatePort(FirstControllerPort, LastControllerPort, usedControllerPorts, listeningPorts),
            StrictNoDirect = ReadBoolean(root, "strictNoDirect", false)
        };

        string selectedNode = ReadString(root, "selectedNode");
        int proxyPort = ReadPort(root, "proxyPort", 7899);
        List<LegacyMapping> mainMappings = ReadMappings(root, "portMappings");
        if (!mainMappings.Any(mapping => mapping.Port == proxyPort))
        {
            mainMappings.Insert(0, new LegacyMapping(proxyPort, selectedNode));
        }
        else if (!string.IsNullOrWhiteSpace(selectedNode))
        {
            int selectedIndex = mainMappings.FindIndex(mapping => mapping.Port == proxyPort);
            if (string.IsNullOrWhiteSpace(mainMappings[selectedIndex].Node))
            {
                mainMappings[selectedIndex] = mainMappings[selectedIndex] with { Node = selectedNode };
            }
        }

        AddBindings(main, mainMappings, usedPreviewPorts, listeningPorts);
        settings.Instances.Add(main);

        if (root.TryGetProperty("customInstances", out JsonElement customInstances) && customInstances.ValueKind == JsonValueKind.Array)
        {
            int customIndex = 0;
            foreach (JsonElement custom in customInstances.EnumerateArray())
            {
                if (custom.ValueKind != JsonValueKind.Object)
                {
                    customIndex++;
                    continue;
                }

                string fallbackId = "legacy-" + StableHash(customIndex + "|" + ReadString(custom, "name"))[..16];
                string id = ClaimId(ReadString(custom, "id", fallbackId), usedIds);
                InstanceProfile instance = new()
                {
                    Id = id,
                    Name = ReadNonEmptyString(custom, "name", "自定义实例 " + (customIndex + 1)),
                    Kind = "antigravity",
                    SubscriptionUrl = ReadString(custom, "subscriptionUrl"),
                    StrictNoDirect = ReadBoolean(custom, "strictNoDirect", false),
                    ExpectedExitIp = ReadString(custom, "expectedExitIp"),
                    Launch = new LaunchProfile { DisableQuic = ReadBoolean(custom, "disableQuic", true) },
                    ControllerPort = AllocatePort(FirstControllerPort, LastControllerPort, usedControllerPorts, listeningPorts)
                };
                List<LegacyMapping> mappings = ReadMappings(custom, "portMappings");
                if (mappings.Count == 0)
                {
                    mappings.Add(new LegacyMapping(ReadPort(custom, "selectedPort", 7899), ""));
                }

                AddBindings(instance, mappings, usedPreviewPorts, listeningPorts);
                settings.Instances.Add(instance);
                customIndex++;
            }
        }

        InstanceProfile chatGpt = CreateChatGptProfile(usedIds, usedPreviewPorts, usedControllerPorts, listeningPorts);
        settings.Instances.Add(chatGpt);
        Validate(settings);
        return settings;
    }

    /// <summary>创建未配置的通用及 ChatGPT 默认实例；Codex，2026-11-12。</summary>
    private static ManagerSettings CreateDefaultSettings()
    {
        HashSet<int> listeningPorts = GetListeningPorts();
        HashSet<int> usedPreviewPorts = [];
        HashSet<int> usedControllerPorts = [];
        HashSet<string> usedIds = new(StringComparer.OrdinalIgnoreCase);
        InstanceProfile main = new()
        {
            Id = ClaimId("main", usedIds),
            Name = "Antigravity",
            Kind = "antigravity",
            ControllerPort = AllocatePort(FirstControllerPort, LastControllerPort, usedControllerPorts, listeningPorts)
        };
        AddBindings(main, [new LegacyMapping(7899, "")], usedPreviewPorts, listeningPorts);
        InstanceProfile chatGpt = CreateChatGptProfile(usedIds, usedPreviewPorts, usedControllerPorts, listeningPorts);
        return new ManagerSettings { Instances = [main, chatGpt] };
    }

    /// <summary>构造不含订阅或链路配置的严格 ChatGPT 实例；Codex，2026-11-12。</summary>
    private static InstanceProfile CreateChatGptProfile(HashSet<string> usedIds, HashSet<int> usedPreviewPorts, HashSet<int> usedControllerPorts, HashSet<int> listeningPorts)
    {
        InstanceProfile profile = new()
        {
            Id = ClaimId("chatgpt", usedIds),
            Name = "ChatGPT",
            Kind = "chatgpt",
            StrictNoDirect = true,
            ControllerPort = AllocatePort(FirstControllerPort, LastControllerPort, usedControllerPorts, listeningPorts)
        };
        AddBindings(profile, [new LegacyMapping(7900, "")], usedPreviewPorts, listeningPorts);
        return profile;
    }

    /// <summary>把旧映射转换为有稳定 ID 的 V2 绑定并分配未占用预览端口；Codex，2026-11-12。</summary>
    private static void AddBindings(InstanceProfile profile, IReadOnlyList<LegacyMapping> mappings, HashSet<int> usedPreviewPorts, HashSet<int> listeningPorts)
    {
        int index = 0;
        foreach (LegacyMapping mapping in mappings)
        {
            string identity = profile.Id + "|" + mapping.Port + "|" + index + "|" + mapping.Node;
            profile.Bindings.Add(new PortBinding
            {
                Id = "b-" + StableHash(identity)[..20],
                OriginalPort = mapping.Port,
                PreviewPort = AllocatePort(FirstPreviewPort, LastPreviewPort, usedPreviewPorts, listeningPorts),
                Node = mapping.Node
            });
            index++;
        }
    }

    /// <summary>读取旧格式的有效端口映射，不复制其他字段；Codex，2026-11-12。</summary>
    private static List<LegacyMapping> ReadMappings(JsonElement source, string propertyName)
    {
        List<LegacyMapping> mappings = [];
        if (!source.TryGetProperty(propertyName, out JsonElement array) || array.ValueKind != JsonValueKind.Array)
        {
            return mappings;
        }

        foreach (JsonElement item in array.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            int port = ReadPort(item, "port", 0);
            if (port > 0)
            {
                mappings.Add(new LegacyMapping(port, ReadString(item, "node")));
            }
        }

        return mappings;
    }

    /// <summary>在规定范围内跳过设置重复端口及操作系统监听端口；Codex，2026-11-12。</summary>
    private static int AllocatePort(int first, int last, HashSet<int> usedPorts, HashSet<int> listeningPorts)
    {
        for (int port = first; port <= last; port++)
        {
            if (usedPorts.Contains(port) || listeningPorts.Contains(port))
            {
                continue;
            }

            usedPorts.Add(port);
            return port;
        }

        throw new InvalidOperationException("V2 可用端口已耗尽");
    }

    /// <summary>获取当前系统监听中的 TCP 端口；Codex，2026-11-12。</summary>
    private static HashSet<int> GetListeningPorts()
    {
        IPGlobalProperties properties = IPGlobalProperties.GetIPGlobalProperties();
        HashSet<int> ports = properties.GetActiveTcpListeners().Select(endpoint => endpoint.Port).ToHashSet();
        ports.UnionWith(properties.GetActiveUdpListeners().Select(endpoint => endpoint.Port));
        return ports;
    }

    /// <summary>把输入 ID 校验为安全且唯一的实例路径段；Codex，2026-11-12。</summary>
    private static string ClaimId(string requestedId, HashSet<string> usedIds)
    {
        string baseId = SafeIdPattern.IsMatch(requestedId) ? requestedId : "legacy-" + StableHash(requestedId)[..16];
        string id = baseId;
        int suffix = 2;
        while (!usedIds.Add(id))
        {
            string suffixText = "-" + suffix;
            id = baseId[..Math.Min(baseId.Length, 64 - suffixText.Length)] + suffixText;
            suffix++;
        }

        return id;
    }

    /// <summary>拒绝空值、路径分隔符及点路径 ID；Codex，2026-11-12。</summary>
    private static void ValidateSafeId(string id, string fieldName)
    {
        if (string.IsNullOrWhiteSpace(id) || !SafeIdPattern.IsMatch(id) || id is "." or "..")
        {
            throw new InvalidDataException(fieldName + " 不安全");
        }
    }

    /// <summary>验证版本、全局 ID 唯一性及实例端口唯一性；Codex，2026-11-12。</summary>
    public static void Validate(ManagerSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (settings.SchemaVersion != 2 || settings.Instances is null)
        {
            throw new InvalidDataException("设置版本或实例列表无效");
        }

        HashSet<string> ids = new(StringComparer.OrdinalIgnoreCase);
        HashSet<int> previewPorts = [];
        HashSet<int> controllerPorts = [];
        foreach (InstanceProfile instance in settings.Instances)
        {
            if (instance is null || instance.Bindings is null)
            {
                throw new InvalidDataException("实例设置无效");
            }

            ValidateUniqueId(instance.Id, ids);
            if (string.IsNullOrWhiteSpace(instance.Name) || string.IsNullOrWhiteSpace(instance.Kind) || instance.SubscriptionUrl is null ||
                instance.ControllerPort < FirstControllerPort || instance.ControllerPort > LastControllerPort || !controllerPorts.Add(instance.ControllerPort))
            {
                throw new InvalidDataException("实例字段或控制端口无效");
            }

            if (instance.Kind.Equals("chatgpt", StringComparison.OrdinalIgnoreCase) && !instance.StrictNoDirect)
            {
                throw new InvalidDataException("ChatGPT 实例必须禁止 DIRECT");
            }

            foreach (PortBinding binding in instance.Bindings)
            {
                if (binding is null)
                {
                    throw new InvalidDataException("端口绑定无效");
                }

                ValidateUniqueId(binding.Id, ids);
                if (binding.OriginalPort < 1 || binding.OriginalPort > 65535 || binding.PreviewPort < 1 || binding.PreviewPort > 65535 || !previewPorts.Add(binding.PreviewPort))
                {
                    throw new InvalidDataException("实例代理端口无效或重复");
                }

                if (binding.Node is null)
                {
                    throw new InvalidDataException("绑定节点字段无效");
                }

                if (binding.Chain is not null)
                {
                    ValidateChain(binding.Chain, instance);
                }
            }
        }

        return;
    }

    /// <summary>验证链路模式、协议和本地前置端口；Codex，2026-11-12。</summary>
    private static void ValidateChain(ChainSpec chain, InstanceProfile instance)
    {
        if (chain.FrontMode is not ("subscription" or "local_port") || chain.LandingMode is not ("subscription" or "custom") ||
            chain.FrontLocalProtocol is not ("socks5" or "http") || chain.FrontLocalPort is < 1 or > 65535 ||
            chain.FrontNode is null || chain.LandingSubscriptionUrl is null || chain.LandingNode is null || chain.LandingSpec is null)
        {
            throw new InvalidDataException("链路字段无效");
        }

        if (chain.Enabled && chain.FrontMode == "subscription" && string.IsNullOrWhiteSpace(instance.SubscriptionUrl))
        {
            throw new InvalidDataException("订阅前置链路缺少实例主订阅");
        }

        if (chain.Enabled && chain.FrontMode == "local_port" &&
            (chain.FrontLocalPort == instance.ControllerPort || instance.Bindings.Any(binding => binding.PreviewPort == chain.FrontLocalPort)))
        {
            throw new InvalidDataException("本地前置端口与实例监听端口冲突");
        }

        if (chain.Enabled && chain.LandingMode == "subscription" && string.IsNullOrWhiteSpace(chain.LandingSubscriptionUrl) && string.IsNullOrWhiteSpace(instance.SubscriptionUrl))
        {
            throw new InvalidDataException("订阅落地链路缺少主订阅或独立订阅");
        }

        if (chain.Enabled && chain.LandingMode == "custom" && string.IsNullOrWhiteSpace(chain.LandingSpec))
        {
            throw new InvalidDataException("自定义落地链路缺少节点配置");
        }

        return;
    }

    /// <summary>验证一个不重复的路径安全 ID；Codex，2026-11-12。</summary>
    private static void ValidateUniqueId(string id, HashSet<string> ids)
    {
        ValidateSafeId(id, "设置 ID");
        if (!ids.Add(id))
        {
            throw new InvalidDataException("设置 ID 重复");
        }

        return;
    }

    /// <summary>判断错误是否属于可尝试备份恢复的文件或 JSON 问题；Codex，2026-11-12。</summary>
    private static bool IsSettingsReadFailure(Exception exception)
    {
        return exception is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or ArgumentException or NotSupportedException;
    }

    /// <summary>读取对象中的字符串字段，不输出字段值；Codex，2026-11-12。</summary>
    /// <summary>导入旧版可选布尔开关，缺失时保持基础版默认值；Codex，2026-11-12。</summary>
    private static bool ReadBoolean(JsonElement root, string name, bool fallback)
    {
        return root.TryGetProperty(name, out JsonElement value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False ? value.GetBoolean() : fallback;
    }

    private static string ReadString(JsonElement source, string propertyName, string fallback = "")
    {
        if (source.TryGetProperty(propertyName, out JsonElement value) && value.ValueKind == JsonValueKind.String)
        {
            return value.GetString() ?? fallback;
        }

        return fallback;
    }

    /// <summary>读取非空字符串字段，避免导入空实例名称；Codex，2026-11-12。</summary>
    private static string ReadNonEmptyString(JsonElement source, string propertyName, string fallback)
    {
        string value = ReadString(source, propertyName, fallback);
        if (string.IsNullOrWhiteSpace(value))
        {
            return fallback;
        }

        return value;
    }

    /// <summary>读取合法整数端口，否则使用指定默认值；Codex，2026-11-12。</summary>
    private static int ReadPort(JsonElement source, string propertyName, int fallback)
    {
        if (!source.TryGetProperty(propertyName, out JsonElement value))
        {
            return fallback;
        }

        int port = value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int number) ? number : 0;
        if (port is < 1 or > 65535)
        {
            return fallback;
        }

        return port;
    }

    /// <summary>生成稳定的小写 SHA-256 标识；Codex，2026-11-12。</summary>
    private static string StableHash(string value)
    {
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
    }

    /// <summary>旧设置中的端口和节点字段；Codex，2026-11-12。</summary>
    private sealed record LegacyMapping(int Port, string Node);
}
