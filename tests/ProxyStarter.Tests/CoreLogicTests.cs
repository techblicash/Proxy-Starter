using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using ProxyStarter.App.Models;
using ProxyStarter.App.Services;
using Xunit;

namespace ProxyStarter.Tests;

public sealed class SubscriptionParserTests
{
    private readonly SubscriptionParser _parser = new();

    [Fact]
    public void Parse_VlessRealityWithPercentNameAndIpv6_Succeeds()
    {
        var link = "vless://11111111-1111-1111-1111-111111111111@[2001:db8::1]:443?encryption=none&security=reality&sni=example.com&fp=chrome&pbk=pub123&sid=ab12&alpn=h2,http/1.1&allowInsecure=1#Speed%20100%_Node";

        var result = _parser.Parse(link, "Sub", "sub1");

        Assert.Single(result.Nodes);
        Assert.Single(result.Proxies);
        var node = result.Nodes[0];
        var proxy = result.Proxies[0];

        Assert.Equal("2001:db8::1", node.Address);
        Assert.Equal(443, node.Port);
        Assert.Equal("vless", node.Type);
        Assert.True((bool)proxy["tls"]);
        Assert.True((bool)proxy["skip-cert-verify"]);
        Assert.IsType<Dictionary<string, object>>(proxy["reality-opts"]);
        var reality = (Dictionary<string, object>)proxy["reality-opts"];
        Assert.Equal("pub123", reality["public-key"]);
        Assert.Equal("ab12", reality["short-id"]);
    }

    [Fact]
    public void Parse_MalformedVmessLine_DoesNotAbortSubsequentNodes()
    {
        var badVmess = "vmess://" + Convert.ToBase64String(Encoding.UTF8.GetBytes("{not-valid-json"));
        var goodVmessJson = """{"v":"2","ps":"HK-01","add":"hk.example.com","port":"443","id":"22222222-2222-2222-2222-222222222222","aid":"0","net":"ws","host":"cdn.example.com","path":"/ws","tls":"tls"}""";
        var goodVmess = "vmess://" + Convert.ToBase64String(Encoding.UTF8.GetBytes(goodVmessJson));
        var content = badVmess + "\n" + goodVmess;

        var result = _parser.Parse(content, "Sub", "sub1");

        Assert.Single(result.Nodes);
        Assert.Equal("HK-01", result.Nodes[0].Name);
        var proxy = result.Proxies[0];
        Assert.Equal("cdn.example.com", proxy["sni"]);
        Assert.True((bool)proxy["tls"]);
    }

    [Fact]
    public void Parse_ShadowsocksSip002Plugin_SplitsIntoPluginAndOpts()
    {
        var userInfo = Convert.ToBase64String(Encoding.UTF8.GetBytes("aes-256-gcm:secret-pass"));
        var link = $"ss://{userInfo}@ss.example.com:8388?plugin=obfs-local%3Bobfs%3Dhttp%3Bobfs-host%3Dbing.com#SS-Obfs";

        var result = _parser.Parse(link, "Sub", "sub1");

        Assert.Single(result.Proxies);
        var proxy = result.Proxies[0];
        Assert.Equal("obfs", proxy["plugin"]);
        var opts = Assert.IsType<Dictionary<string, object>>(proxy["plugin-opts"]);
        Assert.Equal("http", opts["mode"]);
        Assert.Equal("bing.com", opts["host"]);
    }
}

public sealed class ConfigAndNetworkTests
{
    [Theory]
    [InlineData("1.2.3.4", true, "IP-CIDR,1.2.3.4/32,REJECT")]
    [InlineData("10.0.0.0/8", true, "IP-CIDR,10.0.0.0/8,REJECT")]
    [InlineData("2001:db8::1", true, "IP-CIDR6,2001:db8::1/128,REJECT")]
    [InlineData("2001:db8::/32", true, "IP-CIDR6,2001:db8::/32,REJECT")]
    [InlineData("1.2.3.4/99", false, "")]
    [InlineData("example.com", false, "")]
    public void TryFormatIpRule_HandlesIpv4AndIpv6Correctly(string input, bool expectedOk, string expectedRule)
    {
        var ok = ConfigWriter.TryFormatIpRule(input, out var rule);
        Assert.Equal(expectedOk, ok);
        Assert.Equal(expectedRule, rule);
    }

