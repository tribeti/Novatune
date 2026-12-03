using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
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
using Windows.Media;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Media.Streaming.Adaptive;
using Windows.Storage.FileProperties;
using Windows.Storage.Pickers;
using WinRT.Interop;
using YoutubeExplode;
using YoutubeExplode.Videos.Streams;

namespace Novatune.App.ViewModels;

public partial class MediaViewModel : BaseViewModel
{
    private static readonly Windows.Web.Http.HttpClient _winHttpClient = CreateHttpClient();
    private static Windows.Web.Http.HttpClient CreateHttpClient()
    {
        var client = new Windows.Web.Http.HttpClient();
        client.DefaultRequestHeaders.TryAppendWithoutValidation("User-Agent", "Novatune/1.0");
        return client;
    }
    public MediaPlayer MediaPlayer { get; } = new();
    private readonly MediaPlaybackList _mediaPlaybackList = new();
    public ObservableCollection<MediaItem> Playlist { get; } = [];
    public ObservableCollection<MediaItem> TvQueue { get; } = [];
    public ObservableCollection<MediaItem> HomeQueue { get; } = [];
    private readonly DispatcherQueue _dispatcherQueue = DispatcherQueue.GetForCurrentThread();
    private readonly DispatcherTimer _positionTimer = new()
    {
        Interval = TimeSpan.FromMilliseconds(500)
    };
    private static readonly YoutubeClient _youtube = new();

    [ObservableProperty]
    public partial bool IsLive { get; set; } = false;

    private bool _windowVisible = true;

    public void SetWindowVisible(bool visible)
    {
        _windowVisible = visible;
        if (visible && IsPlaying)
            _positionTimer.Start();
    }

    private readonly DiscordRpcService _discordRpc;
    private readonly SettingsService _settingsService;
    private readonly LibraryService _libraryService;

