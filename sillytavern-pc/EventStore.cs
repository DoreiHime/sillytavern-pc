using Microsoft.Data.Sqlite;

namespace SillyTavernPC;

/// <summary>
/// 持久化事件日志：epoch + 全局 seq，SQLite 落盘；数据库不可用时退化为内存。
/// </summary>
internal sealed class EventStore : IDisposable
{
    private readonly object _lock = new();
    private readonly List<(long Seq, string Json)> _cache = new();
    private readonly string _dbPath;
    private readonly string _connectionString;
    private bool _ready;
    private string _epoch = "e0";
    private long _memorySeq;

    public EventStore(string dbPath)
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

    public string Epoch => _epoch;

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
                CREATE TABLE IF NOT EXISTS events (
                    seq        INTEGER PRIMARY KEY AUTOINCREMENT,
                    epoch      TEXT NOT NULL,
                    type       TEXT,
                    body       TEXT NOT NULL,
                    created_at INTEGER NOT NULL
                );
                CREATE TABLE IF NOT EXISTS meta (
                    key   TEXT PRIMARY KEY,
                    value TEXT NOT NULL
                );
                """;
            command.ExecuteNonQuery();

            using var readEpoch = connection.CreateCommand();
            readEpoch.CommandText = "SELECT value FROM meta WHERE key = 'epoch'";
            var existing = readEpoch.ExecuteScalar() as string;
            if (string.IsNullOrEmpty(existing))
            {
                _epoch = "e" + Guid.NewGuid().ToString("N")[..12];
                using var writeEpoch = connection.CreateCommand();
                writeEpoch.CommandText = "INSERT INTO meta (key, value) VALUES ('epoch', $epoch)";
                writeEpoch.Parameters.AddWithValue("$epoch", _epoch);
                writeEpoch.ExecuteNonQuery();
            }
            else
            {
                _epoch = existing;
            }

            _ready = true;
        }
        catch (Exception ex)
        {
            _ready = false;
            _epoch = "e0";
            AppPaths.LogLauncher($"event store fallback to memory: {ex.GetBaseException().Message}");
        }
    }

    public long Emit(string body)
    {
        var type = ExtractType(body);
        lock (_lock)
        {
            if (_ready)
            {
                try
                {
                    using var connection = new SqliteConnection(_connectionString);
                    connection.Open();
                    using var command = connection.CreateCommand();
                    command.CommandText = "INSERT INTO events (epoch, type, body, created_at) VALUES ($epoch, $type, $body, $created)";
                    command.Parameters.AddWithValue("$epoch", _epoch);
                    command.Parameters.AddWithValue("$type", type);
                    command.Parameters.AddWithValue("$body", body);
                    command.Parameters.AddWithValue("$created", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
                    command.ExecuteNonQuery();

                    using var seqCommand = connection.CreateCommand();
                    seqCommand.CommandText = "SELECT last_insert_rowid()";
                    var seq = (long)(seqCommand.ExecuteScalar() ?? 0L);
                    Cache(seq, body);
                    return seq;
                }
                catch (Exception ex)
                {
                    AppPaths.LogLauncher($"event emit failed: {ex.GetBaseException().Message}");
                }
            }

            _memorySeq++;
            Cache(_memorySeq, body);
            return _memorySeq;
        }
    }

    public long CurrentSeq()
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
                    command.CommandText = "SELECT COALESCE(MAX(seq), 0) FROM events";
                    return (long)(command.ExecuteScalar() ?? 0L);
                }
                catch (Exception ex)
                {
                    AppPaths.LogLauncher($"event seq failed: {ex.GetBaseException().Message}");
                }
            }

            return _memorySeq;
        }
    }

    public List<(long Seq, string Json)> Since(long since)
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
                    command.CommandText = "SELECT seq, body FROM events WHERE seq > $since ORDER BY seq LIMIT 1000";
                    command.Parameters.AddWithValue("$since", since);
                    using var reader = command.ExecuteReader();
                    var result = new List<(long Seq, string Json)>();
                    while (reader.Read())
                    {
                        result.Add((reader.GetInt64(0), reader.GetString(1)));
                    }

                    return result;
                }
                catch (Exception ex)
                {
                    AppPaths.LogLauncher($"event replay failed: {ex.GetBaseException().Message}");
                }
            }

            return _cache.FindAll(item => item.Seq > since);
        }
    }

    private void Cache(long seq, string body)
    {
        _cache.Add((seq, body));
        if (_cache.Count > 400)
        {
            _cache.RemoveRange(0, _cache.Count - 400);
        }
    }

    private static string ExtractType(string body)
    {
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(body);
            if (document.RootElement.TryGetProperty("type", out var type))
            {
                return type.GetString() ?? "?";
            }
        }
        catch
        {
            // 非 JSON
        }

        return "?";
    }

    public void Dispose()
    {
        // 连接按操作创建，无长期资源
    }
}
