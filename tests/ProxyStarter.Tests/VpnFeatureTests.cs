using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using ProxyStarter.App.Helpers;
using ProxyStarter.App.Models;
using ProxyStarter.App.Services;
using Xunit;

namespace ProxyStarter.Tests;

public sealed class VpnFeatureTests
{
    [Fact]
    public void BuildPolicy_AndMihomoLeadingRules_WireGuardRoutesIntranetToVpnAndBypassesGateway()
    {
        var profile = new VpnProfile
        {
            Name = "Corp WG",
            Protocol = VpnProtocolType.WireGuard,
            Server = "vpn.corp.example.com",
            Port = 51820,
            WireGuardPeerPublicKey = "peer-pub-key",
            WireGuardLocalAddress = "10.66.0.2/32",
            SplitTunnelOnly = true,
            RouteDomains = "*.corp.local\nfull:git.company.com\nkeyword:intranet",
            RouteCidrs = "10.0.0.0/8\n192.168.100.5\nfd00::/8",
            DnsServers = "10.0.0.53"
        };
        profile.SetWireGuardPrivateKey("client-priv-key");

        var policy = VpnRoutingService.BuildPolicy(profile);
        var rules = VpnRoutingService.BuildMihomoLeadingRules(policy);

        Assert.Equal("DOMAIN,vpn.corp.example.com,DIRECT", rules[0]);
        Assert.Contains("DOMAIN,git.company.com,VPN", rules);
        Assert.Contains("DOMAIN-SUFFIX,corp.local,VPN", rules);
        Assert.Contains("DOMAIN-KEYWORD,intranet,VPN", rules);
        Assert.Contains("IP-CIDR,10.0.0.0/8,VPN,no-resolve", rules);
        Assert.Contains("IP-CIDR,192.168.100.5/32,VPN,no-resolve", rules);
        Assert.Contains("IP-CIDR6,fd00::/8,VPN,no-resolve", rules);

        Assert.True(VpnRoutingService.TryBuildMihomoWireGuardProxy(policy, out var wgProxy));
        Assert.Equal("VPN", wgProxy["name"]);
        Assert.Equal("wireguard", wgProxy["type"]);
        Assert.Equal("10.66.0.2", wgProxy["ip"]);
        Assert.Equal("client-priv-key", wgProxy["private-key"]);
        Assert.Equal("peer-pub-key", wgProxy["public-key"]);
    }

    [Fact]
    public void ApplyMihomoDnsAndTunCoexistence_ArraySslExcludesSubnetsFromTunAndSetsNameserverPolicy()
    {
        var profile = new VpnProfile
        {
            Name = "MotionPro Office",
            Protocol = VpnProtocolType.ArraySsl,
            Server = "203.0.113.10",
            Port = 443,
            SplitTunnelOnly = true,
            RouteDomains = "*.office.local\nfull:oa.office.com",
            RouteCidrs = "10.20.0.0/16\n172.16.0.0/12",
            DnsServers = "10.20.0.53"
        };

        var policy = VpnRoutingService.BuildPolicy(profile);
        var rules = VpnRoutingService.BuildMihomoLeadingRules(policy);

        Assert.Equal("IP-CIDR,203.0.113.10/32,DIRECT,no-resolve", rules[0]);
        Assert.Contains("DOMAIN-SUFFIX,office.local,DIRECT", rules);
        Assert.Contains("IP-CIDR,10.20.0.0/16,DIRECT,no-resolve", rules);

        var dns = new Dictionary<string, object>();
        var tun = new Dictionary<string, object> { ["enable"] = true };
        VpnRoutingService.ApplyMihomoDnsAndTunCoexistence(dns, tun, policy);

        var fakeIpFilter = Assert.IsType<string[]>(dns["fake-ip-filter"]);
        Assert.Contains("+.office.local", fakeIpFilter);
        Assert.Contains("oa.office.com", fakeIpFilter);

        var nsPolicy = Assert.IsType<Dictionary<string, object>>(dns["nameserver-policy"]);
        Assert.Equal("10.20.0.53", nsPolicy["+.office.local"]);
        Assert.Equal("10.20.0.53", nsPolicy["oa.office.com"]);

        var excludes = Assert.IsType<string[]>(tun["route-exclude-address"]);
        Assert.Contains("203.0.113.10/32", excludes);
        Assert.Contains("10.20.0.0/16", excludes);
        Assert.Contains("172.16.0.0/12", excludes);
    }

