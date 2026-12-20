namespace ProxyManager.Core;

/// <summary>仅发现 Antigravity App，旧 IDE 路径不再作为有效目标；Codex。</summary>
public static class AntigravityDiscovery
{
    /// <summary>优先保留有效的绝对手动路径，否则按实例意图搜索已知安装位置；Codex，2026-11-14。</summary>
    public static string ResolveExecutablePath(string? configuredPath, string? instanceName, string? localAppData, string? programFiles)
    {
        if (!string.IsNullOrWhiteSpace(configuredPath) && !configuredPath.Contains("Antigravity IDE", StringComparison.OrdinalIgnoreCase) && Path.IsPathFullyQualified(configuredPath) && File.Exists(configuredPath))
        {
            return Path.GetFullPath(configuredPath);
        }

        string[] appCandidates = GetCandidates(localAppData ?? "", programFiles ?? "");
        IEnumerable<string> candidates = appCandidates;
        foreach (string candidate in candidates)
        {
            if (Path.IsPathFullyQualified(candidate) && File.Exists(candidate))
            {
                return Path.GetFullPath(candidate);
            }
        }

        throw new FileNotFoundException("未找到 Antigravity App，请安装 App 或选择其程序路径；不支持 IDE。 ");
    }

    /// <summary>按标准安装目录构造一个发行版本的候选路径；Codex，2026-11-14。</summary>
    private static string[] GetCandidates(string localAppData, string programFiles)
    {
        string productDirectory = "antigravity";
        string executableName = "Antigravity.exe";
        List<string> candidates = [];
        if (!string.IsNullOrWhiteSpace(localAppData))
        {
            candidates.Add(Path.Combine(localAppData, "Programs", productDirectory, executableName));
        }

        if (!string.IsNullOrWhiteSpace(programFiles))
        {
            candidates.Add(Path.Combine(programFiles, "Antigravity", executableName));
        }

        return candidates.ToArray();
    }
}
