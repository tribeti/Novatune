using Microsoft.Data.Sqlite;
using Novatune.App.Models;
using System;
using System.Collections.Generic;

namespace Novatune.App.Services;

/// <summary>
/// Data-access layer for the media library (favourites + play history)
/// stored in the same SQLite file as playlists: %LocalAppData%\Novatune\novatune.db
///
/// Schema:
///   Favorites   — one row per favourited media (unique by Kind + SourcePathOrUrl)
///   PlayHistory — most recent plays, capped at HistoryCap rows
/// </summary>
public class LibraryDatabase
{
    /// <summary>Maximum number of play-history rows kept.</summary>
    public const int HistoryCap = 50;

    private readonly string _dbPath;

    /// <summary>Path injected by the composition root; tests can pass a temp file.</summary>
    public LibraryDatabase(string dbPath) => _dbPath = dbPath;

    private SqliteConnection CreateConnection() => SqliteConnections.Open(_dbPath);

    /// <summary>
    /// Creates the library tables if they don't already exist.
    /// Idempotent; safe to call on every app start alongside PlaylistDatabase.InitializeDatabase.
    /// </summary>
    public void InitializeDatabase()
    {
        using var db = CreateConnection();

        const string createFavorites =
            """
            CREATE TABLE IF NOT EXISTS Favorites (
                Id             INTEGER PRIMARY KEY AUTOINCREMENT,
                Kind           INTEGER NOT NULL,
                Title          TEXT    NOT NULL,
                Subtitle       TEXT    NOT NULL,
                SourcePathOrUrl TEXT   NOT NULL,
                ThumbnailUrl   TEXT    NOT NULL,
                SavedAt        TEXT    NOT NULL,
                UNIQUE (Kind, SourcePathOrUrl)
            );
            """;

        const string createHistory =
            """
            CREATE TABLE IF NOT EXISTS PlayHistory (
                Id             INTEGER PRIMARY KEY AUTOINCREMENT,
                Kind           INTEGER NOT NULL,
                Title          TEXT    NOT NULL,
                Subtitle       TEXT    NOT NULL,
                SourcePathOrUrl TEXT   NOT NULL,
                ThumbnailUrl   TEXT    NOT NULL,
                PlayedAt       TEXT    NOT NULL
            );
            """;

        using (var cmd = new SqliteCommand(createFavorites, db))
            cmd.ExecuteNonQuery();

        using (var cmd = new SqliteCommand(createHistory, db))
            cmd.ExecuteNonQuery();

        using var dedupeCmd = new SqliteCommand(
            """
            DELETE FROM PlayHistory WHERE Id NOT IN (
                SELECT MAX(Id) FROM PlayHistory GROUP BY Kind, SourcePathOrUrl
            );
            """, db);
        dedupeCmd.ExecuteNonQuery();
    }

    #region Favorites

    public List<LibraryEntry> GetFavorites()
    {
        var result = new List<LibraryEntry>();

        using var db = CreateConnection();

        using var cmd = new SqliteCommand(
            """
            SELECT Kind, Title, Subtitle, SourcePathOrUrl, ThumbnailUrl, SavedAt
            FROM Favorites
            ORDER BY rowid;
            """, db);

        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            result.Add(ReadEntry(reader));

        return result;
    }

    public bool AddFavorite(LibraryEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);

        using var db = CreateConnection();
        using var transaction = db.BeginTransaction();

        using var cmd = new SqliteCommand(
            """
            INSERT INTO Favorites (Kind, Title, Subtitle, SourcePathOrUrl, ThumbnailUrl, SavedAt)
            VALUES (@Kind, @Title, @Subtitle, @SourcePathOrUrl, @ThumbnailUrl, @SavedAt)
            ON CONFLICT(Kind, SourcePathOrUrl) DO NOTHING;
            """, db, transaction);

