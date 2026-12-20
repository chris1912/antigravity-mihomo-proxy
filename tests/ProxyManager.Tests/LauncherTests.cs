using System.Reflection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ProxyManager.Core;

namespace ProxyManager.Tests;

/// <summary>检查参数边界和子进程环境，不启动真实应用；Codex，2026-11-12。</summary>
[TestClass]
public sealed class LauncherTests
{
    [TestMethod]
    public void CombinedProxyFlagDoesNotConsumeFollowingUserArgument()
    {
        string file = Path.Combine(Path.GetTempPath(), "v2-launch-fixture-" + Guid.NewGuid().ToString("N") + ".exe");
        File.WriteAllBytes(file, []);
        try
        {
            var binding = new PortBinding { Id = "b", OriginalPort = 7900, PreviewPort = 17880 };
            var instance = new InstanceProfile { Kind = "chatgpt", Bindings = [binding], Launch = new LaunchProfile { ExecutablePath = file } };
            var start = ApplicationLauncher.CreateStartInfo(instance, binding, ["--proxy-server=http://old.invalid", "argument with spaces", "--enable-quic", "--disable-quic=false"]);
            CollectionAssert.Contains(start.ArgumentList.ToArray(), "argument with spaces");
            CollectionAssert.Contains(start.ArgumentList.ToArray(), "--proxy-server=http://127.0.0.1:17880");
            CollectionAssert.Contains(start.ArgumentList.ToArray(), "--proxy-bypass-list=<-loopback>");
            Assert.AreEqual("http://127.0.0.1:17880", start.Environment["HTTPS_PROXY"]);
            Assert.AreEqual("localhost,127.0.0.1,::1", start.Environment["NO_PROXY"]);
            CollectionAssert.Contains(start.ArgumentList.ToArray(), "--disable-quic");
            Assert.IsFalse(start.ArgumentList.Contains("--enable-quic"));
            Assert.IsFalse(start.ArgumentList.Contains("--disable-quic=false"));
        }
        finally { File.Delete(file); }
        return;
    }

    /// <summary>验证 ChatGPT 自动路径构造不写回设置且保留 QUIC 开关；Codex，2026-11-13。</summary>
    [TestMethod]
    public void AutomaticChatGptStartInfoUsesResolvedPathWithoutChangingProfile()
    {
        string file = Path.Combine(Path.GetTempPath(), "v2-chatgpt-launch-fixture-" + Guid.NewGuid().ToString("N") + ".exe");
        File.WriteAllBytes(file, []);
        try
        {
            var binding = new PortBinding { Id = "b", OriginalPort = 7900, PreviewPort = 17880 };
            var instance = new InstanceProfile
            {
                Kind = "chatgpt",
                Bindings = [binding],
                Launch = new LaunchProfile { ExecutablePath = "", DisableQuic = false }
            };
            MethodInfo createAutomaticStartInfo = typeof(ApplicationLauncher)
                .GetMethods(BindingFlags.NonPublic | BindingFlags.Static)
                .Single(method => method.Name == nameof(ApplicationLauncher.CreateStartInfo) && method.GetParameters().Length == 6);
            var start = (System.Diagnostics.ProcessStartInfo)(createAutomaticStartInfo.Invoke(null, new object?[] { instance, binding, Array.Empty<string>(), file, false, file })
                ?? throw new AssertFailedException("自动启动信息未创建"));

            Assert.AreEqual(Path.GetFullPath(file), start.FileName);
            Assert.AreEqual("http://127.0.0.1:17880", start.Environment["HTTP_PROXY"]);
            CollectionAssert.Contains(start.ArgumentList.ToArray(), "--proxy-server=http://127.0.0.1:17880");
            CollectionAssert.Contains(start.ArgumentList.ToArray(), "--proxy-bypass-list=<-loopback>");
            Assert.AreEqual(2, start.ArgumentList.Count);
            Assert.IsFalse(start.ArgumentList.Contains("--disable-quic"));
            Assert.AreEqual("", instance.Launch.ExecutablePath);
        }
        finally { File.Delete(file); }
        return;
    }
}
