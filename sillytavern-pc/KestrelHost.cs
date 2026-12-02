using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace SillyTavernPC;

/// <summary>
/// 内置 Kestrel 宿主：承载新的诊断、同步与生成任务端点，逐步替代手写裸 TCP HTTP。
/// 与旧代理共享 LanHub 状态与配对会话，便于迁移期间双端并存。
/// </summary>
internal sealed class KestrelHost : IAsyncDisposable
{
    private readonly int _port;
    private readonly string _buildId;
    private static readonly string InstanceId = Guid.NewGuid().ToString("N")[..12];
    private readonly FullUiProxy _proxy;
    private readonly int[] _extraAllowedPorts;
    private WebApplication? _app;
    private int _diagActive;
    private int _syncActive;
    private int _genActive;
    private long? _genJobId;
    private DateTimeOffset _genAt;

    public KestrelHost(int port, string buildId, FullUiProxy proxy, int[]? extraAllowedPorts = null)
    {
        _port = port;
        _buildId = buildId;
        _proxy = proxy;
        _extraAllowedPorts = extraAllowedPorts ?? Array.Empty<int>();
    }

    public int Port => _port;

    public bool Running => _app is not null;

    public async Task StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseKestrel(options => options.ListenAnyIP(_port));
        builder.Logging.ClearProviders();

        var app = builder.Build();
        MapDiagnostics(app);
        MapSync(app);
        MapPending(app);
        MapJobs(app);
        MapChats(app);

