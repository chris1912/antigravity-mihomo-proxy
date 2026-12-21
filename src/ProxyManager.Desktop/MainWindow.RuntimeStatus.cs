using System.Diagnostics;
using System.IO;
using System.Text.Json;
using ProxyManager.Core;

namespace ProxyManager.Desktop;

public partial class MainWindow
{
    /// <summary>核对实例清单PID、启动时间和映像，并确认配置端口在监听；失败保守展示为草稿；Codex，2026-11-14。</summary>
    private void SampleInstanceRuntime(string id)
    {
        _runningInstances[id] = false;
        if (_smokeTest) { return; }
        string manifest = Path.Combine(_projectRoot, "runtime", "v2", "manifests", id + ".json");
        try
        {
            if (!File.Exists(manifest)) { return; }
            using JsonDocument document = JsonDocument.Parse(File.ReadAllText(manifest));
            JsonElement root = document.RootElement;
            if (root.GetProperty("runtimeId").GetString() != id) { return; }
            using Process process = Process.GetProcessById(root.GetProperty("processId").GetInt32());
            if (process.HasExited || process.StartTime.ToUniversalTime() != root.GetProperty("startedAt").GetDateTimeOffset().UtcDateTime
                || !string.Equals(process.MainModule?.FileName, Path.Combine(_projectRoot, "mihomo.exe"), StringComparison.OrdinalIgnoreCase)) { return; }
            if (!new CoreProcessManager(_projectRoot).IsVerifiedOwner(id, process.Id)) { return; }
            var instance = _manager?.Settings.Instances.FirstOrDefault(item => item.Id == id);
            if (instance is null) { return; }
            var listening = System.Net.NetworkInformation.IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Select(endpoint => endpoint.Port).ToHashSet();
            // 未分配的端口保留在编辑器，不参与运行状态判定。Codex，2026-10-17。
            _runningInstances[id] = listening.Contains(instance.ControllerPort) && instance.ActiveBindings.All(binding => listening.Contains(binding.PreviewPort));
        }
        catch (Exception ex) when (ex is IOException or JsonException or ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception or KeyNotFoundException or UnauthorizedAccessException)
        {
            _runningInstances[id] = false;
        }
        return;
    }
}