    [Fact]
    public void OsAdapterVpn_WithDetectedAdapterAndPushedDns_RoutesDomainsViaMihomoVpnDirectOutboundAndSniffer()
    {
        var profile = new VpnProfile
        {
            Name = "Campus Array VPN",
            Protocol = VpnProtocolType.ArraySsl,
            Server = "vpn.tongji.edu.cn",
            Port = 443,
            SplitTunnelOnly = true,
            RouteDomains = "*.tongji.edu.cn\ntongji.edu.cn",
            RouteCidrs = "10.0.0.0/8",
            DnsServers = string.Empty
        };

        var policy = VpnRoutingService.BuildPolicy(
            profile,
            detectedAdapterName: "OpenConnect",
            resolvedGatewayIps: new[] { "202.120.160.5" },
            pushedDnsServers: new[] { "202.120.160.1", "202.120.160.2" });

        Assert.True(policy.HasCoreVpnOutbound);
        Assert.Equal("OpenConnect", policy.EffectiveAdapterName);
        Assert.Equal(new[] { "202.120.160.1", "202.120.160.2" }, policy.DnsServers);
        Assert.Equal(new[] { "202.120.160.1", "202.120.160.2" }, policy.PushedDnsServers);

        Assert.True(VpnRoutingService.TryBuildMihomoVpnDirectProxy(policy, out var directProxy));
        Assert.Equal("VPN", directProxy["name"]);
        Assert.Equal("direct", directProxy["type"]);
        Assert.Equal(true, directProxy["udp"]);
        Assert.Equal("ipv4", directProxy["ip-version"]);
        Assert.Equal("OpenConnect", directProxy["interface-name"]);

        var rules = VpnRoutingService.BuildMihomoLeadingRules(policy);
        Assert.Equal("DOMAIN,vpn.tongji.edu.cn,DIRECT", rules[0]);
        Assert.Contains("IP-CIDR,202.120.160.5/32,DIRECT,no-resolve", rules);
        Assert.Contains("DOMAIN-SUFFIX,tongji.edu.cn,VPN", rules);
        Assert.Contains("IP-CIDR,10.0.0.0/8,VPN,no-resolve", rules);

        var dns = new Dictionary<string, object>();
        var tun = new Dictionary<string, object> { ["enable"] = true };
        VpnRoutingService.ApplyMihomoDnsAndTunCoexistence(dns, tun, policy);

        var fakeIpFilter = Assert.IsType<string[]>(dns["fake-ip-filter"]);
        Assert.Contains("vpn.tongji.edu.cn", fakeIpFilter);
        Assert.DoesNotContain("+.tongji.edu.cn", fakeIpFilter);

        var nsPolicy = Assert.IsType<Dictionary<string, object>>(dns["nameserver-policy"]);
        Assert.Equal(
            new[] { "udp://202.120.160.1:53#VPN", "udp://202.120.160.2:53#VPN" },
            Assert.IsType<string[]>(nsPolicy["+.tongji.edu.cn"]));
        // Gateway hostname under *.tongji.edu.cn stays on direct upstream DNS to prevent loop.
        Assert.Equal("223.5.5.5", nsPolicy["vpn.tongji.edu.cn"]);

        var nrptScript = VpnRoutingService.BuildWindowsNrptSyncScript(policy);
        Assert.Contains("Remove-DnsClientNrptRule -Force", nrptScript);
        Assert.Contains("Add-DnsClientNrptRule -Namespace 'vpn.tongji.edu.cn' -NameServers @('223.5.5.5','119.29.29.29')", nrptScript);
        Assert.Contains("Add-DnsClientNrptRule -Namespace '.tongji.edu.cn' -NameServers @('202.120.160.1','202.120.160.2')", nrptScript);
        Assert.Contains("Add-DnsClientNrptRule -Namespace 'tongji.edu.cn' -NameServers @('202.120.160.1','202.120.160.2')", nrptScript);
        Assert.Contains("Clear-DnsClientCache", nrptScript);

        var nrptCleanup = VpnRoutingService.BuildWindowsNrptSyncScript(null);
        Assert.Contains("Remove-DnsClientNrptRule -Force", nrptCleanup);
        Assert.DoesNotContain("Add-DnsClientNrptRule", nrptCleanup);
        Assert.Contains("Clear-DnsClientCache", nrptCleanup);

        var sniffer = VpnRoutingService.BuildMihomoSnifferConfig(policy);
        Assert.Equal(true, sniffer["enable"]);
        Assert.Equal(true, sniffer["parse-pure-ip"]);
        Assert.Contains("vpn.tongji.edu.cn", Assert.IsType<string[]>(sniffer["skip-domain"]));

        // System proxy must NOT bypass *.tongji.edu.cn once core VPN outbound is active,
        // so browsers send requests to Mihomo/sing-box where DOMAIN-SUFFIX -> VPN routes them.
        var bypass = VpnRoutingService.BuildSystemProxyBypassEntries(policy);
        Assert.Contains("vpn.tongji.edu.cn", bypass);
        Assert.Contains("10.*", bypass);
        Assert.DoesNotContain("tongji.edu.cn", bypass);
        Assert.DoesNotContain("*.tongji.edu.cn", bypass);

        // sing-box DNS must also keep vpn.tongji.edu.cn on dns-local before dns-vpn.
        var sbDns = new Dictionary<string, object>
        {
            ["servers"] = new List<Dictionary<string, object>>(),
            ["rules"] = new List<Dictionary<string, object>>()
        };
        VpnRoutingService.ApplySingBoxDnsCoexistence(sbDns, policy, VpnRoutingService.SingBoxVpnDirectTag);
        var sbRules = Assert.IsType<List<Dictionary<string, object>>>(sbDns["rules"]);
        Assert.Equal("dns-local", sbRules[0]["server"]);
        Assert.Equal(new[] { "vpn.tongji.edu.cn" }, Assert.IsType<string[]>(sbRules[0]["domain"]));
        Assert.Equal(VpnRoutingService.SingBoxVpnDnsTag, sbRules[1]["server"]);
    }

    [Fact]
    public void TryParseOpenConnectRuntimeMeta_ParsesEncodedAdapterNameIndexIpAndDns()
    {
        var line = "PROXYSTARTER_VPN_META:IFNAME=%E4%BB%A5%E5%A4%AA%E7%BD%91%202|IFIDX=42|IP4=10.88.1.5|DNS4=202.120.160.1 202.120.160.2 0.0.0.0|SPLIT_INC=3|BASE=1|DEF_RC=0";
        Assert.True(VpnRoutingService.TryParseOpenConnectRuntimeMeta(
            line,
            out var ifName,
            out var ifIndex,
            out var ip4,
            out var dns4,
            out var defRouteRc,
            out var splitIncCount,
            out var baseScriptFound));

        Assert.Equal("以太网 2", ifName);
        Assert.Equal(42, ifIndex);
        Assert.Equal("10.88.1.5", ip4);
        Assert.Equal(new[] { "202.120.160.1", "202.120.160.2" }, dns4);
        Assert.Equal(0, defRouteRc);
        Assert.Equal(3, splitIncCount);
        Assert.Equal(true, baseScriptFound);

        Assert.False(VpnRoutingService.TryParseOpenConnectRuntimeMeta("CSTP connected", out _, out _, out _, out _));

        Assert.True(VpnRoutingService.TryParseOpenConnectRuntimeError("PROXYSTARTER_VPN_ERROR:Access is denied", out var err));
        Assert.Equal("Access is denied", err);
        Assert.False(VpnRoutingService.TryParseOpenConnectRuntimeError("PROXYSTARTER_VPN_READY", out _));
    }

