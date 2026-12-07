using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Media.Imaging;
using Novatune.App.Models;
using Novatune.App.Services;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Windows.Devices.Enumeration;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace Novatune.App.ViewModels;

public partial class MediaViewModel : ObservableObject
{
    private readonly PlaybackController _controller;
    private readonly DiscordPresenceSubscriber _discordPresence;
    public ObservableCollection<MediaItem> Playlist { get; } = [];
    public ObservableCollection<MediaItem> TvQueue { get; } = [];
    public ObservableCollection<MediaItem> HomeQueue { get; } = [];
    private readonly DispatcherQueue _dispatcherQueue = DispatcherQueue.GetForCurrentThread();
    private readonly StreamResolver _streamResolver;
    private readonly Task _libraryInit;

    public MediaPlayer MediaPlayer => _controller.Player;

    [ObservableProperty]
    public partial bool IsLive { get; set; } = false;

    private bool _windowVisible = true;

    public void SetWindowVisible(bool visible)
    {
        _windowVisible = visible;
        _controller.SetWindowVisible(visible);
    }

    public void SetAudioDevice(DeviceInformation? device) => _controller.SetAudioDevice(device);

    public void SetPlaybackRate(double rate) => _controller.SetPlaybackRate(rate);

    private readonly LibraryService _libraryService;
    private readonly DialogService _dialogService;

