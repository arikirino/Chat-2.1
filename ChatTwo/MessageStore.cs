using System.Buffers;
using System.Collections;
using System.Data.Common;
using ChatTwo.Code;
using ChatTwo.Resources;
using ChatTwo.Ui;
using ChatTwo.Util;
using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Interface.ImGuiNotification;
using MessagePack;
using MessagePack.Formatters;
using MessagePack.Resolvers;
using Microsoft.Data.Sqlite;

using DalamudUtil = Dalamud.Utility.Util;
using Encoding = System.Text.Encoding;

namespace ChatTwo;

public static class DbExtensions
{
    public static void Execute(this DbConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }
}

public enum PayloadMessagePackType : byte
{
    Achievement,
    PartyFinder,
    Uri,
    Emote,
    Other = 255,
}

public class PayloadMessagePackFormatter : IMessagePackFormatter<Payload?>
{
    public void Serialize(ref MessagePackWriter writer, Payload? value, MessagePackSerializerOptions options)
    {
        if (value == null)
        {
            writer.WriteNil();
            return;
        }

        writer.WriteArrayHeader(2);
        switch (value)
        {
            case AchievementPayload achievementPayload:
                writer.WriteUInt8((byte)PayloadMessagePackType.Achievement);
                writer.WriteUInt32(achievementPayload.Id);
                break;
            case PartyFinderPayload partyFinderPayload:
                writer.WriteUInt8((byte)PayloadMessagePackType.PartyFinder);
                writer.WriteUInt32(partyFinderPayload.Id);
                break;
            case UriPayload uriPayload:
                writer.WriteUInt8((byte)PayloadMessagePackType.Uri);
                writer.Write(uriPayload.Uri.ToString());
                break;
            case EmotePayload emotePayload:
                writer.WriteUInt8((byte)PayloadMessagePackType.Emote);
                writer.Write(emotePayload.Code);
                break;
            default:
                writer.WriteUInt8((byte)PayloadMessagePackType.Other);
                writer.Write(value.Encode());
                break;
        }
    }

    public Payload? Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
    {
        if (reader.TryReadNil())
            return null;

        if (reader.ReadArrayHeader() != 2)
            throw new InvalidOperationException("Invalid array count for Payload object");

        var type = (PayloadMessagePackType)reader.ReadByte();
        switch (type)
        {
            case PayloadMessagePackType.Achievement:
                return new AchievementPayload(reader.ReadUInt32());
            case PayloadMessagePackType.PartyFinder:
                return new PartyFinderPayload(reader.ReadUInt32());
            case PayloadMessagePackType.Uri:
                return new UriPayload(new Uri(reader.ReadString() ?? ""));
            case PayloadMessagePackType.Emote:
                return EmotePayload.ResolveEmote(reader.ReadString() ?? "");
            case PayloadMessagePackType.Other:
            default:
                var bytes = reader.ReadBytes() ?? new ReadOnlySequence<byte>();
                var binReader = new BinaryReader(new MemoryStream(bytes.ToArray()));
                return Payload.Decode(binReader);
        }
    }
}

public class SeStringMessagePackFormatter : IMessagePackFormatter<SeString?>
{
    public void Serialize(ref MessagePackWriter writer, SeString? value, MessagePackSerializerOptions options)
    {
        options.Resolver.GetFormatter<List<Payload>>()!.Serialize(ref writer, value?.Payloads ?? [], options);
    }

    public SeString Deserialize(ref MessagePackReader reader, MessagePackSerializerOptions options)
    {
        return new SeString(options.Resolver.GetFormatter<List<Payload>>()!.Deserialize(ref reader, options));
    }
}

public class MessageStore : IDisposable
{
    private const int MessageQueryLimit = 10_000;

    private Plugin Plugin;
    private string DbPath { get; }

    private readonly object WriteLock = new();
    private SqliteConnection Connection { get; set; }
    private SqliteCommand? _upsertCmd;
    private SqliteParameter _pId = null!;
    private SqliteParameter _pReceiver = null!;
    private SqliteParameter _pContentId = null!;
    private SqliteParameter _pDate = null!;
    private SqliteParameter _pChatType = null!;
    private SqliteParameter _pSourceKind = null!;
    private SqliteParameter _pTargetKind = null!;
    private SqliteParameter _pSender = null!;
    private SqliteParameter _pContent = null!;
    private SqliteParameter _pSenderSource = null!;
    private SqliteParameter _pContentSource = null!;
    private SqliteParameter _pExtraChatChannel = null!;

    public static readonly MessagePackSerializerOptions MsgPackOptions = MessagePackSerializerOptions.Standard
        .WithResolver(CompositeResolver.Create([new PayloadMessagePackFormatter(), new SeStringMessagePackFormatter()], [StandardResolver.Instance]));

    public MessageStore(Plugin plugin, string dbPath)
    {
        Plugin = plugin;
        DbPath = dbPath;
        Connection = Connect();
        Migrate();
    }

