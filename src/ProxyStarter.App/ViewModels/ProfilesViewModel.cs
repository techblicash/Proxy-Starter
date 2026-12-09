using System.Collections.ObjectModel;
using System.Linq;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Threading.Tasks;
using System;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ProxyStarter.App.Helpers;
using ProxyStarter.App.Models;
using ProxyStarter.App.Services;

namespace ProxyStarter.App.ViewModels;

public partial class ProfilesViewModel : ObservableObject, IPageLifecycleAware
{
    private readonly SubscriptionStore _subscriptionStore;
    private readonly SubscriptionService _subscriptionService;
    private readonly ProxyCatalogStore _proxyCatalogStore;
    private readonly SubscriptionCacheStore _cacheStore;
    private readonly CoreController _coreController;
    private readonly IDialogService _dialogService;
    private readonly DispatcherTimer _activeTimer;
    private readonly HashSet<SubscriptionProfile> _attachedProfiles = new(ReferenceEqualityComparer.Instance);
    private bool _isActive;
    private bool _suppressProfilePersistence;

    [ObservableProperty]
    private SubscriptionProfile? _selectedProfile;

    public ObservableCollection<SubscriptionProfile> Profiles { get; }

    public ProfilesViewModel(
        SubscriptionStore subscriptionStore,
        SubscriptionService subscriptionService,
        ProxyCatalogStore proxyCatalogStore,
        SubscriptionCacheStore cacheStore,
        CoreController coreController,
        IDialogService dialogService)
    {
        _subscriptionStore = subscriptionStore;
        _subscriptionService = subscriptionService;
        _proxyCatalogStore = proxyCatalogStore;
        _cacheStore = cacheStore;
        _coreController = coreController;
        _dialogService = dialogService;
        Profiles = new ObservableCollection<SubscriptionProfile>(_subscriptionStore.Load());
        _selectedProfile = Profiles.FirstOrDefault(profile => profile.Id == _subscriptionStore.SelectedProfileId);
        Profiles.CollectionChanged += OnProfilesCollectionChanged;
        foreach (var profile in Profiles)
        {
            AttachProfile(profile);
        }

        _activeTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(3)
        };
        _activeTimer.Tick += (_, _) => UpdateActiveProfile();
        // Timer runs only while the Profiles page is visible.
    }

    partial void OnSelectedProfileChanged(SubscriptionProfile? value)
    {
        _subscriptionStore.SelectedProfileId = value?.Id;
    }

    [RelayCommand]
    private async Task AddProfileAsync()
    {
        var profile = _dialogService.ShowAddSubscriptionDialog();
        if (profile is null)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(profile.Name))
        {
            if (Uri.TryCreate(profile.Url, UriKind.Absolute, out var uri))
            {
                profile.Name = uri.Host;
            }
        }

        Profiles.Add(profile);
        PersistProfiles(rebuildCatalog: false);

        try
        {
            await _subscriptionService.RefreshProfileAsync(profile);
            PersistProfiles(rebuildCatalog: false);
            _subscriptionService.RebuildCatalogFromCache(Profiles);
            await ReloadCoreBestEffortAsync();

            ReplaceProfiles(_subscriptionStore.Load());

            UpdateActiveProfile();
            await _dialogService.ShowInfoAsync("Subscription Added", $"Fetched {profile.NodeCount} nodes.");
        }
        catch (System.Exception ex)
        {
            var message = ex.Message;
            if (ex.InnerException is not null)
            {
                message += $"\n\nInner: {ex.InnerException.GetType().Name}: {ex.InnerException.Message}";
            }

            await _dialogService.ShowErrorAsync(DialogError.SubscriptionDownload, message);
        }
    }

    [RelayCommand]
    private async Task UpdateSelectedAsync()
    {
        if (SelectedProfile is null)
        {
            try
            {
                await _dialogService.ShowErrorAsync(DialogError.NoSubscription);
            }
            catch
            {
            }

            return;
        }

        try
        {
            await _subscriptionService.RefreshProfileAsync(SelectedProfile);
            PersistProfiles(rebuildCatalog: false);
            _subscriptionService.RebuildCatalogFromCache(Profiles);
            await ReloadCoreBestEffortAsync();
            UpdateActiveProfile();

            await _dialogService.ShowInfoAsync("Subscription Updated", $"Fetched {SelectedProfile.NodeCount} nodes.");
        }
        catch (Exception ex)
        {
            var message = ex.Message;
            if (ex.InnerException is not null)
            {
                message += $"\n\nInner: {ex.InnerException.GetType().Name}: {ex.InnerException.Message}";
            }

            try
            {
                await _dialogService.ShowErrorAsync(DialogError.SubscriptionDownload, message);
            }
            catch
            {
            }
        }
    }

    [RelayCommand]
    private void EditSelected()
    {
        if (SelectedProfile is null)
        {
            return;
        }

        var updated = _dialogService.ShowEditSubscriptionDialog(SelectedProfile);
        if (updated is null)
        {
            return;
        }

        _suppressProfilePersistence = true;
        try
        {
            SelectedProfile.Name = updated.Name;
            SelectedProfile.Url = updated.Url;
            SelectedProfile.AutoUpdateEnabled = updated.AutoUpdateEnabled;
            SelectedProfile.AutoUpdateIntervalMinutes = updated.AutoUpdateIntervalMinutes;
        }
        finally
        {
            _suppressProfilePersistence = false;
        }

        PersistProfiles(rebuildCatalog: true);
        _ = ReloadCoreBestEffortAsync();
        UpdateActiveProfile();
    }

    [RelayCommand]
    private async Task EditFileSelectedAsync()
    {
        if (SelectedProfile is null)
        {
            return;
        }

        var profile = SelectedProfile;
        var content = _cacheStore.LoadRaw(profile.Id);
        if (string.IsNullOrWhiteSpace(content))
        {
            content = _cacheStore.BuildEditableYaml(profile.Id);
        }

        if (string.IsNullOrWhiteSpace(content))
        {
            try
            {
                await _dialogService.ShowErrorAsync(DialogError.NoSubscriptionCache);
            }
            catch
            {
            }

            return;
        }

        var updated = _dialogService.ShowEditSubscriptionFileDialog(profile.Name, content);
        if (updated is null)
        {
            return;
        }

        try
        {
            var preview = _subscriptionService.ParsePreview(updated, profile.Name, profile.Id);
            if (preview.Nodes.Count == 0 && !updated.Contains("proxy-providers", StringComparison.OrdinalIgnoreCase))
            {
                var confirm = await _dialogService.ShowConfirmAsync("Parsed 0 nodes",
                    "The edited content parsed 0 nodes. Save anyway?");
                if (!confirm)
                {
                    return;
                }
            }

            await _subscriptionService.ApplyProfileContentAsync(profile, updated);
            PersistProfiles(rebuildCatalog: true);
            await ReloadCoreBestEffortAsync();
            UpdateActiveProfile();
        }
        catch (Exception ex)
        {
            var message = ex.Message;
            if (ex.InnerException is not null)
            {
                message += $"\n\nInner: {ex.InnerException.GetType().Name}: {ex.InnerException.Message}";
            }

            try
            {
                await _dialogService.ShowErrorAsync(DialogError.SubscriptionSave, message);
            }
            catch
            {
            }
        }
    }

    [RelayCommand]
    private async Task RefreshAllAsync()
    {
        await _subscriptionService.RefreshAllAsync();
        await ReloadCoreBestEffortAsync();
        ReplaceProfiles(_subscriptionStore.Load());

        UpdateActiveProfile();
    }

    [RelayCommand]
    private void SaveProfiles()
    {
        PersistProfiles(rebuildCatalog: true);
        _ = ReloadCoreBestEffortAsync();
    }

    [RelayCommand]
    private async Task RemoveSelectedAsync()
    {
        if (SelectedProfile is null)
        {
            return;
        }

        var confirm = await _dialogService.ShowConfirmAsync("Remove Subscription",
            $"Remove {SelectedProfile.Name}?");
        if (!confirm)
        {
            return;
        }

        var profile = SelectedProfile;
        SelectedProfile = null;
        Profiles.Remove(profile);
        _cacheStore.Delete(profile.Id);
        PersistProfiles(rebuildCatalog: true);
        await ReloadCoreBestEffortAsync();
        UpdateActiveProfile();
    }

    private async Task ReloadCoreBestEffortAsync()
    {
        try
        {
            await _coreController.ReloadIfRunningAsync();
        }
        catch (Exception ex)
        {
            CrashLogger.Log(ex, "ProfilesViewModel: Reload running core");
        }
    }

    private void OnProfilesCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.OldItems is not null)
        {
            foreach (var item in e.OldItems.OfType<SubscriptionProfile>())
            {
                DetachProfile(item);
            }
        }

        if (e.NewItems is not null)
        {
            foreach (var item in e.NewItems.OfType<SubscriptionProfile>())
            {
                AttachProfile(item);
            }
        }
    }

    private void AttachProfile(SubscriptionProfile profile)
    {
        if (_attachedProfiles.Add(profile))
        {
            profile.PropertyChanged += OnProfilePropertyChanged;
        }
    }

    private void DetachProfile(SubscriptionProfile profile)
    {
        if (_attachedProfiles.Remove(profile))
        {
            profile.PropertyChanged -= OnProfilePropertyChanged;
        }
    }

    private void OnProfilePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_suppressProfilePersistence)
        {
            return;
        }

        if (e.PropertyName is nameof(SubscriptionProfile.IsEnabled)
            or nameof(SubscriptionProfile.AutoUpdateEnabled)
            or nameof(SubscriptionProfile.AutoUpdateIntervalMinutes)
            or nameof(SubscriptionProfile.Name)
            or nameof(SubscriptionProfile.Url))
        {
            PersistProfiles(rebuildCatalog: true);
        }
    }

    private void PersistProfiles(bool rebuildCatalog)
    {
        if (_suppressProfilePersistence)
        {
            return;
        }

        _subscriptionStore.Save(Profiles.ToList());
        if (rebuildCatalog)
        {
            _subscriptionService.RebuildCatalogFromCache(Profiles);
        }
    }

    private void ReplaceProfiles(IEnumerable<SubscriptionProfile> profiles)
    {
        var selectedId = SelectedProfile?.Id;
        _suppressProfilePersistence = true;
        try
        {
            foreach (var profile in _attachedProfiles.ToList())
            {
                DetachProfile(profile);
            }

            Profiles.Clear();
            foreach (var profile in profiles)
            {
                Profiles.Add(profile);
            }

            SelectedProfile = Profiles.FirstOrDefault(profile => profile.Id == selectedId);
        }
        finally
        {
            _suppressProfilePersistence = false;
        }
    }

    private void UpdateActiveProfile()
    {
        if (!_isActive)
        {
            return;
        }

        var activeNode = _coreController.IsRunning ? _coreController.ActiveNodeName : null;
        var activeProfileId = string.Empty;

        if (!string.IsNullOrWhiteSpace(activeNode))
        {
            try
            {
                var nodes = _proxyCatalogStore.LoadNodes();
                var match = nodes.FirstOrDefault(node =>
                    string.Equals(node.Name, activeNode, StringComparison.OrdinalIgnoreCase));
                activeProfileId = match?.SourceId ?? string.Empty;
            }
            catch
            {
            }
        }

        foreach (var profile in Profiles)
        {
            profile.IsActive = !string.IsNullOrWhiteSpace(activeProfileId)
                               && string.Equals(profile.Id, activeProfileId, StringComparison.OrdinalIgnoreCase);
        }
    }

    public void OnPageActivated()
    {
        if (_isActive)
        {
            return;
        }

        _isActive = true;
        _activeTimer.Start();
        UpdateActiveProfile();
    }

    public void OnPageDeactivated()
    {
        _isActive = false;
        _activeTimer.Stop();
    }
}
