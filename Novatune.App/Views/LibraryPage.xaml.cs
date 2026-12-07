using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using Novatune.App.Models;
using Novatune.App.Services;
using Novatune.App.ViewModels;
using System;
using System.Diagnostics;
using System.Threading.Tasks;

namespace Novatune.App.Views;

public sealed partial class LibraryPage : Page
{
    public LibraryViewModel Vm { get; }
    public PlaylistViewModel PlaylistsVm { get; }

    private readonly MediaViewModel ViewModel = App.Current.Services.GetRequiredService<MediaViewModel>();
    private readonly DialogService _dialogService = App.Current.Services.GetRequiredService<DialogService>();
    private bool _isRefreshingPlaylist;

    public LibraryPage()
    {
        InitializeComponent();
        Vm = App.Current.Services.GetRequiredService<LibraryViewModel>();
        PlaylistsVm = App.Current.Services.GetRequiredService<PlaylistViewModel>();
        _ = ShowLoadErrorAsync(PlaylistsVm.LoadAsync());
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _ = ShowLoadErrorAsync(Vm.LoadAsync());
    }

    private async Task ShowLoadErrorAsync(Task<bool> load)
    {
        if (!await load)
            await _dialogService.ShowErrorAsync(Strings.Get("Dialog_LoadLibraryFailed"));
    }

    private async void AddPlaylist_Click(object sender, RoutedEventArgs e)
    {
        var url = await _dialogService.ShowInputAsync(
            Strings.Get("Dialog_ImportPlaylistTitle"),
            "https://youtube.com/playlist?list=...",
            Strings.Get("Dialog_Import"),
            Strings.Get("Dialog_Cancel"));
        if (url is null)
            return;

        DialogService.LoadingDialog? loading = null;
        try
        {
            loading = await _dialogService.ShowLoadingAsync(Strings.Get("Dialog_ImportingPlaylist"));

            var playlist = await PlaylistsVm.ImportAsync(url);
            await loading.HideAsync();

            if (playlist is null)
            {
                await _dialogService.ShowErrorAsync(Strings.Get("Dialog_FailedToLoadPlaylist"));
                return;
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Import playlist failed: {ex.Message}");
            if (loading is not null)
                await loading.HideAsync();
            await _dialogService.ShowErrorAsync(Strings.Format("Dialog_ImportFailed", ex.Message));
        }
    }

    private async void PlaylistItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button button && button.DataContext is YoutubePlaylist playlist)
        {
            try
            {
                await ViewModel.AddYoutubePlaylistToQueueAsync(playlist);
                this.Frame.Navigate(typeof(HomePage));
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Add playlist to queue failed: {ex.Message}");
                await _dialogService.ShowErrorAsync(Strings.Format("Dialog_ImportFailed", ex.Message));
            }
        }
    }

    private async void PlayPlaylist_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuFlyoutItem item && item.Tag is YoutubePlaylist playlist)
        {
            try
            {
                await ViewModel.AddYoutubePlaylistToQueueAsync(playlist);
                this.Frame.Navigate(typeof(HomePage));
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Add playlist to queue failed: {ex.Message}");
                await _dialogService.ShowErrorAsync(Strings.Format("Dialog_ImportFailed", ex.Message));
            }
        }
    }

    private async void RemovePlaylist_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuFlyoutItem item && item.Tag is YoutubePlaylist playlist)
        {
            try
            {
                await PlaylistsVm.RemoveAsync(playlist);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Remove playlist failed: {ex.Message}");
                await _dialogService.ShowErrorAsync(Strings.Format("Dialog_RemovePlaylistFailed", ex.Message));
            }
        }
    }

    private async void RefreshPlaylist_Click(object sender, RoutedEventArgs e)
    {
        if (_isRefreshingPlaylist || sender is not MenuFlyoutItem { Tag: YoutubePlaylist playlist })
            return;

        _isRefreshingPlaylist = true;
        DialogService.LoadingDialog? loading = null;
        try
        {
            loading = await _dialogService.ShowLoadingAsync(Strings.Get("Dialog_RefreshingPlaylist"));

            var refreshedPlaylist = await PlaylistsVm.RefreshAsync(playlist);
            await loading.HideAsync();

            if (refreshedPlaylist is null)
                await _dialogService.ShowErrorAsync(Strings.Get("Dialog_FailedToRefreshPlaylist"));
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Refresh playlist failed: {ex.Message}");
            if (loading is not null)
                await loading.HideAsync();
            await _dialogService.ShowErrorAsync(Strings.Format("Dialog_RefreshFailed", ex.Message));
        }
        finally
        {
            _isRefreshingPlaylist = false;
        }
    }

    private void LibraryEntry_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button button && button.DataContext is LibraryEntry entry)
            _ = PlayLibraryEntryAsync(entry);
    }

    private void PlayEntry_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuFlyoutItem { Tag: LibraryEntry entry })
            _ = PlayLibraryEntryAsync(entry);
    }

    private async Task PlayLibraryEntryAsync(LibraryEntry entry)
    {
        try
        {
            await Vm.PlayEntryAsync(entry);
            this.Frame.Navigate(MainWindow.PageForSource(entry.Kind));
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Failed to play library entry: {ex.Message}");
            await _dialogService.ShowErrorAsync(Strings.Get("Dialog_LibraryPlayFailed"));
        }
    }

    private async void RemoveFavorite_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuFlyoutItem { Tag: LibraryEntry entry })
            await Vm.RemoveFavoriteAsync(entry);
    }

    private async void AddFavorite_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuFlyoutItem { Tag: LibraryEntry entry })
            await Vm.AddFavoriteAsync(entry);
    }

    private async void RemoveHistory_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuFlyoutItem { Tag: LibraryEntry entry })
            await Vm.RemoveFromRecentAsync(entry);
    }

    private async void ClearRecent_Click(object sender, RoutedEventArgs e)
    {
        bool confirmed = await _dialogService.ShowConfirmAsync(
            Strings.Get("Dialog_ClearRecentTitle"),
            Strings.Get("Dialog_ClearRecentConfirm"),
            Strings.Get("Dialog_ClearRecent"),
            Strings.Get("Dialog_Cancel"));
        if (!confirmed)
            return;

        await Vm.ClearRecentAsync();
    }

    public static Visibility InvertedBoolToVisibility(bool value) =>
        value ? Visibility.Collapsed : Visibility.Visible;

    /// <summary>
    /// Converts a stored thumbnail URL to an ImageSource, tolerating empty or
    /// invalid values (e.g. local files have no thumbnail URL). Returning null
    /// lets the placeholder icon behind the Image show through.
    /// </summary>
    public static ImageSource? EntryThumbnail(string? url) => MediaItem.CreateRemoteArt(url);
}