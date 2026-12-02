using System.Net;
using System.Net.Sockets;
using System.Text;

namespace SillyTavernPC;

/// <summary>
/// 手机远控（完整界面）：局域网反向代理到本机 SillyTavern。
/// 鉴权用 PC 端设置的自定义口令；口令留空则不做鉴权。
/// </summary>
internal sealed class FullUiProxy : IDisposable
{
    private const string CookieName = "st_remote";

    private readonly int _listenPort;
    private readonly int _targetPort;
    private readonly string _pin;
    private readonly SessionStore _store;
    private readonly object _cbLock = new();
    private readonly List<(long Seq, string Json)> _cbEvents = new();
    private string? _cbMeta;
    private long _cbSeq;
    public Func<string, Task<string>>? CoBrowseInput { get; set; }
    private readonly string _buildId = Guid.NewGuid().ToString("N")[..8];
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private int _failures;
    private DateTime _lockedUntil = DateTime.MinValue;

    public FullUiProxy(int listenPort, int targetPort, string pin)
    {
        _listenPort = listenPort;
        _targetPort = targetPort;
        _pin = pin ?? string.Empty;
        _store = new SessionStore(Path.Combine(AppPaths.DataRoot, "lan-sessions.db"));
    }

    public bool Running => _listener is not null;

    public string BuildId => _buildId;

    public int RevokeAllSessions() => _store.RevokeAll();

    public (int Total, int Active) SessionCounts() => _store.Counts();

    public bool CheckPin(string code) => string.Equals(code, _pin, StringComparison.Ordinal);

    public string CreateSessionForDevice() => _store.Create("client");

    public string SessionSelfTest()
    {
        var token = _store.Create("selftest");
        var beforeRevoke = _store.Validate(token);
        _store.Revoke(token);
        var afterRevoke = _store.Validate(token);
        var counts = _store.Counts();
        return $"{{\"sqlite\":{_store.UsingSqlite.ToString().ToLowerInvariant()},"
               + $"\"validBeforeRevoke\":{beforeRevoke.ToString().ToLowerInvariant()},"
               + $"\"validAfterRevoke\":{afterRevoke.ToString().ToLowerInvariant()},"
               + $"\"total\":{counts.Total},\"active\":{counts.Active}}}";
    }

