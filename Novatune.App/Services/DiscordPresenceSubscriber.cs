using Novatune.App.Models;
using Novatune.App.ViewModels;
using System;

namespace Novatune.App.Services;

/// <summary>
/// Listens to MediaViewModel.PlaybackChanged and composes Discord presence,
/// keeping presence formatting out of the view-model.
/// </summary>
internal sealed class DiscordPresenceSubscriber
{
    private readonly DiscordRpcService _discordRpc;
    private readonly SettingsService _settingsService;

    public DiscordPresenceSubscriber(MediaViewModel viewModel, DiscordRpcService discordRpc, SettingsService settingsService)
    {
        _discordRpc = discordRpc;
        _settingsService = settingsService;
        viewModel.PlaybackChanged += UpdatePresence;
    }

    public void ClearPresence() => _discordRpc.ClearPresence();

    private void UpdatePresence(MediaItem? track, bool isPlaying, bool isLive, double positionSeconds)
    {
        if (!_settingsService.Settings.EnableDiscordRpc)
        {
            _discordRpc.ClearPresence();
            return;
        }

        if (track is null)
        {
            _discordRpc.ClearPresence();
            return;
        }

        string details = track.Title;
        string state;

        if (!isPlaying)
        {
            state = Strings.Get("Discord_Paused");
        }
        else if (isLive)
        {
            state = track.Kind switch
            {
                SourceKind.Radio => Strings.Get("Discord_ListeningToRadio"),
                SourceKind.TV => Strings.Get("Discord_WatchingTV"),
                _ => Strings.Get("Discord_Live")
            };
        }
        else
        {
            state = string.IsNullOrWhiteSpace(track.Subtitle) ? "Novatune" : track.Subtitle;
        }

        _discordRpc.UpdatePresence(
            details: details,
            state: state,
            largeImageKey: "angry-bird-angry-bird-red_1_",
            startTime: isPlaying ? (isLive ? DateTime.UtcNow : DateTime.UtcNow.Subtract(TimeSpan.FromSeconds(Math.Max(0, positionSeconds)))) : null
        );
    }
}
