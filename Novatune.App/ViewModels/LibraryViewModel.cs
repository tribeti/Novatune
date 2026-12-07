using CommunityToolkit.Mvvm.ComponentModel;
using Novatune.App.Models;
using Novatune.App.Services;
using System;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace Novatune.App.ViewModels;

/// <summary>
/// View model for the Library page: favourites and play history.
/// Owns the displayed collections and library actions; playback is delegated
/// to MediaViewModel, persistence to LibraryService.
/// </summary>
public partial class LibraryViewModel : ObservableObject
{
    private const int RecentDisplayLimit = LibraryDatabase.HistoryCap;

    private readonly LibraryService _libraryService;
    private readonly MediaViewModel _mediaViewModel;

    public ObservableCollection<LibraryEntry> Favorites { get; } = [];
    public ObservableCollection<LibraryEntry> Recent { get; } = [];

    [ObservableProperty]
    public partial bool HasFavorites { get; set; }

    public LibraryViewModel(LibraryService libraryService, MediaViewModel mediaViewModel)
    {
        _libraryService = libraryService;
        _mediaViewModel = mediaViewModel;
        _mediaViewModel.TrackStarted += OnTrackStarted;
    }

    private void OnTrackStarted(LibraryEntry entry)
    {
        RecordHistory(entry);
        AddToRecent(entry);
    }

    private void RecordHistory(LibraryEntry entry) => _libraryService.RecordHistory(entry);

    private void AddToRecent(LibraryEntry entry)
    {
        for (int i = Recent.Count - 1; i >= 0; i--)
        {
            if (Recent[i].Key == entry.Key)
                Recent.RemoveAt(i);
        }

        Recent.Insert(0, entry);

        while (Recent.Count > RecentDisplayLimit)
            Recent.RemoveAt(Recent.Count - 1);
    }

    private bool _loaded;
    private readonly SemaphoreSlim _loadSemaphore = new(1, 1);

    /// <summary>Loads favourites and history once; later calls are no-ops (mutations reload explicitly).
    /// Returns false when loading failed — retry on the next call.</summary>
    public async Task<bool> LoadAsync()
    {
        if (_loaded)
            return true;
        return await ReloadAsync();
    }

    private async Task<bool> ReloadAsync()
    {
        await _loadSemaphore.WaitAsync();
        try
        {
            _loaded = false;
            await _libraryService.InitializeAsync();
            var recent = await _libraryService.GetHistoryAsync(RecentDisplayLimit);

            Favorites.Clear();
            foreach (var favorite in _libraryService.Favorites)
                Favorites.Add(favorite);

            Recent.Clear();
            foreach (var entry in recent)
                Recent.Add(entry);

            HasFavorites = Favorites.Count > 0;
            _loaded = true;
            return true;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Failed to load library: {ex.Message}");
            return false;
        }
        finally
        {
            _loadSemaphore.Release();
        }
    }

    /// <summary>Removes one entry from the play history in the database and the UI.</summary>
    public async Task RemoveFromRecentAsync(LibraryEntry? entry)
    {
        if (entry is null)
            return;

        if (!await _libraryService.RemoveHistoryAsync(entry.Kind, entry.SourcePathOrUrl))
            return;

        for (int i = Recent.Count - 1; i >= 0; i--)
        {
            if (Recent[i].Key == entry.Key)
                Recent.RemoveAt(i);
        }
    }

    /// <summary>Clears the entire play history from the database and the UI.</summary>
    public async Task ClearRecentAsync()
    {
        if (await _libraryService.ClearHistoryAsync())
            Recent.Clear();
    }

    /// <summary>Replays a library entry now.</summary>
    public async Task PlayEntryAsync(LibraryEntry entry)
    {
        await _mediaViewModel.PlayFromLibraryAsync(entry);
    }

    public async Task ToggleFavoriteAsync(MediaItem? item)
    {
        if (item is null || string.IsNullOrWhiteSpace(item.SourcePathOrUrl))
            return;

        if (_libraryService.IsFavorite(item.Kind, item.SourcePathOrUrl))
        {
            if (await _libraryService.RemoveFavoriteAsync(item.Kind, item.SourcePathOrUrl))
            {
                item.IsFavorite = false;
                await ReloadAsync();
            }
        }
        else
        {
            if (await _libraryService.AddFavoriteAsync(LibraryEntry.FromTrack(item)))
            {
                item.IsFavorite = true;
                await ReloadAsync();
            }
        }
    }

    public async Task RemoveFavoriteAsync(LibraryEntry? entry)
    {
        if (entry is null)
            return;

        if (await _libraryService.RemoveFavoriteAsync(entry.Kind, entry.SourcePathOrUrl))
            await ReloadAsync();
    }

    public async Task AddFavoriteAsync(LibraryEntry? entry)
    {
        if (entry is null)
            return;

        if (await _libraryService.AddFavoriteAsync(entry))
            await ReloadAsync();
    }
}
