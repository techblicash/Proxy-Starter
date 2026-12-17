using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using ProxyStarter.App.Models;
using YamlDotNet.Serialization;

namespace ProxyStarter.App.Services;

public sealed class ProxyCatalogStore
{
    private readonly string _nodesPath;
    private readonly string _proxiesPath;
    private readonly ISerializer _serializer;
    private readonly IDeserializer _deserializer;
    private readonly object _sync = new();
    private IReadOnlyList<ProxyNode>? _cachedNodes;
    private IReadOnlyList<Dictionary<string, object>>? _cachedProxies;

    public event EventHandler? CatalogChanged;

    public ProxyCatalogStore()
    {
        _nodesPath = Path.Combine(AppPaths.DataDirectory, "nodes.json");
        _proxiesPath = Path.Combine(AppPaths.DataDirectory, "proxies.yaml");
        _serializer = new SerializerBuilder().Build();
        _deserializer = new DeserializerBuilder().Build();
    }

    public bool TryGetLastWriteTimeUtc(out DateTime lastWriteUtc)
    {
        if (File.Exists(_nodesPath) && File.Exists(_proxiesPath))
        {
            var nodesTime = File.GetLastWriteTimeUtc(_nodesPath);
            var proxiesTime = File.GetLastWriteTimeUtc(_proxiesPath);
            lastWriteUtc = nodesTime < proxiesTime ? nodesTime : proxiesTime;
            return true;
        }

        lastWriteUtc = default;
        return false;
    }

    public IReadOnlyList<ProxyNode> LoadNodes()
    {
        lock (_sync)
        {
            if (_cachedNodes is not null)
            {
                return _cachedNodes;
            }

            foreach (var json in AtomicFile.ReadTextCandidates(_nodesPath))
            {
                try
                {
                    _cachedNodes = JsonSerializer.Deserialize<List<ProxyNode>>(json) ?? new List<ProxyNode>();
                    return _cachedNodes;
                }
                catch (Exception ex)
                {
                    CrashLogger.Log(ex, "ProxyCatalogStore: Load nodes");
                }
            }

            _cachedNodes = new List<ProxyNode>();
            return _cachedNodes;
        }
    }

    public IReadOnlyList<Dictionary<string, object>> LoadProxyDefinitions()
    {
        lock (_sync)
        {
            if (_cachedProxies is not null)
            {
                return CloneProxies(_cachedProxies);
            }

            foreach (var yaml in AtomicFile.ReadTextCandidates(_proxiesPath))
            {
                try
                {
                    _cachedProxies = _deserializer.Deserialize<List<Dictionary<string, object>>>(yaml)
                                     ?? new List<Dictionary<string, object>>();
                    return CloneProxies(_cachedProxies);
                }
                catch (Exception ex)
                {
                    CrashLogger.Log(ex, "ProxyCatalogStore: Load proxy definitions");
                }
            }

            _cachedProxies = new List<Dictionary<string, object>>();
            return CloneProxies(_cachedProxies);
        }
    }

    internal (IReadOnlyList<ProxyNode> Nodes, IReadOnlyList<Dictionary<string, object>> Proxies) LoadOutbounds()
    {
        lock (_sync)
        {
            return (LoadNodes(), LoadProxyDefinitions());
        }
    }

    public void Save(
        IReadOnlyList<ProxyNode> nodes,
        IEnumerable<Dictionary<string, object>> proxies)
    {
        var proxyList = proxies.ToList();
        lock (_sync)
        {
            var utf8NoBom = new UTF8Encoding(false);

            var json = JsonSerializer.Serialize(nodes, new JsonSerializerOptions
            {
                WriteIndented = true
            });
            AtomicFile.WriteAllText(_nodesPath, json, utf8NoBom);

            var yaml = _serializer.Serialize(proxyList);
            AtomicFile.WriteAllText(_proxiesPath, yaml, utf8NoBom);

            _cachedNodes = nodes.ToList();
            _cachedProxies = CloneProxies(proxyList);
        }

        CatalogChanged?.Invoke(this, EventArgs.Empty);
    }

    private static List<Dictionary<string, object>> CloneProxies(IReadOnlyList<Dictionary<string, object>> source)
    {
        var result = new List<Dictionary<string, object>>(source.Count);
        foreach (var proxy in source)
        {
            result.Add(new Dictionary<string, object>(proxy, StringComparer.OrdinalIgnoreCase));
        }

        return result;
    }
}