    public void Dispose()
    {
        lock (WriteLock)
        {
            _upsertCmd?.Dispose();
            _upsertCmd = null;
            Connection.Close();
            Connection.Dispose();
        }
        // Closing the connection doesn't immediately release the file.
        GC.Collect();
        GC.WaitForPendingFinalizers();
    }

    private SqliteConnection Connect()
    {
        var uriBuilder = new SqliteConnectionStringBuilder
        {
            DataSource = DbPath,
            DefaultTimeout = 5,
            Pooling = false,
            Mode = SqliteOpenMode.ReadWriteCreate,
        };

        var conn = new SqliteConnection(uriBuilder.ToString());
        conn.Open();
        conn.Execute(@"PRAGMA journal_mode=WAL;");
        conn.Execute(@"PRAGMA synchronous=NORMAL;");
        conn.Execute(@"PRAGMA temp_store=MEMORY;");
        conn.Execute(@"PRAGMA mmap_size=67108864;");
        conn.Execute(DalamudUtil.IsWine() ? @"PRAGMA cache_size = 32768;" : @"PRAGMA cache_size = -16384;");
        return conn;
    }

    private SqliteConnection OpenReadConnection()
    {
        var uriBuilder = new SqliteConnectionStringBuilder
        {
            DataSource = DbPath,
            DefaultTimeout = 5,
            Pooling = false,
            Mode = SqliteOpenMode.ReadOnly,
        };

        var conn = new SqliteConnection(uriBuilder.ToString());
        conn.Open();
        conn.Execute(@"PRAGMA temp_store=MEMORY;");
        conn.Execute(@"PRAGMA cache_size=-8192;");
        conn.Execute(@"PRAGMA mmap_size=67108864;");
        conn.Execute(@"PRAGMA query_only=ON;");
        return conn;
    }

    private void Migrate()
    {
        // Get current user_version.
        using var cmd = Connection.CreateCommand();
        cmd.CommandText = "PRAGMA user_version;";
        var userVersion = Convert.ToInt32(cmd.ExecuteScalar());

        var migrationsToDo = new List<Action>();
        switch (userVersion)
        {
            case <= 0:
                migrationsToDo.Add(Migrate0);

                // Migration support was only added in version 1. Migrate 0 is
                // idempotent.
                migrationsToDo.Add(Migrate1);
                migrationsToDo.Add(Migrate2);
                migrationsToDo.Add(Migrate3);
                migrationsToDo.Add(Migrate4);
                break;
            case 1:
                migrationsToDo.Add(Migrate2);
                migrationsToDo.Add(Migrate3);
                migrationsToDo.Add(Migrate4);
                break;
            case 2:
                migrationsToDo.Add(Migrate3);
                migrationsToDo.Add(Migrate4);
                break;
            case 3:
                migrationsToDo.Add(Migrate4);
                break;
        }

        foreach (var migration in migrationsToDo)
            migration();
    }