    [Fact]
    public void SingBoxCoexistence_WireGuardAndOsAdapter_GeneratesExpectedOutboundsRoutesDnsAndTunExcludes()
    {
        var wgProfile = new VpnProfile
        {
            Name = "WG Lab",
            Protocol = VpnProtocolType.WireGuard,
            Server = "wg.lab.internal",
            Port = 51820,
            WireGuardPeerPublicKey = "peer-pub",
            WireGuardLocalAddress = "10.88.0.2/32",
            WireGuardReserved = "1,2,3",
            RouteDomains = "*.lab.local",
            RouteCidrs = "10.88.0.0/16",
            DnsServers = "10.88.0.1"
        };
        wgProfile.SetWireGuardPrivateKey("priv-key");

        var wgPolicy = VpnRoutingService.BuildPolicy(wgProfile);
        Assert.True(VpnRoutingService.TryBuildSingBoxWireGuardOutbound(wgPolicy, out var wgOutbound));
        Assert.Equal("wireguard", wgOutbound["type"]);
        Assert.Equal("vpn", wgOutbound["tag"]);
        Assert.Equal(new[] { 1, 2, 3 }, (int[])wgOutbound["reserved"]);

        var wgRules = VpnRoutingService.BuildSingBoxLeadingRouteRules(wgPolicy, VpnRoutingService.SingBoxVpnOutboundTag);
        Assert.Equal("direct", wgRules[0]["outbound"]);
        Assert.Equal("vpn", wgRules[1]["outbound"]);
        Assert.Equal("vpn", wgRules[2]["outbound"]);

        var sstpProfile = new VpnProfile
        {
            Name = "Office SSTP",
            Protocol = VpnProtocolType.Sstp,
            Server = "sstp.corp.example.com",
            AdapterName = "ProxyStarter-Office SSTP",
            RouteDomains = "*.corp.local",
            RouteCidrs = "10.10.0.0/16",
            DnsServers = "10.10.0.53"
        };
        var sstpPolicy = VpnRoutingService.BuildPolicy(sstpProfile);
        var directOutbound = VpnRoutingService.BuildSingBoxVpnDirectOutbound(sstpPolicy);
        Assert.Equal("vpn-direct", directOutbound["tag"]);
        Assert.Equal("ProxyStarter-Office SSTP", directOutbound["bind_interface"]);

        var settings = new AppSettings { MixedPort = 7890, TunEnabled = true };
        var inbounds = SingBoxConfigWriter.BuildInbounds(settings, sstpPolicy);
        var tun = Assert.Single(inbounds, item => Equals(item["type"], "tun"));
        var routeExcludes = Assert.IsType<string[]>(tun["route_exclude_address"]);
        Assert.Contains("10.10.0.0/16", routeExcludes);
    }

