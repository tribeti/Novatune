using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Novatune.App.Models;
using System;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Linq;
using Windows.Devices.Enumeration;
using Windows.Media.Playback;

namespace Novatune.App.Services;

/// <summary>
/// The playback engine. Owns MediaPlayer, the
/// playback list and the position timer, and performs all queue surgery.
/// Raises events for the UI; knows nothing about view state.
/// </summary>
internal class PlaybackController
{
    public MediaPlayer Player { get; } = new();

    private readonly MediaPlaybackList _list = new();
    private readonly DispatcherQueue _dispatcherQueue = DispatcherQueue.GetForCurrentThread();
    private readonly DispatcherTimer _positionTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private readonly ObservableCollection<MediaItem> _playlist;
    private bool _windowVisible = true;

    public bool IsPlaying { get; private set; }

    /// <summary>Playback started/stopped. Carries the engine position in seconds.</summary>
    public event Action<bool, double>? StateChanged;

    /// <summary>Current item changed; null when the queue emptied. Carries the engine position in seconds.</summary>
    public event Action<MediaPlaybackItem?, double>? CurrentChanged;

    /// <summary>Timer heartbeat: position and duration in seconds (0/0 when the queue is empty).</summary>
    public event Action<double, double>? PositionTicked;

    /// <summary>An item failed to play; the UI owns reporting it.</summary>
    public event Action<MediaPlaybackItem, MediaPlaybackItemError>? ItemFailed;

