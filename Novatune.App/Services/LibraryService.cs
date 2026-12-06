using Novatune.App.Models;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Novatune.App.Services;

/// <summary>
/// In-memory facade over LibraryDatabase for favourites and play history.
/// Favorites are cached for fast Contains checks; history is written-through.
/// The gate + Task.Run + failure policy lives in DbExecution.
/// </summary>
public class LibraryService
{
    private readonly SemaphoreSlim _semaphore = new(1, 1);
    private readonly LibraryDatabase _database;
    private List<LibraryEntry> _favorites = [];
    private HashSet<string> _favoriteKeys = new(StringComparer.Ordinal);
    private bool _isLoaded;
    private Task _initializationTask = Task.CompletedTask;

    public LibraryService(LibraryDatabase database) => _database = database;

    public IReadOnlyList<LibraryEntry> Favorites => _favorites;

    /// <summary>
    /// Completes when the favorite set is loaded. Await this before trusting
    /// IsFavorite — it returns false for everything while loading.
    /// </summary>
    public Task InitializationTask => _initializationTask;

    public Task InitializeAsync()
    {
        if (_isLoaded)
            return Task.CompletedTask;
        return _initializationTask = LoadCoreAsync();
    }

    private Task<List<LibraryEntry>> LoadCoreAsync() =>
        DbExecution.TryRunAsync(
            _semaphore, "load library from DB",
            () =>
            {
                if (_isLoaded)
                    return _favorites;

                _database.InitializeDatabase();
                var favorites = _database.GetFavorites();
                _favoriteKeys = favorites.Select(f => f.Key).ToHashSet(StringComparer.Ordinal);
                _isLoaded = true;
                return favorites;
            },
            favorites => _favorites = favorites,
            fallback: []);

    #region Favorites

    public bool IsFavorite(SourceKind kind, string sourcePathOrUrl) =>
        _favoriteKeys.Contains(new LibraryEntry { Kind = kind, SourcePathOrUrl = sourcePathOrUrl }.Key);

    public Task<bool> AddFavoriteAsync(LibraryEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);

        return DbExecution.TryRunAsync(
            _semaphore, "add favourite",
            () => _database.AddFavorite(entry),
            added =>
            {
                if (added)
                {
                    _favorites.Add(entry);
                    _favoriteKeys.Add(entry.Key);
                }
            },
            fallback: false);
    }

    public Task<bool> RemoveFavoriteAsync(SourceKind kind, string sourcePathOrUrl) =>
        DbExecution.TryRunAsync(
            _semaphore, "remove favourite",
            () => _database.RemoveFavorite(kind, sourcePathOrUrl),
            removed =>
            {
                if (removed)
                {
                    var key = new LibraryEntry { Kind = kind, SourcePathOrUrl = sourcePathOrUrl }.Key;
                    _favorites.RemoveAll(f => f.Key == key);
                    _favoriteKeys.Remove(key);
                }
            },
            fallback: false);
    #endregion

    #region Play history

    public void RecordHistory(LibraryEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);

        DbExecution.FireAndForget(_semaphore, "record history", () => _database.AddHistory(entry));
    }

    public Task<bool> RemoveHistoryAsync(SourceKind kind, string sourcePathOrUrl) =>
        DbExecution.TryRunAsync(
            _semaphore, "remove history entry",
            () =>
            {
                _database.RemoveHistory(kind, sourcePathOrUrl);
                return true;
            },
            onSuccess: null,
            fallback: false);

    public Task<bool> ClearHistoryAsync() =>
        DbExecution.TryRunAsync(
            _semaphore, "clear history",
            () =>
            {
                _database.ClearHistory();
                return true;
            },
            onSuccess: null,
            fallback: false);

    public Task<List<LibraryEntry>> GetHistoryAsync(int limit = LibraryDatabase.HistoryCap) =>
        DbExecution.RunAsync(
            _semaphore, "read play history",
            () => _database.GetHistory(limit),
            onSuccess: null);

    #endregion
}