    [Fact]
    public void OpenConnect_AndOpenVpn_AndWindowsRas_EnforceSplitTunneling()
    {
        var motionProProfile = new VpnProfile
        {
            Name = "MotionPro HQ",
            Protocol = VpnProtocolType.ArraySsl,
            Server = "vpn.company.com",
            Port = 443,
            Username = "alice",
            RealmOrGroup = "StaffSite",
            SkipCertVerify = true,
            SplitTunnelOnly = true,
            RouteCidrs = "10.0.0.0/8\n172.16.10.0/24"
        };
        motionProProfile.SetPassword("secret-pass");
        var mpPolicy = VpnRoutingService.BuildPolicy(motionProProfile, resolvedGatewayIps: new[] { "198.51.100.42" });
        var ocArgs = VpnRoutingService.BuildOpenConnectArguments(motionProProfile, mpPolicy, @"C:\temp\split.wsf");

        Assert.Contains("--protocol=array", ocArgs);
        Assert.Contains("--no-proxy", ocArgs);
        Assert.Contains("--force-dpd=30", ocArgs);
        Assert.Contains("--reconnect-timeout=900", ocArgs);
        Assert.Contains("--user=alice", ocArgs);
        Assert.Contains("--authgroup=StaffSite", ocArgs);
        Assert.Contains("--passwd-on-stdin", ocArgs);
        Assert.DoesNotContain("--non-inter", ocArgs);
        Assert.Contains("--no-cert-check", ocArgs);
        Assert.Contains(@"--script=C:\temp\split.wsf", ocArgs);
        Assert.Equal("https://vpn.company.com", ocArgs[^1]);

        var mihomoRules = VpnRoutingService.BuildMihomoLeadingRules(mpPolicy);
        Assert.Contains("IP-CIDR,198.51.100.42/32,DIRECT,no-resolve", mihomoRules);
        var tunExcludes = VpnRoutingService.BuildOsTunnelExcludeCidrs(mpPolicy);
        Assert.Contains("198.51.100.42/32", tunExcludes);

        var wrapper = VpnRoutingService.BuildOpenConnectSplitWrapperWsf(
            mpPolicy,
            @"C:\OpenConnect\vpnc-script-win.js",
            "192.168.1.1",
            @"C:\Users\测试\AppData\Local\ProxyStarter\vpn\vpnc-meta.txt");
        var parsedXml = System.Xml.Linq.XDocument.Parse(wrapper);
        Assert.Equal("job", parsedXml.Root?.Name.LocalName);
        Assert.Contains("language=\"JScript\"", wrapper);
        Assert.Contains("{addr:\"10.0.0.0\",mask:\"255.0.0.0\",len:\"8\"}", wrapper);
        Assert.Contains("{addr:\"172.16.10.0\",mask:\"255.255.255.0\",len:\"24\"}", wrapper);
        Assert.Contains("__ps_physGw = \"192.168.1.1\"", wrapper);
        Assert.Contains("__ps_baseScript = \"C:\\\\OpenConnect\\\\vpnc-script-win.js\"", wrapper);
        Assert.Contains(@"\u6d4b\u8bd5", wrapper);
        Assert.Contains("__ps_env(\"INTERNAL_IP4_DNS\") = \"\"", wrapper);
        Assert.Contains("CISCO_SPLIT_INC", wrapper);
        Assert.Contains("PROXYSTARTER_VPN_META:", wrapper);
        Assert.Contains("PROXYSTARTER_VPN_READY", wrapper);
        Assert.Contains("PROXYSTARTER_VPN_ERROR:", wrapper);
        Assert.Contains("__ps_writeMeta", wrapper);
        Assert.Contains("__ps_parsePushedDns", wrapper);
        Assert.Contains("metric=9000", wrapper);
        Assert.Contains("delete route 0.0.0.0/0", wrapper);
        Assert.Contains("__ps_quitSentinel", wrapper);

        if (OperatingSystem.IsWindows())
        {
            var tempDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"ps-测试-{Guid.NewGuid():N}");
            System.IO.Directory.CreateDirectory(tempDir);
            var tempMockBase = System.IO.Path.Combine(tempDir, "mock-base.js");
            var tempWsf = System.IO.Path.Combine(tempDir, "split-test.wsf");
            var tempMeta = System.IO.Path.Combine(tempDir, "vpnc-meta.txt");
            try
            {
                System.IO.File.WriteAllText(
                    tempMockBase,
                    "WScript.Echo(\"MOCK_VPNC_DONE\"); WScript.Quit(0);",
                    new System.Text.UTF8Encoding(false));
                var wrapperWithMock = VpnRoutingService.BuildOpenConnectSplitWrapperWsf(mpPolicy, tempMockBase, "192.168.1.1", tempMeta);
                System.IO.File.WriteAllText(tempWsf, wrapperWithMock, new System.Text.UTF8Encoding(false));

                System.Diagnostics.ProcessStartInfo CreateWsfPsi(string reason)
                {
                    var psi = new System.Diagnostics.ProcessStartInfo
                    {
                        FileName = "cscript.exe",
                        Arguments = $"//nologo \"{tempWsf}\"",
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true
                    };
                    psi.Environment["reason"] = reason;
                    psi.Environment["TUNDEV"] = "以太网 2";
                    psi.Environment["TUNIDX"] = "";
                    psi.Environment["INTERNAL_IP4_ADDRESS"] = "10.0.0.5";
                    psi.Environment["INTERNAL_IP4_DNS"] = "202.120.160.1";
                    return psi;
                }

                using (var proc = System.Diagnostics.Process.Start(CreateWsfPsi("connect"))!)
                {
                    var stdOut = proc.StandardOutput.ReadToEnd();
                    var stdErr = proc.StandardError.ReadToEnd();
                    proc.WaitForExit(10_000);
                    Assert.True(proc.ExitCode == 0, $"cscript connect failed (exit {proc.ExitCode}): {stdErr}\n{stdOut}");
                    var mockIdx = stdOut.IndexOf("MOCK_VPNC_DONE", StringComparison.Ordinal);
                    var readyIdx = stdOut.IndexOf("PROXYSTARTER_VPN_READY", StringComparison.Ordinal);
                    Assert.True(mockIdx >= 0 && readyIdx > mockIdx, $"Unexpected WSF stdout order:\n{stdOut}");
                }

                Assert.True(System.IO.File.Exists(tempMeta), "WSF connect must atomically create the runtime metadata file.");
                var metaLines = System.IO.File.ReadAllLines(tempMeta);
                Assert.Contains(metaLines, line => line.Contains(VpnRoutingService.OpenConnectRuntimeReadyMarker, StringComparison.Ordinal));
                var metaLine = Assert.Single(metaLines, line => line.StartsWith(VpnRoutingService.OpenConnectRuntimeMetaPrefix, StringComparison.Ordinal));
                Assert.True(VpnRoutingService.TryParseOpenConnectRuntimeMeta(
                    metaLine,
                    out var parsedIfName,
                    out _,
                    out var parsedIp4,
                    out var parsedDns4,
                    out _,
                    out var parsedSplitInc,
                    out var parsedBaseFound));
                Assert.Equal("以太网 2", parsedIfName);
                Assert.Equal("10.0.0.5", parsedIp4);
                Assert.Equal(new[] { "202.120.160.1" }, parsedDns4);
                Assert.Equal(2, parsedSplitInc);
                Assert.Equal(true, parsedBaseFound);

                using (var proc = System.Diagnostics.Process.Start(CreateWsfPsi("disconnect"))!)
                {
                    _ = proc.StandardOutput.ReadToEnd();
                    var stdErr = proc.StandardError.ReadToEnd();
                    proc.WaitForExit(10_000);
                    Assert.True(proc.ExitCode == 0, $"cscript disconnect failed (exit {proc.ExitCode}): {stdErr}");
                }

                Assert.False(System.IO.File.Exists(tempMeta), "WSF disconnect must delete the runtime metadata file.");
            }
            finally
            {
                if (System.IO.Directory.Exists(tempDir))
                {
                    System.IO.Directory.Delete(tempDir, recursive: true);
                }
            }
        }

