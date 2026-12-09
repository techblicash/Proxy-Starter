using System.Collections.Generic;
using System;
using System.IO;
using System.Text.Json;
using ProxyStarter.App.Models;

namespace ProxyStarter.App.Services;

public sealed class SubscriptionStore
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true
    };

    private readonly string _subscriptionsPath;
    private readonly object _sync = new();
    private List<SubscriptionProfile>? _cachedProfiles;

    public string? SelectedProfileId { get; set; }

    public event EventHandler? SubscriptionsChanged;

    public SubscriptionStore()
    {
        _subscriptionsPath = Path.Combine(AppPaths.DataDirectory, "subscriptions.json");
    }

    public IReadOnlyList<SubscriptionProfile> Load()
    {
        lock (_sync)
        {
            if (_cachedProfiles is not null)
            {
                return CloneProfiles(_cachedProfiles);
            }

            foreach (var json in AtomicFile.ReadTextCandidates(_subscriptionsPath))
            {
                try
                {
                    var profiles = JsonSerializer.Deserialize<List<SubscriptionProfile>>(json) ?? new List<SubscriptionProfile>();
                    var updated = false;
                    foreach (var profile in profiles)
                    {
                        if (string.IsNullOrWhiteSpace(profile.Id))
                        {
                            profile.Id = Guid.NewGuid().ToString("N");
                            updated = true;
                        }

                        if (profile.AutoUpdateIntervalMinutes <= 0)
                        {
                            profile.AutoUpdateIntervalMinutes = 360;
                            updated = true;
                        }
                    }

                    _cachedProfiles = CloneProfiles(profiles);
                    if (updated)
                    {
                        SaveInternal(profiles);
                    }

                    return profiles;
                }
                catch (Exception ex)
                {
                    CrashLogger.Log(ex, "SubscriptionStore: Load subscriptions");
                }
            }

            _cachedProfiles = new List<SubscriptionProfile>();
            return new List<SubscriptionProfile>();
        }
    }

    public void Save(IEnumerable<SubscriptionProfile> profiles)
    {
        lock (_sync)
        {
            var list = new List<SubscriptionProfile>(profiles);
            SaveInternal(list);
            _cachedProfiles = CloneProfiles(list);
        }

        SubscriptionsChanged?.Invoke(this, EventArgs.Empty);
    }

    private void SaveInternal(List<SubscriptionProfile> profiles)
    {
        var json = JsonSerializer.Serialize(profiles, Options);
        AtomicFile.WriteAllText(_subscriptionsPath, json);
    }

    private static List<SubscriptionProfile> CloneProfiles(List<SubscriptionProfile> profiles)
    {
        var result = new List<SubscriptionProfile>(profiles.Count);
        foreach (var profile in profiles)
        {
            result.Add(new SubscriptionProfile
            {
                Id = profile.Id,
                Name = profile.Name,
                Url = profile.Url,
                IsEnabled = profile.IsEnabled,
                AutoUpdateEnabled = profile.AutoUpdateEnabled,
                AutoUpdateIntervalMinutes = profile.AutoUpdateIntervalMinutes,
                NodeCount = profile.NodeCount,
                LastUpdated = profile.LastUpdated,
                IsActive = profile.IsActive
            });
        }

        return result;
    }
}
