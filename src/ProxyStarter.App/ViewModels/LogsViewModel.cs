using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Data;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ProxyStarter.App.Helpers;
using ProxyStarter.App.Models;
using ProxyStarter.App.Services;

namespace ProxyStarter.App.ViewModels;

public partial class LogsViewModel : ObservableObject, IPageLifecycleAware
{
    private readonly MihomoLogService _logService;
    private readonly LocalizationService _localizationService;
    private readonly DispatcherTimer _flushTimer;
    private readonly ConcurrentQueue<LogEntry> _pending = new();
    private readonly HashSet<LogEntry> _knownEntries = new();
    private readonly ICollectionView _entriesView;
    private bool _isActive;
    private const int MaxFlushPerTick = 80;

    public ObservableCollection<LogEntry> Entries { get; } = new();
    public ICollectionView EntriesView => _entriesView;

    public ObservableCollection<string> AvailableLevels { get; } = new()
    {
        "ALL",
        "DEBUG",
        "INFO",
        "WARNING",
        "ERROR"
    };

    [ObservableProperty]
    private string _searchText = string.Empty;

    [ObservableProperty]
    private string _selectedLevel = "ALL";

    [ObservableProperty]
    private bool _isPaused;

    [ObservableProperty]
    private string _pauseLabel = "Pause";

    public LogsViewModel(MihomoLogService logService, LocalizationService localizationService)
    {
        _logService = logService;
        _localizationService = localizationService;
        _entriesView = CollectionViewSource.GetDefaultView(Entries);
        _entriesView.Filter = FilterEntry;
        _flushTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(200)
        };
        _flushTimer.Tick += (_, _) => FlushPending();
        _localizationService.LanguageChanged += (_, _) => UpdatePauseLabel();
        UpdatePauseLabel();
    }

    partial void OnSearchTextChanged(string value) => _entriesView.Refresh();

    partial void OnSelectedLevelChanged(string value) => _entriesView.Refresh();

    [RelayCommand]
    private void TogglePause()
    {
        IsPaused = !IsPaused;
        UpdatePauseLabel();
        if (!IsPaused && _isActive)
        {
            FlushPending();
        }
    }

    [RelayCommand]
    private void Clear()
    {
        _logService.Clear();
        Entries.Clear();
        _knownEntries.Clear();
        while (_pending.TryDequeue(out _))
        {
        }
    }

    [RelayCommand]
    private static void CopyLog(LogEntry? entry)
    {
        if (entry is null)
        {
            return;
        }

        try
        {
            System.Windows.Clipboard.SetText($"[{entry.Timestamp:O}] [{entry.Level}] {entry.Message}");
        }
        catch
        {
        }
    }

    private bool FilterEntry(object? item)
    {
        if (item is not LogEntry entry)
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(SelectedLevel)
            && !SelectedLevel.Equals("ALL", StringComparison.OrdinalIgnoreCase)
            && !entry.Level.Equals(SelectedLevel, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(SearchText))
        {
            return true;
        }

        var query = SearchText.Trim();
        return entry.Message.Contains(query, StringComparison.OrdinalIgnoreCase)
               || entry.Level.Contains(query, StringComparison.OrdinalIgnoreCase);
    }

    private void UpdatePauseLabel()
    {
        PauseLabel = IsPaused
            ? _localizationService.GetString("Text_Resume", "Resume")
            : _localizationService.GetString("Text_Pause", "Pause");
    }

    private void OnLogReceived(object? sender, LogEntry entry)
    {
        if (!_isActive)
        {
            return;
        }

        _pending.Enqueue(entry);
    }

    private void FlushPending()
    {
        if (!_isActive || IsPaused || Application.Current is null)
        {
            return;
        }

        var drained = new List<LogEntry>(MaxFlushPerTick);
        while (drained.Count < MaxFlushPerTick && _pending.TryDequeue(out var entry))
        {
            drained.Add(entry);
        }

        if (drained.Count == 0)
        {
            return;
        }

        // Insert newest entries at the top; batch flushing reduces UI-thread pressure.
        foreach (var entry in drained)
        {
            if (!_knownEntries.Add(entry))
            {
                continue;
            }

            Entries.Insert(0, entry);
        }

        TrimEntriesToLimit();
    }

    public void OnPageActivated()
    {
        if (_isActive)
        {
            return;
        }

        _isActive = true;

        try
        {
            _logService.LogReceived -= OnLogReceived;
            _logService.LogReceived += OnLogReceived;
            _logService.Start();
        }
        catch
        {
        }

        LoadSnapshot();
        _flushTimer.Start();
        FlushPending();
    }

    public void OnPageDeactivated()
    {
        _isActive = false;
        _flushTimer.Stop();

        try
        {
            _logService.LogReceived -= OnLogReceived;
        }
        catch
        {
        }
    }

    private void LoadSnapshot()
    {
        var snapshot = _logService.GetSnapshot();
        Entries.Clear();
        _knownEntries.Clear();

        for (var i = snapshot.Count - 1; i >= 0; i--)
        {
            var entry = snapshot[i];
            if (_knownEntries.Add(entry))
            {
                Entries.Add(entry);
            }
        }

        TrimEntriesToLimit();
    }

    private void TrimEntriesToLimit()
    {
        var maxEntries = _logService.RetentionLimit;
        while (Entries.Count > maxEntries)
        {
            var lastIndex = Entries.Count - 1;
            var removed = Entries[lastIndex];
            Entries.RemoveAt(lastIndex);
            _knownEntries.Remove(removed);
        }
    }
}
