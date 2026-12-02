using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Yarp.ReverseProxy.Configuration;

namespace SillyTavernPC;

/// <summary>
/// YARP 反向代理宿主：转发 ST 页面/资源，保留原始 Host；对 HTML 文档注入同步脚本。
/// </summary>
internal sealed class YarpHost : IAsyncDisposable
{
    private readonly int _port;
    private readonly int _stPort;
    private readonly string _buildId;
    private readonly int _kestrelPort;
    private readonly FullUiProxy _proxy;
    private WebApplication? _app;
    private int _pairFailures;
    private DateTime _pairLockedUntil = DateTime.MinValue;

    public YarpHost(int port, int stPort, string buildId, int kestrelPort, FullUiProxy proxy)
    {
        _port = port;
        _stPort = stPort;
        _buildId = buildId;
        _kestrelPort = kestrelPort;
        _proxy = proxy;
    }

    public int Port => _port;

    public bool Running => _app is not null;

    public async Task StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseKestrel(options => options.ListenAnyIP(_port));
        builder.Logging.ClearProviders();

        var routes = new[]
        {
            new RouteConfig
            {
                RouteId = "st",
                ClusterId = "st",
                Match = new RouteMatch { Path = "/{**catch-all}" },
                Transforms = new[]
                {
                    new Dictionary<string, string>
                    {
                        ["RequestHeaderOriginalHost"] = "true",
                    },
                },
            },
        };

        var clusters = new[]
        {
            new ClusterConfig
            {
                ClusterId = "st",
                Destinations = new Dictionary<string, DestinationConfig>
                {
                    ["primary"] = new DestinationConfig { Address = $"http://127.0.0.1:{_stPort}/" },
                },
            },
        };

        builder.Services.AddReverseProxy().LoadFromMemory(routes, clusters);
        var app = builder.Build();

        // 配对鉴权：未授权设备只能看到 /pair
        app.Use(async (context, next) =>
        {
            var path = context.Request.Path.Value ?? "/";
            if (path.Equals("/pair", StringComparison.OrdinalIgnoreCase)
                || path.Equals("/pair/", StringComparison.OrdinalIgnoreCase))
            {
                await HandlePairAsync(context);
                return;
            }

            var loopback = context.Connection.RemoteIpAddress is { } address
                           && System.Net.IPAddress.IsLoopback(address);
            var authorized = _proxy.IsAuthorizedRequest(context.Request.Headers.Cookie.ToString(), loopback);
            if (!authorized)
            {
                var acceptsHtml = context.Request.Headers.Accept.ToString().Contains("text/html", StringComparison.OrdinalIgnoreCase);
                if (context.Request.Path == "/" || acceptsHtml)
                {
                    context.Response.Redirect("/pair");
                    return;
                }

                context.Response.StatusCode = 401;
                return;
            }

            await next();
        });

        // 单写者：非回环客户端（手机）禁止直接写聊天文件，必须经 PC Worker
        app.Use(async (context, next) =>
        {
            var loopback = context.Connection.RemoteIpAddress is { } address
                           && System.Net.IPAddress.IsLoopback(address);
            if (!loopback && LanHub.GenActive != 0 && HttpMethods.IsPost(context.Request.Method))
            {
                var path = context.Request.Path.Value ?? string.Empty;
                if (IsChatWritePath(path))
                {
                    AppPaths.LogLauncher($"chat.write.blocked ip={context.Connection.RemoteIpAddress} path={path}");
                    context.Response.StatusCode = StatusCodes.Status200OK;
                    context.Response.ContentType = "application/json; charset=utf-8";
                    await context.Response.WriteAsync("{\"result\":\"ok\",\"deferred\":true}");
                    return;
                }
            }

            await next();
        });

        app.Use(async (context, next) =>
        {
            if (!HttpMethods.IsGet(context.Request.Method)
                || (context.Request.Path != "/" && context.Request.Path != "/index.html"))
            {
                await next();
                return;
            }

            // 让 ST 返回未压缩 HTML，才能安全注入
            context.Request.Headers.Remove("Accept-Encoding");

            var originalBody = context.Response.Body;
            using var buffer = new MemoryStream();
            context.Response.Body = buffer;

            try
            {
                await next();
            }
            finally
            {
                context.Response.Body = originalBody;
            }

            buffer.Position = 0;
            var contentType = context.Response.ContentType ?? string.Empty;
            if (context.Response.StatusCode == 200 && contentType.Contains("text/html", StringComparison.OrdinalIgnoreCase))
            {
                using var reader = new StreamReader(buffer, Encoding.UTF8);
                var html = await reader.ReadToEndAsync();
                var marker = html.LastIndexOf("</body>", StringComparison.OrdinalIgnoreCase);
                if (marker >= 0)
                {
                    html = html.Insert(marker, Injection());
                }

                var bytes = Encoding.UTF8.GetBytes(html);
                context.Response.Headers.Remove("Content-Length");
                context.Response.Headers.Remove("Transfer-Encoding");
                context.Response.Headers.Remove("Content-Encoding");
                context.Response.Headers.Remove("ETag");
                context.Response.Headers.Remove("Last-Modified");
                context.Response.Headers.CacheControl = "no-store, no-cache, must-revalidate";
                context.Response.ContentLength = bytes.Length;
                await originalBody.WriteAsync(bytes, context.RequestAborted);
                return;
            }

            await buffer.CopyToAsync(originalBody, context.RequestAborted);
        });