    [Fact]
    public void MihomoDnsConfig_FiltersFakeIpLoopbackAndApipa()
    {
        Assert.False(MihomoDnsConfig.IsSafeUpstreamIpv4(IPAddress.Parse("127.0.0.1")));
        Assert.False(MihomoDnsConfig.IsSafeUpstreamIpv4(IPAddress.Parse("198.18.0.2")));
        Assert.False(MihomoDnsConfig.IsSafeUpstreamIpv4(IPAddress.Parse("198.19.1.1")));
        Assert.False(MihomoDnsConfig.IsSafeUpstreamIpv4(IPAddress.Parse("169.254.1.5")));
        Assert.True(MihomoDnsConfig.IsSafeUpstreamIpv4(IPAddress.Parse("223.5.5.5")));
        Assert.True(MihomoDnsConfig.IsSafeUpstreamIpv4(IPAddress.Parse("192.168.1.1")));
    }

    [Fact]
    public void MihomoDnsConfig_BindsLocalhostByDefaultWithEncryptedFallback()
    {
        var dns = MihomoDnsConfig.Build(geoIpFiltering: false);

        Assert.Equal("127.0.0.1:1053", dns["listen"]);
        var fallback = Assert.IsType<string[]>(dns["fallback"]);
        Assert.All(fallback, server => Assert.True(
            server.StartsWith("https://", StringComparison.Ordinal) || server.StartsWith("tls://", StringComparison.Ordinal)));
    }

    [Fact]
    public void SystemProxyService_FormatsSocksOnlyAndMergesBypassEntries()
    {
        var socksOnly = new AppSettings { MixedPort = 0, HttpPort = 0, SocksPort = 7892 };
        Assert.Equal("socks=127.0.0.1:7892", SystemProxyService.BuildProxyServer(socksOnly));

        var mixed = new AppSettings { MixedPort = 7890, HttpPort = 7891, SocksPort = 7892 };
        Assert.Equal("127.0.0.1:7890", SystemProxyService.BuildProxyServer(mixed));

        var merged = SystemProxyService.BuildProxyOverride("*.corp.internal");
        Assert.Contains("*.corp.internal", merged);
        Assert.Contains("<local>", merged);
        Assert.Contains("127.*", merged);
    }

    [Fact]
    public void RoutingDefaults_SplitsNestedCompoundRulesAndRewritesTarget()
    {
        var rule = "AND,((DOMAIN,example.com),(DST-PORT,443)),OldGroup";
        var rewritten = RoutingDefaults.RewriteRule(rule, target => RoutingDefaults.MapMihomoTarget(target, "PROXY"));

        Assert.Equal("AND,((DOMAIN,example.com),(DST-PORT,443)),PROXY", rewritten);
    }

    [Fact]
    public void CoreDownloadService_ParsesReleaseDigestsAndChecksums()
    {
        var hash = new string('a', 64);
        Assert.Equal(hash, CoreDownloadService.ExtractSha256FromDigest($"sha256:{hash}"));
        Assert.Null(CoreDownloadService.ExtractSha256FromDigest("md5:1234"));

        var checksums = $"{new string('b', 64)}  other.zip\n{hash}  *mihomo-windows-amd64-v1.zip\n";
        Assert.Equal(hash, CoreDownloadService.ParseExpectedSha256(checksums, "mihomo-windows-amd64-v1.zip"));
    }

    [Fact]
    public void AtomicFile_WritesCreatesBackupAndReadsLazily()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"proxystarter-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var path = Path.Combine(tempDir, "sample.json");
            AtomicFile.WriteAllText(path, "{\"v\":1}");
            AtomicFile.WriteAllText(path, "{\"v\":2}");

            var candidates = AtomicFile.ReadTextCandidates(path).ToList();
            Assert.Equal(2, candidates.Count);
            Assert.Equal("{\"v\":2}", candidates[0]);
            Assert.Equal("{\"v\":1}", candidates[1]);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }
}
