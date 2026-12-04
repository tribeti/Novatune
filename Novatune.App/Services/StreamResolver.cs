using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Windows.Media.Core;
using Windows.Media.Streaming.Adaptive;
using YoutubeExplode;
using YoutubeExplode.Videos.Streams;

namespace Novatune.App.Services;

/// <summary>
/// Turns a binder token (YouTube watch URL or direct stream URL) into something the
/// media pipeline can play: best audio stream for YouTube, adaptive source for HLS.
/// Pure resolution — no UI state; the caller owns the MediaBinder and its deferral.
/// </summary>
public sealed class StreamResolver
{
    private static readonly Windows.Web.Http.HttpClient _winHttpClient = CreateHttpClient();

    private static Windows.Web.Http.HttpClient CreateHttpClient()
    {
        var client = new Windows.Web.Http.HttpClient();
        client.DefaultRequestHeaders.TryAppendWithoutValidation("User-Agent", "Novatune/1.0");
        return client;
    }

    private readonly YoutubeClient _youtube = new();

    /// <summary>Highest-bitrate audio stream URL for a YouTube video, or null.</summary>
    public async Task<string?> GetBestAudioUrlAsync(string videoUrl, CancellationToken cancellationToken = default)
    {
        var manifest = await _youtube.Videos.Streams.GetManifestAsync(videoUrl, cancellationToken).ConfigureAwait(false);
        return manifest.GetAudioStreams().GetWithHighestBitrate()?.Url;
    }

    /// <summary>Resolves one binder token onto the args. Never throws.</summary>
    public async Task BindAsync(string url, MediaBindingEventArgs args)
    {
        try
        {
            var host = new Uri(url).Host.ToLowerInvariant();
            bool isYoutube = host.Contains("youtube.com") || host.Contains("youtu.be");
            bool isHls = url.Contains(".m3u8", StringComparison.OrdinalIgnoreCase);

            if (isYoutube)
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                var audioUrl = await GetBestAudioUrlAsync(url, cts.Token).ConfigureAwait(false);

                if (audioUrl is not null)
                    args.SetUri(new Uri(audioUrl));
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
    }

    private void Ams_DownloadFailed(AdaptiveMediaSource sender, AdaptiveMediaSourceDownloadFailedEventArgs args) =>
        Debug.WriteLine($"[AMS] download failed: {args.ResourceType} {args.ResourceUri} HResult=0x{args.ExtendedError?.HResult:X8} bytes={args.Statistics?.ContentBytesReceivedCount}");

    private void Ams_DiagnosticAvailable(AdaptiveMediaSourceDiagnostics sender, AdaptiveMediaSourceDiagnosticAvailableEventArgs args) =>
        Debug.WriteLine($"[AMS] diagnostic: {args.DiagnosticType} {args.ResourceUri} HResult=0x{args.ExtendedError?.HResult:X8}");
}