    /// <summary>供 Kestrel 宿主复用同一套配对会话：回环放行，手机需有效 st_remote Cookie。</summary>
    public bool IsAuthorizedRequest(string? cookieHeader, bool loopback)
    {
        if (loopback || _pin.Length == 0)
        {
            return true;
        }

        if (string.IsNullOrEmpty(cookieHeader))
        {
            return false;
        }

        foreach (var cookie in cookieHeader.Split(';'))
        {
            var pair = cookie.Trim().Split('=', 2);
            if (pair.Length == 2 && pair[0].Equals(CookieName, StringComparison.Ordinal) && IsSessionValid(pair[1]))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsChatWritePath(string path)
    {
        return path.Equals("/api/chats/save", StringComparison.OrdinalIgnoreCase)
               || path.Equals("/api/chats/delete", StringComparison.OrdinalIgnoreCase)
               || path.Equals("/api/chats/rename", StringComparison.OrdinalIgnoreCase)
               || path.Equals("/api/chats/import", StringComparison.OrdinalIgnoreCase);
    }

    public Func<(byte[]? Frame, int Width, int Height, long Version)>? FrameProvider { get; set; }

    public Func<string, Task<string>>? InputHandler { get; set; }

    /// <summary>Kestrel 宿主端口；手机页面脚本用它切到新传输层，0 表示仍用旧代理。</summary>
    public int KestrelPort { get; set; }

    public int Port => _listenPort;

    public bool AuthEnabled => _pin.Length > 0;

    public void Start()
    {
        if (_listener is not null)
        {
            return;
        }

        var listener = new TcpListener(IPAddress.Any, _listenPort);
        listener.Start();
        _listener = listener;
        _cts = new CancellationTokenSource();
        _ = AcceptLoopAsync(listener, _cts.Token);
    }

    public void Dispose()
    {
        try
        {
            _cts?.Cancel();
        }
        catch
        {
            // 忽略
        }

        try
        {
            _listener?.Stop();
        }
        catch
        {
            // 忽略
        }

        _listener = null;
        _cts?.Dispose();
        _cts = null;
        _store.Dispose();
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(cancellationToken);
            }
            catch
            {
                return;
            }

            _ = HandleClientAsync(client, cancellationToken);
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken cancellationToken)
    {
        using (client)
        {
            try
            {
                client.NoDelay = true;
                await using var stream = client.GetStream();

                var head = await ReadHeadAsync(stream, cancellationToken);
                if (head is null)
                {
                    return;
                }

                var headText = Encoding.ASCII.GetString(head);
                var lines = headText.Split("\r\n");
                var parts = (lines.Length > 0 ? lines[0] : string.Empty).Split(' ');
                var method = parts.Length > 0 ? parts[0] : "GET";
                var target = parts.Length > 1 ? parts[1] : "/";

                var headers = new List<string>();
                var cookieSession = string.Empty;
                var hasUpgrade = false;
                foreach (var line in lines.Skip(1))
                {
                    if (string.IsNullOrWhiteSpace(line))
                    {
                        break;
                    }

                    headers.Add(line);
                    if (line.StartsWith("Cookie:", StringComparison.OrdinalIgnoreCase))
                    {
                        foreach (var cookie in line[7..].Split(';'))
                        {
                            var pair = cookie.Trim().Split('=', 2);
                            if (pair.Length == 2 && pair[0].Equals(CookieName, StringComparison.Ordinal))
                            {
                                cookieSession = pair[1];
                            }
                        }
                    }

                    if (line.StartsWith("Upgrade:", StringComparison.OrdinalIgnoreCase))
                    {
                        hasUpgrade = true;
                    }
                }

                var path = target.Split('?', 2)[0];
                if (path == "/" && !hasUpgrade)
                {
                    var agent = headers.FirstOrDefault(h => h.StartsWith("User-Agent:", StringComparison.OrdinalIgnoreCase)) ?? "ua=?";
                    AppPaths.LogLauncher($"page request {target} {agent[..Math.Min(agent.Length, 90)]}");
                }

                var authorized = _pin.Length == 0 || IsSessionValid(cookieSession);
                var loopbackClient = IsLoopbackClient(stream);

    if (!loopbackClient && LanHub.GenActive != 0 && method.Equals("POST", StringComparison.OrdinalIgnoreCase)
        && IsChatWritePath(path))
    {
        AppPaths.LogLauncher($"legacy chat.write.blocked path={path}");
        await WriteRawAsync(stream, 200, "OK", "application/json; charset=utf-8",
            "{\"result\":\"ok\",\"deferred\":true}", BuildCors(headers), cancellationToken);
        return;
    }

                // 内部接口 /__pc、/__sync、诊断：必须先鉴权（本机回环放行，PC 自己的页面在回环上）
                if (path.StartsWith("/__pc/", StringComparison.Ordinal)
                    || path.StartsWith("/__sync/", StringComparison.Ordinal)
                    || path.StartsWith("/__diag/", StringComparison.Ordinal)
                    || path == "/__diagnostics/sse")
                {
                    if (!authorized && !loopbackClient)
                    {
                        AppPaths.LogLauncher($"internal 401 {method} {path} from {(stream.Socket.RemoteEndPoint as IPEndPoint)?.Address}");
                        await WriteRawAsync(stream, 401, "Unauthorized", "application/json; charset=utf-8",
                            "{\"ok\":false,\"error\":\"unauthorized\"}", BuildCors(headers), cancellationToken);
                        return;
                    }

                    if (path.StartsWith("/__pc/", StringComparison.Ordinal))
                    {
                        await HandleRelayAsync(stream, method, path, target, headers, cancellationToken);
                        return;
                    }

                    if (path.StartsWith("/__sync/", StringComparison.Ordinal))
                    {
                        await HandleSyncAsync(stream, method, path, target, headers, cancellationToken);
                        return;
                    }

                    if (path == "/__diagnostics/sse")
                    {
                        await WriteRawAsync(stream, 200, "OK", "text/html; charset=utf-8",
                            DiagnosticsPage.Html, BuildCors(headers), cancellationToken);
                        return;
                    }

                    await HandleDiagnosticsAsync(stream, method, path, headers, cancellationToken);
                    return;
                }

                if (path.StartsWith("/__cb", StringComparison.Ordinal))
                {
                    if (!authorized && !loopbackClient)
                    {
                        await WriteRawAsync(stream, 401, "Unauthorized", "text/plain; charset=utf-8",
                            "需要先在配对页输入口令", string.Empty, cancellationToken);
                        return;
                    }

                    await HandleCoBrowseAsync(stream, method, path, target, headers, cancellationToken);
                    return;
                }

                if (!authorized)
                {
                    if (method.Equals("POST", StringComparison.OrdinalIgnoreCase) && path == "/pair")
                    {
                        await HandlePairAsync(stream, headers, cancellationToken);
                        return;
                    }

                    if (method.Equals("GET", StringComparison.OrdinalIgnoreCase) && (path == "/" || path == "/pair"))
                    {
                        await WritePairPageAsync(stream, string.Empty, cancellationToken);
                        return;
                    }

                    await WriteTextAsync(stream, 401, "需要口令", "text/plain; charset=utf-8",
                        "需要手机配对口令，请从电脑窗口里的地址重新打开。", cancellationToken);
                    return;
                }

                if (path == "/__version")
                {
                    await WriteRawAsync(stream, 200, "OK", "text/plain; charset=utf-8", _buildId, string.Empty, cancellationToken);
                    return;
                }

                if (path.StartsWith("/__mirror", StringComparison.Ordinal))
                {
                    await HandleMirrorAsync(stream, method, path, headers, cancellationToken);
                    return;
                }

                await ProxyAsync(stream, method, target, headers, hasUpgrade, cancellationToken);
            }
            catch
            {
                // 手机断开等
            }
        }
    }

    private bool IsSessionValid(string session)
    {
        return session.Length > 0 && _store.Validate(session);
    }

    private async Task HandlePairAsync(NetworkStream stream, List<string> headers, CancellationToken cancellationToken)
    {
        if (DateTime.UtcNow < _lockedUntil)
        {
            var seconds = Math.Max(1, (int)(_lockedUntil - DateTime.UtcNow).TotalSeconds);
            await WritePairPageAsync(stream, $"尝试次数过多，{seconds} 秒后再试", cancellationToken);
            return;
        }

        var contentLength = 0;
        foreach (var header in headers)
        {
            if (header.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
            {
                int.TryParse(header[15..].Trim(), out contentLength);
            }
        }

        if (contentLength is <= 0 or > 8192)
        {
            await WritePairPageAsync(stream, "请求无效", cancellationToken);
            return;
        }

        var buffer = new byte[contentLength];
        var read = 0;
        while (read < contentLength)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(read, contentLength - read), cancellationToken);
            if (n <= 0)
            {
                break;
            }

            read += n;
        }

        var body = Encoding.UTF8.GetString(buffer, 0, read);
        var code = ExtractFormValue(body, "code");

        if (string.Equals(code, _pin, StringComparison.Ordinal))
        {
            _failures = 0;
            var session = _store.Create("client");

            var response = "HTTP/1.1 302 Found\r\n"
                           + "Location: /\r\n"
                           + $"Set-Cookie: {CookieName}={session}; Path=/; HttpOnly; SameSite=Lax\r\n"
                           + "Content-Length: 0\r\nConnection: close\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(response), cancellationToken);
            return;
        }

        _failures++;
        if (_failures >= 5)
        {
            _failures = 0;
            _lockedUntil = DateTime.UtcNow.AddSeconds(60);
            await WritePairPageAsync(stream, "错误次数过多，锁定 60 秒", cancellationToken);
            return;
        }

        await WritePairPageAsync(stream, $"口令不对，还能试 {5 - _failures} 次", cancellationToken);
    }

