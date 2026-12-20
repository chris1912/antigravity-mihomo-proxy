namespace ProxyManager.Desktop;

/// <summary>集中生成桌面快捷方式参数，避免界面自行拼接参数边界；Codex。</summary>
internal static class ShortcutArguments
{
    internal static string Build(string projectRoot, string instanceId, string bindingId)
    {
        return "--project-root " + Quote(projectRoot) + " --launch-instance " + Quote(instanceId) + " --binding " + Quote(bindingId);
    }

    /// <summary>按 Windows argv 规则转义：引号前反斜杠翻倍，闭引号前的尾随反斜杠也翻倍；Codex。</summary>
    private static string Quote(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.IndexOfAny(['\0', '\r', '\n']) >= 0) { throw new ArgumentException("快捷方式参数包含无效控制字符。", nameof(value)); }
        var result = new System.Text.StringBuilder("\"");
        int slashes = 0;
        foreach (char character in value)
        {
            if (character == '\\')
            {
                slashes++;
                continue;
            }
            if (character == '"')
            {
                result.Append('\\', slashes * 2 + 1);
            }
            else { result.Append('\\', slashes); }
            result.Append(character);
            slashes = 0;
        }
        result.Append('\\', slashes * 2);
        result.Append('"');
        return result.ToString();
    }
}
