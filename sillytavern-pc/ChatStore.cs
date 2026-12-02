using Microsoft.Data.Sqlite;

namespace SillyTavernPC;

/// <summary>
/// 权威聊天提交记录：每个 chat 的 revision 与内容哈希，绑定 ST 成功写盘后的提交。
/// </summary>
internal sealed class ChatStore
{
    private readonly string _dbPath;
    private readonly string _connectionString;
    private readonly object _lock = new();
    private bool _ready;
    private readonly Dictionary<string, (long Revision, string Hash)> _memory = new(StringComparer.Ordinal);

    public ChatStore(string dbPath)
    {
        _dbPath = dbPath;
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared,
        }.ToString();
        TryInit();
    }

    public bool UsingSqlite => _ready;

    private void TryInit()
    {
        try
        {
            var directory = Path.GetDirectoryName(_dbPath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            using var connection = new SqliteConnection(_connectionString);
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TABLE IF NOT EXISTS chat_states (
                    chat_id    TEXT PRIMARY KEY,
                    revision   INTEGER NOT NULL,
                    hash       TEXT NOT NULL,
                    updated_at INTEGER NOT NULL,
                    last_seq   INTEGER
                );
                CREATE TABLE IF NOT EXISTS chat_commits (
                    id         INTEGER PRIMARY KEY AUTOINCREMENT,
                    chat_id    TEXT NOT NULL,
                    revision   INTEGER NOT NULL,
                    hash       TEXT NOT NULL,
                    seq        INTEGER,
                    created_at INTEGER NOT NULL
                );
                """;
            command.ExecuteNonQuery();
            _ready = true;
        }
        catch (Exception ex)
        {
            _ready = false;
            AppPaths.LogLauncher($"chat store fallback to memory: {ex.GetBaseException().Message}");
        }
    }

    public (long Revision, bool Changed) Commit(string chatId, string hash)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        lock (_lock)
        {
            if (_ready)
            {
                try
                {
                    using var connection = new SqliteConnection(_connectionString);
                    connection.Open();

                    long currentRevision = 0;
                    string? currentHash = null;
                    using (var read = connection.CreateCommand())
                    {
                        read.CommandText = "SELECT revision, hash FROM chat_states WHERE chat_id = $id";
                        read.Parameters.AddWithValue("$id", chatId);
                        using var reader = read.ExecuteReader();
                        if (reader.Read())
                        {
                            currentRevision = reader.GetInt64(0);
                            currentHash = reader.GetString(1);
                        }
                    }

                    if (currentHash == hash)
                    {
                        return (currentRevision, false);
                    }

                    var next = currentRevision + 1;
                    using (var write = connection.CreateCommand())
                    {
                        write.CommandText = """
                            INSERT INTO chat_states (chat_id, revision, hash, updated_at, last_seq)
                            VALUES ($id, $rev, $hash, $now, NULL)
                            ON CONFLICT(chat_id) DO UPDATE SET revision = $rev, hash = $hash, updated_at = $now
                            """;
                        write.Parameters.AddWithValue("$id", chatId);
                        write.Parameters.AddWithValue("$rev", next);
                        write.Parameters.AddWithValue("$hash", hash);
                        write.Parameters.AddWithValue("$now", now);
                        write.ExecuteNonQuery();
                    }

                    using (var commit = connection.CreateCommand())
                    {
                        commit.CommandText = "INSERT INTO chat_commits (chat_id, revision, hash, created_at) VALUES ($id, $rev, $hash, $now)";
                        commit.Parameters.AddWithValue("$id", chatId);
                        commit.Parameters.AddWithValue("$rev", next);
                        commit.Parameters.AddWithValue("$hash", hash);
                        commit.Parameters.AddWithValue("$now", now);
                        commit.ExecuteNonQuery();
                    }

                    return (next, true);
                }
                catch (Exception ex)
                {
                    AppPaths.LogLauncher($"chat commit failed: {ex.GetBaseException().Message}");
                }
            }

            if (_memory.TryGetValue(chatId, out var entry) && entry.Hash == hash)
            {
                return (entry.Revision, false);
            }

            var revision = (_memory.TryGetValue(chatId, out var old) ? old.Revision : 0) + 1;
            _memory[chatId] = (revision, hash);
            return (revision, true);
        }
    }

    public void AttachSeq(string chatId, long revision, long seq)
    {
        lock (_lock)
        {
            if (!_ready)
            {
                return;
            }

            try
            {
                using var connection = new SqliteConnection(_connectionString);
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = "UPDATE chat_states SET last_seq = $seq WHERE chat_id = $id AND revision = $rev";
                command.Parameters.AddWithValue("$seq", seq);
                command.Parameters.AddWithValue("$id", chatId);
                command.Parameters.AddWithValue("$rev", revision);
                command.ExecuteNonQuery();
                using var commit = connection.CreateCommand();
                commit.CommandText = "UPDATE chat_commits SET seq = $seq WHERE chat_id = $id AND revision = $rev";
                commit.Parameters.AddWithValue("$seq", seq);
                commit.Parameters.AddWithValue("$id", chatId);
                commit.Parameters.AddWithValue("$rev", revision);
                commit.ExecuteNonQuery();
            }
            catch (Exception ex)
            {
                AppPaths.LogLauncher($"chat seq attach failed: {ex.GetBaseException().Message}");
            }
        }
    }

    public (long Revision, string Hash, long? LastSeq)? Get(string chatId)
    {
        lock (_lock)
        {
            if (_ready)
            {
                try
                {
                    using var connection = new SqliteConnection(_connectionString);
                    connection.Open();
                    using var command = connection.CreateCommand();
                    command.CommandText = "SELECT revision, hash, last_seq FROM chat_states WHERE chat_id = $id";
                    command.Parameters.AddWithValue("$id", chatId);
                    using var reader = command.ExecuteReader();
                    if (!reader.Read())
                    {
                        return null;
                    }

                    return (reader.GetInt64(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetInt64(2));
                }
                catch (Exception ex)
                {
                    AppPaths.LogLauncher($"chat get failed: {ex.GetBaseException().Message}");
                }
            }

            return _memory.TryGetValue(chatId, out var entry) ? (entry.Revision, entry.Hash, (long?)null) : null;
        }
    }
}