    private async Task HandleRelayAsync(
        NetworkStream stream,
        string method,
        string path,
        string target,
        List<string> headers,
        CancellationToken cancellationToken)
    {
        var cors = BuildCors(headers);
        if (HasOrigin(headers) && cors.Length == 0)
        {
            await WriteRawAsync(stream, 403, "Forbidden", "text/plain; charset=utf-8", "origin not allowed", string.Empty, cancellationToken);
            return;
        }

        if (method.Equals("OPTIONS", StringComparison.OrdinalIgnoreCase))
        {
            if (HasOrigin(headers) && cors.Length == 0)
            {
                await WriteRawAsync(stream, 403, "Forbidden", "text/plain; charset=utf-8", "origin not allowed", string.Empty, cancellationToken);
                return;
            }

            await WriteRawAsync(stream, 204, "No Content", string.Empty, string.Empty, cors, cancellationToken);
            return;
        }

        if (path == "/__pc/pending" && method.Equals("GET", StringComparison.OrdinalIgnoreCase))
        {
            var pending = LanHub.GetPending();
            var json = $"{{\"id\":{pending.Id},\"text\":{System.Text.Json.JsonSerializer.Serialize(pending.Text)}}}";
            await WriteRawAsync(stream, 200, "OK", "application/json; charset=utf-8", json, cors, cancellationToken);
            return;
        }

        if (path == "/__pc/pending" && method.Equals("POST", StringComparison.OrdinalIgnoreCase))
        {
            var body = await ReadBodyAsync(stream, headers, cancellationToken);
            var text = string.Empty;
            try
            {
                using var document = System.Text.Json.JsonDocument.Parse(body);
                if (document.RootElement.TryGetProperty("text", out var value))
                {
                    text = value.GetString() ?? string.Empty;
                }
            }
            catch
            {
                // 非法 JSON 按空处理
            }

            if (string.IsNullOrWhiteSpace(text))
            {
                await WriteRawAsync(stream, 400, "Bad Request", "application/json; charset=utf-8",
                    "{\"ok\":false}", cors, cancellationToken);
                return;
            }

            var id = LanHub.SetPending(text.Trim());

            AppPaths.LogLauncher($"pc.pending id={id} chars={text.Length} dry={body.Contains("\"dry\":true", StringComparison.Ordinal)}");

            await WriteRawAsync(stream, 200, "OK", "application/json; charset=utf-8",
                $"{{\"ok\":true,\"id\":{id}}}", cors, cancellationToken);
            return;
        }

        if (path == "/__pc/ack" && method.Equals("GET", StringComparison.OrdinalIgnoreCase))
        {
            var query = target.Contains('?') ? target[(target.IndexOf('?') + 1)..] : string.Empty;
            var id = 0;
            foreach (var pair in query.Split('&'))
            {
                var parts = pair.Split('=', 2);
                if (parts.Length == 2 && parts[0] == "id")
                {
                    int.TryParse(parts[1], out id);
                }
            }

            LanHub.AckPending(id);

            AppPaths.LogLauncher($"pc.ack id={id}");
            await WriteRawAsync(stream, 200, "OK", "application/json; charset=utf-8",
                "{\"ok\":true}", cors, cancellationToken);
            return;
        }