        BindEntry(cmd, entry);
        bool added = cmd.ExecuteNonQuery() > 0;
        transaction.Commit();
        return added;
    }

    public bool RemoveFavorite(SourceKind kind, string sourcePathOrUrl)
    {
        using var db = CreateConnection();
        using var transaction = db.BeginTransaction();

        using var cmd = new SqliteCommand("DELETE FROM Favorites WHERE Kind = @Kind AND SourcePathOrUrl = @SourcePathOrUrl;", db, transaction);

        cmd.Parameters.AddWithValue("@Kind", (int) kind);
        cmd.Parameters.AddWithValue("@SourcePathOrUrl", sourcePathOrUrl ?? string.Empty);
        bool removed = cmd.ExecuteNonQuery() > 0;
        transaction.Commit();
        return removed;
    }

    #endregion

    #region Play history

    /// <summary>
    /// Records a play. Keeps at most one row per media: a replay removes the old
    /// row and re-inserts at the top with a fresh PlayedAt, then trims to HistoryCap.
    /// Mirrored in-memory by LibraryViewModel.AddToRecent — keep the two rules in sync.
    /// </summary>
    public void AddHistory(LibraryEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);

        using var db = CreateConnection();
        // replay must not lose the row between delete and insert
        using var transaction = db.BeginTransaction();

        using (var cmd = new SqliteCommand(
            """
            DELETE FROM PlayHistory WHERE Kind = @Kind AND SourcePathOrUrl = @SourcePathOrUrl;
            INSERT INTO PlayHistory (Kind, Title, Subtitle, SourcePathOrUrl, ThumbnailUrl, PlayedAt)
            VALUES (@Kind, @Title, @Subtitle, @SourcePathOrUrl, @ThumbnailUrl, @PlayedAt);
            """, db, transaction))
        {
            BindEntry(cmd, entry, timestampName: "@PlayedAt");
            cmd.ExecuteNonQuery();
        }

        using (var trimCmd = new SqliteCommand(
            """
            DELETE FROM PlayHistory WHERE Id NOT IN (
                SELECT Id FROM PlayHistory ORDER BY PlayedAt DESC, Id DESC LIMIT @Cap
            );
            """, db, transaction))
        {
            trimCmd.Parameters.AddWithValue("@Cap", HistoryCap);
            trimCmd.ExecuteNonQuery();
        }

        transaction.Commit();
    }

    /// <summary>Deletes the play-history rows for one media.</summary>
    public void RemoveHistory(SourceKind kind, string sourcePathOrUrl)
    {
        using var db = CreateConnection();
        using var transaction = db.BeginTransaction();

        using var cmd = new SqliteCommand(
            "DELETE FROM PlayHistory WHERE Kind = @Kind AND SourcePathOrUrl = @SourcePathOrUrl;", db, transaction);
        cmd.Parameters.AddWithValue("@Kind", (int) kind);
        cmd.Parameters.AddWithValue("@SourcePathOrUrl", sourcePathOrUrl);
        cmd.ExecuteNonQuery();
        transaction.Commit();
    }

    /// <summary>Deletes every play-history row.</summary>
    public void ClearHistory()
    {
        using var db = CreateConnection();
        using var transaction = db.BeginTransaction();

        using var cmd = new SqliteCommand("DELETE FROM PlayHistory;", db, transaction);
        cmd.ExecuteNonQuery();
        transaction.Commit();
    }

    public List<LibraryEntry> GetHistory(int limit = HistoryCap)
    {
        var result = new List<LibraryEntry>();

        using var db = CreateConnection();

        using var cmd = new SqliteCommand(
            """
            SELECT Kind, Title, Subtitle, SourcePathOrUrl, ThumbnailUrl, PlayedAt
            FROM PlayHistory
            ORDER BY PlayedAt DESC, Id DESC
            LIMIT @Limit;
            """, db);

        cmd.Parameters.AddWithValue("@Limit", limit);

        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            result.Add(ReadEntry(reader));

        return result;
    }

    #endregion

    #region Helpers

    private static LibraryEntry ReadEntry(SqliteDataReader reader)
    {
        return new LibraryEntry
        {
            Kind = (SourceKind) reader.GetInt32(0),
            Title = reader.GetString(1),
            Subtitle = reader.GetString(2),
            SourcePathOrUrl = reader.GetString(3),
            ThumbnailUrl = reader.GetString(4),
            SavedAt = DateTime.TryParse(reader.GetString(5), out var ts) ? ts : DateTime.UtcNow,
        };
    }

    private static void BindEntry(SqliteCommand cmd, LibraryEntry entry, string timestampName = "@SavedAt")
    {
        cmd.Parameters.AddWithValue("@Kind", (int) entry.Kind);
        cmd.Parameters.AddWithValue("@Title", entry.Title);
        cmd.Parameters.AddWithValue("@Subtitle", entry.Subtitle);
        cmd.Parameters.AddWithValue("@SourcePathOrUrl", entry.SourcePathOrUrl);
        cmd.Parameters.AddWithValue("@ThumbnailUrl", entry.ThumbnailUrl);
        cmd.Parameters.AddWithValue(timestampName, entry.SavedAt.ToString("O"));
    }

    #endregion
}
