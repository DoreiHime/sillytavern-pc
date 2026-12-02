using Microsoft.Data.Sqlite;

namespace SillyTavernPC;

internal sealed record JobRecord(long Id, string Text, bool Dry, string Status, string? Error, string Operation = "send", string Preset = "", string ChatId = "");

/// <summary>
/// 持久化生成任务队列：pending → claimed（租约）→ completed/failed/cancelled；幂等键去重。
/// </summary>
internal sealed class JobStore
{
    private static readonly TimeSpan Lease = TimeSpan.FromSeconds(60);

    private readonly string _dbPath;
    private readonly string _connectionString;
    private readonly object _lock = new();
    private bool _ready;
    private long _memoryId;
    private readonly List<JobRecord> _memoryJobs = new();

    public JobStore(string dbPath)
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
                CREATE TABLE IF NOT EXISTS jobs (
                    id              INTEGER PRIMARY KEY AUTOINCREMENT,
                    text            TEXT NOT NULL,
                    dry             INTEGER NOT NULL DEFAULT 0,
                    status          TEXT NOT NULL,
                    idempotency_key TEXT,
                    operation       TEXT NOT NULL DEFAULT 'send',
                    preset          TEXT NOT NULL DEFAULT '',
                    chat_id         TEXT NOT NULL DEFAULT '',
                    created_at      INTEGER NOT NULL,
                    claimed_at      INTEGER,
                    lease_until     INTEGER,
                    completed_at    INTEGER,
                    result          TEXT,
                    error           TEXT
                );
                CREATE UNIQUE INDEX IF NOT EXISTS idx_jobs_idem ON jobs(idempotency_key) WHERE idempotency_key IS NOT NULL;
                """;
            command.ExecuteNonQuery();
            try
            {
                using var info = connection.CreateCommand();
                info.CommandText = "PRAGMA table_info(jobs)";
                var hasOperation = false;
                using (var reader = info.ExecuteReader())
                {
                    while (reader.Read())
                    {
                        if (string.Equals(reader.GetString(1), "operation", StringComparison.OrdinalIgnoreCase)) { hasOperation = true; break; }
                    }
                }
                if (!hasOperation)
                {
                    using var alter = connection.CreateCommand();
                    alter.CommandText = "ALTER TABLE jobs ADD COLUMN operation TEXT NOT NULL DEFAULT 'send'";
                    alter.ExecuteNonQuery();
                }
            }
            catch (Exception ex)
            {
                AppPaths.LogLauncher("job operation migration failed: " + ex.GetBaseException().Message);
            }
            try
            {
                using var info2 = connection.CreateCommand();
                info2.CommandText = "PRAGMA table_info(jobs)";
                var hasPreset = false;
                using (var reader2 = info2.ExecuteReader())
                {
                    while (reader2.Read())
                    {
                        if (string.Equals(reader2.GetString(1), "preset", StringComparison.OrdinalIgnoreCase)) { hasPreset = true; break; }
                    }
                }
                if (!hasPreset)
                {
                    using var alter2 = connection.CreateCommand();
                    alter2.CommandText = "ALTER TABLE jobs ADD COLUMN preset TEXT NOT NULL DEFAULT ''";
                    alter2.ExecuteNonQuery();
                }
            }
            catch (Exception ex)
            {
                AppPaths.LogLauncher("job preset migration failed: " + ex.GetBaseException().Message);
            }
            try
            {
                using var info3 = connection.CreateCommand();
                info3.CommandText = "PRAGMA table_info(jobs)";
                var hasChatId = false;
                using (var reader3 = info3.ExecuteReader())
                {
                    while (reader3.Read())
                    {
                        if (string.Equals(reader3.GetString(1), "chat_id", StringComparison.OrdinalIgnoreCase)) { hasChatId = true; break; }
                    }
                }
                if (!hasChatId)
                {
                    using var alter3 = connection.CreateCommand();
                    alter3.CommandText = "ALTER TABLE jobs ADD COLUMN chat_id TEXT NOT NULL DEFAULT ''";
                    alter3.ExecuteNonQuery();
                }
            }
            catch (Exception ex)
            {
                AppPaths.LogLauncher("job chat_id migration failed: " + ex.GetBaseException().Message);
            }
            _ready = true;
        }
        catch (Exception ex)
        {
            _ready = false;
            AppPaths.LogLauncher($"job store fallback to memory: {ex.GetBaseException().Message}");
        }
    }

    public (long Id, bool Created) Submit(string text, bool dry, string? idempotencyKey, string operation = "send", string preset = "", string chatId = "")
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
                    if (!string.IsNullOrEmpty(idempotencyKey))
                    {
                        using var existing = connection.CreateCommand();
                        existing.CommandText = "SELECT id FROM jobs WHERE idempotency_key = $key";
                        existing.Parameters.AddWithValue("$key", idempotencyKey);
                        var found = existing.ExecuteScalar();
                        if (found is not null)
                        {
                            return (Convert.ToInt64(found), false);
                        }
                    }

                    using var insert = connection.CreateCommand();
                    insert.CommandText = """
                        INSERT INTO jobs (text, dry, status, idempotency_key, operation, preset, chat_id, created_at)
                        VALUES ($text, $dry, 'pending', $key, $operation, $preset, $chatId, $now)
                        """;
                    insert.Parameters.AddWithValue("$text", text);
                    insert.Parameters.AddWithValue("$dry", dry ? 1 : 0);
                    insert.Parameters.AddWithValue("$key", (object?)idempotencyKey ?? DBNull.Value);
                    insert.Parameters.AddWithValue("$operation", operation);
                    insert.Parameters.AddWithValue("$preset", preset ?? string.Empty);
                    insert.Parameters.AddWithValue("$chatId", chatId ?? string.Empty);
                    insert.Parameters.AddWithValue("$now", now);
                    insert.ExecuteNonQuery();
                    using var idCommand = connection.CreateCommand();
                    idCommand.CommandText = "SELECT last_insert_rowid()";
                    return ((long)(idCommand.ExecuteScalar() ?? 0L), true);
                }
                catch (Exception ex)
                {
                    AppPaths.LogLauncher($"job submit failed: {ex.GetBaseException().Message}");
                }
            }

            _memoryId++;
            _memoryJobs.Add(new JobRecord(_memoryId, text, dry, "pending", null, operation, preset, chatId));
            return (_memoryId, true);
        }
    }

    public JobRecord? ClaimNext()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var leaseUntil = now + (long)Lease.TotalSeconds;
        lock (_lock)
        {
            if (_ready)
            {
                try
                {
                    using var connection = new SqliteConnection(_connectionString);
                    connection.Open();
                    using var transaction = connection.BeginTransaction();

                    using (var staleCommit = connection.CreateCommand())
                    {
                        staleCommit.Transaction = transaction;
                        staleCommit.CommandText = "UPDATE jobs SET status = 'failed', error = 'lease-expired', completed_at = $now WHERE status = 'committing' AND lease_until IS NOT NULL AND lease_until < $now";
                        staleCommit.Parameters.AddWithValue("$now", now);
                        staleCommit.ExecuteNonQuery();
                    }

                    using (var reclaim = connection.CreateCommand())
                    {
                        reclaim.Transaction = transaction;
                        reclaim.CommandText = "UPDATE jobs SET status = 'pending', claimed_at = NULL, lease_until = NULL WHERE status = 'claimed' AND lease_until < $now";
                        reclaim.Parameters.AddWithValue("$now", now);
                        reclaim.ExecuteNonQuery();
                    }

                    long? id = null;
                    string text = string.Empty;
                    var dry = false;
                    var operation = "send";
                    var preset = "";
                    var chatId = "";
                    using (var select = connection.CreateCommand())
                    {
                        select.Transaction = transaction;
                        select.CommandText = "SELECT id, text, dry, operation, preset, chat_id FROM jobs WHERE status = 'pending' ORDER BY id LIMIT 1";
                        using var reader = select.ExecuteReader();
                        if (reader.Read())
                        {
                            id = reader.GetInt64(0);
                            text = reader.GetString(1);
                            dry = reader.GetInt32(2) != 0;
                            operation = reader.IsDBNull(3) ? "send" : reader.GetString(3);
                            preset = reader.IsDBNull(4) ? "" : reader.GetString(4);
                            chatId = reader.IsDBNull(5) ? "" : reader.GetString(5);
                        }
                    }

                    if (id is null)
                    {
                        transaction.Commit();
                        return null;
                    }

                    using (var claim = connection.CreateCommand())
                    {
                        claim.Transaction = transaction;
                        claim.CommandText = "UPDATE jobs SET status = 'claimed', claimed_at = $now, lease_until = $lease WHERE id = $id AND status = 'pending'";
                        claim.Parameters.AddWithValue("$now", now);
                        claim.Parameters.AddWithValue("$lease", leaseUntil);
                        claim.Parameters.AddWithValue("$id", id.Value);
                        var affected = claim.ExecuteNonQuery();
                        if (affected != 1)
                        {
                            transaction.Rollback();
                            return null;
                        }
                    }

                    transaction.Commit();
                    return new JobRecord(id.Value, text, dry, "claimed", null, operation, preset, chatId);
                }
                catch (Exception ex)
                {
                    AppPaths.LogLauncher($"job claim failed: {ex.GetBaseException().Message}");
                }
            }

            var next = _memoryJobs.FirstOrDefault(job => job.Status == "pending");
            if (next is null)
            {
                return null;
            }

            var index = _memoryJobs.IndexOf(next);
            var claimed = next with { Status = "claimed" };
            _memoryJobs[index] = claimed;
            return claimed;
        }
    }

    public Dictionary<string, int> Stats()
    {
        var stats = new Dictionary<string, int>(StringComparer.Ordinal);
        lock (_lock)
        {
            if (_ready)
            {
                try
                {
                    using var connection = new SqliteConnection(_connectionString);
                    connection.Open();
                    using var command = connection.CreateCommand();
                    command.CommandText = "SELECT status, COUNT(*) FROM jobs GROUP BY status";
                    using var reader = command.ExecuteReader();
                    while (reader.Read())
                    {
                        stats[reader.GetString(0)] = reader.GetInt32(1);
                    }

                    return stats;
                }
                catch (Exception ex)
                {
                    AppPaths.LogLauncher($"job stats failed: {ex.GetBaseException().Message}");
                }
            }

            foreach (var group in _memoryJobs.GroupBy(job => job.Status))
            {
                stats[group.Key] = group.Count();
            }

            return stats;
        }
    }

    public bool Touch(long id)
    {
        var lease = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + (long)Lease.TotalSeconds;
        lock (_lock)
        {
            if (_ready)
            {
                try
                {
                    using var connection = new SqliteConnection(_connectionString);
                    connection.Open();
                    using var command = connection.CreateCommand();
                    command.CommandText = "UPDATE jobs SET lease_until = $lease WHERE id = $id AND status IN ('claimed','committing')";
                    command.Parameters.AddWithValue("$lease", lease);
                    command.Parameters.AddWithValue("$id", id);
                    return command.ExecuteNonQuery() == 1;
                }
                catch (Exception ex)
                {
                    AppPaths.LogLauncher($"job touch failed: {ex.GetBaseException().Message}");
                }
            }

            return _memoryJobs.Any(job => job.Id == id && (job.Status == "claimed" || job.Status == "committing"));
        }
    }

    public bool SetStatus(long id, string status)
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
                    command.CommandText = "UPDATE jobs SET status = $status WHERE id = $id AND status IN ('claimed','pending')";
                    command.Parameters.AddWithValue("$status", status);
                    command.Parameters.AddWithValue("$id", id);
                    return command.ExecuteNonQuery() == 1;
                }
                catch (Exception ex)
                {
                    AppPaths.LogLauncher($"job status failed: {ex.GetBaseException().Message}");
                }
            }

            var index = _memoryJobs.FindIndex(job => job.Id == id);
            if (index < 0)
            {
                return false;
            }

            _memoryJobs[index] = _memoryJobs[index] with { Status = status };
            return true;
        }
    }

    public bool Complete(long id, string? result)
    {
        return Settle(id, "completed", result, null);
    }

    public bool Fail(long id, string? error)
    {
        return Settle(id, "failed", null, error);
    }

    public bool Cancel(long id)
    {
        return Settle(id, "cancelled", null, null);
    }

    private bool Settle(long id, string status, string? result, string? error)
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
                    using var command = connection.CreateCommand();
                    command.CommandText = "UPDATE jobs SET status = $status, completed_at = $now, result = $result, error = $error WHERE id = $id AND status IN ('claimed','pending','committing')";
                    command.Parameters.AddWithValue("$status", status);
                    command.Parameters.AddWithValue("$now", now);
                    command.Parameters.AddWithValue("$result", (object?)result ?? DBNull.Value);
                    command.Parameters.AddWithValue("$error", (object?)error ?? DBNull.Value);
                    command.Parameters.AddWithValue("$id", id);
                    return command.ExecuteNonQuery() == 1;
                }
                catch (Exception ex)
                {
                    AppPaths.LogLauncher($"job settle failed: {ex.GetBaseException().Message}");
                }
            }

            var index = _memoryJobs.FindIndex(job => job.Id == id);
            if (index < 0)
            {
                return false;
            }

            _memoryJobs[index] = _memoryJobs[index] with { Status = status, Error = error };
            return true;
        }
    }

    public JobRecord? Get(long id)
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
                    command.CommandText = "SELECT id, text, dry, status, error, operation, preset, chat_id FROM jobs WHERE id = $id";
                    command.Parameters.AddWithValue("$id", id);
                    using var reader = command.ExecuteReader();
                    if (!reader.Read())
                    {
                        return null;
                    }

                    return new JobRecord(
                        reader.GetInt64(0),
                        reader.GetString(1),
                        reader.GetInt32(2) != 0,
                        reader.GetString(3),
                        reader.IsDBNull(4) ? null : reader.GetString(4),
                        reader.IsDBNull(5) ? "send" : reader.GetString(5),
                        reader.IsDBNull(6) ? "" : reader.GetString(6),
                        reader.IsDBNull(7) ? "" : reader.GetString(7));
                }
                catch (Exception ex)
                {
                    AppPaths.LogLauncher($"job get failed: {ex.GetBaseException().Message}");
                }
            }

            return _memoryJobs.FirstOrDefault(job => job.Id == id);
        }
    }

    public List<JobRecord> List(int limit)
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
                    command.CommandText = "SELECT id, text, dry, status, error, operation, preset, chat_id FROM jobs ORDER BY id DESC LIMIT $limit";
                    command.Parameters.AddWithValue("$limit", limit);
                    using var reader = command.ExecuteReader();
                    var result = new List<JobRecord>();
                    while (reader.Read())
                    {
                        result.Add(new JobRecord(
                            reader.GetInt64(0),
                            reader.GetString(1),
                            reader.GetInt32(2) != 0,
                            reader.GetString(3),
                            reader.IsDBNull(4) ? null : reader.GetString(4),
                            reader.IsDBNull(5) ? "send" : reader.GetString(5),
                            reader.IsDBNull(6) ? "" : reader.GetString(6),
                            reader.IsDBNull(7) ? "" : reader.GetString(7)));
                    }

                    return result;
                }
                catch (Exception ex)
                {
                    AppPaths.LogLauncher($"job list failed: {ex.GetBaseException().Message}");
                }
            }

            return _memoryJobs.TakeLast(limit).Reverse().ToList();
        }
    }

    public void Dispose()
    {
        // 连接按操作创建
    }
}
