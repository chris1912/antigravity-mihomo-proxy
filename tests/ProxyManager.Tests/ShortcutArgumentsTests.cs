using System.Runtime.InteropServices;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ProxyManager.Desktop;

namespace ProxyManager.Tests;

/// <summary>用 Windows 原生解析器验证快捷方式参数往返，不启动业务应用；Codex。</summary>
[TestClass]
public sealed class ShortcutArgumentsTests
{
    [TestMethod]
    [DataRow(@"D:\example\proxy")]
    [DataRow(@"D:\example\proxy\")]
    [DataRow(@"D:\example with spaces\proxy\")]
    [DataRow(@"D:\")]
    [DataRow(@"\\server\share\proxy\")]
    [DataRow(@"D:\中文目录\代理\\")]
    public void NativeParserPreservesEveryArgument(string root)
    {
        string arguments = ShortcutArguments.Build(root, "main", "example");
        CollectionAssert.AreEqual(new[] { "manager.exe", "--project-root", root, "--launch-instance", "main", "--binding", "example" }, Parse("manager.exe " + arguments));
        return;
    }

    /// <summary>覆盖真实 LNK 持久化，确认 WScript.Shell 不改变参数边界；Codex。</summary>
    [TestMethod]
    public void SavedShortcutRetainsTrailingSlashArguments()
    {
        string directory = Path.Combine(Path.GetTempPath(), "proxy-shortcut-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        string link = Path.Combine(directory, "fixture.lnk");
        string root = @"D:\example with spaces\proxy\";
        dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell")!)!;
        try
        {
            dynamic shortcut = shell.CreateShortcut(link);
            try
            {
                shortcut.TargetPath = Environment.ProcessPath!;
                shortcut.Arguments = ShortcutArguments.Build(root, "main", "example");
                shortcut.Save();
            }
            finally { Marshal.FinalReleaseComObject(shortcut); }
            dynamic saved = shell.CreateShortcut(link);
            try
            {
                CollectionAssert.AreEqual(new[] { "manager.exe", "--project-root", root, "--launch-instance", "main", "--binding", "example" }, Parse("manager.exe " + (string)saved.Arguments));
            }
            finally { Marshal.FinalReleaseComObject(saved); }
        }
        finally
        {
            Marshal.FinalReleaseComObject(shell);
            File.Delete(link);
            Directory.Delete(directory);
        }
        return;
    }

    /// <summary>读取原生参数数组并释放系统分配的内存；Codex。</summary>
    private static string[] Parse(string commandLine)
    {
        IntPtr pointer = CommandLineToArgvW(commandLine, out int count);
        if (pointer == IntPtr.Zero) { throw new InvalidOperationException("Windows 命令行解析失败。"); }
        try
        {
            string[] values = new string[count];
            for (int index = 0; index < count; index++)
            {
                values[index] = Marshal.PtrToStringUni(Marshal.ReadIntPtr(pointer, index * IntPtr.Size))!;
            }
            return values;
        }
        finally { _ = LocalFree(pointer); }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CommandLineToArgvW(string commandLine, out int count);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr pointer);
}
