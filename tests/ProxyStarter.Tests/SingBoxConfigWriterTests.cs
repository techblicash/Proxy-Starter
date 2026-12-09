using System;
using System.Collections.Generic;
using System.Linq;
using ProxyStarter.App.Models;
using ProxyStarter.App.Services;
using Xunit;

namespace ProxyStarter.Tests;

public sealed class SingBoxConfigWriterTests
{
    [Fact]
    public void BuildInbounds_WhenTunEnabled_IncludesTunInboundAndRespectsAllowLan()
    {
        var settings = new AppSettings
        {
            AllowLan = false,
            MixedPort = 7890,
            HttpPort = 0,
            SocksPort = 0,
            TunEnabled = true
        };

        var inbounds = SingBoxConfigWriter.BuildInbounds(settings);

        Assert.Equal(2, inbounds.Count);
        Assert.Equal("127.0.0.1", inbounds[0]["listen"]);
        var tun = Assert.Single(inbounds, item => Equals(item["type"], "tun"));
        Assert.Equal("tun-in", tun["tag"]);
        Assert.True((bool)tun["auto_route"]);
        Assert.True((bool)tun["strict_route"]);
    }

    [Fact]
    public void TryBuildOutbound_VlessWithRealityOptsWithoutSecurityField_EnablesRealityAndUtls()
    {
        var proxy = new Dictionary<string, object>
        {
            ["name"] = "Reality-Node",
            ["type"] = "vless",
            ["server"] = "node.example.com",
            ["port"] = 443,
            ["uuid"] = "11111111-1111-1111-1111-111111111111",
            ["servername"] = "www.microsoft.com",
            ["reality-opts"] = new Dictionary<string, object>
            {
                ["public-key"] = "pubkey-xyz",
                ["short-id"] = "abcd"
            }
        };

        var ok = SingBoxConfigWriter.TryBuildOutbound(proxy, new HashSet<string>(StringComparer.OrdinalIgnoreCase), out var outbound);

        Assert.True(ok);
        var tls = Assert.IsType<Dictionary<string, object>>(outbound["tls"]);
        Assert.True((bool)tls["enabled"]);
        var reality = Assert.IsType<Dictionary<string, object>>(tls["reality"]);
        Assert.True((bool)reality["enabled"]);
        Assert.Equal("pubkey-xyz", reality["public_key"]);
        Assert.Equal("abcd", reality["short_id"]);
        Assert.True(tls.ContainsKey("utls"));
    }

    [Fact]
    public void TryBuildOutbound_H2AndShadowsocksPlugin_MapsCorrectly()
    {
        var h2Proxy = new Dictionary<string, object>
        {
            ["name"] = "VMess-H2",
            ["type"] = "vmess",
            ["server"] = "h2.example.com",
            ["port"] = 443,
            ["uuid"] = "22222222-2222-2222-2222-222222222222",
            ["network"] = "h2",
            ["h2-opts"] = new Dictionary<string, object>
            {
                ["path"] = "/ray",
                ["host"] = new[] { "cdn.example.com" }
            }
        };

        Assert.True(SingBoxConfigWriter.TryBuildOutbound(h2Proxy, new HashSet<string>(StringComparer.OrdinalIgnoreCase), out var h2Outbound));
        var transport = Assert.IsType<Dictionary<string, object>>(h2Outbound["transport"]);
        Assert.Equal("http", transport["type"]);
        Assert.Equal("/ray", transport["path"]);

        var ssProxy = new Dictionary<string, object>
        {
            ["name"] = "SS-Obfs",
            ["type"] = "ss",
            ["server"] = "ss.example.com",
            ["port"] = 8388,
            ["cipher"] = "aes-256-gcm",
            ["password"] = "secret",
            ["plugin"] = "obfs",
            ["plugin-opts"] = new Dictionary<string, object>
            {
                ["mode"] = "http",
                ["host"] = "bing.com"
            }
        };

        Assert.True(SingBoxConfigWriter.TryBuildOutbound(ssProxy, new HashSet<string>(StringComparer.OrdinalIgnoreCase), out var ssOutbound));
        Assert.Equal("obfs-local", ssOutbound["plugin"]);
        Assert.Contains("obfs=http", ssOutbound["plugin_opts"]?.ToString());
        Assert.Contains("obfs-host=bing.com", ssOutbound["plugin_opts"]?.ToString());
    }
}
