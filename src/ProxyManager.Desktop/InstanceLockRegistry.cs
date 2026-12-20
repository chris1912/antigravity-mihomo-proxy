using System.Collections.Concurrent;

namespace ProxyManager.Desktop;

/// <summary>统一协调同进程 UI 编辑和 IPC 操作的实例锁；Codex，2026-11-12。</summary>
internal static class InstanceLockRegistry
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Locks = new(StringComparer.OrdinalIgnoreCase);
    public static SemaphoreSlim SettingsLock { get; } = new(1, 1);

    public static SemaphoreSlim ForInstance(string instanceId)
    {
        return Locks.GetOrAdd(instanceId, static _ => new SemaphoreSlim(1, 1));
    }
}
