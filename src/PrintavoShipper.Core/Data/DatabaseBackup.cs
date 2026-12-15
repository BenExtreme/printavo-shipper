using Microsoft.Data.Sqlite;

namespace PrintavoShipper.Core.Data;

/// <summary>
/// Copies the database aside before a new app version upgrades its schema.
/// Uses SQLite's own online backup rather than a file copy, so the copy is
/// complete even if recent writes are still in the journal.
/// </summary>
public static class DatabaseBackup
{
    private const string FilePrefix = "printavoshipper_";
    private const int BackupsToKeep = 5;

    /// <returns>The backup's full path.</returns>
    public static string Create(string databasePath, string backupsFolder)
    {
        var backupPath = Path.Combine(backupsFolder, $"{FilePrefix}{DateTime.Now:yyyy-MM-dd_HHmmss}.db");

        // Pooling off so neither file stays locked afterwards.
        using (var source = new SqliteConnection(ConnectionString(databasePath, SqliteOpenMode.ReadOnly)))
        using (var destination = new SqliteConnection(ConnectionString(backupPath, SqliteOpenMode.ReadWriteCreate)))
        {
            source.Open();
            destination.Open();
            source.BackupDatabase(destination);
        }

        // The timestamp in the name sorts chronologically.
        foreach (var old in Directory.GetFiles(backupsFolder, FilePrefix + "*.db").OrderByDescending(f => f).Skip(BackupsToKeep))
        {
            File.Delete(old);
        }

        return backupPath;
    }

    private static string ConnectionString(string path, SqliteOpenMode mode) =>
        new SqliteConnectionStringBuilder { DataSource = path, Mode = mode, Pooling = false }.ToString();
}
