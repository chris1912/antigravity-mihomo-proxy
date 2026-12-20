using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;

namespace ProxyManager.Core;

/// <summary>迁移参考项目的进程级 WinHTTP 代理模块，仅在明确启动时部署；Codex，2026-11-13。</summary>
internal static class CodexProxyShim
{
    // 固定为只读参考部署中取得的二进制哈希，未知 DLL 不覆盖。
    private const string ExpectedHash = "C0E682D169EEE08F7DF401E7FF66571F42902E22A50485E3E1B1EDA1A62B53E5";
    private const string Marker = "proxy-manager-v2-shim.owner";

    /// <summary>先检查应用均已退出，再逐目录备份并部署，失败不继续启动应用；Codex，2026-11-13。</summary>
    internal static void Install(ChatGptTarget target, int port)
    {
        Install(target, port, GetDefaultRoot(), isProcessRunning: null);
        return;
    }

    /// <summary>支持注入根目录与进程探测的可测试部署入口，允许 codex.exe 直接位于根目录或子目录；Codex，2026-11-13。</summary>
    internal static void Install(ChatGptTarget target, int port, string root, Func<string, bool>? isProcessRunning = null)
    {
        if (port is < 1 or > 65535) { throw new ArgumentOutOfRangeException(nameof(port)); }
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        string normalizedRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (!Directory.Exists(normalizedRoot) || string.IsNullOrWhiteSpace(target.CodexBinPath)) { throw new InvalidOperationException("未找到 Codex 二进制目录，无法部署子进程专用代理；未启动应用。"); }
        string[] directories = ResolveVerifiedDirectories(normalizedRoot);
        if (directories.Length == 0) { throw new InvalidOperationException("未找到 codex.exe，无法部署专用代理。"); }
        foreach (string name in new[] { "ChatGPT", "codex" })
        {
            if (isProcessRunning is not null)
            {
                if (isProcessRunning(name)) { throw new InvalidOperationException("ChatGPT/Codex 仍在运行；请先保存工作并正常退出，再点击专用启动。不会自动结束当前会话。"); }
                continue;
            }

            foreach (Process process in Process.GetProcessesByName(name))
            {
                using (process)
                {
                    if (!process.HasExited) { throw new InvalidOperationException("ChatGPT/Codex 仍在运行；请先保存工作并正常退出，再点击专用启动。不会自动结束当前会话。"); }
                }
            }
        }
        using Stream stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("ProxyManager.CodexWinHttp") ?? throw new InvalidDataException("缺少 Codex 代理模块。");
        using var buffer = new MemoryStream(); stream.CopyTo(buffer); byte[] dll = buffer.ToArray();
        if (Convert.ToHexString(SHA256.HashData(dll)) != ExpectedHash) { throw new InvalidDataException("代理模块哈希校验失败。"); }
        foreach (string directory in directories)
        {
            string path = Path.Combine(directory, "winhttp.dll");
            if (File.Exists(path) && Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))) != ExpectedHash) { throw new InvalidOperationException("发现未知 winhttp.dll，拒绝覆盖；请先核查既有模块。"); }
        }
        // 先备份全部既有配置，部署异常会保留可恢复文件，并阻止启动。
        foreach (string directory in directories.Prepend(normalizedRoot).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            string config = Path.Combine(directory, "codex-proxy-override.txt");
            if (File.Exists(config) && !File.Exists(config + ".before-v2")) { File.Copy(config, config + ".before-v2", false); }
        }
        foreach (string directory in directories)
        {
            string path = Path.Combine(directory, "winhttp.dll");
            if (!File.Exists(path)) { File.WriteAllBytes(path, dll); }
            File.WriteAllText(Path.Combine(directory, Marker), ExpectedHash, new UTF8Encoding(false));
            WriteOverride(directory, "127.0.0.1:" + port);
        }
        WriteOverride(normalizedRoot, "127.0.0.1:" + port);
        return;
    }

    /// <summary>返回本地 Codex 二进制根目录的规范路径；Codex，2026-11-13。</summary>
    internal static string GetDefaultRoot()
    {
        return Path.GetFullPath(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OpenAI", "Codex", "bin"))
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    /// <summary>枚举并校验位于根目录自身或其子目录下的全部 codex.exe 目录；Codex，2026-11-13。</summary>
    internal static string[] ResolveVerifiedDirectories(string root)
    {
        string normalizedRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (!Directory.Exists(normalizedRoot)) { return []; }
        string[] directories = Directory.GetFiles(normalizedRoot, "codex.exe", SearchOption.AllDirectories)
            .Select(Path.GetDirectoryName)
            .OfType<string>()
            .Select(Path.GetFullPath)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        foreach (string directory in directories)
        {
            if (!IsSameOrSubdirectory(directory, normalizedRoot)) { throw new InvalidDataException("Codex 目录越界。"); }
        }
        return directories;
    }

    /// <summary>判断候选路径是否为根目录本身或位于根目录之下，避免误把根目录本身判成越界；Codex，2026-11-13。</summary>
    internal static bool IsSameOrSubdirectory(string candidate, string root)
    {
        string normalizedRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string normalizedCandidate = Path.GetFullPath(candidate).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return string.Equals(normalizedCandidate, normalizedRoot, StringComparison.OrdinalIgnoreCase)
            || normalizedCandidate.StartsWith(normalizedRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>只识别本版本已部署且哈希一致的模块，旧版或未知模块继续保护。</summary>
    internal static bool IsOwned(string directory)
    {
        string path = Path.Combine(directory, "winhttp.dll");
        return File.Exists(Path.Combine(directory, Marker)) && File.Exists(path)
            && File.ReadAllText(Path.Combine(directory, Marker)).Trim() == ExpectedHash
            && Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))) == ExpectedHash;
    }

    /// <summary>为全部已核验的自有目录切回系统模式，不删除或覆盖未知模块。</summary>
    internal static void UseSystem(ChatGptTarget target)
    {
        UseSystem(target, GetDefaultRoot());
        return;
    }

    /// <summary>支持注入根目录的切回系统模式实现，确保根目录和哈希子目录同步恢复；Codex，2026-11-13。</summary>
    internal static void UseSystem(ChatGptTarget target, string defaultRoot)
    {
        if (string.IsNullOrWhiteSpace(target.CodexBinPath)) { return; }
        string? targetDir = Path.GetDirectoryName(target.CodexBinPath);
        if (string.IsNullOrWhiteSpace(targetDir)) { return; }

        if (Directory.Exists(defaultRoot) && IsSameOrSubdirectory(targetDir, defaultRoot))
        {
            string normalizedRoot = Path.GetFullPath(defaultRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string[] candidates = ResolveVerifiedDirectories(normalizedRoot)
                .Append(Path.GetFullPath(targetDir))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            bool anyOwned = false;
            foreach (string directory in candidates)
            {
                if (!IsOwned(directory)) { continue; }
                WriteOverride(directory, "system");
                anyOwned = true;
            }
            if (anyOwned) { WriteOverride(normalizedRoot, "system"); }
            return;
        }

        if (!IsOwned(targetDir)) { return; }
        WriteOverride(targetDir, "system");
        return;
    }

    /// <summary>原子更新并读回配置，禁止旧版的静默失败。</summary>
    private static void WriteOverride(string directory, string value)
    {
        string path = Path.Combine(directory, "codex-proxy-override.txt");
        string temporary = path + ".v2.tmp";
        File.WriteAllText(temporary, value, new UTF8Encoding(false));
        File.Move(temporary, path, true);
        if (File.ReadAllText(path, Encoding.UTF8) != value) { throw new IOException("Codex 专用端口配置读回失败。"); }
        return;
    }
}