    public MediaViewModel(
        DiscordRpcService discordRpc,
        SettingsService settingsService,
        LibraryService libraryService,
        StreamResolver streamResolver,
        DialogService dialogService)
    {
        _libraryService = libraryService;
        _streamResolver = streamResolver;
        _dialogService = dialogService;
        _libraryInit = _libraryService.InitializeAsync();

        _controller = new PlaybackController(Playlist);
        _discordPresence = new DiscordPresenceSubscriber(this, discordRpc, settingsService);

        // queue sync and filter
        Playlist.CollectionChanged += (_, e) =>
        {
            switch (e.Action)
            {
                case NotifyCollectionChangedAction.Add:
                    foreach (MediaItem i in e.NewItems!)
                        (i.Kind == SourceKind.TV ? TvQueue : HomeQueue).Add(i);
                    break;
                case NotifyCollectionChangedAction.Remove:
                    foreach (MediaItem i in e.OldItems!)
                        (i.Kind == SourceKind.TV ? TvQueue : HomeQueue).Remove(i);
                    break;
                case NotifyCollectionChangedAction.Replace:
                    foreach (MediaItem i in e.OldItems!)
                        (i.Kind == SourceKind.TV ? TvQueue : HomeQueue).Remove(i);
                    foreach (MediaItem i in e.NewItems!)
                        (i.Kind == SourceKind.TV ? TvQueue : HomeQueue).Add(i);
                    break;
                case NotifyCollectionChangedAction.Reset:
                    TvQueue.Clear();
                    HomeQueue.Clear();
                    break;
            }
        };

        _controller.StateChanged += (playing, positionSeconds) =>
        {
            IsPlaying = playing;
            RaisePlaybackChanged(positionSeconds);
        };

        _controller.PositionTicked += (positionSeconds, durationSeconds) =>
        {
            if (CurrentTrack is not null && !IsLive)
            {
                var naturalDuration = TimeSpan.FromSeconds(durationSeconds);
                var position = TimeSpan.FromSeconds(positionSeconds);
                CurrentTrack.SavedPosition = naturalDuration > TimeSpan.Zero && naturalDuration - position < TimeSpan.FromSeconds(20)
                    ? TimeSpan.Zero
                    : position;
            }

            if (!_windowVisible)
                return;

            if (Math.Abs(durationSeconds - MediaDuration) > 0.001)
                MediaDuration = durationSeconds;

            PlaybackPosition = positionSeconds;

            if (!IsUserInteracting && Math.Abs(positionSeconds - TimelinePosition) > 0.001)
                TimelinePosition = positionSeconds;
        };

        _controller.CurrentChanged += (item, positionSeconds) =>
        {
            if (item is null)
            {
                Title = string.Empty;
                CurrentImage = null;
                CurrentTrack = null;
                IsLive = false;
                RaisePlaybackChanged(positionSeconds);
                return;
            }

            var kind = PlaybackSourceFactory.GetKind(item);
            IsLive = kind is SourceKind.Radio or SourceKind.TV;

            var currentTrack = Playlist.FirstOrDefault(t => t.PlaybackItem == item);
            if (currentTrack is not null)
            {
                Title = currentTrack.Title;
                CurrentImage = currentTrack.Thumbnail;
                CurrentTrack = currentTrack;

                TrackStarted?.Invoke(LibraryEntry.FromTrack(currentTrack));

                if (!IsLive && currentTrack.SavedPosition > TimeSpan.Zero)
                {
                    _controller.Seek(currentTrack.SavedPosition);
                    positionSeconds = currentTrack.SavedPosition.TotalSeconds;
                }
            }
            else
            {
                CurrentTrack = null;
            }
            RaisePlaybackChanged(positionSeconds);
        };

        _controller.ItemFailed += (failedItem, error) =>
        {
            try
            {
                var failedTrack = Playlist.FirstOrDefault(t => t.PlaybackItem == failedItem);
                Debug.WriteLine($"ItemFailed: errorCode={error?.ErrorCode}");

                if (failedTrack is not null)
                    RemoveMedia(failedTrack);

                if (error is { } itemError)
                    _ = ShowPlaybackFailureDialogAsync(failedTrack, itemError);
            }
            catch (System.Runtime.InteropServices.COMException ex)
            {
                Debug.WriteLine($"ItemFailed cleanup COMException: HResult=0x{ex.HResult:X8}, Message={ex.Message}");
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"ItemFailed cleanup unexpected exception: {ex}");
            }
        };
    }

    /// <summary>
    /// Raised on the UI thread whenever playback state that Discord presence cares
    /// about changes (track, play state, live flag, position). DiscordPresenceSubscriber
    /// listens; the view-model never formats presence.
    /// </summary>
    public event Action<MediaItem?, bool, bool, double>? PlaybackChanged;

    private void RaisePlaybackChanged(double positionSeconds) =>
        PlaybackChanged?.Invoke(CurrentTrack, IsPlaying, IsLive, positionSeconds);

    /// <summary>Re-applies presence now (the settings page calls this when RPC is toggled).</summary>
    public void UpdateDiscordPresence() => RaisePlaybackChanged(PlaybackPosition);

    #region Media buttons controls

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PlayGlyph))]
    public partial bool IsPlaying { get; set; } = false;
    public string PlayGlyph => IsPlaying ? "\uF8AE" : "\uF5B0";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DurationText))]
    public partial double MediaDuration { get; set; } = 0;
    public string DurationText
    {
        get
        {
            var ts = TimeSpan.FromSeconds(MediaDuration);
            return ts.TotalHours >= 1 ? ts.ToString(@"h\:mm\:ss") : ts.ToString(@"mm\:ss");
        }
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PositionText))]
    public partial double PlaybackPosition { get; set; } = 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PositionText))]
    public partial double TimelinePosition { get; set; } = 0;
    public string PositionText
    {
        get
        {
            var seconds = IsUserInteracting ? TimelinePosition : PlaybackPosition;
            var ts = TimeSpan.FromSeconds(seconds);
            return ts.TotalHours >= 1 ? ts.ToString(@"h\:mm\:ss") : ts.ToString(@"mm\:ss");
        }
    }

    [ObservableProperty]
    public partial double Volume { get; set; } = 100.0;

    partial void OnVolumeChanged(double value)
    {
        _controller.SetVolume(value / 100.0);
    }

    [ObservableProperty]
    public partial bool IsUserInteracting { get; set; } = false;

    [ObservableProperty]
    public partial bool IsQueueVisible { get; set; } = true;

    public void ToggleQueue() => IsQueueVisible = !IsQueueVisible;

    public void PlayPause() => _controller.PlayPause();

    public void CommitSeek()
    {
        _controller.Seek(TimeSpan.FromSeconds(TimelinePosition));
        PlaybackPosition = TimelinePosition;
        IsUserInteracting = false;
        RaisePlaybackChanged(TimelinePosition);
    }

    public void Previous() => _controller.Previous();

    public void Next() => _controller.Next();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShuffleFontWeight))]
    public partial bool IsShuffleEnabled { get; set; } = false;
    public Windows.UI.Text.FontWeight ShuffleFontWeight =>
        IsShuffleEnabled ? Microsoft.UI.Text.FontWeights.ExtraBold : Microsoft.UI.Text.FontWeights.ExtraLight;

    public void Shuffle()
    {
        IsShuffleEnabled = !IsShuffleEnabled;
        _controller.SetShuffle(IsShuffleEnabled);
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RepeatFontWeight))]
    public partial bool IsRepeatEnabled { get; set; } = false;
    public Windows.UI.Text.FontWeight RepeatFontWeight =>
        IsRepeatEnabled ? Microsoft.UI.Text.FontWeights.ExtraBold : Microsoft.UI.Text.FontWeights.ExtraLight;

    public void Repeat()
    {
        IsRepeatEnabled = !IsRepeatEnabled;
        _controller.SetRepeat(IsRepeatEnabled);
    }

    #endregion

    #region Media playlist controls

    [ObservableProperty]
    public partial string Title { get; set; } = string.Empty;

    [ObservableProperty]
    public partial BitmapImage? CurrentImage { get; set; }

    [ObservableProperty]
    public partial MediaItem? CurrentTrack { get; set; }

    [ObservableProperty]
    public partial bool IsMediaLoading { get; set; } = false;

    [RelayCommand]
    public async Task AddLocalMedia()
    {
        var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.DocumentsLibrary, ViewMode = PickerViewMode.List };
        picker.FileTypeFilter.Add(".mp3");
        picker.FileTypeFilter.Add(".flac");
        picker.FileTypeFilter.Add(".wav");
        picker.FileTypeFilter.Add(".m4a");
        picker.FileTypeFilter.Add(".aac");
        picker.FileTypeFilter.Add(".wma");
        picker.FileTypeFilter.Add(".ogg");
        picker.FileTypeFilter.Add(".opus");
        var hwnd = WindowNative.GetWindowHandle((App.Current as App)!.MainWindow);
        InitializeWithWindow.Initialize(picker, hwnd);

        var files = await picker.PickMultipleFilesAsync();
        if (files is null || files.Count == 0)
            return;

        // favorites must be loaded before the IsFavorite check below
        await _libraryInit;

        var tasks = files.Select(async file =>
        {
            try
            {
                var (playbackItem, title, artist, art) = await PlaybackSourceFactory.FromStorageFileAsync(file);
                return new { File = file, Title = title, Artist = artist, Art = art, PlaybackItem = playbackItem };
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Failed to process file {file.Name}: {ex.Message}");
                return null;
            }
        });

        var results = await Task.WhenAll(tasks);

        try
        {
            var validResults = results.Where(r => r is not null).ToList();

            foreach (var res in validResults)
            {
                var track = MediaItem.FromLocal(res!.File.Path, res.Title, res.Artist, res.Art, res.PlaybackItem);

                track.IsFavorite = _libraryService.IsFavorite(track.Kind, track.SourcePathOrUrl ?? string.Empty);
                _controller.AddToQueue(track, playNow: false);
            }

            if (validResults.Count > 0)
                _controller.PlayIfIdle();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Error processing media on UI thread: {ex.Message}");
        }
    }

    public void RemoveMedia(MediaItem? item)
    {
        _controller.RemoveMedia(item);

        if (Playlist.Count == 0)
        {
            MediaDuration = 0;
            PlaybackPosition = 0;
            TimelinePosition = 0;
        }
    }

    public void ClearQueue(Func<MediaItem, bool> where)
    {
        bool wasEmpty = Playlist.Count == 0;
        _controller.ClearQueue(where);

        if (!wasEmpty && Playlist.Count == 0)
        {
            MediaDuration = 0;
            PlaybackPosition = 0;
            TimelinePosition = 0;
            _discordPresence.ClearPresence();
        }
    }

    public void AddRadio(RadioItem station) => _ = AddRadioAsync(station, playNow: true);

    public void AddRadioToQueue(RadioItem station) => _ = AddRadioAsync(station, playNow: false);

    private async Task AddRadioAsync(RadioItem station, bool playNow)
    {
        try
        {
            var playbackItem = PlaybackSourceFactory.FromBinder(
                station.UrlResolved, station.Name, Strings.Get("Smtc_RadioArtist"),
                SourceKind.Radio, asMusic: true, Binder_Binding);

            var track = MediaItem.FromRadio(station, playbackItem);

            await AddToPlaybackListAsync(track, playNow);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[Radio] Add failed: {ex.Message}");
        }
    }

    public async void AddYoutube(YoutubeItem item) => await AddYoutube(item, playNow: true);

    public async void AddYoutubeToQueue(YoutubeItem item) => await AddYoutube(item, playNow: false);

    private async Task AddYoutube(YoutubeItem item, bool playNow)
    {
        _dispatcherQueue.TryEnqueue(() => IsMediaLoading = true);
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var audioUrl = await _streamResolver.GetBestAudioUrlAsync(item.VideoUrl, cts.Token);

            if (audioUrl is not null)
            {
                var playbackItem = PlaybackSourceFactory.FromUrl(audioUrl, item.Title, item.Author, SourceKind.Youtube);

                var track = MediaItem.FromYoutube(item, playbackItem);

                await AddToPlaybackListAsync(track, playNow);
            }
        }
        catch (Exception e)
        {
            Debug.WriteLine($"[Youtube] Loading error: {e.Message}");
        }
        finally
        {
            _dispatcherQueue.TryEnqueue(() => IsMediaLoading = false);
        }
    }

    public async Task AddYoutubePlaylistToQueueAsync(YoutubePlaylist playlist)
    {
        if (playlist?.Videos is null || playlist.Videos.Count == 0)
            return;

        bool isFirst = true;
        foreach (var chunk in playlist.Videos.Chunk(50))
        {
            var existingUrls = new HashSet<string?>(Playlist.Select(t => t.SourcePathOrUrl));
            foreach (var video in chunk)
            {
                if (!existingUrls.Add(video.VideoUrl))
                    continue;

                var playbackItem = CreatePlaybackItem(video.VideoUrl, video.Title, video.Author, SourceKind.Youtube);
                var track = MediaItem.FromYoutube(video, playbackItem);
                await AddToPlaybackListAsync(track, isFirst);
                isFirst = false;
            }

            await Task.Delay(20);
        }
    }

    private MediaPlaybackItem CreatePlaybackItem(string url, string title, string subtitle, SourceKind kind) =>
        PlaybackSourceFactory.FromBinder(url, title, subtitle, kind, asMusic: false, Binder_Binding);

    public void AddTV(IptvChannel channel) => _ = AddTVAsync(channel, playNow: true);

    public void AddTVToQueue(IptvChannel channel) => _ = AddTVAsync(channel, playNow: false);

    private async Task AddTVAsync(IptvChannel channel, bool playNow)
    {
        try
        {
            var stream = channel.Streams.FirstOrDefault(s => s.IsWorking) ?? channel.Streams.FirstOrDefault();
            if (stream is null || string.IsNullOrWhiteSpace(stream.Url))
                return;

            var streamUrl = stream.Url;

            var playbackItem = CreatePlaybackItem(streamUrl, channel.Name, Strings.Get("Smtc_TvArtist"), SourceKind.TV);
            var track = MediaItem.FromTV(channel, streamUrl, playbackItem);
            await AddToPlaybackListAsync(track, playNow);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[TV] Add failed: {ex.Message}");
        }
    }

    private async Task AddToPlaybackListAsync(MediaItem track, bool playNow)
    {
        // favorites must be loaded before the IsFavorite check below
        await _libraryInit;

        track.IsFavorite = _libraryService.IsFavorite(track.Kind, track.SourcePathOrUrl ?? string.Empty);
        _controller.AddToQueue(track, playNow);
    }

    private async void Binder_Binding(MediaBinder sender, MediaBindingEventArgs args)
    {
        var deferral = args.GetDeferral();
        _dispatcherQueue.TryEnqueue(() => IsMediaLoading = true);

        try
        {
            await _streamResolver.BindAsync(sender.Token, args);
        }
        finally
        {
            _dispatcherQueue.TryEnqueue(() => IsMediaLoading = false);
            deferral.Complete();
        }
    }

    public void PlayTrack(MediaItem track) => _controller.PlayTrack(track);

    private async Task ShowPlaybackFailureDialogAsync(MediaItem? failedTrack, MediaPlaybackItemError error)
    {
        try
        {
            var hResult = error.ExtendedError is null
                ? "-"
                : $"0x{error.ExtendedError.HResult:X8}";
            var message = Strings.Format(
                "Dialog_PlaybackFailedDetails",
                failedTrack?.Title ?? Strings.Get("Dialog_UnknownTrack"),
                failedTrack?.Kind.ToString() ?? "-",
                error.ErrorCode.ToString(),
                string.IsNullOrWhiteSpace(error.ExtendedError?.Message) ? "-" : error.ExtendedError.Message,
                hResult,
                string.IsNullOrWhiteSpace(failedTrack?.SourcePathOrUrl) ? "-" : failedTrack.SourcePathOrUrl,
                DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));

            await _dialogService.ShowErrorAsync(message, Strings.Get("Dialog_PlaybackFailedTitle"));
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Playback failure dialog failed: {ex.Message}");
        }
    }

    #endregion

    #region Library (playback surface for persisted media)

    /// <summary>
    /// Raised on the UI thread whenever playback moves to a new track.
    /// LibraryViewModel subscribes to record play history.
    /// </summary>
    public event Action<LibraryEntry>? TrackStarted;

    /// <summary>
    /// Replays a persisted library entry (favourite or history item) immediately.
    /// Local entries are re-opened from disk; everything else is bound by URL.
    /// </summary>
    public async Task PlayFromLibraryAsync(LibraryEntry entry)
    {
        if (entry.Kind == SourceKind.Local)
        {
            var track = await CreateLocalTrackAsync(entry);
            await AddToPlaybackListAsync(track, playNow: true);
        }
        else
        {
            var playbackItem = CreatePlaybackItem(entry.SourcePathOrUrl, entry.Title, entry.Subtitle, entry.Kind);
            var track = MediaItem.FromLibraryEntry(entry, playbackItem);
            track.IsFavorite = _libraryService.IsFavorite(entry.Kind, entry.SourcePathOrUrl);
            await AddToPlaybackListAsync(track, playNow: true);
        }
    }

    private async Task<MediaItem> CreateLocalTrackAsync(LibraryEntry entry)
    {
        var file = await Windows.Storage.StorageFile.GetFileFromPathAsync(entry.SourcePathOrUrl);

        var (playbackItem, art) = await PlaybackSourceFactory.FromLibraryFileAsync(file, entry.Title, entry.Subtitle);

        var track = MediaItem.FromLocal(entry.SourcePathOrUrl, entry.Title, entry.Subtitle, art, playbackItem);
        track.IsFavorite = _libraryService.IsFavorite(SourceKind.Local, entry.SourcePathOrUrl);
        return track;
    }

    #endregion

    public void ReleaseForTray() => _controller.ReleaseForTray();

    public void RestoreFromTray() => _controller.RestoreFromTray();
}