        var ovpnProfile = new VpnProfile
        {
            Name = "Corp OpenVPN",
            Protocol = VpnProtocolType.OpenVpn,
            ConfigFilePath = @"C:\vpn\corp.ovpn",
            SplitTunnelOnly = true,
            RouteCidrs = "192.168.50.0/24"
        };
        var ovpnArgs = VpnRoutingService.BuildOpenVpnArguments(ovpnProfile, VpnRoutingService.BuildPolicy(ovpnProfile));
        Assert.Contains("--route-nopull", ovpnArgs);
        Assert.Contains("192.168.50.0", ovpnArgs);
        Assert.Contains("255.255.255.0", ovpnArgs);
        Assert.Contains("vpn_gateway", ovpnArgs);
        Assert.Contains("9000", ovpnArgs);

        var l2tpProfile = new VpnProfile
        {
            Name = "Branch's L2TP",
            Protocol = VpnProtocolType.L2tpIpsec,
            Server = "l2tp.branch.com",
            SplitTunnelOnly = true,
            RouteCidrs = "10.30.0.0/16"
        };
        l2tpProfile.SetPreSharedKey("p's\"k");
        var psScript = VpnRoutingService.BuildWindowsRasProvisionScript(l2tpProfile, VpnRoutingService.BuildPolicy(l2tpProfile));
        Assert.Contains("-TunnelType L2tp", psScript);
        Assert.Contains("-SplitTunneling", psScript);
        Assert.Contains("-L2tpPsk 'p''s\"k'", psScript);
        Assert.Contains("Add-VpnConnectionRoute -ConnectionName $name -DestinationPrefix '10.30.0.0/16'", psScript);
    }

    [Fact]
    public void ParseWireGuardConfig_StripsDefaultCatchAllAndPreservesIntranetSubnets()
    {
        const string wgConf = """
            [Interface]
            PrivateKey = my-secret-private-key
            Address = 10.77.0.5/32
            DNS = 10.77.0.1
            MTU = 1380

            [Peer]
            PublicKey = peer-public-key-123
            PresharedKey = optional-psk-456
            Endpoint = wg.company.org:51821
            AllowedIPs = 0.0.0.0/0, ::/0, 10.77.0.0/16, 172.20.0.0/16
            """;

        var parsed = VpnRoutingService.ParseWireGuardConfig(wgConf, "CompanyWG");

        Assert.Equal("CompanyWG", parsed.Name);
        Assert.Equal(VpnProtocolType.WireGuard, parsed.Protocol);
        Assert.Equal("wg.company.org", parsed.Server);
        Assert.Equal(51821, parsed.Port);
        Assert.Equal("my-secret-private-key", parsed.GetWireGuardPrivateKey());
        Assert.Equal("peer-public-key-123", parsed.WireGuardPeerPublicKey);
        Assert.Equal("optional-psk-456", parsed.GetWireGuardPsk());
        Assert.Equal("10.77.0.5/32", parsed.WireGuardLocalAddress);
        Assert.Equal(1380, parsed.WireGuardMtu);
        Assert.True(parsed.SplitTunnelOnly);
        Assert.DoesNotContain("0.0.0.0/0", parsed.RouteCidrs);
        Assert.Contains("10.77.0.0/16", parsed.RouteCidrs);
        Assert.Contains("172.20.0.0/16", parsed.RouteCidrs);
    }

    [Fact]
    public void SystemProxyBypass_IncludesOsAdapterVpnDomainsAndSkipsInCoreWireGuard()
    {
        var osVpn = new VpnProfile
        {
            Name = "MotionPro",
            Protocol = VpnProtocolType.ArraySsl,
            Server = "vpn.corp.com",
            RouteDomains = "*.corp.local\nfull:jira.corp.com",
            RouteCidrs = "10.50.0.0/16"
        };
        var osBypass = VpnRoutingService.BuildSystemProxyBypassEntries(VpnRoutingService.BuildPolicy(osVpn));
        var merged = SystemProxyService.BuildProxyOverride("custom.local", osBypass);

        Assert.Contains("vpn.corp.com", merged);
        Assert.Contains("*.corp.local", merged);
        Assert.Contains("jira.corp.com", merged);
        Assert.Contains("10.50.*", merged);

        var wgVpn = new VpnProfile
        {
            Name = "WG",
            Protocol = VpnProtocolType.WireGuard,
            Server = "wg.corp.com",
            RouteDomains = "*.corp.local",
            RouteCidrs = "10.50.0.0/16"
        };
        var wgBypass = VpnRoutingService.BuildSystemProxyBypassEntries(VpnRoutingService.BuildPolicy(wgVpn));
        Assert.Empty(wgBypass);
    }

    [Fact]
    public void SecretProtector_RoundTripsWithoutPlaintextPrefixLeak()
    {
        var protectedValue = SecretProtector.Protect("SuperSecret!123");
        Assert.StartsWith("dpapi:", protectedValue);
        Assert.DoesNotContain("SuperSecret!123", protectedValue);
        Assert.Equal("SuperSecret!123", SecretProtector.Unprotect(protectedValue));
    }

    [Fact]
    public void VpnClientDownloadService_SelectsExpectedReleaseTagInstallerAndOpenVpnUrls()
    {
        const string releasesJson = """
            [
              { "tag_name": "v9.01", "upcoming_release": false },
              { "tag_name": "v9.12", "upcoming_release": false },
              { "tag_name": "v9.99", "upcoming_release": true }
            ]
            """;

        var latestTag = VpnClientDownloadService.SelectLatestOpenConnectReleaseTag(releasesJson);
        Assert.Equal("v9.12", latestTag);

        var url = VpnClientDownloadService.BuildOpenConnectPersistedArtifactUrl(latestTag!);
        Assert.Contains("/jobs/artifacts/v9.12/download?job=persist-windows-builds-for-tagged-releases", url);

        var installers = new[]
        {
            @"C:\tmp\openconnect-installer-MinGW32-GnuTLS-v9.12.exe",
            @"C:\tmp\openconnect-installer-MinGW64-OpenSSL-v9.12.exe",
            @"C:\tmp\openconnect-installer-MinGW64-GnuTLS-v9.12.exe"
        };
        Assert.Equal(installers[2], VpnClientDownloadService.SelectOpenConnectInstallerExecutable(installers, System.Runtime.InteropServices.Architecture.X64));
        Assert.Equal(installers[0], VpnClientDownloadService.SelectOpenConnectInstallerExecutable(installers, System.Runtime.InteropServices.Architecture.X86));

        var x64Urls = VpnClientDownloadService.GetOpenVpnDownloadUrls(System.Runtime.InteropServices.Architecture.X64);
        Assert.Single(x64Urls);
        Assert.Contains("openvpn-latest-stable-amd64.msi", x64Urls[0]);

        var armUrls = VpnClientDownloadService.GetOpenVpnDownloadUrls(System.Runtime.InteropServices.Architecture.Arm64);
        Assert.Equal(2, armUrls.Count);
        Assert.Contains("openvpn-latest-stable-arm64.msi", armUrls[0]);
        Assert.Contains("openvpn-latest-stable-amd64.msi", armUrls[1]);

        Assert.Equal(@"/S /D=C:\Users\Alice\AppData\Local\ProxyStarter\runtime\vpn\openconnect",
            VpnClientDownloadService.BuildNsisSilentArgs(@"C:\Users\Alice\AppData\Local\ProxyStarter\runtime\vpn\openconnect\"));
        Assert.Equal(@"/a ""C:\temp\ovpn.msi"" /qn TARGETDIR=""C:\vpn\openvpn""",
            VpnClientDownloadService.BuildMsiAdminExtractArguments(@"C:\temp\ovpn.msi", @"C:\vpn\openvpn\"));
    }

    [Fact]
    public void VpnClientDownloadService_FindsNestedClientExecutableLocally()
    {
        var tempRoot = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"ps-vpn-test-{Guid.NewGuid():N}");
        var nestedDir = System.IO.Path.Combine(tempRoot, "Program Files", "OpenVPN", "bin");
        System.IO.Directory.CreateDirectory(nestedDir);
        var fakeExe = System.IO.Path.Combine(nestedDir, "openvpn.exe");
        System.IO.File.WriteAllText(fakeExe, "stub");

        try
        {
            var found = VpnClientDownloadService.FindClientExecutable(null, "openvpn.exe", new[] { tempRoot });
            Assert.Equal(fakeExe, found);
        }
        finally
        {
            if (System.IO.Directory.Exists(tempRoot))
            {
                System.IO.Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void EvaluateOpenConnectPrompt_HandlesAuthgroupDefaultChoicesOtpAndLoopProtection()
    {
        var profile = new VpnProfile
        {
            Name = "Array VPN",
            Protocol = VpnProtocolType.ArraySsl,
            Server = "vpn.example.com",
            Username = "bob",
            SkipCertVerify = true,
            TransientOtpCode = "654321"
        };
        profile.SetPassword("hunter2");

        var state = new OpenConnectPromptState { PasswordSentOnStdin = true };

        // 1. Bare "authgroup:" with no RealmOrGroup -> empty string (accepts server default Virtual Site).
        var agDefault = VpnRoutingService.EvaluateOpenConnectPrompt("authgroup:", profile, state);
        Assert.Equal(OpenConnectPromptAction.Reply, agDefault.Action);
        Assert.Equal(string.Empty, agDefault.Reply);

        // 2. Bracketed choices -> picks first option when RealmOrGroup is empty.
        var agChoices = VpnRoutingService.EvaluateOpenConnectPrompt("GROUP: [Staff|Guest]:", profile, state);
        Assert.Equal(OpenConnectPromptAction.Reply, agChoices.Action);
        Assert.Equal("Staff", agChoices.Reply);

        // 3. Repeated authgroup prompt -> aborts instead of infinite loop.
        var agLoop = VpnRoutingService.EvaluateOpenConnectPrompt("authgroup:", profile, state);
        Assert.Equal(OpenConnectPromptAction.AbortMissingInput, agLoop.Action);

        // 4. Configured RealmOrGroup wins over bracketed choices.
        profile.RealmOrGroup = "CorpSite";
        var state2 = new OpenConnectPromptState { PasswordSentOnStdin = true };
        var agExplicit = VpnRoutingService.EvaluateOpenConnectPrompt("GROUP: [Staff|Guest]:", profile, state2);
        Assert.Equal(OpenConnectPromptAction.Reply, agExplicit.Action);
        Assert.Equal("CorpSite", agExplicit.Reply);

        // 5. Username prompt -> returns Username.
        var userDecision = VpnRoutingService.EvaluateOpenConnectPrompt("Username:", profile, state2);
        Assert.Equal(OpenConnectPromptAction.Reply, userDecision.Action);
        Assert.Equal("bob", userDecision.Reply);

        // 6. When PasswordSentOnStdin=true and OTP is set, a Password prompt uses OTP.
        var otpFromPassword = VpnRoutingService.EvaluateOpenConnectPrompt("Password:", profile, state2);
        Assert.Equal(OpenConnectPromptAction.Reply, otpFromPassword.Action);
        Assert.Equal("654321", otpFromPassword.Reply);

        // 7. Certificate prompt with SkipCertVerify=true -> "yes".
        var certYes = VpnRoutingService.EvaluateOpenConnectPrompt(
            "Enter 'yes' to accept, 'no' to abort; anything else to view:", profile, state2);
        Assert.Equal(OpenConnectPromptAction.Reply, certYes.Action);
        Assert.Equal("yes", certYes.Reply);

        // 8. Missing OTP when server prompts Passcode: -> aborts with diagnostic.
        profile.TransientOtpCode = string.Empty;
        var state3 = new OpenConnectPromptState { PasswordSentOnStdin = false };
        var missingOtp = VpnRoutingService.EvaluateOpenConnectPrompt("Passcode:", profile, state3);
        Assert.Equal(OpenConnectPromptAction.AbortMissingInput, missingOtp.Action);
        Assert.False(string.IsNullOrWhiteSpace(missingOtp.DiagnosticMessage));

        // 9. Non-prompt log line -> None.
        var nonPrompt = VpnRoutingService.EvaluateOpenConnectPrompt("POST https://vpn.example.com", profile, state3);
        Assert.Equal(OpenConnectPromptAction.None, nonPrompt.Action);
    }

    [Fact]
    public void AutoStartService_BuildTaskXml_CreatesElevatedLogonTaskWithXmlEscaping()
    {
        var xml = AutoStartService.BuildTaskXml(
            @"C:\Apps\Proxy & Starter\ProxyStarter.App.exe",
            AutoStartService.StartupArgument,
            runElevated: true,
            userId: @"DESKTOP\Alice");

        Assert.Contains("<RunLevel>HighestAvailable</RunLevel>", xml);
        Assert.Contains("<LogonTrigger>", xml);
        Assert.Contains("<DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>", xml);
        Assert.Contains("<Priority>4</Priority>", xml);
        Assert.Contains(@"<Command>C:\Apps\Proxy &amp; Starter\ProxyStarter.App.exe</Command>", xml);
        Assert.Contains($"<Arguments>{AutoStartService.StartupArgument}</Arguments>", xml);
        Assert.Contains(@"<UserId>DESKTOP\Alice</UserId>", xml);
    }

    [Fact]
    public void ProxyCorePath_DefaultPathMatchesDownloadTarget_AndIsRecognizedAsDefault()
    {
        foreach (var core in CoreCatalog.All)
        {
            var defaultPath = ProxyCorePath.GetDefaultCorePath(core.CoreType);
            var downloadTarget = ProxyCorePath.ResolveDownloadTarget(core.RelativeExecutablePath);

            Assert.Equal(downloadTarget, defaultPath);
            Assert.True(CoreCatalog.IsDefaultPath(defaultPath));
            Assert.True(CoreCatalog.IsDefaultPath(core.RelativeExecutablePath));
        }

        Assert.False(CoreCatalog.IsDefaultPath(@"D:\Custom\my-mihomo.exe"));
    }

    [Fact]
    public async System.Threading.Tasks.Task VpnController_DisconnectAsync_TerminatesManagedProcessWithoutCrashingOnExitedCallback()
    {
        var routingState = new VpnRoutingState();
        var settingsStore = new AppSettingsStore();
        var systemProxyService = new SystemProxyService(routingState);
        var stubProcess = new StubMihomoProcessService();
        using var logService = new MihomoLogService(settingsStore, stubProcess);
        using var coreController = new CoreController(
            stubProcess,
            settingsStore,
            new ProxyCoreAdapterFactory(null!, null!),
            systemProxyService,
            new MihomoApiClient(null!, settingsStore));
        using var controller = new VpnController(
            routingState,
            coreController,
            systemProxyService,
            settingsStore,
            logService);

        var metaFilePath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"ps-vpn-meta-{Guid.NewGuid():N}.txt");
        var escapedMetaPath = metaFilePath.Replace("'", "''", StringComparison.Ordinal);
        var script = $"Set-Content -LiteralPath '{escapedMetaPath}' -Value '{VpnRoutingService.OpenConnectRuntimeReadyMarker}' -Encoding UTF8; Start-Sleep -Seconds 30";
        var encodedScript = Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(script));

        object? unhandledException = null;
        UnhandledExceptionEventHandler onUnhandled = (_, args) => unhandledException = args.ExceptionObject;
        AppDomain.CurrentDomain.UnhandledException += onUnhandled;

        try
        {
            var executable = OperatingSystem.IsWindows() ? "powershell.exe" : "/bin/sh";
            var args = OperatingSystem.IsWindows()
                ? new[] { "-NoProfile", "-NonInteractive", "-EncodedCommand", encodedScript }
                : new[] { "-c", "echo \"$1\" > \"$2\"; exec sleep 30", "vpn-test", VpnRoutingService.OpenConnectRuntimeReadyMarker, metaFilePath };
            await controller.StartManagedVpnProcessForTestAsync(executable, args, metaFilePath);

            Assert.True(System.IO.File.Exists(metaFilePath), "Test process should have written runtime metadata file before disconnect.");

            await controller.DisconnectAsync();
            await System.Threading.Tasks.Task.Delay(300);

            Assert.Null(unhandledException);
            Assert.False(System.IO.File.Exists(metaFilePath), "DisconnectAsync must remove the runtime metadata file.");
        }
        finally
        {
            AppDomain.CurrentDomain.UnhandledException -= onUnhandled;
            if (System.IO.File.Exists(metaFilePath))
            {
                System.IO.File.Delete(metaFilePath);
            }
        }
    }

    [Fact]
    public async Task VpnController_DelayedExitFromPreviousSession_DoesNotDisconnectReplacement()
    {
        var state = new VpnRoutingState();
        var settings = new AppSettingsStore();
        var systemProxy = new SystemProxyService(state);
        var stub = new StubMihomoProcessService();
        using var logs = new MihomoLogService(settings, stub);
        using var core = new CoreController(stub, settings, new ProxyCoreAdapterFactory(null!, null!),
            systemProxy, new MihomoApiClient(null!, settings));
        using var vpn = new VpnController(state, core, systemProxy, settings, logs);
        var executable = OperatingSystem.IsWindows() ? "powershell.exe" : "/bin/sh";
        var args = OperatingSystem.IsWindows()
            ? new[] { "-NoProfile", "-NonInteractive", "-Command", "Write-Output 'Initialization Sequence Completed'; Start-Sleep 30" }
            : new[] { "-c", "echo 'Initialization Sequence Completed'; exec sleep 30" };

        var previous = await vpn.StartManagedVpnProcessForTestAsync(executable, args, null);
        await vpn.DisconnectAsync();
        var current = await vpn.StartManagedVpnProcessForTestAsync(executable, args, null);
        var policy = VpnRoutingService.BuildPolicy(new VpnProfile { Server = "vpn.example.com" });
        state.SetActivePolicy(policy);
        var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        vpn.ConnectionChanged += (_, profile) =>
        {
            if (profile is null)
            {
                disconnected.TrySetResult();
            }
        };

        await vpn.HandleVpnProcessExitAsync(previous);
        Assert.False(current.HasExited);
        Assert.Same(policy, vpn.ActivePolicy);
        Assert.False(disconnected.Task.IsCompleted);

        // An actual exit of the current process must still remove its routing policy.
        current.Kill();
        await disconnected.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Null(vpn.ActivePolicy);
        Assert.Single(vpn.GetRecentLogs(), line => line.Contains("exited unexpectedly", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CoreHealthMonitor_VpnReloadDuringFourthFailure_DiscardsOldProbes()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var store = new AppSettingsStore();
            var settings = store.Settings;
            settings.CoreType = "mihomo";
            settings.CorePath = Environment.ProcessPath!;
            settings.ConfigPath = Path.Combine(directory.FullName, "config.yaml");
            settings.SubscriptionRulesProfileId = string.Empty;
            settings.TunEnabled = false;
            settings.MixedPort = settings.HttpPort = settings.SocksPort = 0;
            using var handler = new ReloadDuringProbeHandler();
            var api = new MihomoApiClient(handler, store);
            var state = new VpnRoutingState();
            var catalog = new ProxyCatalogStore();
            var subscriptions = new SubscriptionService(handler, new SubscriptionStore(), new SubscriptionParser(),
                catalog, new SubscriptionCacheStore(store));
            var writer = new ConfigWriter(catalog, new RulesStore(), new DefaultRulesService(), subscriptions, state);
            var stub = new StubMihomoProcessService { IsRunning = true };
            using var core = new CoreController(stub, store,
                new ProxyCoreAdapterFactory(new MihomoCoreAdapter(writer), null!), new SystemProxyService(state), api);
            using var monitor = new CoreHealthMonitorService(core, api);
            monitor.Start();
            var oldVersion = core.ConfigurationVersion;
            for (var i = 0; i < 3; i++)
            {
                await monitor.OnTickAsync();
            }

            var pendingProbe = monitor.OnTickAsync();
            await handler.FourthProbeStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            state.SetActivePolicy(VpnRoutingService.BuildPolicy(new VpnProfile { Server = "vpn.example.com" }));
            await core.ReloadIfRunningAsync();
            handler.ResumeProbe.TrySetResult();
            await pendingProbe;

            Assert.NotEqual(oldVersion, core.ConfigurationVersion);
            await core.RestartIfUnresponsiveAsync(oldVersion, CancellationToken.None);
            for (var i = 0; i < 3; i++)
            {
                await monitor.OnTickAsync();
            }

            Assert.Equal(7, handler.Probes);
            Assert.True(core.IsRunning);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private sealed class ReloadDuringProbeHandler : HttpMessageHandler, IHttpClientFactory
    {
        public int Probes { get; private set; }
        public TaskCompletionSource FourthProbeStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ResumeProbe { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Put)
            {
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }

            if (++Probes == 4)
            {
                FourthProbeStarted.TrySetResult();
                await ResumeProbe.Task.WaitAsync(cancellationToken);
            }

            throw new HttpRequestException("Connection refused");
        }
    }

    private sealed class StubMihomoProcessService : IMihomoProcessService
    {
        public bool IsRunning { get; set; }

        public event EventHandler<string>? LogReceived
        {
            add { }
            remove { }
        }

        public event EventHandler<bool>? RunningChanged
        {
            add { }
            remove { }
        }

        public System.Threading.Tasks.Task StartAsync(
            MihomoLaunchOptions options,
            System.Threading.CancellationToken cancellationToken = default)
        {
            return System.Threading.Tasks.Task.CompletedTask;
        }

        public System.Threading.Tasks.Task StopAsync(
            System.Threading.CancellationToken cancellationToken = default)
        {
            IsRunning = false;
            return System.Threading.Tasks.Task.CompletedTask;
        }

        public string GetRecentOutput() => string.Empty;
    }
}