        await app.StartAsync();
        _app = app;
        AppPaths.LogLauncher($"kestrel.listen port={_port} build={_buildId}");
    }

    private void MapDiagnostics(WebApplication app)
    {
        app.MapGet("/health", () => Results.Text("ok", "text/plain"));
        app.MapGet("/__version", () => Results.Text(_buildId, "text/plain"));
        app.MapGet("/__instance", (HttpContext context) =>
        {
            AddCors(context);
            return Results.Text(InstanceId, "text/plain");
        });
        app.MapGet("/__health", (HttpContext context) =>
        {
            if (!Loopback(context))
            {
                return Results.StatusCode(403);
            }

            var sessions = _proxy.SessionCounts();
            return Results.Json(new
            {
                build = _buildId,
                epoch = LanHub.Epoch,
                seq = LanHub.CurrentSeq(),
                eventsSqlite = LanHub.Store.UsingSqlite,
                jobs = LanHub.Jobs.Stats(),
                sessions = new { total = sessions.Total, active = sessions.Active },
                diagActive = _diagActive,
                syncActive = _syncActive,
                at = DateTimeOffset.UtcNow,
            });
        });
        app.MapGet("/__diag/connections", (HttpContext context) =>
        {
            if (!Authorized(context))
            {
                return Results.StatusCode(401);
            }

            return Results.Json(new { diagActive = _diagActive, syncActive = _syncActive, at = DateTimeOffset.UtcNow });
        });
        app.MapMethods("/__gen/state", new[] { "GET", "OPTIONS" }, (HttpContext context) =>
        {
            AddCors(context);
            if (HttpMethods.IsOptions(context.Request.Method))
            {
                return Results.StatusCode(204);
            }

            if (!Authorized(context))
            {
                return Results.StatusCode(401);
            }

            var lastJob = LanHub.Jobs.List(1).FirstOrDefault();
            if (_genActive != 0 && lastJob is { Status: "completed" or "failed" or "cancelled" }) { _genActive = 0; _genJobId = null; }
            if (_genActive != 0 && _genAt != default && (DateTimeOffset.UtcNow - _genAt) > TimeSpan.FromMinutes(10)) { _genActive = 0; _genJobId = null; }
            var activeJob = lastJob is { Status: "claimed" or "committing" } ? lastJob : null;
            var active = _genActive != 0 || activeJob != null;
            var jobId = _genActive != 0 ? _genJobId : activeJob?.Id;
            return Results.Json(new { active, jobId, at = DateTimeOffset.UtcNow });
        });
        app.MapMethods("/__gen/report", new[] { "POST", "OPTIONS" }, async (HttpContext context) =>
        {
            AddCors(context);
            if (HttpMethods.IsOptions(context.Request.Method))
            {
                return Results.StatusCode(204);
            }

            if (!Loopback(context))
            {
                return Results.StatusCode(403);
            }

            using var reader = new StreamReader(context.Request.Body);
            var body = await reader.ReadToEndAsync(context.RequestAborted);
            var active = false;
            long? jobId = null;
            try
            {
                using var parsed = JsonDocument.Parse(body);
                if (parsed.RootElement.TryGetProperty("active", out var activeProp))
                {
                    active = activeProp.ValueKind == JsonValueKind.True;
                }

                if (parsed.RootElement.TryGetProperty("jobId", out var jobProp) && jobProp.TryGetInt64(out var id))
                {
                    jobId = id;
                }
            }
            catch
            {
                return Results.BadRequest(new { ok = false });
            }

            _genActive = active ? 1 : 0;
            _genAt = DateTimeOffset.UtcNow;
            LanHub.GenActive = _genActive;
            _genJobId = active ? jobId : null;
            return Results.Ok(new { ok = true });
        });
        app.MapGet("/__sync/state", (HttpContext context) =>
        {
            if (!Authorized(context))
            {
                return Results.StatusCode(401);
            }

            return Results.Ok(new { epoch = LanHub.Epoch, seq = LanHub.CurrentSeq() });
        });
        app.MapGet("/__sessions/selftest", (HttpContext context) =>
        {
            var loopback = context.Connection.RemoteIpAddress is { } address && System.Net.IPAddress.IsLoopback(address);
            if (!loopback)
            {
                return Results.StatusCode(403);
            }

            return Results.Text(_proxy.SessionSelfTest(), "application/json");
        });
        app.MapPost("/__sessions/revoke", (HttpContext context) =>
        {
            if (!Loopback(context))
            {
                return Results.StatusCode(403);
            }

            var count = _proxy.RevokeAllSessions();
            AppPaths.LogLauncher($"sessions.revoke count={count}");
            return Results.Ok(new { ok = true, count });
        });
        app.MapGet("/__diagnostics/sse", () => Results.Content(DiagnosticsPage.Html, "text/html; charset=utf-8"));

        app.MapGet("/__diag/sse", async (HttpContext context) =>
        {
            var remote = context.Connection.RemoteIpAddress?.ToString() ?? "?";
            var cid = context.Request.Query["cid"].ToString();
            AppPaths.LogLauncher($"kestrel.diag.connect ip={remote} cid={cid}");
            Interlocked.Increment(ref _diagActive);
            context.Response.ContentType = "text/event-stream";
            context.Response.Headers.CacheControl = "no-cache, no-store, no-transform";
            context.Response.Headers["X-Accel-Buffering"] = "no";
            await context.Response.StartAsync(context.RequestAborted);

            var started = DateTime.UtcNow;
            var seq = 0;
            try
            {
                await WriteEventAsync(context, "hello", $"{{\"build\":\"{_buildId}\",\"seq\":0}}");
                while (!context.RequestAborted.IsCancellationRequested)
                {
                    await Task.Delay(1000, context.RequestAborted);
                    seq++;
                    var json = $"{{\"seq\":{seq},\"time\":{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()},\"uptime\":{(int)(DateTime.UtcNow - started).TotalSeconds}}}";
                    await WriteEventAsync(context, "tick", json);
                }
            }
            catch (OperationCanceledException)
            {
                // 手机断开
            }
            catch (Exception ex)
            {
                AppPaths.LogLauncher($"kestrel.diag.disconnect ip={remote} reason={ex.GetType().Name}");
            }
            finally
            {
                Interlocked.Decrement(ref _diagActive);
            }
        });
    }

    private void MapSync(WebApplication app)
    {
        app.MapMethods("/__sync/emit", new[] { "POST", "OPTIONS" }, async (HttpContext context) =>
        {
            AddCors(context);
            if (HttpMethods.IsOptions(context.Request.Method))
            {
                if (context.Request.Headers.Origin.Count > 0
                    && !context.Response.Headers.ContainsKey("Access-Control-Allow-Origin"))
                {
                    return Results.StatusCode(403);
                }

                return Results.NoContent();
            }

            if (!Authorized(context))
            {
                return Results.StatusCode(401);
            }

            using var reader = new StreamReader(context.Request.Body);
            var body = await reader.ReadToEndAsync(context.RequestAborted);
            if (string.IsNullOrWhiteSpace(body) || body.Length > 4_000_000)
            {
                return Results.BadRequest(new { ok = false });
            }

            var seq = LanHub.Emit(body);
            var type = "?";
            try
            {
                using var parsed = JsonDocument.Parse(body);
                if (parsed.RootElement.TryGetProperty("type", out var typeProp))
                {
                    type = typeProp.GetString() ?? "?";
                }
            }
            catch
            {
                // 只影响日志
            }

            AppPaths.LogLauncher($"kestrel.sync.emit seq={seq} type={type} bytes={body.Length}");
            return Results.Ok(new { ok = true, seq });
        });

        app.MapGet("/__sync/events", async (HttpContext context) =>
        {
            if (!Authorized(context))
            {
                context.Response.StatusCode = 401;
                return;
            }

            long since = -1;
            if (long.TryParse(context.Request.Query["since"], out var querySince))
            {
                since = querySince;
            }

            long lastEventId = -1;
            if (long.TryParse(context.Request.Headers["Last-Event-ID"], out var headerSince))
            {
                lastEventId = headerSince;
            }

            if (lastEventId >= 0)
            {
                since = lastEventId;
            }

            var currentSeq = LanHub.CurrentSeq();
            if (since < 0)
            {
                since = currentSeq;
            }

            var remote = context.Connection.RemoteIpAddress?.ToString() ?? "?";
            var cid = context.Request.Query["cid"].ToString();
            AppPaths.LogLauncher($"kestrel.sync.connect ip={remote} cid={cid} since={since} lastId={lastEventId}");

            AddCors(context);
            context.Response.ContentType = "text/event-stream";
            context.Response.Headers.CacheControl = "no-cache, no-store, no-transform";
            context.Response.Headers["X-Accel-Buffering"] = "no";
            await context.Response.StartAsync(context.RequestAborted);

            var lastPing = DateTime.UtcNow;
            var lastAuthCheck = DateTime.UtcNow;
            Interlocked.Increment(ref _syncActive);
            try
            {
                await WriteEventAsync(context, "hello", $"{{\"build\":\"{_buildId}\",\"epoch\":\"{LanHub.Epoch}\",\"seq\":{currentSeq}}}");
                while (!context.RequestAborted.IsCancellationRequested)
                {
                    foreach (var (seq, json) in LanHub.Since(since))
                    {
                        var payload = $"id: {seq}\ndata: {json}\n\n";
                        await context.Response.WriteAsync(payload, context.RequestAborted);
                        await context.Response.Body.FlushAsync(context.RequestAborted);
                        since = seq;
                    }

                    if ((DateTime.UtcNow - lastPing).TotalSeconds >= 10)
                    {
                        var beat = $"{{\"time\":{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()},\"seq\":{since}}}";
                        await WriteEventAsync(context, "heartbeat", beat);
                        lastPing = DateTime.UtcNow;
                    }

                    if ((DateTime.UtcNow - lastAuthCheck).TotalSeconds >= 2)
                    {
                        lastAuthCheck = DateTime.UtcNow;
                        if (!Authorized(context))
                        {
                            AppPaths.LogLauncher($"kestrel.sync.revoked ip={remote} cid={cid}");
                            break;
                        }
                    }

                    await Task.Delay(200, context.RequestAborted);
                }
            }
            catch (OperationCanceledException)
            {
                // 断开
            }
            finally
            {
                Interlocked.Decrement(ref _syncActive);
                AppPaths.LogLauncher($"kestrel.sync.disconnect ip={remote} cid={cid} since={since}");
            }
        });
    }

    private void MapPending(WebApplication app)
    {
        app.MapGet("/__pc/pending", (HttpContext context) =>
        {
            if (!Authorized(context))
            {
                return Results.StatusCode(401);
            }

            AddCors(context);
            var pending = LanHub.GetPending();
            return Results.Ok(new { id = pending.Id, text = pending.Text });
        });

        app.MapMethods("/__pc/pending", new[] { "POST", "OPTIONS" }, async (HttpContext context) =>
        {
            AddCors(context);
            if (HttpMethods.IsOptions(context.Request.Method))
            {
                if (context.Request.Headers.Origin.Count > 0
                    && !context.Response.Headers.ContainsKey("Access-Control-Allow-Origin"))
                {
                    return Results.StatusCode(403);
                }

                return Results.NoContent();
            }

            if (!Authorized(context))
            {
                return Results.StatusCode(401);
            }
            using var reader = new StreamReader(context.Request.Body);
            var body = await reader.ReadToEndAsync(context.RequestAborted);
            var text = string.Empty;
            try
            {
                using var parsed = JsonDocument.Parse(body);
                if (parsed.RootElement.TryGetProperty("text", out var textProp))
                {
                    text = textProp.GetString() ?? string.Empty;
                }
            }
            catch
            {
                // 非法 JSON 按空处理
            }

            if (string.IsNullOrWhiteSpace(text))
            {
                return Results.BadRequest(new { ok = false });
            }

            var id = LanHub.SetPending(text.Trim());
            AppPaths.LogLauncher($"kestrel.pc.pending id={id} chars={text.Length} dry={body.Contains("\"dry\":true", StringComparison.Ordinal)}");
            return Results.Ok(new { ok = true, id });
        });

        app.MapGet("/__pc/ack", (HttpContext context) =>
        {
            if (!Authorized(context))
            {
                return Results.StatusCode(401);
            }

            AddCors(context);
            var id = 0;
            int.TryParse(context.Request.Query["id"], out id);
            LanHub.AckPending(id);
            AppPaths.LogLauncher($"kestrel.pc.ack id={id}");
            return Results.Ok(new { ok = true });
        });
    }

    private void MapJobs(WebApplication app)
    {
        app.MapMethods("/__jobs/submit", new[] { "POST", "OPTIONS" }, async (HttpContext context) =>
        {
            AddCors(context);
            if (HttpMethods.IsOptions(context.Request.Method))
            {
                if (context.Request.Headers.Origin.Count > 0
                    && !context.Response.Headers.ContainsKey("Access-Control-Allow-Origin"))
                {
                    return Results.StatusCode(403);
                }

                return Results.NoContent();
            }

            if (!Authorized(context))
            {
                return Results.StatusCode(401);
            }

            using var reader = new StreamReader(context.Request.Body);
            var body = await reader.ReadToEndAsync(context.RequestAborted);
            var text = string.Empty;
            var dry = false;
            var operation = "send";
            var preset = "";
            var chatId = "";
            string? key = null;
            try
            {
                using var parsed = JsonDocument.Parse(body);
                if (parsed.RootElement.TryGetProperty("text", out var textProp))
                {
                    text = textProp.GetString() ?? string.Empty;
                }

                if (parsed.RootElement.TryGetProperty("dry", out var dryProp))
                {
                    dry = dryProp.ValueKind == JsonValueKind.True;
                }

                if (parsed.RootElement.TryGetProperty("operation", out var opProp))
                {
                    operation = opProp.GetString() ?? "send";
                }

                                if (parsed.RootElement.TryGetProperty("preset", out var presetProp))
                {
                    preset = presetProp.GetString() ?? "";
                }
                if (parsed.RootElement.TryGetProperty("chatId", out var chatProp))
                {
                    chatId = chatProp.GetString() ?? "";
                }

                if (parsed.RootElement.TryGetProperty("idempotencyKey", out var keyProp))
                {
                    key = keyProp.GetString();
                }
            }
            catch
            {
                return Results.BadRequest(new { ok = false });
            }

            var textOptional = operation is "regenerate" or "impersonate" or "continue";
            if (string.IsNullOrWhiteSpace(text) && !textOptional)
            {
                return Results.BadRequest(new { ok = false });
            }

            var (id, created) = LanHub.Jobs.Submit(text.Trim(), dry, key, operation, preset, chatId);
            AppPaths.LogLauncher($"job.submit id={id} created={created} dry={dry} op={operation} preset={preset} chat={chatId} chars={text.Length}");
            if (created)
            {
                LanHub.Emit($"{{\"type\":\"job.submitted\",\"id\":{id},\"dry\":{(dry ? "true" : "false")}}}");
            }

            return Results.Ok(new { ok = true, id, created });
        });

        app.MapGet("/__jobs/next", (HttpContext context) =>
        {
            if (!Loopback(context))
            {
                return Results.StatusCode(403);
            }

            AddCors(context);
            var job = LanHub.Jobs.ClaimNext();
            if (job is null)
            {
                return Results.NoContent();
            }

            AppPaths.LogLauncher($"job.claim id={job.Id} dry={job.Dry}");
            LanHub.Emit($"{{\"type\":\"job.claimed\",\"id\":{job.Id},\"dry\":{(job.Dry ? "true" : "false")}}}");
            return Results.Json(new { id = job.Id, text = job.Text, dry = job.Dry, status = job.Status, operation = job.Operation, preset = job.Preset, chatId = job.ChatId });
        });

        app.MapMethods("/__jobs/{id:long}/complete", new[] { "POST", "OPTIONS" }, async (HttpContext context, long id) =>
        {
            AddCors(context);
            if (HttpMethods.IsOptions(context.Request.Method))
            {
                return Results.NoContent();
            }

            if (!Loopback(context))
            {
                return Results.StatusCode(403);
            }

            using var reader = new StreamReader(context.Request.Body);
            var body = await reader.ReadToEndAsync(context.RequestAborted);
            var result = string.Empty;
            try
            {
                using var parsed = JsonDocument.Parse(body);
                if (parsed.RootElement.TryGetProperty("result", out var resultProp))
                {
                    result = resultProp.GetString() ?? string.Empty;
                }
            }
            catch
            {
                // 允许空 body
            }

            var ok = LanHub.Jobs.Complete(id, result);
            AppPaths.LogLauncher($"job.complete id={id} ok={ok}");
            if (ok)
            {
                LanHub.Emit($"{{\"type\":\"job.completed\",\"id\":{id}}}");
            }

            return Results.Ok(new { ok });
        });

        app.MapMethods("/__jobs/{id:long}/fail", new[] { "POST", "OPTIONS" }, async (HttpContext context, long id) =>
        {
            AddCors(context);
            if (HttpMethods.IsOptions(context.Request.Method))
            {
                return Results.NoContent();
            }

            if (!Loopback(context))
            {
                return Results.StatusCode(403);
            }

            using var reader = new StreamReader(context.Request.Body);
            var body = await reader.ReadToEndAsync(context.RequestAborted);
            var error = string.Empty;
            try
            {
                using var parsed = JsonDocument.Parse(body);
                if (parsed.RootElement.TryGetProperty("error", out var errorProp))
                {
                    error = errorProp.GetString() ?? string.Empty;
                }
            }
            catch
            {
                // 允许空 body
            }

            var ok = LanHub.Jobs.Fail(id, error);
            AppPaths.LogLauncher($"job.fail id={id} ok={ok} reason={error}");
            if (ok)
            {
                LanHub.Emit($"{{\"type\":\"job.failed\",\"id\":{id}}}");
            }

            return Results.Ok(new { ok });
        });

        app.MapPost("/__jobs/{id:long}/heartbeat", (HttpContext context, long id) =>
        {
            if (!Loopback(context))
            {
                return Results.StatusCode(403);
            }

            var ok = LanHub.Jobs.Touch(id);
            return Results.Ok(new { ok });
        });

        app.MapPost("/__jobs/{id:long}/committing", (HttpContext context, long id) =>
        {
            if (!Loopback(context))
            {
                return Results.StatusCode(403);
            }

            var ok = LanHub.Jobs.SetStatus(id, "committing");
            AppPaths.LogLauncher($"job.committing id={id} ok={ok}");
            if (ok)
            {
                LanHub.Emit($"{{\"type\":\"job.committing\",\"id\":{id}}}");
            }

            return Results.Ok(new { ok });
        });

        app.MapGet("/__jobs/status/{id:long}", (HttpContext context, long id) =>
        {
            if (!Authorized(context))
            {
                return Results.StatusCode(401);
            }

            AddCors(context);
            var job = LanHub.Jobs.Get(id);
            if (job is null)
            {
                return Results.NotFound();
            }

            return Results.Json(new { id = job.Id, status = job.Status, dry = job.Dry, error = job.Error, operation = job.Operation, preset = job.Preset, chatId = job.ChatId });
        });

        app.MapPost("/__jobs/{id:long}/cancel", (HttpContext context, long id) =>
        {
            if (!Authorized(context))
            {
                return Results.StatusCode(401);
            }

            AddCors(context);
            var ok = LanHub.Jobs.Cancel(id);
            AppPaths.LogLauncher($"job.cancel id={id} ok={ok}");
            if (ok)
            {
                LanHub.Emit($"{{\"type\":\"job.cancelled\",\"id\":{id}}}");
            }

            return Results.Ok(new { ok });
        });

        app.MapGet("/__jobs/list", (HttpContext context) =>
        {
            if (!Loopback(context))
            {
                return Results.StatusCode(403);
            }

            AddCors(context);
            return Results.Json(LanHub.Jobs.List(20));
        });
    }

    private void MapChats(WebApplication app)
    {
        app.MapPost("/__chat/commit", async (HttpContext context) =>
        {
            if (!Loopback(context))
            {
                return Results.StatusCode(403);
            }

            string chatId = string.Empty;
            string hash = string.Empty;
            var messageCount = -1;
            bool? lastIsUser = null;
            try
            {
                using var reader = new StreamReader(context.Request.Body);
                var body = await reader.ReadToEndAsync(context.RequestAborted);
                using var parsed = JsonDocument.Parse(body);
                chatId = parsed.RootElement.GetProperty("chatId").GetString() ?? string.Empty;
                hash = parsed.RootElement.GetProperty("hash").GetString() ?? string.Empty;
                if (parsed.RootElement.TryGetProperty("messageCount", out var mcProp) && mcProp.TryGetInt32(out var mc))
                {
                    messageCount = mc;
                }
                if (parsed.RootElement.TryGetProperty("lastIsUser", out var luProp)
                    && (luProp.ValueKind == JsonValueKind.True || luProp.ValueKind == JsonValueKind.False))
                {
                    lastIsUser = luProp.ValueKind == JsonValueKind.True;
                }
            }
            catch
            {
                return Results.BadRequest(new { error = "invalid body" });
            }

            if (string.IsNullOrEmpty(chatId) || string.IsNullOrEmpty(hash))
            {
                return Results.BadRequest(new { error = "chatId/hash required" });
            }

            var (revision, changed) = LanHub.Chats.Commit(chatId, hash);
            long seq = 0;
            if (changed)
            {
                seq = LanHub.Emit(JsonSerializer.Serialize(new { type = "chat.committed", chatId, revision, messageCount, lastIsUser }));
                LanHub.Chats.AttachSeq(chatId, revision, seq);
            }

            AppPaths.LogLauncher($"chat.commit id={chatId} rev={revision} changed={changed} seq={seq}");
            return Results.Ok(new { ok = true, revision, changed, seq });
        });

        app.MapPost("/__settings/commit", async (HttpContext context) =>
        {
            if (!Loopback(context))
            {
                return Results.StatusCode(403);
            }

            using var reader = new StreamReader(context.Request.Body);
            var body = await reader.ReadToEndAsync(context.RequestAborted);
            string changesJson;
            var origin = "unknown";
            var reload = false;
            try
            {
                using var parsed = JsonDocument.Parse(body);
                if (!parsed.RootElement.TryGetProperty("changes", out var changes) || changes.ValueKind != JsonValueKind.Object)
                {
                    return Results.BadRequest(new { error = "changes required" });
                }

                changesJson = changes.GetRawText();
                if (parsed.RootElement.TryGetProperty("origin", out var originProp))
                {
                    origin = originProp.GetString() ?? "unknown";
                }
                if (parsed.RootElement.TryGetProperty("reload", out var reloadProp) && reloadProp.ValueKind == JsonValueKind.True)
                {
                    reload = true;
                }
            }
            catch
            {
                return Results.BadRequest(new { error = "invalid body" });
            }

            var (revision, changed) = LanHub.Chats.Commit("settings:global", body);
            long seq = 0;
            if (changed || reload)
            {
                seq = LanHub.Emit($"{{\"type\":\"settings.changed\",\"revision\":{revision},\"origin\":\"{origin}\",\"reload\":{(reload ? "true" : "false")},\"changes\":{changesJson}}}");
                LanHub.Chats.AttachSeq("settings:global", revision, seq);
            }

            AppPaths.LogLauncher($"settings.commit rev={revision} changed={changed} seq={seq}");
            return Results.Ok(new { ok = true, revision, changed, seq });
        });

        app.MapGet("/__chat/snapshot", async (HttpContext context) =>
        {
            if (!Authorized(context))
            {
                return Results.StatusCode(401);
            }

            var chatId = context.Request.Query["chatId"].ToString();
            var state = LanHub.Chats.Get(chatId);
            if (state is null)
            {
                return Results.NotFound();
            }

            var parts = chatId.Split("::");
            if (parts.Length != 3)
            {
                return Results.BadRequest(new { error = "bad chatId" });
            }

            var root = Path.GetFullPath(Path.Combine(AppPaths.DataRoot, "st", "data"));
            var path = Path.GetFullPath(Path.Combine(root, parts[0], "chats", parts[1], parts[2]));
            if (!path.StartsWith(root, StringComparison.OrdinalIgnoreCase) || !File.Exists(path))
            {
                return Results.NotFound();
            }

            var messages = new List<JsonElement>();
            try
            {
                var lines = await File.ReadAllLinesAsync(path, context.RequestAborted);
                foreach (var line in lines)
                {
                    if (string.IsNullOrWhiteSpace(line))
                    {
                        continue;
                    }

                    try
                    {
                        using var document = JsonDocument.Parse(line);
                        messages.Add(document.RootElement.Clone());
                    }
                    catch
                    {
                        // 跳过坏行
                    }

                    if (messages.Count >= 500)
                    {
                        break;
                    }
                }
            }
            catch (Exception ex)
            {
                return Results.Problem($"snapshot read failed: {ex.GetBaseException().Message}");
            }

            return Results.Json(new { chatId, revision = state.Value.Revision, messages });
        });

        app.MapGet("/__chat/state", (HttpContext context) =>
        {
            if (!Loopback(context))
            {
                return Results.StatusCode(403);
            }

            var chatId = context.Request.Query["chatId"].ToString();
            var state = LanHub.Chats.Get(chatId);
            if (state is null)
            {
                return Results.NotFound();
            }

            return Results.Ok(new { chatId, revision = state.Value.Revision, hash = state.Value.Hash, lastSeq = state.Value.LastSeq });
        });
    }

    private static bool Loopback(HttpContext context)
    {
        return context.Connection.RemoteIpAddress is { } address && System.Net.IPAddress.IsLoopback(address);
    }

    private bool Authorized(HttpContext context)
    {
        var loopback = context.Connection.RemoteIpAddress is { } address && System.Net.IPAddress.IsLoopback(address);
        return _proxy.IsAuthorizedRequest(context.Request.Headers.Cookie.ToString(), loopback);
    }

    private void AddCors(HttpContext context)
    {
        var origin = context.Request.Headers.Origin.ToString();
        if (string.IsNullOrEmpty(origin))
        {
            return;
        }

        if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri))
        {
            return;
        }

        var allowed = uri.Port == _port
                      || uri.Port == _proxy.Port
                      || _extraAllowedPorts.Contains(uri.Port)
                      || (System.Net.IPAddress.TryParse(uri.Host, out var address) && System.Net.IPAddress.IsLoopback(address));
        if (!allowed)
        {
            return;
        }

        context.Response.Headers["Access-Control-Allow-Origin"] = origin;
        context.Response.Headers["Access-Control-Allow-Credentials"] = "true";
        context.Response.Headers["Vary"] = "Origin";
        context.Response.Headers["Access-Control-Allow-Methods"] = "GET, POST, OPTIONS";
        context.Response.Headers["Access-Control-Allow-Headers"] = "Content-Type, Last-Event-ID";
    }

    private static async Task WriteEventAsync(HttpContext context, string name, string json)
    {
        var payload = $"event: {name}\ndata: {json}\n\n";
        await context.Response.WriteAsync(payload, context.RequestAborted);
        await context.Response.Body.FlushAsync(context.RequestAborted);
    }

    public async ValueTask DisposeAsync()
    {
        if (_app is null)
        {
            return;
        }

        try
        {
            await _app.StopAsync();
        }
        catch
        {
            // 关闭超时忽略
        }

        await _app.DisposeAsync();
        _app = null;
    }
}
