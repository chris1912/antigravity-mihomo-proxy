using Microsoft.VisualStudio.TestTools.UnitTesting;
using ProxyManager.Core;

namespace ProxyManager.Tests;

/// <summary>落地输入转换保持凭据及传输选项语义；Codex，2026-11-12。</summary>
[TestClass]
public sealed class LandingTests
{
    [TestMethod]
    public void QuotedYamlCredentialsRemainStrings()
    {
        var node = LandingNodeParser.Parse("type: socks5\nserver: 127.0.0.1\nport: 1080\nusername: \"true\"\npassword: \"007\"\n", "exit", "front");
        Assert.AreEqual("007", node["password"]);
        Assert.AreEqual("true", node["username"]);
        Assert.AreEqual("front", node["dialer-proxy"]);
        return;
    }

    [TestMethod]
    public void EncodedUriCredentialsAndTlsArePreserved()
    {
        var node = LandingNodeParser.Parse("https://user:p%40ss@127.0.0.1:9443", "exit", "front");
        Assert.AreEqual("p@ss", node["password"]);
        Assert.AreEqual(true, node["tls"]);
        return;
    }

    [TestMethod]
    public void DirectLandingCannotBypassChain()
    {
        Assert.ThrowsExactly<InvalidDataException>(() => LandingNodeParser.Parse("type: direct\nname: bypass", "exit", "front"));
        return;
    }
}
