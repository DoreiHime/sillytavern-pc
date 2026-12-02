namespace SillyTavernPC;

/// <summary>
/// 同步事件与生成任务的进程内共享入口：事件日志落 SQLite（EventStore），
/// 旧裸 TCP 代理和 Kestrel 宿主共用同一份，迁移期间行为一致。
/// </summary>
internal static class LanHub
{
    private static readonly object InitLock = new();
    private static EventStore? _store;
    private static JobStore? _jobs;
    private static ChatStore? _chats;
    internal static volatile int GenActive;

    private static readonly object PendingLock = new();
    private static string _pendingText = string.Empty;
    private static int _pendingId;

    public static EventStore Store
    {
        get
        {
            if (_store is not null)
            {
                return _store;
            }

            lock (InitLock)
            {
                _store ??= new EventStore(Path.Combine(AppPaths.DataRoot, "lan-events.db"));
                AppPaths.LogLauncher($"event store ready sqlite={_store.UsingSqlite} epoch={_store.Epoch}");
                return _store;
            }
        }
    }

    public static string Epoch => Store.Epoch;

    public static ChatStore Chats
    {
        get
        {
            if (_chats is not null)
            {
                return _chats;
            }

            lock (InitLock)
            {
                _chats ??= new ChatStore(Path.Combine(AppPaths.DataRoot, "lan-chats.db"));
                AppPaths.LogLauncher($"chat store ready sqlite={_chats.UsingSqlite}");
                return _chats;
            }
        }
    }

    public static JobStore Jobs
    {
        get
        {
            if (_jobs is not null)
            {
                return _jobs;
            }

            lock (InitLock)
            {
                _jobs ??= new JobStore(Path.Combine(AppPaths.DataRoot, "lan-jobs.db"));
                AppPaths.LogLauncher($"job store ready sqlite={_jobs.UsingSqlite}");
                return _jobs;
            }
        }
    }

    public static long Emit(string json) => Store.Emit(json);

    public static long CurrentSeq() => Store.CurrentSeq();

    public static List<(long Seq, string Json)> Since(long since) => Store.Since(since);

    public static (int Id, string Text) GetPending()
    {
        lock (PendingLock)
        {
            return (_pendingId, _pendingText);
        }
    }

    public static int SetPending(string text)
    {
        lock (PendingLock)
        {
            _pendingText = text;
            return ++_pendingId;
        }
    }

    public static bool AckPending(int id)
    {
        lock (PendingLock)
        {
            if (id == _pendingId)
            {
                _pendingText = string.Empty;
                return true;
            }

            return false;
        }
    }
}
