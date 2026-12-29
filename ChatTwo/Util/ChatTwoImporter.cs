using Microsoft.Data.Sqlite;

namespace ChatTwo.Util;

public static class ChatTwoImporter
{
    public static string? GetChatTwoConfigPath()
    {
        var dir = Plugin.Interface.ConfigFile.Directory?.FullName;
        return dir != null ? Path.Combine(dir, "ChatTwo.json") : null;
    }

    public static string? GetChatTwoDatabasePath()
    {
        var parent = Plugin.Interface.ConfigDirectory.Parent?.FullName;
        return parent != null ? Path.Combine(parent, "ChatTwo", "chat-sqlite.db") : null;
    }

    public static bool HasChatTwoConfig()
    {
        var path = GetChatTwoConfigPath();
        return path != null && File.Exists(path);
    }

    public static bool HasChatTwoDatabase()
    {
        var path = GetChatTwoDatabasePath();
        return path != null && File.Exists(path);
    }

    public static bool HasChatTwoData() => HasChatTwoConfig() || HasChatTwoDatabase();

    /// <summary>
    /// Copies ChatTwo.json into this plugin's ConfigFile path if present.
    /// </summary>
    public static bool TryImportConfigFile(bool overwrite = false)
    {
        try
        {
            var src = GetChatTwoConfigPath();
            if (src == null || !File.Exists(src))
                return false;

            var dest = Plugin.Interface.ConfigFile.FullName;
            if (!overwrite && File.Exists(dest))
                return false;

            var destDir = Path.GetDirectoryName(dest);
            if (!string.IsNullOrEmpty(destDir))
                Directory.CreateDirectory(destDir);

            File.Copy(src, dest, overwrite: true);
            Plugin.Log.Information($"Imported Chat 2 settings from '{src}'");
            return true;
        }
        catch (Exception ex)
        {
            Plugin.Log.Error(ex, "Failed to import Chat 2 settings");
            return false;
        }
    }

    /// <summary>
    /// Copies ChatTwo\chat-sqlite.db into destDbPath using SQLite online backup
    /// (cleanly handles WAL files without modifying or locking Chat 2's DB).
    /// </summary>
    public static bool TryImportDatabaseFile(string destDbPath, bool overwrite = false)
    {
        try
        {
            var src = GetChatTwoDatabasePath();
            if (src == null || !File.Exists(src))
                return false;

            if (!overwrite && File.Exists(destDbPath) && new FileInfo(destDbPath).Length > 0)
                return false;

            var destDir = Path.GetDirectoryName(destDbPath);
            if (!string.IsNullOrEmpty(destDir))
                Directory.CreateDirectory(destDir);

            try
            {
                var srcBuilder = new SqliteConnectionStringBuilder
                {
                    DataSource = src,
                    Mode = SqliteOpenMode.ReadOnly,
                    Pooling = false,
                    DefaultTimeout = 5,
                };
                var dstBuilder = new SqliteConnectionStringBuilder
                {
                    DataSource = destDbPath,
                    Mode = SqliteOpenMode.ReadWriteCreate,
                    Pooling = false,
                    DefaultTimeout = 5,
                };

                using var srcConn = new SqliteConnection(srcBuilder.ToString());
                using var dstConn = new SqliteConnection(dstBuilder.ToString());
                srcConn.Open();
                dstConn.Open();
                srcConn.BackupDatabase(dstConn);
            }
            catch (Exception backupEx)
            {
                Plugin.Log.Warning(backupEx, "SQLite BackupDatabase failed during Chat 2 import, falling back to file copy");
                File.Copy(src, destDbPath, overwrite: true);
                foreach (var suffix in new[] { "-wal", "-shm" })
                {
                    var sidecar = src + suffix;
                    if (File.Exists(sidecar))
                        File.Copy(sidecar, destDbPath + suffix, overwrite: true);
                }
            }

            Plugin.Log.Information($"Imported Chat 2 database from '{src}'");
            return true;
        }
        catch (Exception ex)
        {
            Plugin.Log.Error(ex, "Failed to import Chat 2 database");
            return false;
        }
    }
}
