using Novatune.App.Models;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Novatune.App.Services;

/// <summary>
/// In-memory facade over LibraryDatabase for favourites and play history.
/// Favorites are cached for fast Contains checks; history is written-through.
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
        // callers are all on the UI thread, so no ??= race is possible
        return _initializationTask = LoadCoreAsync();
    }

    private async Task LoadCoreAsync()
    {
        await _semaphore.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_isLoaded)
                return;

            try
            {
                _favorites = await Task.Run(() =>
                {
                    _database.InitializeDatabase();
                    return _database.GetFavorites();
                }).ConfigureAwait(false);
                _favoriteKeys = _favorites.Select(f => f.Key).ToHashSet(StringComparer.Ordinal);
                _isLoaded = true;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Failed to load library from DB: {ex.Message}");
                _favorites = [];
                _favoriteKeys = new HashSet<string>(StringComparer.Ordinal);
            }
        }
        finally
        {
            _semaphore.Release();
        }
    }

    #region Favorites

    public bool IsFavorite(SourceKind kind, string sourcePathOrUrl) =>
        _favoriteKeys.Contains(new LibraryEntry { Kind = kind, SourcePathOrUrl = sourcePathOrUrl }.Key);

    public async Task<bool> AddFavoriteAsync(LibraryEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);

        await _semaphore.WaitAsync().ConfigureAwait(false);
        try
        {
            bool added = await Task.Run(() => _database.AddFavorite(entry)).ConfigureAwait(false);
            if (added)
            {
                _favorites.Add(entry);
                _favoriteKeys.Add(entry.Key);
            }
            return added;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Failed to add favourite: {ex.Message}");
            return false;
        }
        finally
        {
            _semaphore.Release();
        }
    }

    public async Task<bool> RemoveFavoriteAsync(SourceKind kind, string sourcePathOrUrl)
    {
        await _semaphore.WaitAsync().ConfigureAwait(false);
        try
        {
            bool removed = await Task.Run(() => _database.RemoveFavorite(kind, sourcePathOrUrl)).ConfigureAwait(false);
            if (removed)
            {
                var key = new LibraryEntry { Kind = kind, SourcePathOrUrl = sourcePathOrUrl }.Key;
                _favorites.RemoveAll(f => f.Key == key);
                _favoriteKeys.Remove(key);
            }
            return removed;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Failed to remove favourite: {ex.Message}");
            return false;
        }
        finally
        {
            _semaphore.Release();
        }
    }

    #endregion

    #region Play history

    public void RecordHistory(LibraryEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);

        _ = Task.Run(async () =>
        {
            await _semaphore.WaitAsync().ConfigureAwait(false);
            try
            {
                _database.AddHistory(entry);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Failed to record history: {ex.Message}");
            }
            finally
            {
                _semaphore.Release();
            }
        });
    }

    public async Task<bool> RemoveHistoryAsync(SourceKind kind, string sourcePathOrUrl)
    {
        await _semaphore.WaitAsync().ConfigureAwait(false);
        try
        {
            await Task.Run(() => _database.RemoveHistory(kind, sourcePathOrUrl)).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Failed to remove history entry: {ex.Message}");
            return false;
        }
        finally
        {
            _semaphore.Release();
        }
    }

    public async Task<bool> ClearHistoryAsync()
    {
        await _semaphore.WaitAsync().ConfigureAwait(false);
        try
        {
            await Task.Run(_database.ClearHistory).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Failed to clear history: {ex.Message}");
            return false;
        }
        finally
        {
            _semaphore.Release();
        }
    }

    public async Task<List<LibraryEntry>> GetHistoryAsync(int limit = LibraryDatabase.HistoryCap)
    {
        await _semaphore.WaitAsync().ConfigureAwait(false);
        try
        {
            return await Task.Run(() => _database.GetHistory(limit)).ConfigureAwait(false);
        }
        finally
        {
            _semaphore.Release();
        }
    }

    #endregion
}
