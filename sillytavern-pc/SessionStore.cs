using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace SillyTavernPC;

/// <summary>
/// 每设备配对会话：SQLite 持久化 token 哈希、空闲/最长过期、撤销；数据库不可用时退化为内存会话。
/// </summary>
internal sealed class SessionStore : IDisposable
{
    private static readonly TimeSpan IdleTimeout = TimeSpan.FromDays(7);
    private static readonly TimeSpan MaxLifetime = TimeSpan.FromDays(30);

    private readonly string _dbPath;
    private readonly object _lock = new();
    private readonly Dictionary<string, (long ExpiresAt, long LastSeen)> _memory = new(StringComparer.Ordinal);
    private readonly string _connectionString;
    private bool _sqliteReady;

    public SessionStore(string dbPath)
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

    public bool UsingSqlite => _sqliteReady;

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
                CREATE TABLE IF NOT EXISTS sessions (
                    token_hash   TEXT PRIMARY KEY,
                    role         TEXT NOT NULL,
                    created_at   INTEGER NOT NULL,
                    last_seen_at INTEGER NOT NULL,
                    expires_at   INTEGER NOT NULL,
                    revoked_at   INTEGER
                );
                """;
            command.ExecuteNonQuery();
            _sqliteReady = true;
        }
        catch (Exception ex)
        {
            _sqliteReady = false;
            AppPaths.LogLauncher($"session store fallback to memory: {ex.GetBaseException().Message}");
        }
    }

    public string Create(string role)
    {
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        var hash = Hash(token);
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var expires = now + (long)MaxLifetime.TotalSeconds;

        lock (_lock)
        {
            if (_sqliteReady)
            {
                try
                {
                    using var connection = new SqliteConnection(_connectionString);
                    connection.Open();
                    using var command = connection.CreateCommand();
                    command.CommandText = """
                        INSERT INTO sessions (token_hash, role, created_at, last_seen_at, expires_at, revoked_at)
                        VALUES ($hash, $role, $created, $seen, $expires, NULL)
                        """;
                    command.Parameters.AddWithValue("$hash", hash);
                    command.Parameters.AddWithValue("$role", role);
                    command.Parameters.AddWithValue("$created", now);
                    command.Parameters.AddWithValue("$seen", now);
                    command.Parameters.AddWithValue("$expires", expires);
                    command.ExecuteNonQuery();
                    return token;
                }
                catch (Exception ex)
                {
                    AppPaths.LogLauncher($"session create failed: {ex.GetBaseException().Message}");
                }
            }

            _memory[hash] = (expires, now);
            return token;
        }
    }

    public bool Validate(string token)
    {
        if (string.IsNullOrEmpty(token))
        {
            return false;
        }

        var hash = Hash(token);
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        lock (_lock)
        {
            if (_sqliteReady)
            {
                try
                {
                    using var connection = new SqliteConnection(_connectionString);
                    connection.Open();
                    using var query = connection.CreateCommand();
                    query.CommandText = "SELECT last_seen_at, expires_at, revoked_at FROM sessions WHERE token_hash = $hash";
                    query.Parameters.AddWithValue("$hash", hash);
                    using var reader = query.ExecuteReader();
                    if (!reader.Read())
                    {
                        return false;
                    }

                    var lastSeen = reader.GetInt64(0);
                    var expires = reader.GetInt64(1);
                    var revoked = reader.IsDBNull(2) ? (long?)null : reader.GetInt64(2);
                    if (revoked is not null || now > expires || now - lastSeen > (long)IdleTimeout.TotalSeconds)
                    {
                        return false;
                    }

                    if (now - lastSeen > 60)
                    {
                        using var touch = connection.CreateCommand();
                        touch.CommandText = "UPDATE sessions SET last_seen_at = $now WHERE token_hash = $hash";
                        touch.Parameters.AddWithValue("$now", now);
                        touch.Parameters.AddWithValue("$hash", hash);
                        touch.ExecuteNonQuery();
                    }

                    return true;
                }
                catch (Exception ex)
                {
                    AppPaths.LogLauncher($"session validate failed: {ex.GetBaseException().Message}");
                }
            }

            if (!_memory.TryGetValue(hash, out var entry))
            {
                return false;
            }

            if (now > entry.ExpiresAt || now - entry.LastSeen > (long)IdleTimeout.TotalSeconds)
            {
                _memory.Remove(hash);
                return false;
            }

            _memory[hash] = (entry.ExpiresAt, now);
            return true;
        }
    }

    public void Revoke(string token)
    {
        var hash = Hash(token);
        lock (_lock)
        {
            if (_sqliteReady)
            {
                try
                {
                    using var connection = new SqliteConnection(_connectionString);
                    connection.Open();
                    using var command = connection.CreateCommand();
                    command.CommandText = "UPDATE sessions SET revoked_at = $now WHERE token_hash = $hash";
                    command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
                    command.Parameters.AddWithValue("$hash", hash);
                    command.ExecuteNonQuery();
                    return;
                }
                catch (Exception ex)
                {
                    AppPaths.LogLauncher($"session revoke failed: {ex.GetBaseException().Message}");
                }
            }

            _memory.Remove(hash);
        }
    }

    public int RevokeAll()
    {
        lock (_lock)
        {
            if (_sqliteReady)
            {
                try
                {
                    using var connection = new SqliteConnection(_connectionString);
                    connection.Open();
                    using var command = connection.CreateCommand();
                    command.CommandText = "UPDATE sessions SET revoked_at = $now WHERE revoked_at IS NULL";
                    command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
                    return command.ExecuteNonQuery();
                }
                catch (Exception ex)
                {
                    AppPaths.LogLauncher($"session revoke-all failed: {ex.GetBaseException().Message}");
                }
            }

            var count = _memory.Count;
            _memory.Clear();
            return count;
        }
    }

    public (int Total, int Active) Counts()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        lock (_lock)
        {
            if (_sqliteReady)
            {
                try
                {
                    using var connection = new SqliteConnection(_connectionString);
                    connection.Open();
                    using var command = connection.CreateCommand();
                    command.CommandText = "SELECT COUNT(*), SUM(CASE WHEN revoked_at IS NULL AND expires_at > $now THEN 1 ELSE 0 END) FROM sessions";
                    command.Parameters.AddWithValue("$now", now);
                    using var reader = command.ExecuteReader();
                    if (reader.Read())
                    {
                        var total = reader.GetInt32(0);
                        var active = reader.IsDBNull(1) ? 0 : reader.GetInt32(1);
                        return (total, active);
                    }
                }
                catch
                {
                    // 忽略
                }
            }

            return (_memory.Count, _memory.Count);
        }
    }

    private static string Hash(string token)
    {
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token))).ToLowerInvariant();
    }

    public void Dispose()
    {
        // 连接按操作创建，无长期资源
    }
}
