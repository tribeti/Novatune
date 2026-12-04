using CommunityToolkit.Mvvm.ComponentModel;
using Novatune.App.Models;
using Novatune.App.Services;
using System;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Threading.Tasks;

namespace Novatune.App.ViewModels;

/// <summary>
/// View model for the Library page's online playlists: load, import, refresh, remove.
/// Favourites and history live in LibraryViewModel; playback is delegated to MediaViewModel.
/// </summary>
public partial class PlaylistViewModel : ObservableObject
{
    private readonly PlaylistStorageService _storage;
    private readonly YoutubeService _youtubeService;

    public ObservableCollection<YoutubePlaylist> OnlinePlaylistItems { get; } = [];

    public PlaylistViewModel(PlaylistStorageService storage, YoutubeService youtubeService)
    {
        _storage = storage;
        _youtubeService = youtubeService;
    }

    /// <summary>Loads stored playlists, then re-reads them once the background YouTube refresh finishes.</summary>
    public async Task LoadAsync()
    {
        try
        {
            await _storage.InitializeAsync();
            RefreshItems();

            await _storage.RefreshTask;
            RefreshItems();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Failed to load playlists: {ex.Message}");
        }
    }

    /// <summary>Fetches a playlist from a URL and persists it. Returns null when the fetch failed.</summary>
    public async Task<YoutubePlaylist?> ImportAsync(string url)
    {
        var playlist = await _youtubeService.GetPlaylistAsync(url);
        if (playlist is null)
            return null;

        await _storage.AddAsync(playlist);
        RemoveLocal(playlist.PlaylistId);
        OnlinePlaylistItems.Add(playlist);
        return playlist;
    }

    /// <summary>Re-fetches one playlist from YouTube and persists it. Returns null when the fetch failed.</summary>
    public async Task<YoutubePlaylist?> RefreshAsync(YoutubePlaylist playlist)
    {
        var refreshed = await _youtubeService.GetPlaylistAsync(playlist.PlaylistUrl);
        if (refreshed is null)
            return null;

        await _storage.AddAsync(refreshed);
        RefreshItems();
        return refreshed;
    }

    public async Task RemoveAsync(YoutubePlaylist playlist)
    {
        await _storage.RemoveAsync(playlist.PlaylistId);
        RemoveLocal(playlist.PlaylistId);
    }

    private void RefreshItems()
    {
        OnlinePlaylistItems.Clear();
        foreach (var playlist in _storage.Playlists)
            OnlinePlaylistItems.Add(playlist);
    }

    private void RemoveLocal(string playlistId)
    {
        for (int i = OnlinePlaylistItems.Count - 1; i >= 0; i--)
        {
            if (OnlinePlaylistItems[i].PlaylistId == playlistId)
                OnlinePlaylistItems.RemoveAt(i);
        }
    }
}