    private void Migrate0()
    {
        Plugin.Log.Information("Running migration 0: Creating tables");
        Connection.Execute(@"
            CREATE TABLE IF NOT EXISTS messages (
                Id BLOB PRIMARY KEY NOT NULL,  -- Guid
                Receiver INTEGER NOT NULL,     -- uint64 (first bits are always 0)
                ContentId INTEGER NOT NULL,    -- uint64 (first bits are always 0)
                Date INTEGER NOT NULL,         -- unix timestamp with millisecond precision
                Code INTEGER NOT NULL,         -- ChatCode encoding
                Sender BLOB NOT NULL,          -- Chunk[] msgpack
                Content BLOB NOT NULL,         -- Chunk[] msgpack
                SenderSource BLOB NOT NULL,    -- SeString
                ContentSource BLOB NOT NULL,   -- SeString
                SortCode INTEGER NOT NULL,     -- SortCode encoding
                ExtraChatChannel BLOB NOT NULL -- Guid
            );

            CREATE INDEX IF NOT EXISTS idx_messages_receiver ON messages (Receiver);
            CREATE INDEX IF NOT EXISTS idx_messages_date ON messages (Date);
        ");

        SetMigrationVersion(0);
    }

    private void Migrate1()
    {
        Plugin.Log.Information("Running migration 1: Adding Deleted column");
        Connection.Execute(@"
            -- Migration 1: Add Deleted column
            ALTER TABLE messages ADD COLUMN Deleted BOOLEAN NOT NULL DEFAULT false;
        ");

        SetMigrationVersion(1);
    }

    private void Migrate2()
    {
        Plugin.Log.Information("Running migration 2: Adding Channel generated column");
        Connection.Execute(@"
            -- Migration 2: Add Channel generated column
            ALTER TABLE messages ADD COLUMN Channel INTEGER GENERATED ALWAYS AS (Code & 0x7f) VIRTUAL;
            CREATE INDEX IF NOT EXISTS idx_messages_channel ON messages (Channel);
        ");

        SetMigrationVersion(2);
    }

    private void Migrate3()
    {
        Plugin.Log.Information("Running migration 3: Fix log kinds to fit the new format");

        // Only set this the first
        if (Plugin.Config.MigrationStatus == MigrationStatus.NotStarted)
        {
            Plugin.Config.MigrationStatus = MigrationStatus.Started;
            Plugin.SaveConfig();
        }

        try
        {
            // Only backup if this is the first time
            if (Plugin.Config.MigrationStatus == MigrationStatus.Started)
            {
                File.Copy(DbPath, $"{DbPath}-migration-bak");

                Plugin.Config.MigrationStatus = MigrationStatus.Copied;
                Plugin.SaveConfig();
            }

            Connection.Execute(@"
                -- Migration 3: Fix log kinds to fit the new format
                -- Add new ChatType, SourceKind, TargetKind (byte), SortCodeV2
                -- Migrate OldChatColumn
                    -- ChatType = OldChatColumn & 0x7f
                    -- SourceKind = log2(1 << ((OldChatColumn >> 11) & 0xF))
                    -- TargetKind = trunc(log2(1 << ((OldChatColumn >> 7) & 0xF)))
                    -- Virtual SortCodeV2 = ChatType << 16 | SourceKind << 8 | TargetKind
                -- Delete OldChatColumn, Virtual Channel

                ALTER TABLE messages ADD COLUMN ChatType INTEGER;
                CREATE INDEX IF NOT EXISTS idx_messages_chat_type ON messages (ChatType);
                ALTER TABLE messages ADD COLUMN SourceKind INTEGER;
                ALTER TABLE messages ADD COLUMN TargetKind INTEGER;

                UPDATE messages SET
                                    ChatType = Code & 0x7f,
                                    SourceKind = trunc(log2(1 << ((Code >> 11) & 0xF))),
                                    TargetKind = trunc(log2(1 << ((Code >> 7) & 0xF)))
                WHERE true;

                DROP INDEX idx_messages_channel;
                ALTER TABLE messages DROP COLUMN Channel;
                ALTER TABLE messages DROP COLUMN Code;
                ALTER TABLE messages DROP COLUMN SortCode;
            ");

            SetMigrationVersion(3);
        }
        catch (Exception ex)
        {
            Plugin.Log.Error(ex, "Failed to migrate database");
            Plugin.Notification.AddNotification(
                new Notification
                {
                    Title = Language.Database_Migration_Error_Title,
                    Content = Language.Database_Migration_Error_Desc,
                    Type = NotificationType.Error,
                    Minimized = false,
                    UserDismissable = true,
                    InitialDuration = TimeSpan.FromSeconds(100000),
                });

            Connection.Close();
            Connection.Dispose();

            File.Delete(DbPath);

            Plugin.Config.MigrationStatus = MigrationStatus.Failed;
            Plugin.SaveConfig();

            throw;
        }

        // Only delete backup if migration has successfully ran the first time
        if (Plugin.Config.MigrationStatus == MigrationStatus.Copied)
        {
            File.Delete($"{DbPath}-migration-bak");

            Plugin.Config.MigrationStatus = MigrationStatus.Finished;
            Plugin.SaveConfig();
        }
    }

    private void Migrate4()
    {
        Plugin.Log.Information("Running migration 4: Adding composite indexes for paged tab history");
        Connection.Execute(@"
            CREATE INDEX IF NOT EXISTS idx_messages_receiver_date
                ON messages (Receiver, Deleted, Date DESC);
            CREATE INDEX IF NOT EXISTS idx_messages_receiver_chattype_date
                ON messages (Receiver, Deleted, ChatType, Date DESC);
        ");

        SetMigrationVersion(4);
    }

    private void SetMigrationVersion(int version)
    {
        Plugin.Log.Information($"Setting version {version}");
        using var cmd = Connection.CreateCommand();
        // Parameters aren't supported for PRAGMA queries, and you can't set the
        // version with a pragma_ function.
        cmd.CommandText = $"PRAGMA user_version = {version};";
        cmd.ExecuteNonQuery();
    }

    public void ClearMessages()
    {
        lock (WriteLock)
        {
            Connection.Execute("DELETE FROM messages;");
            PerformMaintenanceLocked();
        }
    }

    public void PerformMaintenance()
    {
        lock (WriteLock)
            PerformMaintenanceLocked();
    }

    private void PerformMaintenanceLocked()
    {
        Connection.Execute(@"
            VACUUM;
            REINDEX messages;
            ANALYZE;
        ");
    }

    private string LogPath => DbPath + "-wal";
    public long DatabaseSize() => !File.Exists(DbPath) ? 0 : new FileInfo(DbPath).Length;
    public long DatabaseLogSize() => !File.Exists(LogPath) ? 0 : new FileInfo(LogPath).Length;

    public int MessageCount()
    {
        using var conn = OpenReadConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM messages;";
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    /// <summary>
    /// Merges messages from another ChatTwo SQLite database (v3+) into this store
    /// without overwriting or deleting existing rows.
    /// </summary>
    public int ImportFromDatabase(string sourceDbPath)
    {
        if (!File.Exists(sourceDbPath))
            return 0;

        var tempCopy = Path.Combine(Path.GetTempPath(), $"chat21-import-{Guid.NewGuid():N}.db");
        try
        {
            // Snapshot source via read-only backup so we never lock Chat 2's live DB and WAL is included.
            var srcBuilder = new SqliteConnectionStringBuilder
            {
                DataSource = sourceDbPath,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false,
                DefaultTimeout = 5,
            };
            var tmpBuilder = new SqliteConnectionStringBuilder
            {
                DataSource = tempCopy,
                Mode = SqliteOpenMode.ReadWriteCreate,
                Pooling = false,
                DefaultTimeout = 5,
            };
            using (var srcConn = new SqliteConnection(srcBuilder.ToString()))
            using (var tmpConn = new SqliteConnection(tmpBuilder.ToString()))
            {
                srcConn.Open();
                tmpConn.Open();
                srcConn.BackupDatabase(tmpConn);
            }

            lock (WriteLock)
            {
                using var attachCmd = Connection.CreateCommand();
                attachCmd.CommandText = "ATTACH DATABASE $Path AS import_src;";
                attachCmd.Parameters.AddWithValue("$Path", tempCopy);
                attachCmd.ExecuteNonQuery();

                try
                {
                    using var insertCmd = Connection.CreateCommand();
                    insertCmd.CommandTimeout = 120;
                    insertCmd.CommandText = @"
                        INSERT OR IGNORE INTO main.messages (
                            Id, Receiver, ContentId, Date, ChatType, SourceKind, TargetKind,
                            Sender, Content, SenderSource, ContentSource, ExtraChatChannel, Deleted
                        )
                        SELECT
                            Id, Receiver, ContentId, Date, ChatType, SourceKind, TargetKind,
                            Sender, Content, SenderSource, ContentSource, ExtraChatChannel, Deleted
                        FROM import_src.messages;
                    ";
                    return insertCmd.ExecuteNonQuery();
                }
                finally
                {
                    Connection.Execute("DETACH DATABASE import_src;");
                }
            }
        }
        finally
        {
            try
            {
                if (File.Exists(tempCopy))
                    File.Delete(tempCopy);
            }
            catch
            {
                // Ignore temp cleanup errors
            }
        }
    }

    private SqliteCommand GetOrCreateUpsertCommandLocked()
    {
        if (_upsertCmd != null)
            return _upsertCmd;

        var cmd = Connection.CreateCommand();
        cmd.CommandText = @"
            INSERT INTO messages (
                Id,
                Receiver,
                ContentId,
                Date,
                ChatType,
                SourceKind,
                TargetKind,
                Sender,
                Content,
                SenderSource,
                ContentSource,
                ExtraChatChannel,
                Deleted
            ) VALUES (
                $Id,
                $Receiver,
                $ContentId,
                $Date,
                $ChatType,
                $SourceKind,
                $TargetKind,
                $Sender,
                $Content,
                $SenderSource,
                $ContentSource,
                $ExtraChatChannel,
                false
            )
            ON CONFLICT (id) DO UPDATE SET
                Receiver = excluded.Receiver,
                ContentId = excluded.ContentId,
                Date = excluded.Date,
                ChatType = excluded.ChatType,
                SourceKind = excluded.SourceKind,
                TargetKind = excluded.TargetKind,
                Sender = excluded.Sender,
                Content = excluded.Content,
                SenderSource = excluded.SenderSource,
                ContentSource = excluded.ContentSource,
                ExtraChatChannel = excluded.ExtraChatChannel,
                Deleted = false;
        ";

        _pId = cmd.Parameters.Add("$Id", SqliteType.Blob);
        _pReceiver = cmd.Parameters.Add("$Receiver", SqliteType.Integer);
        _pContentId = cmd.Parameters.Add("$ContentId", SqliteType.Integer);
        _pDate = cmd.Parameters.Add("$Date", SqliteType.Integer);
        _pChatType = cmd.Parameters.Add("$ChatType", SqliteType.Integer);
        _pSourceKind = cmd.Parameters.Add("$SourceKind", SqliteType.Integer);
        _pTargetKind = cmd.Parameters.Add("$TargetKind", SqliteType.Integer);
        _pSender = cmd.Parameters.Add("$Sender", SqliteType.Blob);
        _pContent = cmd.Parameters.Add("$Content", SqliteType.Blob);
        _pSenderSource = cmd.Parameters.Add("$SenderSource", SqliteType.Blob);
        _pContentSource = cmd.Parameters.Add("$ContentSource", SqliteType.Blob);
        _pExtraChatChannel = cmd.Parameters.Add("$ExtraChatChannel", SqliteType.Blob);

        cmd.Prepare();
        _upsertCmd = cmd;
        return cmd;
    }

    private void ExecuteUpsertLocked(SqliteCommand cmd, Message message, byte[] senderBytes, byte[] contentBytes, byte[] senderSourceBytes, byte[] contentSourceBytes)
    {
        _pId.Value = message.Id;
        _pReceiver.Value = message.Receiver;
        _pContentId.Value = message.ContentId;
        _pDate.Value = message.Date.ToUnixTimeMilliseconds();
        _pChatType.Value = message.Code.Type;
        _pSourceKind.Value = message.Code.Source;
        _pTargetKind.Value = message.Code.Target;
        _pSender.Value = senderBytes;
        _pContent.Value = contentBytes;
        _pSenderSource.Value = senderSourceBytes;
        _pContentSource.Value = contentSourceBytes;
        _pExtraChatChannel.Value = message.ExtraChatChannel;
        cmd.ExecuteNonQuery();
    }

    public void UpsertMessage(Message message)
    {
        // Serialize MessagePack payloads outside WriteLock so serialization never blocks other DB operations.
        var senderBytes = MessagePackSerializer.Serialize(message.Sender, MsgPackOptions);
        var contentBytes = MessagePackSerializer.Serialize(message.Content, MsgPackOptions);
        var senderSourceBytes = MessagePackSerializer.Serialize(message.SenderSource, MsgPackOptions);
        var contentSourceBytes = MessagePackSerializer.Serialize(message.ContentSource, MsgPackOptions);

        lock (WriteLock)
        {
            var cmd = GetOrCreateUpsertCommandLocked();
            cmd.Transaction = null;
            ExecuteUpsertLocked(cmd, message, senderBytes, contentBytes, senderSourceBytes, contentSourceBytes);
        }
    }

    public void UpsertMessages(IReadOnlyList<Message> messages)
    {
        if (messages.Count == 0)
            return;

        if (messages.Count == 1)
        {
            UpsertMessage(messages[0]);
            return;
        }

        // Pre-serialize all payloads outside the write lock
        var serialized = new (Message Msg, byte[] Sender, byte[] Content, byte[] SenderSource, byte[] ContentSource)[messages.Count];
        for (var i = 0; i < messages.Count; i++)
        {
            var msg = messages[i];
            serialized[i] = (
                msg,
                MessagePackSerializer.Serialize(msg.Sender, MsgPackOptions),
                MessagePackSerializer.Serialize(msg.Content, MsgPackOptions),
                MessagePackSerializer.Serialize(msg.SenderSource, MsgPackOptions),
                MessagePackSerializer.Serialize(msg.ContentSource, MsgPackOptions)
            );
        }

        lock (WriteLock)
        {
            var cmd = GetOrCreateUpsertCommandLocked();
            using var tx = Connection.BeginTransaction();
            cmd.Transaction = tx;
            try
            {
                for (var i = 0; i < serialized.Length; i++)
                {
                    var item = serialized[i];
                    ExecuteUpsertLocked(cmd, item.Msg, item.Sender, item.Content, item.SenderSource, item.ContentSource);
                }

                tx.Commit();
            }
            catch
            {
                tx.Rollback();
                throw;
            }
            finally
            {
                cmd.Transaction = null;
            }
        }
    }

    /// <summary>
    /// Get the most recent messages.
    /// </summary>
    /// <param name="receiver">The receiver content ID to filter by. If null, no filtering is performed.</param>
    /// <param name="since">Only show messages since this date. If null, no filtering is performed.</param>
    /// <param name="count">The amount to return. Defaults to 10,000.</param>
    public MessageEnumerator GetMostRecentMessages(ulong? receiver = null, DateTimeOffset? since = null, int count = MessageQueryLimit)
    {
        List<string> whereClauses = ["deleted = false"];
        if (receiver != null)
            whereClauses.Add("Receiver = $Receiver");
        if (since != null)
            whereClauses.Add("Date >= $Since");

        var whereClause = "WHERE " + string.Join(" AND ", whereClauses);

        var conn = OpenReadConnection();
        var cmd = conn.CreateCommand();
        // Select last N messages by date DESC, but reverse the order to get
        // them in ascending order.
        cmd.CommandText = @"
            SELECT *
            FROM (
                SELECT
                    Id,
                    Receiver,
                    ContentId,
                    Date,
                    ChatType,
                    SourceKind,
                    TargetKind,
                    Sender,
                    Content,
                    SenderSource,
                    ContentSource,
                    ExtraChatChannel
                FROM messages
                " + whereClause + @"
                ORDER BY Date DESC
                LIMIT $Count
            )
            ORDER BY Date ASC;
        ";
        cmd.CommandTimeout = 120; // this could take a while on slow computers

        if (receiver != null)
            cmd.Parameters.AddWithValue("$Receiver", receiver);
        if (since != null)
            cmd.Parameters.AddWithValue("$Since", since.Value.ToUnixTimeMilliseconds());

        cmd.Parameters.AddWithValue("$Count", count);

        return new MessageEnumerator(cmd.ExecuteReader(), conn);
    }

    /// <summary>
    /// Fetches a single page of messages matching a tab, ordered oldest-to-newest.
    /// Uses a read-only WAL connection so history paging never blocks incoming chat writes.
    /// </summary>
    public List<Message> GetMessagesForTab(
        Tab tab,
        ulong? receiver,
        DateTimeOffset? since,
        DateTimeOffset? before,
        int limit,
        IReadOnlySet<Guid>? excludeIds,
        out bool hasMore,
        out List<Guid> failedIds)
    {
        hasMore = false;
        failedIds = [];
        if (limit <= 0)
            return [];

        var channelFilter = BuildSqlChannelFilter(tab);
        if (channelFilter is { Count: 0 })
            return [];

        var matched = new List<Message>(limit + 1);
        var seen = excludeIds != null ? new HashSet<Guid>(excludeIds) : new HashSet<Guid>();
        var cursorBeforeMs = before?.ToUnixTimeMilliseconds();
        var sinceMs = since?.ToUnixTimeMilliseconds();

        // Read in bounded batches so even heavily post-filtered tabs stay responsive.
        var batchSize = Math.Clamp(limit * 2, 100, 1000);
        const int maxBatches = 5;

        using var conn = OpenReadConnection();
        var exhausted = false;

        for (var batch = 0; batch < maxBatches && matched.Count <= limit; batch++)
        {
            var whereClauses = new List<string> { "Deleted = false" };
            if (receiver != null)
                whereClauses.Add("Receiver = $Receiver");
            if (sinceMs != null)
                whereClauses.Add("Date >= $Since");
            if (cursorBeforeMs != null)
                whereClauses.Add("Date <= $Before");
            if (channelFilter != null)
                whereClauses.Add($"ChatType IN ({string.Join(", ", channelFilter)})");

            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                SELECT
                    Id,
                    Receiver,
                    ContentId,
                    Date,
                    ChatType,
                    SourceKind,
                    TargetKind,
                    Sender,
                    Content,
                    SenderSource,
                    ContentSource,
                    ExtraChatChannel
                FROM messages
                WHERE " + string.Join(" AND ", whereClauses) + @"
                ORDER BY Date DESC
                LIMIT $BatchSize;
            ";
            cmd.CommandTimeout = 30;

            if (receiver != null)
                cmd.Parameters.AddWithValue("$Receiver", receiver.Value);
            if (sinceMs != null)
                cmd.Parameters.AddWithValue("$Since", sinceMs.Value);
            if (cursorBeforeMs != null)
                cmd.Parameters.AddWithValue("$Before", cursorBeforeMs.Value);
            cmd.Parameters.AddWithValue("$BatchSize", batchSize);

            var rowsRead = 0;
            long? oldestRowMs = null;
            var errorCount = 0;
            const int maxErrorLogs = 10;

            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                rowsRead++;
                var id = Guid.Empty;
                try
                {
                    id = reader.GetGuid(0);
                    var dateMs = reader.GetInt64(3);
                    oldestRowMs = dateMs;

                    if (!seen.Add(id))
                        continue;

                    var contentId = (ulong)reader.GetInt64(2);
                    var code = new ChatCode((byte)reader.GetInt32(4), (byte)reader.GetInt32(5), (byte)reader.GetInt32(6));
                    var extraChatChannel = reader.GetGuid(11);

                    // Pre-filter on cheap scalar columns BEFORE deserializing the 4 MessagePack blobs.
                    if (!CanRowMatchTab(tab, code, contentId, extraChatChannel, out var needsPostMatch))
                        continue;

                    var msg = new Message(
                        id,
                        (ulong)reader.GetInt64(1),
                        contentId,
                        DateTimeOffset.FromUnixTimeMilliseconds(dateMs),
                        code,
                        MessagePackSerializer.Deserialize<List<Chunk>>(reader.GetFieldValue<byte[]>(7), MsgPackOptions),
                        MessagePackSerializer.Deserialize<List<Chunk>>(reader.GetFieldValue<byte[]>(8), MsgPackOptions),
                        MessagePackSerializer.Deserialize<SeString>(reader.GetFieldValue<byte[]>(9), MsgPackOptions),
                        MessagePackSerializer.Deserialize<SeString>(reader.GetFieldValue<byte[]>(10), MsgPackOptions),
                        extraChatChannel
                    );

                    if (needsPostMatch && !tab.Matches(msg))
                        continue;

                    matched.Add(msg);
                    if (matched.Count > limit)
                        break;
                }
                catch (Exception e)
                {
                    if (errorCount < maxErrorLogs)
                        Plugin.Log.Error($"Exception while reading message '{id}' from database: {e}");
                    errorCount++;
                    if (errorCount == maxErrorLogs)
                        Plugin.Log.Error("Further parsing errors will not be logged");
                    if (id != Guid.Empty)
                        failedIds.Add(id);
                }
            }

            if (matched.Count > limit)
            {
                hasMore = true;
                matched.RemoveAt(matched.Count - 1);
                break;
            }

            if (rowsRead < batchSize || oldestRowMs == null)
            {
                exhausted = true;
                break;
            }

            // Advance cursor strictly past the oldest row timestamp to guarantee progress.
            var nextCursor = oldestRowMs.Value - 1;
            if (cursorBeforeMs != null && nextCursor >= cursorBeforeMs.Value)
            {
                exhausted = true;
                break;
            }

            cursorBeforeMs = nextCursor;
        }

        if (!exhausted && !hasMore)
            hasMore = true;

        matched.Reverse();
        return matched;
    }

    /// <summary>
    /// Fast scalar-column pre-check matching <see cref="Tab.Matches"/> without deserializing MessagePack blobs.
    /// </summary>
    private static bool CanRowMatchTab(Tab tab, ChatCode code, ulong contentId, Guid extraChatChannel, out bool needsPostMatch)
    {
        needsPostMatch = false;

        if (tab.Channel == InputChannel.Tell && tab.TellTarget.IsSet())
        {
            if (!code.IsPlayerMessage())
                return false;

            if (tab.TellTarget.ContentId == 0)
            {
                needsPostMatch = true;
                return true;
            }

            if (!tab.AllSenderMessages && code.Type != ChatType.TellIncoming && code.Type != ChatType.TellOutgoing)
                return false;

            return tab.TellTarget.ContentId == contentId;
        }

        if (extraChatChannel != Guid.Empty)
            return tab.ExtraChatAll || tab.ExtraChatChannels.Contains(extraChatChannel);

        if (code.Type.IsGm())
            return true;

        if (!tab.SelectedChannels.TryGetValue(code.Type, out var sources))
            return false;

        if (code.Source is 0)
            return true;

        var source = (ChatSource)(1 << (int)code.Source);
        var target = (ChatSource)(1 << (int)code.Target);
        return sources.Item1.HasFlag(source) || sources.Item2.HasFlag(target);
    }

    /// <summary>
    /// Returns the set of SQL ChatType integer values that can match this tab,
    /// or null if no SQL-level ChatType filter should be applied.
    /// </summary>
    private static HashSet<int>? BuildSqlChannelFilter(Tab tab)
    {
        if (tab.ExtraChatAll || tab.ExtraChatChannels.Count > 0)
            return null;

        if (tab.Channel == InputChannel.Tell && tab.TellTarget.IsSet())
        {
            if (tab.AllSenderMessages)
                return null;

            return [(int)ChatType.TellIncoming, (int)ChatType.TellOutgoing];
        }

        if (tab.SelectedChannels.Count == 0)
            return [];

        var types = new HashSet<int>(tab.SelectedChannels.Count + 16);
        foreach (var chatType in tab.SelectedChannels.Keys)
            types.Add((int)chatType);

        // Message.Matches always allows GM messages regardless of SelectedChannels.
        for (var gm = (int)ChatType.GmTell; gm <= (int)ChatType.GmNoviceNetwork; gm++)
            types.Add(gm);

        return types;
    }

    /// <summary>
    /// Marks a message as deleted so it won't get returned in queries.
    /// </summary>
    public void DeleteMessage(Guid id)
    {
        lock (WriteLock)
        {
            using var cmd = Connection.CreateCommand();
            cmd.CommandText = "UPDATE messages SET Deleted = true WHERE Id = $Id;";
            cmd.Parameters.AddWithValue("$Id", id);
            cmd.ExecuteNonQuery();
        }
    }

    public long CountDateRange(DateTime after, DateTime before, IEnumerable<byte> channels, ulong? receiver = null)
    {
        List<string> whereClauses = ["deleted = false"];
        if (receiver != null)
            whereClauses.Add("Receiver = $Receiver");

        whereClauses.Add("Date BETWEEN $After AND $Before");
        whereClauses.Add($"ChatType IN ({string.Join(", ", channels)})");

        var whereClause = "WHERE " + string.Join(" AND ", whereClauses);

        using var conn = OpenReadConnection();
        using var cmd = conn.CreateCommand();
        // Select last N messages by date DESC, but reverse the order to get
        // them in ascending order.
        cmd.CommandText = @"
            SELECT COUNT(*)
            FROM messages
            " + whereClause;

        if (receiver != null)
            cmd.Parameters.AddWithValue("$Receiver", receiver);

        cmd.Parameters.AddWithValue("$After", ((DateTimeOffset) after).ToUnixTimeMilliseconds());
        cmd.Parameters.AddWithValue("$Before", ((DateTimeOffset) before).ToUnixTimeMilliseconds());
        cmd.CommandTimeout = 120; // this could take a while on slow computers

        return (long) cmd.ExecuteScalar()!;
    }

    public MessageEnumerator GetDateRange(DateTime after, DateTime before, IEnumerable<byte> channels, ulong? receiver = null)
    {
        List<string> whereClauses = ["deleted = false"];
        if (receiver != null)
            whereClauses.Add("Receiver = $Receiver");

        whereClauses.Add("Date BETWEEN $After AND $Before");
        whereClauses.Add($"ChatType IN ({string.Join(", ", channels)})");

        var whereClause = $"WHERE {string.Join(" AND ", whereClauses)}";

        var conn = OpenReadConnection();
        var cmd = conn.CreateCommand();
        // Select last N messages by date DESC, but reverse the order to get
        // them in ascending order.
        cmd.CommandText = @"
            SELECT
                Id,
                Receiver,
                ContentId,
                Date,
                ChatType,
                SourceKind,
                TargetKind,
                Sender,
                Content,
                SenderSource,
                ContentSource,
                ExtraChatChannel
            FROM messages
            " + whereClause;
        cmd.CommandTimeout = 120; // this could take a while on slow computers

        if (receiver != null)
            cmd.Parameters.AddWithValue("$Receiver", receiver);

        cmd.Parameters.AddWithValue("$After", ((DateTimeOffset) after).ToUnixTimeMilliseconds());
        cmd.Parameters.AddWithValue("$Before", ((DateTimeOffset) before).ToUnixTimeMilliseconds());

        return new MessageEnumerator(cmd.ExecuteReader(), conn);
    }

    public MessageEnumerator GetPagedDateRange(DateTime after, DateTime before, IEnumerable<byte> channels, ulong? receiver = null, int page = 0)
    {
        List<string> whereClauses = ["deleted = false"];
        if (receiver != null)
            whereClauses.Add("Receiver = $Receiver");

        whereClauses.Add("Date BETWEEN $After AND $Before");
        whereClauses.Add($"ChatType IN ({string.Join(", ", channels)})");

        var whereClause = $"WHERE {string.Join(" AND ", whereClauses)}";

        var conn = OpenReadConnection();
        var cmd = conn.CreateCommand();
        // Select last N messages by date DESC, but reverse the order to get
        // them in ascending order.
        cmd.CommandText = @"
            SELECT
                Id,
                Receiver,
                ContentId,
                Date,
                ChatType,
                SourceKind,
                TargetKind,
                Sender,
                Content,
                SenderSource,
                ContentSource,
                ExtraChatChannel
            FROM messages
            " + whereClause + @"
            ORDER BY Date
            LIMIT $Offset, $OffsetCount;
        ";
        cmd.CommandTimeout = 120; // this could take a while on slow computers

        if (receiver != null)
            cmd.Parameters.AddWithValue("$Receiver", receiver);

        cmd.Parameters.AddWithValue("$After", ((DateTimeOffset) after).ToUnixTimeMilliseconds());
        cmd.Parameters.AddWithValue("$Before", ((DateTimeOffset) before).ToUnixTimeMilliseconds());
        cmd.Parameters.AddWithValue("$Offset", DbViewer.RowPerPage * page);
        cmd.Parameters.AddWithValue("$OffsetCount", DbViewer.RowPerPage);

        return new MessageEnumerator(cmd.ExecuteReader(), conn);
    }
}

public class MessageEnumerator(DbDataReader reader, SqliteConnection? ownedConnection = null) : IEnumerable<Message>, IDisposable, IAsyncDisposable
{
    private const int MaxErrorLogs = 10;

    // FailedIds and FailedCount are separate, because messages might fail to
    // even parse the ID field.
    private readonly List<Guid> FailedIds = [];
    private int FailedCount;
    public bool DidError => FailedCount > 0;

    public IEnumerator<Message> GetEnumerator()
    {
        while (reader.Read())
        {
            var id = Guid.Empty;
            Message msg;
            try
            {
                id = reader.GetGuid(0);
                msg = new Message(
                    id,
                    (ulong)reader.GetInt64(1),
                    (ulong)reader.GetInt64(2),
                    DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(3)),
                    new ChatCode((byte)reader.GetInt32(4), (byte)reader.GetInt32(5), (byte)reader.GetInt32(6)),
                    MessagePackSerializer.Deserialize<List<Chunk>>(reader.GetFieldValue<byte[]>(7), MessageStore.MsgPackOptions),
                    MessagePackSerializer.Deserialize<List<Chunk>>(reader.GetFieldValue<byte[]>(8), MessageStore.MsgPackOptions),
                    MessagePackSerializer.Deserialize<SeString>(reader.GetFieldValue<byte[]>(9), MessageStore.MsgPackOptions),
                    MessagePackSerializer.Deserialize<SeString>(reader.GetFieldValue<byte[]>(10), MessageStore.MsgPackOptions),
                    reader.GetGuid(11)
                );
            }
            catch (Exception e)
            {
                if (FailedCount < MaxErrorLogs)
                    Plugin.Log.Error($"Exception while reading message '{id}' from database: {e}");
                FailedCount++;
                if (FailedCount == MaxErrorLogs)
                    Plugin.Log.Error("Further parsing errors will not be logged");
                if (id != Guid.Empty)
                    FailedIds.Add(id);

                continue;
            }

            yield return msg;
        }
    }

    IEnumerator IEnumerable.GetEnumerator()
    {
        return GetEnumerator();
    }

    public IReadOnlyList<Guid> FailedMessageIds()
    {
        return FailedIds;
    }

    public void Dispose()
    {
        reader.Dispose();
        ownedConnection?.Dispose();
    }
    public async ValueTask DisposeAsync()
    {
        await reader.DisposeAsync();
        if (ownedConnection != null)
            await ownedConnection.DisposeAsync();
    }
}
