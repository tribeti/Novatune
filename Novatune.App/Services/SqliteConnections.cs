using Microsoft.Data.Sqlite;

namespace Novatune.App.Services;

/// <summary>
/// Shared SQLite connection policy for both databases: busy-wait instead of
/// throwing SQLITE_BUSY, and FK enforcement (a per-connection setting in SQLite).
/// </summary>
internal static class SqliteConnections
{
    internal static SqliteConnection Open(string dbPath)
    {
        var db = new SqliteConnection($"Filename={dbPath}");
        db.Open();
        // writers can collide (history writes vs playlist refresh); wait instead of throwing SQLITE_BUSY
        using var cmd = new SqliteCommand("PRAGMA busy_timeout=3000; PRAGMA foreign_keys=ON;", db);
        cmd.ExecuteNonQuery();
        return db;
    }
}
