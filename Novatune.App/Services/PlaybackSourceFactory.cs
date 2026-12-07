using Microsoft.UI.Xaml.Media.Imaging;
using Novatune.App.Models;
using System;
using System.Diagnostics;
using System.Threading.Tasks;
using Windows.Foundation;
using Windows.Media;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Storage;
using Windows.Storage.FileProperties;

namespace Novatune.App.Services;

/// <summary>
/// The one module that assembles playable items: MediaSource → Kind tag →
/// MediaPlaybackItem → display properties. Every item is tagged here and the
/// tag is read back here, so a source can never be built untagged.
/// </summary>
internal static class PlaybackSourceFactory
{
    /// <summary>Reads the Kind tag stamped at construction; untagged items read as Local.</summary>
    public static SourceKind GetKind(MediaPlaybackItem item) =>
        Enum.TryParse<SourceKind>(item.Source.CustomProperties["Kind"] as string, out var kind) ? kind : SourceKind.Local;

    /// <summary>
    /// Local media picked from disk: metadata comes from the file (title falls back
    /// to the file name); the 100px art thumbnail is decoded here as well.
    /// </summary>
    public static async Task<(MediaPlaybackItem Item, string Title, string Artist, BitmapImage? Art)> FromStorageFileAsync(StorageFile file)
    {
        var playbackItem = TaggedItem(MediaSource.CreateFromStorageFile(file), SourceKind.Local);

        var musicProps = await file.Properties.GetMusicPropertiesAsync();

        var props = playbackItem.GetDisplayProperties();
        props.Type = MediaPlaybackType.Music;
        string title = string.IsNullOrWhiteSpace(musicProps.Title) ? file.DisplayName : musicProps.Title;
        props.MusicProperties.Title = title;
        props.MusicProperties.Artist = musicProps.Artist;
        playbackItem.ApplyDisplayProperties(props);

        return (playbackItem, title, musicProps.Artist, await GetArtAsync(file));
    }

    /// <summary>
    /// Local media replayed from a persisted library entry: title/artist come from
    /// the entry. Art failure is tolerated so the track still plays.
    /// </summary>
    public static async Task<(MediaPlaybackItem Item, BitmapImage? Art)> FromLibraryFileAsync(StorageFile file, string title, string artist)
    {
        var playbackItem = TaggedItem(MediaSource.CreateFromStorageFile(file), SourceKind.Local);

        var props = playbackItem.GetDisplayProperties();
        props.Type = MediaPlaybackType.Music;
        props.MusicProperties.Title = title;
        props.MusicProperties.Artist = artist;
        playbackItem.ApplyDisplayProperties(props);

        BitmapImage? art = null;
        try
        {
            art = await GetArtAsync(file);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Thumbnail for '{title}' unavailable: {ex.Message}");
        }
        return (playbackItem, art);
    }

    /// <summary>Item that is playable right away from an already-resolved url.</summary>
    public static MediaPlaybackItem FromUrl(string url, string title, string subtitle, SourceKind kind)
    {
        var playbackItem = TaggedItem(MediaSource.CreateFromUri(new Uri(url)), kind);

        var props = playbackItem.GetDisplayProperties();
        props.Type = MediaPlaybackType.Video;
        props.VideoProperties.Title = title;
        props.VideoProperties.Subtitle = subtitle;
        playbackItem.ApplyDisplayProperties(props);
        return playbackItem;
    }

    /// <summary>
    /// Deferred-resolution item: the url is bound later through the caller's handler,
    /// so the factory stays free of UI state (matching StreamResolver's convention).
    /// </summary>
    public static MediaPlaybackItem FromBinder(string url, string title, string subtitle, SourceKind kind, bool asMusic, TypedEventHandler<MediaBinder, MediaBindingEventArgs> onBind)
    {
        var binder = new MediaBinder { Token = url ?? string.Empty };
        binder.Binding += onBind;

        var playbackItem = TaggedItem(MediaSource.CreateFromMediaBinder(binder), kind);

        var props = playbackItem.GetDisplayProperties();
        props.Type = asMusic ? MediaPlaybackType.Music : MediaPlaybackType.Video;
        if (asMusic)
        {
            props.MusicProperties.Title = title;
            props.MusicProperties.Artist = subtitle;
        }
        else
        {
            props.VideoProperties.Title = title;
            props.VideoProperties.Subtitle = subtitle;
        }
        playbackItem.ApplyDisplayProperties(props);
        return playbackItem;
    }

    // the single place a Kind tag is written
    private static MediaPlaybackItem TaggedItem(MediaSource source, SourceKind kind)
    {
        source.CustomProperties["Kind"] = kind.ToString();
        return new MediaPlaybackItem(source);
    }

    private static async Task<BitmapImage?> GetArtAsync(StorageFile file)
    {
        using var thumbnail = await file.GetThumbnailAsync(ThumbnailMode.MusicView, 100);
        if (thumbnail is null)
            return null;

        var bitmap = new BitmapImage
        {
            DecodePixelWidth = 100,
            DecodePixelType = DecodePixelType.Physical
        };
        await bitmap.SetSourceAsync(thumbnail);
        return bitmap;
    }
}
