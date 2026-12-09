using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using ProxyStarter.App.Models;

namespace ProxyStarter.App.Services;

public sealed class VpnStore
{
    private const string FileName = "vpn-profiles.json";
    private readonly string _path;
    private readonly object _sync = new();
    private readonly JsonSerializerOptions _jsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private List<VpnProfile>? _cache;

    public event EventHandler? ProfilesChanged;

    public VpnStore()
        : this(Path.Combine(AppPaths.DataDirectory, FileName))
    {
    }

    internal VpnStore(string filePath)
    {
        _path = filePath;
    }

    public List<VpnProfile> Load()
    {
        lock (_sync)
        {
            if (_cache is not null)
            {
                return _cache.Select(item => item.Clone()).ToList();
            }

            if (!File.Exists(_path))
            {
                _cache = new List<VpnProfile>();
                return new List<VpnProfile>();
            }

            try
            {
                foreach (var json in AtomicFile.ReadTextCandidates(_path))
                {
                    var items = JsonSerializer.Deserialize<List<VpnProfile>>(json, _jsonOptions);
                    if (items is null)
                    {
                        continue;
                    }

                    foreach (var item in items)
                    {
                        if (string.IsNullOrWhiteSpace(item.Id))
                        {
                            item.Id = Guid.NewGuid().ToString("N");
                        }
                    }

                    _cache = items;
                    return _cache.Select(item => item.Clone()).ToList();
                }

                _cache = new List<VpnProfile>();
                return new List<VpnProfile>();
            }
            catch (Exception ex)
            {
                CrashLogger.Log(ex, "VpnStore: Load");
                _cache = new List<VpnProfile>();
                return new List<VpnProfile>();
            }
        }
    }

    public void Save(IEnumerable<VpnProfile> profiles)
    {
        var snapshot = profiles.Select(item => item.Clone()).ToList();
        lock (_sync)
        {
            var json = JsonSerializer.Serialize(snapshot, _jsonOptions);
            AtomicFile.WriteAllText(_path, json);
            _cache = snapshot;
        }

        ProfilesChanged?.Invoke(this, EventArgs.Empty);
    }
}