    public PlaybackController(ObservableCollection<MediaItem> playlist)
    {
        _playlist = playlist;

        _positionTimer.Tick += (_, _) =>
        {
            var session = Player.PlaybackSession;
            var hasItems = _list.Items.Count > 0;
            PositionTicked?.Invoke(
                hasItems ? session.Position.TotalSeconds : 0,
                hasItems ? session.NaturalDuration.TotalSeconds : 0);
        };

        _list.MaxPlayedItemsToKeepOpen = 3;
        _list.CurrentItemChanged += (_, args) =>
            _dispatcherQueue.TryEnqueue(() =>
                CurrentChanged?.Invoke(args.NewItem, Player.PlaybackSession.Position.TotalSeconds));
        _list.ItemFailed += (_, args) =>
            _dispatcherQueue.TryEnqueue(() => ItemFailed?.Invoke(args.Item, args.Error));
        Player.Source = _list;
        Player.MediaFailed += (_, e) =>
        {
            _dispatcherQueue.TryEnqueue(() =>
            {
                Debug.WriteLine($"MediaPlayer failed: {e.Error}, HResult: 0x{e.ExtendedErrorCode?.HResult:X8}, Message: {e.ErrorMessage}");
            });
        };
        Player.PlaybackSession.PlaybackStateChanged += (s, _) =>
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

                StateChanged?.Invoke(playing, Player.PlaybackSession.Position.TotalSeconds);
            });
        };
    }

    public void SetWindowVisible(bool visible)
    {
        _windowVisible = visible;
        if (visible && IsPlaying)
            _positionTimer.Start();
    }

    public void PlayPause()
    {
        if (IsPlaying)
            Player.Pause();
        else
            Player.Play();
    }

    public void Seek(TimeSpan position) => Player.PlaybackSession.Position = position;

    public void Previous()
    {
        var items = _list.Items;
        var currentIndex = items.IndexOf(_list.CurrentItem);
        if (currentIndex < 0 || (currentIndex == 0 && !_list.AutoRepeatEnabled && !_list.ShuffleEnabled))
            return;

        _list.MovePrevious();
    }

    public void Next()
    {
        var items = _list.Items;
        var currentIndex = items.IndexOf(_list.CurrentItem);
        if (currentIndex < 0 || (currentIndex == items.Count - 1 && !_list.AutoRepeatEnabled && !_list.ShuffleEnabled))
            return;

        _list.MoveNext();
    }

    public void SetShuffle(bool enabled) => _list.ShuffleEnabled = enabled;

    public void SetRepeat(bool enabled) => _list.AutoRepeatEnabled = enabled;

    public void SetVolume(double normalized) => Player.Volume = Math.Clamp(normalized, 0.0, 1.0);

    public void SetAudioDevice(DeviceInformation? device) => Player.AudioDevice = device;

    public void SetPlaybackRate(double rate) => Player.PlaybackSession.PlaybackRate = rate;

    public void PlayTrack(MediaItem track)
    {
        if (track?.PlaybackItem is null)
            return;

        if (_list.CurrentItem == track.PlaybackItem)
        {
            if (Player.PlaybackSession.PlaybackState != MediaPlaybackState.Playing)
                Player.Play();
            return;
        }

        var index = _list.Items.IndexOf(track.PlaybackItem);

        if (index >= 0)
        {
            _list.MoveTo((uint) index);
            Player.Play();
        }
    }

    public void AddToQueue(MediaItem track, bool playNow)
    {
        _playlist.Add(track);
        _list.Items.Add(track.PlaybackItem);

        if (playNow)
        {
            _list.MoveTo((uint) (_list.Items.Count - 1));
            Player.Play();
        }
    }

    public void PlayIfIdle()
    {
        if (Player.PlaybackSession.PlaybackState == MediaPlaybackState.None)
            Player.Play();
    }

    public void RemoveMedia(MediaItem? item)
    {
        if (item is null)
            return;

        var index = _playlist.IndexOf(item);
        if (index < 0)
            return;

        bool wasCurrent = _list.CurrentItem == item.PlaybackItem;
        bool wasPlaying = IsPlaying;

        if (wasCurrent && _playlist.Count > 1)
        {
            if (index == _playlist.Count - 1)
                _list.MovePrevious();
            else
                _list.MoveNext();
        }

        _playlist.RemoveAt(index);
        _list.Items.RemoveAt(index);

        if (item.PlaybackItem?.Source is IDisposable disposableSource)
        {
            disposableSource.Dispose();
        }

        if (_playlist.Count == 0)
        {
            Player.Pause();
            Player.Source = null;
            Player.Source = _list;
        }

        else if (wasCurrent)
        {
            Player.Pause();
            Player.Source = null;
            Player.Source = _list;

            if (wasPlaying)
            {
                Player.Play();
            }
        }
    }

    public void ClearQueue(Func<MediaItem, bool> where)
    {
        var doomed = _playlist.Where(where).ToList();
        if (doomed.Count == 0)
            return;

        var currentPlaybackItem = _list.CurrentItem;
        bool wasPlaying = IsPlaying;
        bool currentRemoved = doomed.Any(d => d.PlaybackItem == currentPlaybackItem);
        var survivors = _playlist.Except(doomed).ToList();

        if (currentRemoved)
        {
            var currentIndex = _playlist.IndexOf(doomed.First(d => d.PlaybackItem == currentPlaybackItem));
            var nextTrack = _playlist.Skip(currentIndex + 1)
                .Concat(_playlist.Take(currentIndex).Reverse())
                .FirstOrDefault(track => survivors.Contains(track));

            Player.Pause();
            Player.Source = null;

            foreach (var item in doomed)
            {
                if (item.PlaybackItem?.Source is IDisposable disposableSource)
                    disposableSource.Dispose();
            }

            _list.Items.Clear();
            _playlist.Clear();

            foreach (var track in survivors)
            {
                _playlist.Add(track);
                _list.Items.Add(track.PlaybackItem);
            }

            Player.Source = _list;

            if (survivors.Count > 0)
            {
                _list.MoveTo((uint) survivors.IndexOf(nextTrack!));
                if (wasPlaying)
                    Player.Play();
            }
        }
        else
        {
            foreach (var item in doomed)
            {
                int index = _playlist.IndexOf(item);
                if (index < 0)
                    continue;
                _playlist.RemoveAt(index);
                _list.Items.RemoveAt(index);
                if (item.PlaybackItem?.Source is IDisposable disposableSource)
                    disposableSource.Dispose();
            }
        }
    }

    public void ReleaseForTray()
    {
        _positionTimer.Stop();
        _list.MaxPlayedItemsToKeepOpen = 1;
    }

    public void RestoreFromTray()
    {
        if (IsPlaying)
            _positionTimer.Start();

        _list.MaxPlayedItemsToKeepOpen = 3;
    }
}