        await WriteRawAsync(stream, 404, "Not Found", "text/plain; charset=utf-8", "not found", cors, cancellationToken);
    }

    private static async Task<string> ReadBodyAsync(NetworkStream stream, List<string> headers, CancellationToken cancellationToken)
    {
        var length = 0;
        foreach (var header in headers)
        {
            if (header.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
            {
                int.TryParse(header[15..].Trim(), out length);
            }
        }

        if (length is <= 0 or > 33_554_432)
        {
            return string.Empty;
        }

        var buffer = new byte[length];
        var read = 0;
        while (read < length)
        {
            var count = await stream.ReadAsync(buffer.AsMemory(read, length - read), cancellationToken);
            if (count <= 0)
            {
                break;
            }

            read += count;
        }

        return Encoding.UTF8.GetString(buffer, 0, read);
    }

    private static async Task WriteRawAsync(
        NetworkStream stream,
        int status,
        string reason,
        string contentType,
        string body,
        string extraHeaders,
        CancellationToken cancellationToken)
    {
        var payload = Encoding.UTF8.GetBytes(body);
        var head = $"HTTP/1.1 {status} {reason}\r\n";
        if (contentType.Length > 0)
        {
            head += $"Content-Type: {contentType}\r\n";
        }

        head += extraHeaders;
        head += $"Content-Length: {payload.Length}\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head), cancellationToken);
        if (payload.Length > 0)
        {
            await stream.WriteAsync(payload, cancellationToken);
        }
    }

    private static bool IsLoopbackClient(NetworkStream stream)
    {
        try
        {
            return stream.Socket.RemoteEndPoint is IPEndPoint endpoint && IPAddress.IsLoopback(endpoint.Address);
        }
        catch
        {
            return false;
        }
    }

    private async Task HandleCoBrowseAsync(
        NetworkStream stream,
        string method,
        string path,
        string target,
        List<string> headers,
        CancellationToken cancellationToken)
    {
        const string cors = "Access-Control-Allow-Origin: *\r\n"
                            + "Access-Control-Allow-Methods: GET, POST, OPTIONS\r\n"
                            + "Access-Control-Allow-Headers: Content-Type\r\n";

        if (method.Equals("OPTIONS", StringComparison.OrdinalIgnoreCase))
        {
            await WriteRawAsync(stream, 204, "No Content", string.Empty, string.Empty, cors, cancellationToken);
            return;
        }

        if (path == "/__cb" || path == "/__cb/")
        {
            await WriteRawAsync(stream, 200, "OK", "text/html; charset=utf-8", CoBrowse.Page, string.Empty, cancellationToken);
            return;
        }

        if (path == "/__cb/lib.js")
        {
            var file = Path.Combine(AppContext.BaseDirectory, "assets", "rrweb.umd.cjs");
            if (!File.Exists(file))
            {
                await WriteRawAsync(stream, 404, "Not Found", "text/plain; charset=utf-8", "rrweb missing", string.Empty, cancellationToken);
                return;
            }

            var bytes = await File.ReadAllBytesAsync(file, cancellationToken);
            var head = "HTTP/1.1 200 OK\r\nContent-Type: text/javascript; charset=utf-8\r\n"
                       + $"Content-Length: {bytes.Length}\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(head), cancellationToken);
            await stream.WriteAsync(bytes, cancellationToken);
            return;
        }

        if (path == "/__cb/record" && method.Equals("POST", StringComparison.OrdinalIgnoreCase))
        {
            if (!IsLoopbackClient(stream))
            {
                await WriteRawAsync(stream, 403, "Forbidden", "text/plain; charset=utf-8", "local only", cors, cancellationToken);
                return;
            }

            var body = await ReadBodyAsync(stream, headers, cancellationToken);
            var added = 0;
            try
            {
                using var document = System.Text.Json.JsonDocument.Parse(body);
                if (document.RootElement.ValueKind == System.Text.Json.JsonValueKind.Array)
                {
                    lock (_cbLock)
                    {
                        foreach (var element in document.RootElement.EnumerateArray())
                        {
                            var raw = element.GetRawText();
                            var type = element.TryGetProperty("type", out var typeValue) ? typeValue.GetInt32() : 0;

                            if (type == 4)
                            {
                                _cbMeta = raw;
                                _cbSeq++;
                                _cbEvents.Add((_cbSeq, raw));
                            }
                            else if (type == 2)
                            {
                                // 新的完整快照：从它开始重建，避免旧增量事件丢失基准
                                _cbEvents.Clear();
                                if (_cbMeta is not null)
                                {
                                    _cbSeq++;
                                    _cbEvents.Add((_cbSeq, _cbMeta));
                                }

                                _cbSeq++;
                                _cbEvents.Add((_cbSeq, raw));
                            }
                            else
                            {
                                _cbSeq++;
                                _cbEvents.Add((_cbSeq, raw));
                                if (_cbEvents.Count > 6000)
                                {
                                    _cbEvents.RemoveAt(1);
                                }
                            }

                            added++;
                        }
                    }
                }
            }
            catch
            {
                // 非法批次忽略
            }

            await WriteRawAsync(stream, 200, "OK", "application/json; charset=utf-8",
                $"{{\"ok\":true,\"n\":{added}}}", cors, cancellationToken);
            if (added == 0 || body.Length > 1_000_000)
            {
                AppPaths.LogLauncher($"cb record bytes={body.Length} added={added}");
            }
            return;
        }

        if (path == "/__cb/stats")
        {
            int count;
            string first = string.Empty;
            lock (_cbLock)
            {
                count = _cbEvents.Count;
                if (count > 0)
                {
                    first = _cbEvents[0].Json.Length > 160 ? _cbEvents[0].Json[..160] : _cbEvents[0].Json;
                }
            }

            var json = $"{{\"count\":{count},\"first\":{System.Text.Json.JsonSerializer.Serialize(first)}}}";
            await WriteRawAsync(stream, 200, "OK", "application/json; charset=utf-8", json, cors, cancellationToken);
            return;
        }

        if (path == "/__cb/events" && method.Equals("GET", StringComparison.OrdinalIgnoreCase))
        {
            long since = 0;
            var query = target.Contains('?') ? target[(target.IndexOf('?') + 1)..] : string.Empty;
            foreach (var pair in query.Split('&'))
            {
                var parts = pair.Split('=', 2);
                if (parts.Length == 2 && parts[0] == "since")
                {
                    long.TryParse(parts[1], out since);
                }
            }

            var wantsGzip = headers.Any(h => h.StartsWith("Accept-Encoding:", StringComparison.OrdinalIgnoreCase)
                                             && h.Contains("gzip", StringComparison.OrdinalIgnoreCase))
                               && !target.Contains("nogzip=1", StringComparison.OrdinalIgnoreCase);

            var head = "HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nCache-Control: no-store\r\n"
                       + (wantsGzip ? "Content-Encoding: gzip\r\n" : string.Empty)
                       + "Access-Control-Allow-Origin: *\r\nX-Accel-Buffering: no\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(head), cancellationToken);

            System.IO.Compression.GZipStream? gzip = null;
            Stream outStream = stream;
            if (wantsGzip)
            {
                gzip = new System.IO.Compression.GZipStream(stream, System.IO.Compression.CompressionLevel.Fastest, leaveOpen: true);
                outStream = gzip;
            }

            long sent = since;
            var lastPing = DateTime.UtcNow;
            try
            {
                while (!cancellationToken.IsCancellationRequested)
                {
                    List<(long Seq, string Json)> batch;
                    lock (_cbLock)
                    {
                        batch = _cbEvents.FindAll(item => item.Seq > sent);
                    }

                    foreach (var (seq, json) in batch)
                    {
                        var payload = $"id: {seq}\ndata: {json}\n\n";
                        await outStream.WriteAsync(Encoding.UTF8.GetBytes(payload), cancellationToken);
                        sent = seq;
                    }

                    if (gzip is not null)
                    {
                        await gzip.FlushAsync(cancellationToken);
                    }

                    if ((DateTime.UtcNow - lastPing).TotalSeconds >= 10)
                    {
                        await outStream.WriteAsync(Encoding.ASCII.GetBytes(": ping\n\n"), cancellationToken);
                        if (gzip is not null)
                        {
                            await gzip.FlushAsync(cancellationToken);
                        }

                        lastPing = DateTime.UtcNow;
                    }

                    await Task.Delay(150, cancellationToken);
                }
            }
            catch
            {
                // 断开
            }
            finally
            {
                gzip?.Dispose();
            }

            return;
        }

        if (path == "/__cb/input" && method.Equals("POST", StringComparison.OrdinalIgnoreCase))
        {
            var body = await ReadBodyAsync(stream, headers, cancellationToken);
            if (body.Contains("\"op\":\"eval\"", StringComparison.Ordinal) && !IsLoopbackClient(stream))
            {
                await WriteRawAsync(stream, 403, "Forbidden", "application/json; charset=utf-8",
                    "{\"ok\":false}", cors, cancellationToken);
                return;
            }

            var result = CoBrowseInput is null ? "{\"ok\":false}" : await CoBrowseInput(body);
            await WriteRawAsync(stream, 200, "OK", "application/json; charset=utf-8", result, string.Empty, cancellationToken);
            return;
        }

        await WriteRawAsync(stream, 404, "Not Found", "text/plain; charset=utf-8", "not found", string.Empty, cancellationToken);
    }

    private string BuildCors(List<string> headers)
    {
        var originHeader = headers.FirstOrDefault(h => h.StartsWith("Origin:", StringComparison.OrdinalIgnoreCase));
        if (originHeader is null)
        {
            return string.Empty;
        }

        var origin = originHeader[7..].Trim();
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri))
        {
            return string.Empty;
        }

        var allowed = uri.Port == _listenPort
                      || uri.Port == _targetPort
                      || (IPAddress.TryParse(uri.Host, out var address) && IPAddress.IsLoopback(address));
        if (!allowed)
        {
            return string.Empty;
        }

        return $"Access-Control-Allow-Origin: {origin}\r\nVary: Origin\r\n"
               + "Access-Control-Allow-Methods: GET, POST, OPTIONS\r\n"
               + "Access-Control-Allow-Headers: Content-Type, Last-Event-ID\r\n";
    }

    private static bool HasOrigin(List<string> headers)
    {
        return headers.Any(h => h.StartsWith("Origin:", StringComparison.OrdinalIgnoreCase));
    }

    private static async Task WriteSseAsync(NetworkStream stream, string evt, string json, CancellationToken cancellationToken)
    {
        var payload = $"event: {evt}\ndata: {json}\n\n";
        await stream.WriteAsync(Encoding.UTF8.GetBytes(payload), cancellationToken);
        await stream.FlushAsync(cancellationToken);
    }

    private async Task HandleDiagnosticsAsync(
        NetworkStream stream,
        string method,
        string path,
        List<string> headers,
        CancellationToken cancellationToken)
    {
        var cors = BuildCors(headers);
        if (HasOrigin(headers) && cors.Length == 0)
        {
            await WriteRawAsync(stream, 403, "Forbidden", "text/plain; charset=utf-8", "origin not allowed", string.Empty, cancellationToken);
            return;
        }

        if (path == "/__diag/sse" && method.Equals("GET", StringComparison.OrdinalIgnoreCase))
        {
            var remote = (stream.Socket.RemoteEndPoint as IPEndPoint)?.Address?.ToString() ?? "?";
            AppPaths.LogLauncher($"diag.connect ip={remote}");
            var head = "HTTP/1.1 200 OK\r\n"
                       + "Content-Type: text/event-stream\r\n"
                       + "Cache-Control: no-store\r\n"
                       + cors
                       + "X-Accel-Buffering: no\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(head), cancellationToken);

            var started = DateTime.UtcNow;
            var seq = 0;
            try
            {
                await WriteSseAsync(stream, "hello", $"{{\"build\":\"{_buildId}\",\"seq\":0}}", cancellationToken);
                while (!cancellationToken.IsCancellationRequested)
                {
                    await Task.Delay(1000, cancellationToken);
                    seq++;
                    var json = $"{{\"seq\":{seq},\"time\":{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()},\"uptime\":{(int)(DateTime.UtcNow - started).TotalSeconds}}}";
                    await WriteSseAsync(stream, "tick", json, cancellationToken);
                }
            }
            catch (Exception ex)
            {
                AppPaths.LogLauncher($"diag.disconnect ip={remote} reason={ex.GetType().Name}");
            }

            return;
        }

        await WriteRawAsync(stream, 404, "Not Found", "text/plain; charset=utf-8", "not found", cors, cancellationToken);
    }

    private async Task HandleSyncAsync(
        NetworkStream stream,
        string method,
        string path,
        string target,
        List<string> headers,
        CancellationToken cancellationToken)
    {
        var cors = BuildCors(headers);
        if (HasOrigin(headers) && cors.Length == 0)
        {
            await WriteRawAsync(stream, 403, "Forbidden", "text/plain; charset=utf-8", "origin not allowed", string.Empty, cancellationToken);
            return;
        }

        if (method.Equals("OPTIONS", StringComparison.OrdinalIgnoreCase))
        {
            if (HasOrigin(headers) && cors.Length == 0)
            {
                await WriteRawAsync(stream, 403, "Forbidden", "text/plain; charset=utf-8", "origin not allowed", string.Empty, cancellationToken);
                return;
            }

            await WriteRawAsync(stream, 204, "No Content", string.Empty, string.Empty, cors, cancellationToken);
            return;
        }

        if (path == "/__sync/emit" && method.Equals("POST", StringComparison.OrdinalIgnoreCase))
        {
            var body = await ReadBodyAsync(stream, headers, cancellationToken);
            if (string.IsNullOrWhiteSpace(body) || body.Length > 4_000_000)
            {
                await WriteRawAsync(stream, 400, "Bad Request", "application/json; charset=utf-8", "{\"ok\":false}", cors, cancellationToken);
                return;
            }

            var seq = LanHub.Emit(body);

            var type = "?";
            try
            {
                using var parsed = System.Text.Json.JsonDocument.Parse(body);
                if (parsed.RootElement.TryGetProperty("type", out var typeProp))
                {
                    type = typeProp.GetString() ?? "?";
                }
            }
            catch
            {
                // 非 JSON 也照样存，只影响日志类型
            }

            AppPaths.LogLauncher($"sync.emit seq={seq} type={type} bytes={body.Length}");

            await WriteRawAsync(stream, 200, "OK", "application/json; charset=utf-8",
                $"{{\"ok\":true,\"seq\":{seq}}}", cors, cancellationToken);
            return;
        }

        if (path == "/__sync/events" && method.Equals("GET", StringComparison.OrdinalIgnoreCase))
        {
            var query = target.Contains('?') ? target[(target.IndexOf('?') + 1)..] : string.Empty;
            long since = -1;
            foreach (var pair in query.Split('&'))
            {
                var parts = pair.Split('=', 2);
                if (parts.Length == 2 && parts[0] == "since")
                {
                    long.TryParse(parts[1], out since);
                }
            }

            long lastEventId = -1;
            var lastEventHeader = headers.FirstOrDefault(h => h.StartsWith("Last-Event-ID:", StringComparison.OrdinalIgnoreCase));
            if (lastEventHeader is not null)
            {
                long.TryParse(lastEventHeader[15..].Trim(), out lastEventId);
            }

            if (lastEventId >= 0)
            {
                since = lastEventId;
            }

            var currentSeq = LanHub.CurrentSeq();

            if (since < 0)
            {
                // 没有 since 也没有 Last-Event-ID：只接新事件，不回放历史
                since = currentSeq;
            }

            var remote = (stream.Socket.RemoteEndPoint as IPEndPoint)?.Address?.ToString() ?? "?";
            AppPaths.LogLauncher($"sync.connect ip={remote} since={since} lastId={lastEventId}");

            var head = "HTTP/1.1 200 OK\r\n"
                       + "Content-Type: text/event-stream\r\n"
                       + "Cache-Control: no-cache, no-store, no-transform\r\n"
                       + cors
                       + "X-Accel-Buffering: no\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(head), cancellationToken);
            await WriteSseAsync(stream, "hello", $"{{\"build\":\"{_buildId}\",\"epoch\":\"{LanHub.Epoch}\",\"seq\":{currentSeq}}}", cancellationToken);

            var lastPing = DateTime.UtcNow;
            try
            {
                while (!cancellationToken.IsCancellationRequested)
                {
                    var batch = LanHub.Since(since);

                    foreach (var (seq, json) in batch)
                    {
                        var payload = $"id: {seq}\ndata: {json}\n\n";
                        await stream.WriteAsync(Encoding.UTF8.GetBytes(payload), cancellationToken);
                        await stream.FlushAsync(cancellationToken);
                        since = seq;
                    }

                    if ((DateTime.UtcNow - lastPing).TotalSeconds >= 10)
                    {
                        var beat = $"{{\"time\":{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()},\"seq\":{since}}}";
                        await WriteSseAsync(stream, "heartbeat", beat, cancellationToken);
                        lastPing = DateTime.UtcNow;
                    }

                    await Task.Delay(200, cancellationToken);
                }
            }
            catch (Exception ex)
            {
                AppPaths.LogLauncher($"sync.writefail ip={remote} since={since} reason={ex.GetType().Name}:{ex.Message}");
            }
            finally
            {
                AppPaths.LogLauncher($"sync.disconnect ip={remote} since={since}");
            }

            return;
        }

        await WriteRawAsync(stream, 404, "Not Found", "text/plain; charset=utf-8", "not found", cors, cancellationToken);
    }

    private async Task HandleMirrorAsync(
        NetworkStream stream,
        string method,
        string path,
        List<string> headers,
        CancellationToken cancellationToken)
    {
        if (path == "/__mirror" || path == "/__mirror/")
        {
            await WriteRawAsync(stream, 200, "OK", "text/html; charset=utf-8", MirrorPage.Html, string.Empty, cancellationToken);
            return;
        }

        if (path == "/__mirror/stream")
        {
            await StreamMirrorAsync(stream, cancellationToken);
            return;
        }

        if (path == "/__mirror/frame" && method.Equals("GET", StringComparison.OrdinalIgnoreCase))
        {
            var (frame, width, height, _) = FrameProvider?.Invoke() ?? (null, 0, 0, 0);
            if (frame is null || frame.Length == 0)
            {
                await WriteRawAsync(stream, 204, "No Content", string.Empty, string.Empty,
                    $"X-Screen-W: {width}\r\nX-Screen-H: {height}\r\n", cancellationToken);
                return;
            }

            var head = "HTTP/1.1 200 OK\r\nContent-Type: image/jpeg\r\n"
                       + $"X-Screen-W: {width}\r\nX-Screen-H: {height}\r\n"
                       + $"Content-Length: {frame.Length}\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(head), cancellationToken);
            await stream.WriteAsync(frame, cancellationToken);
            return;
        }

        if (path == "/__mirror/input" && method.Equals("POST", StringComparison.OrdinalIgnoreCase))
        {
            var body = await ReadBodyAsync(stream, headers, cancellationToken);
            var result = InputHandler is null ? "{\"ok\":false}" : await InputHandler(body);
            await WriteRawAsync(stream, 200, "OK", "application/json; charset=utf-8", result, string.Empty, cancellationToken);
            return;
        }

        await WriteRawAsync(stream, 404, "Not Found", "text/plain; charset=utf-8", "not found", string.Empty, cancellationToken);
    }

    private async Task StreamMirrorAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        var head = "HTTP/1.1 200 OK\r\n"
                   + "Content-Type: multipart/x-mixed-replace; boundary=frame\r\n"
                   + "Cache-Control: no-store\r\nConnection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head), cancellationToken);

        long lastVersion = -1;
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var (frame, _, _, version) = FrameProvider?.Invoke() ?? (null, 0, 0, 0);
                if (frame is not null && frame.Length > 0 && version != lastVersion)
                {
                    lastVersion = version;
                    var header = $"--frame\r\nContent-Type: image/jpeg\r\nContent-Length: {frame.Length}\r\n\r\n";
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(header), cancellationToken);
                    await stream.WriteAsync(frame, cancellationToken);
                    await stream.WriteAsync(Encoding.ASCII.GetBytes("\r\n"), cancellationToken);
                }

                await Task.Delay(25, cancellationToken);
            }
        }
        catch
        {
            // 手机端断开
        }
    }

    private async Task ProxyAsync(
        NetworkStream clientStream,
        string method,
        string target,
        List<string> headers,
        bool hasUpgrade,
        CancellationToken cancellationToken)
    {
        var path = target.Split('?', 2)[0];
        var isHtmlPage = method.Equals("GET", StringComparison.OrdinalIgnoreCase)
                         && (path == "/" || path.Equals("/index.html", StringComparison.OrdinalIgnoreCase));
        var isCssPage = method.Equals("GET", StringComparison.OrdinalIgnoreCase)
                        && path.EndsWith(".css", StringComparison.OrdinalIgnoreCase);

        using var upstream = new TcpClient();
        await upstream.ConnectAsync(IPAddress.Loopback, _targetPort, cancellationToken);
        await using var upstreamStream = upstream.GetStream();

        var builder = new StringBuilder();
        builder.Append(method).Append(' ').Append(target).Append(" HTTP/1.1\r\n");
        foreach (var header in headers)
        {
            var lower = header.ToLowerInvariant();
            if (lower.StartsWith("connection:") || lower.StartsWith("proxy-connection:"))
            {
                continue;
            }

            if ((isHtmlPage || isCssPage) && lower.StartsWith("accept-encoding:"))
            {
                continue;
            }

            // 过滤掉我们自己的会话 cookie，其余（SillyTavern 的 session）原样转发
            if (lower.StartsWith("cookie:"))
            {
                var kept = header[7..]
                    .Split(';')
                    .Select(item => item.Trim())
                    .Where(item => !item.StartsWith(CookieName + "=", StringComparison.Ordinal))
                    .ToList();
                if (kept.Count > 0)
                {
                    builder.Append("Cookie: ").Append(string.Join("; ", kept)).Append("\r\n");
                }

                continue;
            }

            builder.Append(header).Append("\r\n");
        }

        if (isHtmlPage || isCssPage)
        {
            builder.Append("Accept-Encoding: identity\r\n");
        }

        if (!hasUpgrade)
        {
            builder.Append("Connection: close\r\n");
        }

        builder.Append("\r\n");
        await upstreamStream.WriteAsync(Encoding.ASCII.GetBytes(builder.ToString()), cancellationToken);

        if (isHtmlPage && !hasUpgrade)
        {
            await ProxyPageWithSyncInjectionAsync(clientStream, upstreamStream, path, cancellationToken);
            return;
        }

        if (isCssPage && !hasUpgrade)
        {
            await ProxyCssAsync(clientStream, upstreamStream, path, cancellationToken);
            return;
        }

        var up = PumpAsync(clientStream, upstreamStream, cancellationToken);

        var first = new byte[8192];
        var read = await upstreamStream.ReadAsync(first, cancellationToken);
        if (read > 0)
        {
            LogRequest(method, path, first, read);
            await clientStream.WriteAsync(first.AsMemory(0, read), cancellationToken);
        }

        var down = PumpAsync(upstreamStream, clientStream, cancellationToken);
        await Task.WhenAny(up, down);
    }

    private async Task ProxyCssAsync(
        NetworkStream clientStream,
        NetworkStream upstreamStream,
        string path,
        CancellationToken cancellationToken)
    {
        var head = await ReadHeadAsync(upstreamStream, cancellationToken);
        if (head is null)
        {
            return;
        }

        var headText = Encoding.ASCII.GetString(head);
        using var buffer = new MemoryStream();
        await upstreamStream.CopyToAsync(buffer, cancellationToken);
        var body = buffer.ToArray();

        if (statusOk(headText) && headText.Contains("text/css", StringComparison.OrdinalIgnoreCase))
        {
            var text = Encoding.UTF8.GetString(body);
            text = text.Replace("http://127.0.0.1:8001", string.Empty)
                       .Replace("http://localhost:8001", string.Empty);
            body = Encoding.UTF8.GetBytes(text);
        }

        var lines = headText.Split("\r\n");
        var outHead = new StringBuilder();
        outHead.Append(lines[0]).Append("\r\n");
        foreach (var line in lines.Skip(1))
        {
            if (string.IsNullOrWhiteSpace(line)
                || line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)
                || line.StartsWith("Transfer-Encoding:", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            outHead.Append(line).Append("\r\n");
        }

        outHead.Append("Content-Length: ").Append(body.Length).Append("\r\n");
        outHead.Append("Connection: close\r\n\r\n");
        await clientStream.WriteAsync(Encoding.ASCII.GetBytes(outHead.ToString()), cancellationToken);
        await clientStream.WriteAsync(body, cancellationToken);
    }

    private static bool statusOk(string headText)
    {
        var first = headText.Split("\r\n")[0];
        return first.Contains(" 200 ", StringComparison.Ordinal);
    }

    private async Task ProxyPageWithSyncInjectionAsync(
        NetworkStream clientStream,
        NetworkStream upstreamStream,
        string path,
        CancellationToken cancellationToken)
    {
        var head = await ReadHeadAsync(upstreamStream, cancellationToken);
        if (head is null)
        {
            return;
        }

        var headText = Encoding.ASCII.GetString(head);
        var statusLine = headText.Split("\r\n")[0];
        LogRequest("GET", path, head, head.Length);

        using var buffer = new MemoryStream();
        await upstreamStream.CopyToAsync(buffer, cancellationToken);
        var body = buffer.ToArray();

        var isChunked = headText.Contains("Transfer-Encoding: chunked", StringComparison.OrdinalIgnoreCase);
        var isOk = statusLine.Contains(" 200 ", StringComparison.Ordinal);
        var isHtml = headText.Contains("Content-Type: text/html", StringComparison.OrdinalIgnoreCase);
        var injectedPage = false;

        if (isOk && isHtml && !isChunked && body.Length > 0)
        {
            var text = Encoding.UTF8.GetString(body);
            var marker = text.LastIndexOf("</body>", StringComparison.OrdinalIgnoreCase);
            if (marker >= 0)
            {
                var injected = text.Insert(marker, $"<script>window.__stBuild='{_buildId}';window.__stLanPort={KestrelPort};</script>\n<script>{SyncScript.Js}</script>\n<script>{RelayScripts.Phone}</script>\n<script>{LiveSyncScript.Build(false, 0)}</script>\n");
                body = Encoding.UTF8.GetBytes(injected);
                injectedPage = true;
            }

            var lines = headText.Split("\r\n");
            var outHead = new StringBuilder();
            outHead.Append(lines[0]).Append("\r\n");
            foreach (var line in lines.Skip(1))
            {
                if (string.IsNullOrWhiteSpace(line)
                    || line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)
                    || line.StartsWith("Transfer-Encoding:", StringComparison.OrdinalIgnoreCase)
                    || line.StartsWith("Cache-Control:", StringComparison.OrdinalIgnoreCase)
                    || line.StartsWith("Pragma:", StringComparison.OrdinalIgnoreCase)
                    || line.StartsWith("Expires:", StringComparison.OrdinalIgnoreCase)
                    || line.StartsWith("ETag:", StringComparison.OrdinalIgnoreCase)
                    || line.StartsWith("Last-Modified:", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                outHead.Append(line).Append("\r\n");
            }

            outHead.Append("Cache-Control: no-store, no-cache, must-revalidate\r\n");
            outHead.Append("Pragma: no-cache\r\n");
            outHead.Append("Content-Length: ").Append(body.Length).Append("\r\n");
            outHead.Append("Connection: close\r\n\r\n");
            await clientStream.WriteAsync(Encoding.ASCII.GetBytes(outHead.ToString()), cancellationToken);
            await clientStream.WriteAsync(body, cancellationToken);
            AppPaths.LogLauncher($"page injected build={_buildId} chunked={isChunked} status200={isOk} html={isHtml} len={body.Length}");
            return;
        }

        AppPaths.LogLauncher($"page raw chunked={isChunked} status200={isOk} html={isHtml} len={body.Length}");
        await clientStream.WriteAsync(head, cancellationToken);
        await clientStream.WriteAsync(body, cancellationToken);
    }

    private static void LogRequest(string method, string path, byte[] headBuffer, int length)
    {
        try
        {
            var text = Encoding.ASCII.GetString(headBuffer, 0, Math.Min(length, 120));
            var statusLine = text.Split("\r\n")[0];
            var status = statusLine.Split(' ').Length > 1 ? statusLine.Split(' ')[1] : "?";
            if (path.StartsWith("/api", StringComparison.OrdinalIgnoreCase)
                || path == "/"
                || path == "/pair")
            {
                AppPaths.LogLauncher($"proxy {method} {path} -> {status}");
            }
        }
        catch
        {
            // 日志失败忽略
        }
    }

    private static string ExtractFormValue(string body, string key)
    {
        foreach (var pair in body.Split('&'))
        {
            var parts = pair.Split('=', 2);
            if (parts.Length == 2 && Uri.UnescapeDataString(parts[0]) == key)
            {
                return Uri.UnescapeDataString(parts[1].Replace('+', ' '));
            }
        }

        return string.Empty;
    }

    private async Task WritePairPageAsync(NetworkStream stream, string message, CancellationToken cancellationToken)
    {
        var error = string.IsNullOrEmpty(message)
            ? string.Empty
            : $"<p class='err'>{WebUtility.HtmlEncode(message)}</p>";

        var html = """
<!doctype html>
<html lang="zh-CN">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<title>SillyTavern 配对</title>
<style>
  html,body{margin:0;height:100%;background:#0d1017;color:#e6e9ef;
    font:16px/1.5 -apple-system,"Segoe UI","Microsoft YaHei",sans-serif}
  body{display:flex;align-items:center;justify-content:center;padding:24px}
  form{width:100%;max-width:320px;display:flex;flex-direction:column;gap:14px}
  h2{margin:0 0 6px;font-size:18px}
  p{margin:0;font-size:13px;color:#8b96a8}
  .err{color:#f85149;min-height:18px}
  input{height:52px;border-radius:12px;border:1px solid #262d3d;background:#0b0f16;color:#e6e9ef;
    font:22px/1 monospace;letter-spacing:6px;text-align:center;outline:none}
  button{height:48px;border:0;border-radius:12px;background:#1f6feb;color:#fff;font:16px/1 inherit;font-weight:600}
</style>
</head>
<body>
<form method="post" action="/pair">
  <h2>输入电脑上显示的口令</h2>
  <p>在电脑端“服务 → 设置手机配对码”里查看；留空表示没有口令。</p>
  <input name="code" inputmode="numeric" autocomplete="one-time-code" maxlength="12" autofocus>
  <button type="submit">连接</button>
  __ERROR__
</form>
</body>
</html>
""";

        var page = html.Replace("__ERROR__", error);
        await WriteTextAsync(stream, 200, "OK", "text/html; charset=utf-8", page, cancellationToken);
    }

    private static async Task WriteTextAsync(
        NetworkStream stream,
        int status,
        string reason,
        string contentType,
        string body,
        CancellationToken cancellationToken)
    {
        var payload = Encoding.UTF8.GetBytes(body);
        var head = $"HTTP/1.1 {status} {reason}\r\nContent-Type: {contentType}\r\n"
                   + $"Content-Length: {payload.Length}\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head), cancellationToken);
        await stream.WriteAsync(payload, cancellationToken);
    }

    private static async Task PumpAsync(NetworkStream from, NetworkStream to, CancellationToken cancellationToken)
    {
        var buffer = new byte[32768];
        try
        {
            while (true)
            {
                var read = await from.ReadAsync(buffer, cancellationToken);
                if (read <= 0)
                {
                    return;
                }

                await to.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            }
        }
        catch
        {
            // 任一端关闭
        }
    }

    private static async Task<byte[]?> ReadHeadAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        var buffer = new List<byte>(4096);
        var single = new byte[1];
        while (buffer.Count < 32768)
        {
            var n = await stream.ReadAsync(single, cancellationToken);
            if (n <= 0)
            {
                return buffer.Count > 0 ? buffer.ToArray() : null;
            }

            buffer.Add(single[0]);
            var count = buffer.Count;
            if (count >= 4
                && buffer[count - 4] == 13 && buffer[count - 3] == 10
                && buffer[count - 2] == 13 && buffer[count - 1] == 10)
            {
                return buffer.ToArray();
            }
        }

        return null;
    }
}