        app.MapReverseProxy();
        await app.StartAsync();
        _app = app;
        AppPaths.LogLauncher($"yarp.listen port={_port} -> 127.0.0.1:{_stPort} inject={_kestrelPort}");
    }

    private async Task HandlePairAsync(HttpContext context)
    {
        if (HttpMethods.IsGet(context.Request.Method))
        {
            await WritePairPageAsync(context, null);
            return;
        }

        if (!HttpMethods.IsPost(context.Request.Method))
        {
            context.Response.StatusCode = 405;
            return;
        }

        if (DateTime.UtcNow < _pairLockedUntil)
        {
            var seconds = Math.Max(1, (int)(_pairLockedUntil - DateTime.UtcNow).TotalSeconds);
            await WritePairPageAsync(context, $"尝试次数过多，{seconds} 秒后再试");
            return;
        }

        var form = await context.Request.ReadFormAsync(context.RequestAborted);
        var code = form["code"].ToString();
        if (_proxy.CheckPin(code))
        {
            _pairFailures = 0;
            var token = _proxy.CreateSessionForDevice();
            context.Response.Cookies.Append("st_remote", token, new CookieOptions
            {
                Path = "/",
                HttpOnly = true,
                SameSite = SameSiteMode.Lax,
            });
            context.Response.Redirect("/");
            return;
        }

        _pairFailures++;
        if (_pairFailures >= 5)
        {
            _pairFailures = 0;
            _pairLockedUntil = DateTime.UtcNow.AddSeconds(60);
            await WritePairPageAsync(context, "错误次数过多，锁定 60 秒");
            return;
        }

        await WritePairPageAsync(context, $"口令不对，还能试 {5 - _pairFailures} 次");
    }

    private static async Task WritePairPageAsync(HttpContext context, string? error)
    {
        var message = string.IsNullOrEmpty(error)
            ? string.Empty
            : $"<p class='err'>{System.Net.WebUtility.HtmlEncode(error)}</p>";
        var html = """
<!doctype html>
<html lang="zh-CN"><head><meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<title>SillyTavern 配对</title>
<style>
  html,body{margin:0;height:100%;background:#0d1017;color:#e6e9ef;font:16px/1.5 -apple-system,"Segoe UI","Microsoft YaHei",sans-serif}
  body{display:flex;align-items:center;justify-content:center;padding:24px}
  form{width:100%;max-width:320px;display:flex;flex-direction:column;gap:14px}
  h2{margin:0;font-size:18px}
  p{margin:0;font-size:13px;color:#8b96a8}
  .err{color:#f85149;min-height:18px}
  input{height:52px;border-radius:12px;border:1px solid #262d3d;background:#0b0f16;color:#e6e9ef;
    font:22px/1 monospace;letter-spacing:6px;text-align:center;outline:none}
  button{height:48px;border:0;border-radius:12px;background:#1f6feb;color:#fff;font-weight:600}
</style></head><body>
<form method="post" action="/pair">
  <h2>输入电脑上显示的口令</h2>
  <p>在电脑端“服务 → 设置手机配对码”里查看。</p>
  <input name="code" inputmode="numeric" autocomplete="one-time-code" maxlength="10" autofocus>
  <button type="submit">连接</button>
  __ERROR__
</form></body></html>
""";
        context.Response.ContentType = "text/html; charset=utf-8";
        context.Response.Headers.CacheControl = "no-store";
        await context.Response.WriteAsync(html.Replace("__ERROR__", message), context.RequestAborted);
    }

    private static bool IsChatWritePath(string path)
    {
        return path.Equals("/api/chats/save", StringComparison.OrdinalIgnoreCase)
               || path.Equals("/api/chats/delete", StringComparison.OrdinalIgnoreCase)
               || path.Equals("/api/chats/rename", StringComparison.OrdinalIgnoreCase)
               || path.Equals("/api/chats/import", StringComparison.OrdinalIgnoreCase);
    }

    private string Injection()
    {
        return $"<script>window.__stBuild='{_buildId}';window.__stLanPort={_kestrelPort};</script>\n"
               + $"<script>{SyncScript.Js}</script>\n"
               + $"<script>{RelayScripts.Phone}</script>\n"
               + $"<script>{LiveSyncScript.Build(false, 0)}</script>\n";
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
            // 忽略
        }

        await _app.DisposeAsync();
        _app = null;
    }
}
