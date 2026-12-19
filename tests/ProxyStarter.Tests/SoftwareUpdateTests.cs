using System;
using System.Threading.Tasks;
using ProxyStarter.App.Models;
using ProxyStarter.App.Services;
using Xunit;

namespace ProxyStarter.Tests;

public sealed class SoftwareUpdateTests
{
    [Fact]
    public void IsCheckDue_RespectsEnabledStateStartupCooldownAndInterval()
    {
        var now = new DateTimeOffset(2026, 12, 19, 12, 0, 0, TimeSpan.Zero);

        // Disabled -> never due.
        Assert.False(SoftwareAutoUpdateService.IsCheckDue(
            enabled: false,
            intervalHours: 24,
            lastCheckedUtc: null,
            nowUtc: now,
            hasCheckedThisSession: false));

        // First-ever check -> always due when enabled.
        Assert.True(SoftwareAutoUpdateService.IsCheckDue(
            enabled: true,
            intervalHours: 24,
            lastCheckedUtc: null,
            nowUtc: now,
            hasCheckedThisSession: false));

        // Restarted within 10-minute startup cooldown -> skipped.
        Assert.False(SoftwareAutoUpdateService.IsCheckDue(
            enabled: true,
            intervalHours: 24,
            lastCheckedUtc: now.AddMinutes(-5),
            nowUtc: now,
            hasCheckedThisSession: false));

        // Restarted after 10-minute startup cooldown -> due on startup even if < 24h.
        Assert.True(SoftwareAutoUpdateService.IsCheckDue(
            enabled: true,
            intervalHours: 24,
            lastCheckedUtc: now.AddMinutes(-15),
            nowUtc: now,
            hasCheckedThisSession: false));

        // Same session before interval elapsed -> not due.
        Assert.False(SoftwareAutoUpdateService.IsCheckDue(
            enabled: true,
            intervalHours: 12,
            lastCheckedUtc: now.AddHours(-6),
            nowUtc: now,
            hasCheckedThisSession: true));

        // Same session after interval elapsed -> due.
        Assert.True(SoftwareAutoUpdateService.IsCheckDue(
            enabled: true,
            intervalHours: 12,
            lastCheckedUtc: now.AddHours(-12),
            nowUtc: now,
            hasCheckedThisSession: true));

        // Clock moved backward -> allow check.
        Assert.True(SoftwareAutoUpdateService.IsCheckDue(
            enabled: true,
            intervalHours: 24,
            lastCheckedUtc: now.AddHours(2),
            nowUtc: now,
            hasCheckedThisSession: true));
    }

    [Fact]
    public void AppSettingsStore_Normalize_ClampsAutoCheckUpdateIntervalHoursAndPreservesDefaults()
    {
        var defaults = new AppSettings();
        Assert.True(defaults.AutoCheckUpdates);
        Assert.Equal(24, defaults.AutoCheckUpdateIntervalHours);

        var zero = AppSettingsStore.Normalize(new AppSettings { AutoCheckUpdateIntervalHours = 0 });
        Assert.Equal(24, zero.AutoCheckUpdateIntervalHours);

        var negative = AppSettingsStore.Normalize(new AppSettings { AutoCheckUpdateIntervalHours = -5 });
        Assert.Equal(24, negative.AutoCheckUpdateIntervalHours);

        var huge = AppSettingsStore.Normalize(new AppSettings { AutoCheckUpdateIntervalHours = 999 });
        Assert.Equal(168, huge.AutoCheckUpdateIntervalHours);

        var valid = AppSettingsStore.Normalize(new AppSettings { AutoCheckUpdateIntervalHours = 6 });
        Assert.Equal(6, valid.AutoCheckUpdateIntervalHours);
    }

    [Fact]
    public async Task SoftwareUpdateService_CheckForUpdateOnly_EmptyFeedReturnsFeedNotConfigured()
    {
        var service = new SoftwareUpdateService();
        string? observedStatus = null;
        service.StatusChanged += (_, msg) => observedStatus = msg;

        var result = await service.CheckForUpdateOnlyAsync("   ");

        Assert.Equal(SoftwareUpdateStatus.FeedNotConfigured, result.Status);
        Assert.Same(result, service.LastResult);
        Assert.False(string.IsNullOrWhiteSpace(observedStatus));
        Assert.Equal(observedStatus, service.LastStatusMessage);
    }

    [Fact]
    public void SoftwareAutoUpdateService_DismissedVersionTracking_IsCaseInsensitiveAndTrimmed()
    {
        var store = new AppSettingsStore();
        var updater = new SoftwareUpdateService();
        using var autoUpdater = new SoftwareAutoUpdateService(store, updater);

        Assert.False(autoUpdater.IsVersionDismissed("1.3.0"));
        autoUpdater.MarkVersionDismissed(" 1.3.0 ");
        Assert.True(autoUpdater.IsVersionDismissed("1.3.0"));
        Assert.False(autoUpdater.IsVersionDismissed("1.3.1"));
        Assert.False(autoUpdater.IsVersionDismissed(null));
    }
}