    public MediaViewModel(DiscordRpcService discordRpc, SettingsService settingsService, LibraryService libraryService)
    {
        _discordRpc = discordRpc;
        _settingsService = settingsService;
        _libraryService = libraryService;
        _ = _libraryService.InitializeAsync();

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
        MediaPlayer.PlaybackSession.PlaybackStateChanged += (s, _) =>
        {
            var playing = s.PlaybackState == MediaPlaybackState.Playing;

            _dispatcherQueue.TryEnqueue(() =>
            {
                if (playing == IsPlaying)
                    return;

                IsPlaying = playing;
                if (IsPlaying && _windowVisible)
                    _positionTimer.Start();
                else
                    _positionTimer.Stop();

                UpdateDiscordPresence();
            });
        };

        _positionTimer.Tick += (_, _) =>
        {
            var session = MediaPlayer.PlaybackSession;
            if (CurrentTrack is not null && !IsLive)
            {
                var naturalDuration = session.NaturalDuration;
                CurrentTrack.SavedPosition = naturalDuration > TimeSpan.Zero && naturalDuration - session.Position < TimeSpan.FromSeconds(20)
                    ? TimeSpan.Zero
                    : session.Position;
            }

            if (!_windowVisible)
                return;

            var durationSeconds = _mediaPlaybackList.Items.Count == 0 ? 0 : session.NaturalDuration.TotalSeconds;
            var positionSeconds = _mediaPlaybackList.Items.Count == 0 ? 0 : session.Position.TotalSeconds;

            if (Math.Abs(durationSeconds - MediaDuration) > 0.001)
                MediaDuration = durationSeconds;

            PlaybackPosition = positionSeconds;

            if (!IsUserInteracting && Math.Abs(positionSeconds - TimelinePosition) > 0.001)
                TimelinePosition = positionSeconds;
        };

        _mediaPlaybackList.MaxPlayedItemsToKeepOpen = 3;
        _mediaPlaybackList.CurrentItemChanged += MediaPlaybackList_CurrentItemChanged;
        _mediaPlaybackList.ItemFailed += MediaPlaybackList_ItemFailed;
        MediaPlayer.Source = _mediaPlaybackList;
        MediaPlayer.MediaFailed += (s, e) =>
        {
            _dispatcherQueue.TryEnqueue(() =>
            {
                Debug.WriteLine($"MediaPlayer failed: {e.Error}, HResult: 0x{e.ExtendedErrorCode?.HResult:X8}, Message: {e.ErrorMessage}");
            });
        };
    }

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
        MediaPlayer.Volume = Math.Clamp(value / 100.0, 0.0, 1.0);
    }

    [ObservableProperty]
    public partial bool IsUserInteracting { get; set; } = false;

    [ObservableProperty]
    public partial bool IsQueueVisible { get; set; } = true;

    public void ToggleQueue() => IsQueueVisible = !IsQueueVisible;

    public void PlayPause()
    {
        if (IsPlaying)
            MediaPlayer.Pause();
        else
            MediaPlayer.Play();
    }

    public void CommitSeek()
    {
        MediaPlayer.PlaybackSession.Position = TimeSpan.FromSeconds(TimelinePosition);
        PlaybackPosition = TimelinePosition;
        IsUserInteracting = false;
        UpdateDiscordPresence();
    }

    public void Previous()
    {
        var items = _mediaPlaybackList.Items;
        var currentIndex = items.IndexOf(_mediaPlaybackList.CurrentItem);
        if (currentIndex < 0 || (currentIndex == 0 && !_mediaPlaybackList.AutoRepeatEnabled && !_mediaPlaybackList.ShuffleEnabled))
            return;

        _mediaPlaybackList.MovePrevious();
    }

    public void Next()
    {
        var items = _mediaPlaybackList.Items;
        var currentIndex = items.IndexOf(_mediaPlaybackList.CurrentItem);
        if (currentIndex < 0 || (currentIndex == items.Count - 1 && !_mediaPlaybackList.AutoRepeatEnabled && !_mediaPlaybackList.ShuffleEnabled))
            return;

        _mediaPlaybackList.MoveNext();
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShuffleFontWeight))]
    public partial bool IsShuffleEnabled { get; set; } = false;
    public Windows.UI.Text.FontWeight ShuffleFontWeight =>
        IsShuffleEnabled ? Microsoft.UI.Text.FontWeights.ExtraBold : Microsoft.UI.Text.FontWeights.ExtraLight;

    public void Shuffle()
    {
        IsShuffleEnabled = !IsShuffleEnabled;
        _mediaPlaybackList.ShuffleEnabled = IsShuffleEnabled;
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RepeatFontWeight))]
    public partial bool IsRepeatEnabled { get; set; } = false;
    public Windows.UI.Text.FontWeight RepeatFontWeight =>
        IsRepeatEnabled ? Microsoft.UI.Text.FontWeights.ExtraBold : Microsoft.UI.Text.FontWeights.ExtraLight;

    public void Repeat()
    {
        IsRepeatEnabled = !IsRepeatEnabled;
        _mediaPlaybackList.AutoRepeatEnabled = IsRepeatEnabled;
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
        var hwnd = WindowNative.GetWindowHandle((App.Current as App)!.MainWindow);
        InitializeWithWindow.Initialize(picker, hwnd);

        var files = await picker.PickMultipleFilesAsync();
        if (files is null || files.Count == 0)
            return;

        var tasks = files.Select(async file =>
        {
            StorageItemThumbnail? thumbnail = null;
            try
            {
                var source = MediaSource.CreateFromStorageFile(file);
                source.CustomProperties["Kind"] = SourceKind.Local.ToString();
                var musicProps = await file.Properties.GetMusicPropertiesAsync();
                thumbnail = await file.GetThumbnailAsync(ThumbnailMode.MusicView, 100);

                var playbackItem = new MediaPlaybackItem(source);

                var props = playbackItem.GetDisplayProperties();
                props.Type = MediaPlaybackType.Music;

                string title = string.IsNullOrWhiteSpace(musicProps.Title) ? file.DisplayName : musicProps.Title;
                string artist = musicProps.Artist;

                props.MusicProperties.Title = title;
                props.MusicProperties.Artist = artist;
                playbackItem.ApplyDisplayProperties(props);

                return new
                {
                    File = file,
                    Title = title,
                    Artist = artist,
                    Thumbnail = thumbnail,
                    PlaybackItem = playbackItem
                };
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Failed to process file {file.Name}: {ex.Message}");
                thumbnail?.Dispose();
                return null;
            }
        });

        var results = await Task.WhenAll(tasks);

        try
        {
            var validResults = results.Where(r => r is not null);

            foreach (var res in validResults)
            {
                BitmapImage? bitmap = null;
                try
                {
                    if (res!.Thumbnail is not null)
                    {
                        bitmap = new BitmapImage
                        {
                            DecodePixelWidth = 100,
                            DecodePixelType = DecodePixelType.Physical
                        };
                        await bitmap.SetSourceAsync(res.Thumbnail);
                    }
                }
                finally
                {
                    res!.Thumbnail?.Dispose();
                }

                var track = MediaItem.FromLocal(res.File.Path, res.Title, res.Artist, bitmap, res.PlaybackItem);

                track.IsFavorite = _libraryService.IsFavorite(track.Kind, track.SourcePathOrUrl ?? string.Empty);
                Playlist.Add(track);
                _mediaPlaybackList.Items.Add(track.PlaybackItem);
            }

            if (validResults.Any() && MediaPlayer.PlaybackSession.PlaybackState == MediaPlaybackState.None)
                MediaPlayer.Play();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Error processing media on UI thread: {ex.Message}");
        }
    }

    public void RemoveMedia(MediaItem? item)
    {
        if (item is null)
            return;

        var index = Playlist.IndexOf(item);
        if (index < 0)
            return;

        bool wasCurrent = _mediaPlaybackList.CurrentItem == item.PlaybackItem;
        bool wasPlaying = IsPlaying;

        if (wasCurrent && Playlist.Count > 1)
        {
            if (index == Playlist.Count - 1)
                _mediaPlaybackList.MovePrevious();
            else
                _mediaPlaybackList.MoveNext();
        }

        Playlist.RemoveAt(index);
        _mediaPlaybackList.Items.RemoveAt(index);

        if (item.PlaybackItem?.Source is IDisposable disposableSource)
        {
            disposableSource.Dispose();
        }

        if (Playlist.Count == 0)
        {
            MediaDuration = 0;
            PlaybackPosition = 0;
            TimelinePosition = 0;
            MediaPlayer.Pause();
            MediaPlayer.Source = null;
            MediaPlayer.Source = _mediaPlaybackList;
        }

        else if (wasCurrent)
        {
            MediaPlayer.Pause();
            MediaPlayer.Source = null;
            MediaPlayer.Source = _mediaPlaybackList;

            if (wasPlaying)
            {
                MediaPlayer.Play();
            }
        }
    }

    public void ClearQueue(Func<MediaItem, bool> where)
    {
        var doomed = Playlist.Where(where).ToList();
        if (doomed.Count == 0)
            return;

        var currentPlaybackItem = _mediaPlaybackList.CurrentItem;
        bool wasPlaying = IsPlaying;
        bool currentRemoved = doomed.Any(d => d.PlaybackItem == currentPlaybackItem);
        var survivors = Playlist.Except(doomed).ToList();

        if (currentRemoved)
        {
            var currentIndex = Playlist.IndexOf(doomed.First(d => d.PlaybackItem == currentPlaybackItem));
            var nextTrack = Playlist.Skip(currentIndex + 1)
                .Concat(Playlist.Take(currentIndex).Reverse())
                .FirstOrDefault(track => survivors.Contains(track));

            MediaPlayer.Pause();
            MediaPlayer.Source = null;

            foreach (var item in doomed)
            {
                if (item.PlaybackItem?.Source is IDisposable disposableSource)
                    disposableSource.Dispose();
            }

            _mediaPlaybackList.Items.Clear();
            Playlist.Clear();

            foreach (var track in survivors)
            {
                Playlist.Add(track);
                _mediaPlaybackList.Items.Add(track.PlaybackItem);
            }

            MediaPlayer.Source = _mediaPlaybackList;

            if (survivors.Count == 0)
            {
                MediaDuration = 0;
                PlaybackPosition = 0;
                TimelinePosition = 0;
            }
            else
            {
                _mediaPlaybackList.MoveTo((uint) survivors.IndexOf(nextTrack!));
                if (wasPlaying)
                    MediaPlayer.Play();
            }
        }
        else
        {
            foreach (var item in doomed)
            {
                int index = Playlist.IndexOf(item);
                if (index < 0)
                    continue;
                Playlist.RemoveAt(index);
                _mediaPlaybackList.Items.RemoveAt(index);
                if (item.PlaybackItem?.Source is IDisposable disposableSource)
                    disposableSource.Dispose();
            }
        }

        if (survivors.Count == 0)
            _discordRpc.ClearPresence();
    }

    public void AddRadio(RadioItem station) => AddRadio(station, playNow: true);

    public void AddRadioToQueue(RadioItem station) => AddRadio(station, playNow: false);

    private void AddRadio(RadioItem station, bool playNow)
    {
        var binder = new MediaBinder { Token = $"{station.UrlResolved}" };
        binder.Binding += Binder_Binding;

        var source = MediaSource.CreateFromMediaBinder(binder);
        source.CustomProperties["Kind"] = SourceKind.Radio.ToString();

        var playbackItem = new MediaPlaybackItem(source);

        var props = playbackItem.GetDisplayProperties();
        props.Type = MediaPlaybackType.Music;
        props.MusicProperties.Title = station.Name;
        props.MusicProperties.Artist = Strings.Get("Smtc_RadioArtist");
        playbackItem.ApplyDisplayProperties(props);

        var track = MediaItem.FromRadio(station, playbackItem);

        AddToPlaybackList(track, playNow);
    }

    public async void AddYoutube(YoutubeItem item) => await AddYoutube(item, playNow: true);

    public async void AddYoutubeToQueue(YoutubeItem item) => await AddYoutube(item, playNow: false);

    private async Task AddYoutube(YoutubeItem item, bool playNow)
    {
        _dispatcherQueue.TryEnqueue(() => IsMediaLoading = true);
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var manifest = await _youtube.Videos.Streams.GetManifestAsync(item.VideoUrl, cts.Token);
            var streamInfo = manifest.GetAudioStreams().GetWithHighestBitrate();

            if (streamInfo is not null)
            {
                var source = MediaSource.CreateFromUri(new Uri(streamInfo.Url));
                source.CustomProperties["Kind"] = SourceKind.Youtube.ToString();

                var playbackItem = new MediaPlaybackItem(source);

                var props = playbackItem.GetDisplayProperties();
                props.Type = MediaPlaybackType.Video;
                props.VideoProperties.Title = item.Title;
                props.VideoProperties.Subtitle = item.Author;
                playbackItem.ApplyDisplayProperties(props);

                var track = MediaItem.FromYoutube(item, playbackItem);

                AddToPlaybackList(track, playNow);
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

    public async void AddYoutubePlaylistToQueue(YoutubePlaylist playlist)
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
                AddToPlaybackList(track, isFirst);
                isFirst = false;
            }

            await Task.Delay(20);
        }
    }

    private MediaPlaybackItem CreatePlaybackItem(string url, string title, string subtitle, SourceKind kind)
    {
        var binder = new MediaBinder { Token = url };
        binder.Binding += Binder_Binding;

        var source = MediaSource.CreateFromMediaBinder(binder);
        source.CustomProperties["Kind"] = kind.ToString();

        var playbackItem = new MediaPlaybackItem(source);

        var props = playbackItem.GetDisplayProperties();
        props.Type = MediaPlaybackType.Video;
        props.VideoProperties.Title = title;
        props.VideoProperties.Subtitle = subtitle;
        playbackItem.ApplyDisplayProperties(props);

        return playbackItem;
    }

    public void AddTV(IptvChannel channel) => AddTV(channel, playNow: true);

    public void AddTVToQueue(IptvChannel channel) => AddTV(channel, playNow: false);

    private void AddTV(IptvChannel channel, bool playNow)
    {
        var stream = channel.Streams.FirstOrDefault(s => s.IsWorking) ?? channel.Streams.FirstOrDefault();
        if (stream is null || string.IsNullOrWhiteSpace(stream.Url))
            return;

        var streamUrl = stream.Url;

        var playbackItem = CreatePlaybackItem(streamUrl, channel.Name, Strings.Get("Smtc_TvArtist"), SourceKind.TV);
        var track = MediaItem.FromTV(channel, streamUrl, playbackItem);
        AddToPlaybackList(track, playNow);
    }

    private void AddToPlaybackList(MediaItem track, bool playNow)
    {
        track.IsFavorite = _libraryService.IsFavorite(track.Kind, track.SourcePathOrUrl ?? string.Empty);
        Playlist.Add(track);
        _mediaPlaybackList.Items.Add(track.PlaybackItem);

        if (playNow)
        {
            var index = _mediaPlaybackList.Items.Count - 1;
            _mediaPlaybackList.MoveTo((uint) index);
            MediaPlayer.Play();
        }
    }

    private async void Binder_Binding(MediaBinder sender, MediaBindingEventArgs args)
    {
        var deferral = args.GetDeferral();
        var url = sender.Token;
        _dispatcherQueue.TryEnqueue(() => IsMediaLoading = true);

        try
        {
            var host = new Uri(url).Host.ToLowerInvariant();
            bool isYoutube = host.Contains("youtube.com") || host.Contains("youtu.be");
            bool isHls = url.Contains(".m3u8", StringComparison.OrdinalIgnoreCase);

            if (isYoutube)
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                var manifest = await _youtube.Videos.Streams.GetManifestAsync(url, cts.Token);
                var streamInfo = manifest.GetAudioStreams().GetWithHighestBitrate();

                if (streamInfo is not null)
                {
                    args.SetUri(new Uri(streamInfo.Url));
                }
            }
            else if (isHls)
            {
                var amsTask = AdaptiveMediaSource.CreateFromUriAsync(new Uri(url), _winHttpClient).AsTask();
                var amsResult = await Task.WhenAny(amsTask, Task.Delay(TimeSpan.FromSeconds(10))) == amsTask
                    ? await amsTask
                    : null;

                if (amsResult?.Status == AdaptiveMediaSourceCreationStatus.Success)
                {
                    var ams = amsResult.MediaSource;
                    if (ams.AudioOnlyPlayback)
                    {
                        args.SetUri(new Uri(url));
                    }
                    else
                    {
                        if (ams.AvailableBitrates.Count > 0)
                            ams.InitialBitrate = ams.AvailableBitrates.Max();
                        ams.DesiredLiveOffset = TimeSpan.FromSeconds(Math.Max(12, (ams.MinLiveOffset ?? TimeSpan.Zero).TotalSeconds));
                        ams.AdvancedSettings.AllSegmentsIndependent = true;
                        ams.DownloadFailed += Ams_DownloadFailed;
                        ams.Diagnostics.DiagnosticAvailable += Ams_DiagnosticAvailable;
                        args.SetAdaptiveMediaSource(ams);
                    }
                }
                else
                {
                    args.SetUri(new Uri(url));
                }
            }
            else
            {
                args.SetUri(new Uri(url));
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Binding failed: {ex.Message}");
            if (Uri.TryCreate(url, UriKind.Absolute, out var fallbackUri))
                args.SetUri(fallbackUri);
        }
        finally
        {
            _dispatcherQueue.TryEnqueue(() => IsMediaLoading = false);
            deferral.Complete();
        }
    }

    private void Ams_DownloadFailed(AdaptiveMediaSource sender, AdaptiveMediaSourceDownloadFailedEventArgs args) =>
        Debug.WriteLine($"[AMS] download failed: {args.ResourceType} {args.ResourceUri} HResult=0x{args.ExtendedError?.HResult:X8} bytes={args.Statistics?.ContentBytesReceivedCount}");

    private void Ams_DiagnosticAvailable(AdaptiveMediaSourceDiagnostics sender, AdaptiveMediaSourceDiagnosticAvailableEventArgs args) =>
        Debug.WriteLine($"[AMS] diagnostic: {args.DiagnosticType} {args.ResourceUri} HResult=0x{args.ExtendedError?.HResult:X8}");

    public void PlayTrack(MediaItem track)
    {
        if (track?.PlaybackItem is null)
            return;

        if (_mediaPlaybackList.CurrentItem == track.PlaybackItem)
        {
            if (MediaPlayer.PlaybackSession.PlaybackState != MediaPlaybackState.Playing)
            {
                MediaPlayer.Play();
            }
            return;
        }

        var index = _mediaPlaybackList.Items.IndexOf(track.PlaybackItem);

        if (index >= 0)
        {
            _mediaPlaybackList.MoveTo((uint) index);
            MediaPlayer.Play();
        }
    }

    private void MediaPlaybackList_CurrentItemChanged(MediaPlaybackList sender, CurrentMediaPlaybackItemChangedEventArgs args)
    {
        _dispatcherQueue.TryEnqueue(() =>
        {
            if (args.NewItem is null)
            {
                Title = string.Empty;
                CurrentImage = null;
                CurrentTrack = null;
                IsLive = false;
                UpdateDiscordPresence();
                return;
            }

            var kind = args.NewItem.Source.CustomProperties["Kind"] as string ?? "Unknown";
            IsLive = (kind == SourceKind.Radio.ToString() || kind == SourceKind.TV.ToString());

            var currentTrack = Playlist.FirstOrDefault(t => t.PlaybackItem == args.NewItem);
            if (currentTrack is not null)
            {
                Title = currentTrack.Title;
                CurrentImage = currentTrack.Thumbnail;
                CurrentTrack = currentTrack;

                TrackStarted?.Invoke(LibraryEntry.FromTrack(currentTrack));

                if (!IsLive && currentTrack.SavedPosition > TimeSpan.Zero)
                    MediaPlayer.PlaybackSession.Position = currentTrack.SavedPosition;
            }
            else
            {
                CurrentTrack = null;
            }
            UpdateDiscordPresence();
        });
    }

    private void MediaPlaybackList_ItemFailed(MediaPlaybackList sender, MediaPlaybackItemFailedEventArgs args)
    {
        Debug.WriteLine($"ItemFailed: {args.Error.ErrorCode}");
        _dispatcherQueue.TryEnqueue(() =>
        {
            try
            {
                var failedTrack = Playlist.FirstOrDefault(t => t.PlaybackItem == args.Item);
                Debug.WriteLine($"ItemFailed: errorCode={args?.Error?.ErrorCode}");

                if (failedTrack is not null)
                    RemoveMedia(failedTrack);

                if (args?.Error is { } itemError)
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
        });
    }

    private static async Task ShowPlaybackFailureDialogAsync(MediaItem? failedTrack, MediaPlaybackItemError error)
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

            await DialogService.ShowErrorAsync(message, Strings.Get("Dialog_PlaybackFailedTitle"));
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
            AddToPlaybackList(track, playNow: true);
        }
        else
        {
            var playbackItem = CreatePlaybackItem(entry.SourcePathOrUrl, entry.Title, entry.Subtitle, entry.Kind);
            var track = MediaItem.FromLibraryEntry(entry, playbackItem);
            track.IsFavorite = _libraryService.IsFavorite(entry.Kind, entry.SourcePathOrUrl);
            AddToPlaybackList(track, playNow: true);
        }
    }

    private async Task<MediaItem> CreateLocalTrackAsync(LibraryEntry entry)
    {
        var file = await Windows.Storage.StorageFile.GetFileFromPathAsync(entry.SourcePathOrUrl);

        var source = MediaSource.CreateFromStorageFile(file);
        source.CustomProperties["Kind"] = SourceKind.Local.ToString();

        bool isVideo = file.FileType.Equals(".mp4", StringComparison.OrdinalIgnoreCase) ||
                       file.FileType.Equals(".mkv", StringComparison.OrdinalIgnoreCase) ||
                       file.FileType.Equals(".wmv", StringComparison.OrdinalIgnoreCase);

        var playbackItem = new MediaPlaybackItem(source);

        var props = playbackItem.GetDisplayProperties();
        props.Type = isVideo ? MediaPlaybackType.Video : MediaPlaybackType.Music;
        if (isVideo)
            props.VideoProperties.Title = entry.Title;
        else
        {
            props.MusicProperties.Title = entry.Title;
            props.MusicProperties.Artist = entry.Subtitle;
        }
        playbackItem.ApplyDisplayProperties(props);

        BitmapImage? bitmap = null;
        try
        {
            using var thumbnail = await file.GetThumbnailAsync(ThumbnailMode.MusicView, 100);
            if (thumbnail is not null)
            {
                bitmap = new BitmapImage
                {
                    DecodePixelWidth = 100,
                    DecodePixelType = DecodePixelType.Physical
                };
                await bitmap.SetSourceAsync(thumbnail);
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Thumbnail for '{entry.Title}' unavailable: {ex.Message}");
        }

        var track = MediaItem.FromLocal(entry.SourcePathOrUrl, entry.Title, entry.Subtitle, bitmap, playbackItem);
        track.IsFavorite = _libraryService.IsFavorite(SourceKind.Local, entry.SourcePathOrUrl);
        return track;
    }

    #endregion

    public void ReleaseForTray()
    {
        _positionTimer.Stop();
        _mediaPlaybackList.MaxPlayedItemsToKeepOpen = 1;
    }

    public void RestoreFromTray()
    {
        if (IsPlaying)
            _positionTimer.Start();

        _mediaPlaybackList.MaxPlayedItemsToKeepOpen = 3;
    }

    public void UpdateDiscordPresence()
    {
        if (!_settingsService.Settings.EnableDiscordRpc)
        {
            _discordRpc.ClearPresence();
            return;
        }

        if (CurrentTrack is null)
        {
            _discordRpc.ClearPresence();
            return;
        }

        string details = CurrentTrack.Title;
        string state;

        if (!IsPlaying)
        {
            state = Strings.Get("Discord_Paused");
        }
        else if (IsLive)
        {
            state = CurrentTrack.Kind switch
            {
                SourceKind.Radio => Strings.Get("Discord_ListeningToRadio"),
                SourceKind.TV => Strings.Get("Discord_WatchingTV"),
                _ => Strings.Get("Discord_Live")
            };
        }
        else
        {
            state = string.IsNullOrWhiteSpace(CurrentTrack.Subtitle) ? "Novatune" : CurrentTrack.Subtitle;
        }

        _discordRpc.UpdatePresence(
            details: details,
            state: state,
            largeImageKey: "angry-bird-angry-bird-red_1_",
            startTime: IsPlaying ? (IsLive ? DateTime.UtcNow : DateTime.UtcNow.Subtract(TimeSpan.FromSeconds(Math.Max(0, MediaPlayer.PlaybackSession.Position.TotalSeconds)))) : null
        );
    }
}
