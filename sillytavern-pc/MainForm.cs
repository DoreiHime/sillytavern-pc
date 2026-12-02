using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace SillyTavernPC;

internal sealed class MainForm : Form
{
    private readonly ServerManager _server = new();
    private readonly WebView2 _web = new();
    private bool _chatMasked;
    private readonly Panel _overlay = new();
    private readonly Panel _content = new();
    private readonly Label _status = new();
    private readonly List<string> _uiUrls = new();
    private readonly List<string> _uiLabels = new();
    private FullUiProxy? _fullUi;
    private KestrelHost? _kestrel;
    private YarpHost? _yarp;
    private FileSystemWatcher? _chatWatcher;
    private DateTime _lastReloadRequest = DateTime.MinValue;
    private DateTime _lastInteraction = DateTime.MinValue;
    private MenuStrip _menu = null!;
    private ToolStripMenuItem _uiStartItem = null!;
    private ToolStripMenuItem _uiStopItem = null!;
    private bool _closing;
    private bool _uiReady;

    public MainForm()
    {
        Text = "SillyTavern";
        MinimumSize = new Size(900, 620);
        Size = new Size(1440, 920);
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Color.FromArgb(17, 19, 24);
        KeyPreview = true;

        try
        {
            Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        }
        catch
        {
            // 没有图标也能跑
        }

        BuildMenu();
        BuildOverlay();

        _web.Dock = DockStyle.Fill;
        _web.Visible = false;
        _web.DefaultBackgroundColor = Color.FromArgb(17, 19, 24);

        _content.Dock = DockStyle.Fill;
        _content.Controls.Add(_web);
        _content.Controls.Add(_overlay);

        // WinForms 按控件集合倒序做停靠：最后加入的菜单栏先占顶部，内容容器再填剩余区域
        Controls.Add(_content);
        Controls.Add(_menu);
        MainMenuStrip = _menu;

        RestoreWindowState();
        MouseDown += (_, _) => _lastInteraction = DateTime.UtcNow;
    }

    private bool _screencast;

    private void EnsureScreencast()
    {
        if (_screencast || _web.IsDisposed)
        {
            return;
        }

        try
        {
            BeginInvoke(new Action(StartScreencast));
        }
        catch
        {
            // 窗口已关闭
        }
    }

    private async void StartScreencast()
    {
        if (_screencast || _web.CoreWebView2 is null)
        {
            return;
        }

        _screencast = true;
        try
        {
            var core = _web.CoreWebView2;
            var receiver = core.GetDevToolsProtocolEventReceiver("Page.screencastFrame");
            receiver.DevToolsProtocolEventReceived += OnScreencastFrame;
            await core.CallDevToolsProtocolMethodAsync(
                "Page.startScreencast",
                "{\"format\":\"jpeg\",\"quality\":62,\"maxWidth\":1600,\"everyNthFrame\":1}");
            AppPaths.LogLauncher("screencast on");
        }
        catch (Exception ex)
        {
            _screencast = false;
            AppPaths.LogLauncher($"screencast failed: {ex.Message}");
        }
    }

    private void OnScreencastFrame(object? sender, Microsoft.Web.WebView2.Core.CoreWebView2DevToolsProtocolEventReceivedEventArgs e)
    {
        try
        {
            using var document = JsonDocument.Parse(e.ParameterObjectAsJson);
            var root = document.RootElement;
            var data = root.GetProperty("data").GetString();
            var session = root.GetProperty("sessionId").GetInt32();
            var metadata = root.GetProperty("metadata");
            var width = metadata.GetProperty("deviceWidth").GetInt32();
            var height = metadata.GetProperty("deviceHeight").GetInt32();
            if (!string.IsNullOrEmpty(data))
            {
                ScreenRelay.Set(Convert.FromBase64String(data), width, height);
            }

            _ = _web.CoreWebView2?.CallDevToolsProtocolMethodAsync(
                "Page.screencastFrameAck",
                $"{{\"sessionId\":{session}}}");
        }
        catch
        {
            // 单帧失败忽略
        }
    }

    private Task<string> HandleCoBrowseInputAsync(string json)
    {
        var completion = new TaskCompletionSource<string>();
        try
        {
            BeginInvoke(new Action(async () =>
            {
                try
                {
                    completion.SetResult(await DispatchCoBrowseAsync(json));
                }
                catch (Exception ex)
                {
                    AppPaths.LogLauncher($"cobrowse input failed: {ex.Message}");
                    completion.SetResult("{\"ok\":false}");
                }
            }));
        }
        catch
        {
            completion.SetResult("{\"ok\":false}");
        }

        return completion.Task;
    }

    private double _dragX;
    private double _dragY;

    private async Task<string> DispatchCoBrowseAsync(string json)
    {
        var core = _web.CoreWebView2;
        if (core is null)
        {
            return "{\"ok\":false}";
        }

        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var op = root.TryGetProperty("op", out var opValue) ? opValue.GetString() : string.Empty;
        var selLog = root.TryGetProperty("sel", out var selLogValue) ? selLogValue.GetString() : string.Empty;
        AppPaths.LogLauncher($"cb input {op} {selLog}");

        if (op == "eval")
        {
            var code = root.TryGetProperty("js", out var jsValue) ? jsValue.GetString() ?? "''" : "''";
            var resultJson = await core.ExecuteScriptAsync(code);
            return "{\"ok\":true,\"r\":" + resultJson + "}";
        }
        var selector = root.TryGetProperty("sel", out var selValue) ? selValue.GetString() ?? string.Empty : string.Empty;
        var selectorJson = JsonSerializer.Serialize(selector);

        if (op == "focus")
        {
            await core.ExecuteScriptAsync($"(function(){{var e=document.querySelector({selectorJson});if(e&&e.focus)e.focus();return true;}})()");
            return "{\"ok\":true}";
        }

        if (op == "value")
        {
            var text = root.TryGetProperty("text", out var textValue) ? textValue.GetString() ?? string.Empty : string.Empty;
            var textJson = JsonSerializer.Serialize(text);
            await core.ExecuteScriptAsync(
                $"(function(){{var e=document.querySelector({selectorJson});if(!e)return false;"
                + $"if(e.isContentEditable){{e.innerText={textJson};}}else{{e.value={textJson};}}"
                + "e.dispatchEvent(new Event('input',{bubbles:true}));return true;})()");
            return "{\"ok\":true}";
        }

        if (op == "key")
        {
            var key = root.TryGetProperty("key", out var keyValue) ? keyValue.GetString() ?? "Enter" : "Enter";
            var virtualKey = key switch
            {
                "Enter" => 13,
                "Tab" => 9,
                "Backspace" => 8,
                "Escape" => 27,
                _ => 0,
            };
            var payload = new Dictionary<string, object>
            {
                ["type"] = "keyDown",
                ["key"] = key,
                ["code"] = key,
                ["windowsVirtualKeyCode"] = virtualKey,
                ["nativeVirtualKeyCode"] = virtualKey,
            };
            await core.CallDevToolsProtocolMethodAsync("Input.dispatchKeyEvent", JsonSerializer.Serialize(payload));
            payload["type"] = "keyUp";
            await core.CallDevToolsProtocolMethodAsync("Input.dispatchKeyEvent", JsonSerializer.Serialize(payload));
            return "{\"ok\":true}";
        }

        if (op == "options")
        {
            var optScript = "(function(){var s=document.querySelector(" + selectorJson + ");if(!s||!s.options)return '';"
                            + "return JSON.stringify([].map.call(s.options,function(o){return {v:o.value,t:(o.textContent||'').trim()};}));})()";
            var rawOptions = await core.ExecuteScriptAsync(optScript);
            var optionsInner = string.Empty;
            try { optionsInner = JsonSerializer.Deserialize<string>(rawOptions) ?? string.Empty; } catch { }
            return string.IsNullOrEmpty(optionsInner) ? "{\"ok\":false}" : "{\"ok\":true,\"list\":" + optionsInner + "}";
        }

        if (op == "select")
        {
            var value = root.TryGetProperty("value", out var valueProp) ? valueProp.GetString() ?? string.Empty : string.Empty;
            var valueJson = JsonSerializer.Serialize(value);
            await core.ExecuteScriptAsync(
                $"(function(){{var e=document.querySelector({selectorJson});if(!e)return false;e.value={valueJson};"
                + "e.dispatchEvent(new Event('input',{bubbles:true}));e.dispatchEvent(new Event('change',{bubbles:true}));return true;})()");
            return "{\"ok\":true}";
        }

        // drag press/move/release 需要坐标
        if (op == "dragmove")
        {
            var dx = root.TryGetProperty("dx", out var dxProp) ? dxProp.GetDouble() : 0;
            var dy = root.TryGetProperty("dy", out var dyProp) ? dyProp.GetDouble() : 0;
            _dragX += dx;
            _dragY += dy;
            var movePayload = new Dictionary<string, object>
            {
                ["type"] = "mouseMoved",
                ["x"] = _dragX,
                ["y"] = _dragY,
            };
            await core.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent", JsonSerializer.Serialize(movePayload));
            return "{\"ok\":true}";
        }

        if (op == "release")
        {
            var releasePayload = new Dictionary<string, object>
            {
                ["type"] = "mouseReleased",
                ["x"] = _dragX,
                ["y"] = _dragY,
                ["button"] = "left",
                ["clickCount"] = 1,
            };
            await core.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent", JsonSerializer.Serialize(releasePayload));
            return "{\"ok\":true}";
        }

        if (op == "press")
        {
            var pressRectScript = "(function(){var e=document.querySelector(" + selectorJson + ");if(!e)return '';"
                                  + "e.scrollIntoView({block:'center'});var r=e.getBoundingClientRect();"
                                  + "return JSON.stringify({x:r.left+r.width/2,y:r.top+r.height/2});})()";
            var pressRaw = await core.ExecuteScriptAsync(pressRectScript);
            var pressInner = string.Empty;
            try { pressInner = JsonSerializer.Deserialize<string>(pressRaw) ?? string.Empty; } catch { }
            if (string.IsNullOrEmpty(pressInner))
            {
                return "{\"ok\":false}";
            }

            using var pressDoc = JsonDocument.Parse(pressInner);
            _dragX = pressDoc.RootElement.GetProperty("x").GetDouble();
            _dragY = pressDoc.RootElement.GetProperty("y").GetDouble();
            var pressPayload = new Dictionary<string, object>
            {
                ["type"] = "mousePressed",
                ["x"] = _dragX,
                ["y"] = _dragY,
                ["button"] = "left",
                ["clickCount"] = 1,
            };
            await core.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent", JsonSerializer.Serialize(pressPayload));
            return "{\"ok\":true}";
        }

        // click / wheel 需要坐标
        var rectScript = "(function(){var e=document.querySelector(" + selectorJson + ");if(!e)return '';"
                         + "e.scrollIntoView({block:'center'});var r=e.getBoundingClientRect();"
                         + "return JSON.stringify({x:r.left+r.width/2,y:r.top+r.height/2});})()";
        var raw = await core.ExecuteScriptAsync(rectScript);
        var inner = string.Empty;
        try
        {
            inner = JsonSerializer.Deserialize<string>(raw) ?? string.Empty;
        }
        catch
        {
            inner = string.Empty;
        }

        if (string.IsNullOrEmpty(inner))
        {
            return "{\"ok\":false}";
        }

        using var pointDoc = JsonDocument.Parse(inner);
        var x = pointDoc.RootElement.GetProperty("x").GetDouble();
        var y = pointDoc.RootElement.GetProperty("y").GetDouble();

        if (op == "wheel")
        {
            var dy = root.TryGetProperty("dy", out var dyValue) ? dyValue.GetDouble() : 0;
            var wheel = new Dictionary<string, object>
            {
                ["type"] = "mouseWheel",
                ["x"] = x,
                ["y"] = y,
                ["deltaX"] = 0,
                ["deltaY"] = dy,
            };
            await core.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent", JsonSerializer.Serialize(wheel));
            return "{\"ok\":true}";
        }

        var mouse = new Dictionary<string, object>
        {
            ["type"] = "mousePressed",
            ["x"] = x,
            ["y"] = y,
            ["button"] = "left",
            ["clickCount"] = 1,
        };
        await core.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent", JsonSerializer.Serialize(mouse));
        mouse["type"] = "mouseReleased";
        await core.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent", JsonSerializer.Serialize(mouse));
        return "{\"ok\":true}";
    }

    private Task<string> HandleMirrorInputAsync(string json)
    {
        var completion = new TaskCompletionSource<string>();
        try
        {
            BeginInvoke(new Action(async () =>
            {
                try
                {
                    completion.SetResult(await DispatchMirrorInputAsync(json));
                }
                catch (Exception ex)
                {
                    AppPaths.LogLauncher($"mirror input failed: {ex.Message}");
                    completion.SetResult("{\"ok\":false}");
                }
            }));
        }
        catch
        {
            completion.SetResult("{\"ok\":false}");
        }

        return completion.Task;
    }

    private async Task<string> DispatchMirrorInputAsync(string json)
    {
        var core = _web.CoreWebView2;
        if (core is null)
        {
            return "{\"ok\":false}";
        }

        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var kind = root.TryGetProperty("kind", out var kindValue) ? kindValue.GetString() : string.Empty;
        var size = ScreenRelay.Get();

        if (kind == "mouse")
        {
            var type = root.TryGetProperty("type", out var typeValue) ? typeValue.GetString() : "mousePressed";
            var x = root.GetProperty("x").GetDouble() * Math.Max(size.Width, 1);
            var y = root.GetProperty("y").GetDouble() * Math.Max(size.Height, 1);
            var payload = new Dictionary<string, object>
            {
                ["type"] = type ?? "mousePressed",
                ["x"] = x,
                ["y"] = y,
                ["button"] = "left",
                ["clickCount"] = 1,
            };
            await core.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent", JsonSerializer.Serialize(payload));
        }
        else if (kind == "wheel")
        {
            var x = root.GetProperty("x").GetDouble() * Math.Max(size.Width, 1);
            var y = root.GetProperty("y").GetDouble() * Math.Max(size.Height, 1);
            var deltaY = root.TryGetProperty("deltaY", out var deltaValue) ? deltaValue.GetDouble() : 0;
            var payload = new Dictionary<string, object>
            {
                ["type"] = "mouseWheel",
                ["x"] = x,
                ["y"] = y,
                ["deltaX"] = 0,
                ["deltaY"] = deltaY,
            };
            await core.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent", JsonSerializer.Serialize(payload));
        }
        else if (kind == "text")
        {
            var text = root.TryGetProperty("text", out var textValue) ? textValue.GetString() ?? string.Empty : string.Empty;
            await core.CallDevToolsProtocolMethodAsync(
                "Input.insertText",
                JsonSerializer.Serialize(new Dictionary<string, object> { ["text"] = text }));
        }
        else if (kind == "key")
        {
            var key = root.TryGetProperty("key", out var keyValue) ? keyValue.GetString() ?? "Enter" : "Enter";
            var code = key;
            var virtualKey = key switch
            {
                "Enter" => 13,
                "Tab" => 9,
                "Backspace" => 8,
                "Escape" => 27,
                _ => 0,
            };
            var payload = new Dictionary<string, object>
            {
                ["type"] = "keyDown",
                ["key"] = key,
                ["code"] = code,
                ["windowsVirtualKeyCode"] = virtualKey,
                ["nativeVirtualKeyCode"] = virtualKey,
            };
            await core.CallDevToolsProtocolMethodAsync("Input.dispatchKeyEvent", JsonSerializer.Serialize(payload));
            payload["type"] = "keyUp";
            await core.CallDevToolsProtocolMethodAsync("Input.dispatchKeyEvent", JsonSerializer.Serialize(payload));
        }

        return "{\"ok\":true}";
    }

    private void StartChatWatcher()
    {
        try
        {
            var chatsDir = Path.Combine(AppPaths.InstallDir, "data", "default-user", "chats");
            if (!Directory.Exists(chatsDir))
            {
                AppPaths.LogLauncher($"chat watcher skipped, no dir: {chatsDir}");
                return;
            }

            _chatWatcher = new FileSystemWatcher(chatsDir, "*.jsonl")
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName,
                EnableRaisingEvents = true,
            };
            _chatWatcher.Changed += (_, _) => OnChatFileChanged();
            _chatWatcher.Created += (_, _) => OnChatFileChanged();
            AppPaths.LogLauncher($"chat watcher on: {chatsDir}");
        }
        catch (Exception ex)
        {
            AppPaths.LogLauncher($"chat watcher failed: {ex.Message}");
        }
    }

    private async void OnChatFileChanged()
    {
        // 同一个文件保存会连发多次事件，节流 + 延迟合并
        if (DateTime.UtcNow - _lastReloadRequest < TimeSpan.FromSeconds(4))
        {
            return;
        }

        _lastReloadRequest = DateTime.UtcNow;
        try
        {
            await Task.Delay(1200);
            if (_closing || !_uiReady)
            {
                return;
            }

            // WebView2 只能在 UI 线程访问，切回去再判断/重载
            BeginInvoke(new Action(async () =>
            {
                try
                {
                    if (_closing || _web.CoreWebView2 is null)
                    {
                        return;
                    }

                    // 自己正在操作 PC（最近 20 秒内有键鼠）时不打断，避免刚发完消息就重载
                    if (ContainsFocus && DateTime.UtcNow - _lastInteraction < TimeSpan.FromSeconds(20))
                    {
                        AppPaths.LogLauncher("chat changed -> skip reload (pc focused)");
                        return;
                    }

                    var busyJson = await _web.CoreWebView2.ExecuteScriptAsync(
                        "!!(document.querySelector('#mes_stop') && document.querySelector('#mes_stop').offsetParent !== null)");
                    if (string.Equals(busyJson, "true", StringComparison.OrdinalIgnoreCase))
                    {
                        AppPaths.LogLauncher("chat changed -> skip reload (busy)");
                        return;
                    }

                    AppPaths.LogLauncher("chat changed -> reload");
                    _web.CoreWebView2.Reload();
                }
                catch (Exception ex)
                {
                    AppPaths.LogLauncher($"chat reload failed: {ex.Message}");
                }
            }));
        }
        catch (Exception ex)
        {
            AppPaths.LogLauncher($"chat reload failed: {ex.Message}");
        }
    }

    private void BuildMenu()
    {
        var menu = new MenuStrip
        {
            BackColor = Color.FromArgb(22, 26, 34),
            ForeColor = Color.Gainsboro,
            Renderer = new ToolStripProfessionalRenderer(),
            Padding = new Padding(6, 2, 0, 2),
        };

        var file = new ToolStripMenuItem("文件");
        file.DropDownItems.Add("打开 SillyTavern 数据目录", null, (_, _) => OpenFolder(AppPaths.InstallDir));
        file.DropDownItems.Add("打开日志目录", null, (_, _) => OpenFolder(AppPaths.LogDir));
        file.DropDownItems.Add(new ToolStripSeparator());
        file.DropDownItems.Add("退出", null, (_, _) => Close());

        var view = new ToolStripMenuItem("视图");
        view.DropDownItems.Add("重新加载", null, (_, _) => ReloadPage());
        view.DropDownItems.Add(new ToolStripSeparator());
        view.DropDownItems.Add("放大", null, (_, _) => Zoom(1.1));
        view.DropDownItems.Add("缩小", null, (_, _) => Zoom(1 / 1.1));
        view.DropDownItems.Add("实际大小", null, (_, _) => ZoomTo(1));
        view.DropDownItems.Add(new ToolStripSeparator());
        view.DropDownItems.Add("全屏 (F11)", null, (_, _) => ToggleFullScreen());
        view.DropDownItems.Add("开发者工具", null, (_, _) => OpenDevTools());

        var service = new ToolStripMenuItem("服务");
        service.DropDownItems.Add("重启 SillyTavern", null, async (_, _) => await RestartAsync());
        service.DropDownItems.Add("在默认浏览器中打开", null, (_, _) => OpenExternal(_server.Url));
        service.DropDownItems.Add(new ToolStripSeparator());
        _uiStartItem = new ToolStripMenuItem("开启手机远控", null, (_, _) => StartMobileUi());
        _uiStopItem = new ToolStripMenuItem("关闭手机远控", null, (_, _) => StopMobileUi()) { Enabled = false };
        service.DropDownItems.Add(_uiStartItem);
        service.DropDownItems.Add(_uiStopItem);
        service.DropDownItems.Add("显示手机地址", null, (_, _) => ShowMobileInfo());
        service.DropDownItems.Add("设置手机配对码…", null, (_, _) => ConfigurePairCode());
        service.DropDownItems.Add("撤销所有手机配对", null, (_, _) =>
        {
            var count = _fullUi?.RevokeAllSessions() ?? 0;
            MessageBox.Show(this, $"已撤销 {count} 个设备会话，手机需要重新配对。", "手机远控",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
        });

        menu.Items.Add(file);
        menu.Items.Add(view);
        menu.Items.Add(service);
        var maskButton = new ToolStripButton("打码")
        {
            CheckOnClick = true,
            ToolTipText = "遮住 PC 端聊天内容（只影响本机显示，不影响手机）",
        };
        maskButton.CheckedChanged += async (_, _) =>
        {
            _chatMasked = maskButton.Checked;
            await ApplyChatMaskAsync(_chatMasked);
        };
        menu.Items.Add(maskButton);
        _menu = menu;
    }

    private async Task ApplyChatMaskAsync(bool enabled)
    {
        if (_web.CoreWebView2 is null)
        {
            return;
        }

        var on = enabled ? "true" : "false";
        var js = """
(function (on) {
    var id = 'st-pc-mask-style';
    var style = document.getElementById(id);
    if (!on) {
        if (style) style.remove();
        return 'off';
    }
    if (!style) {
        style = document.createElement('style');
        style.id = id;
        style.textContent = '#chat{filter:blur(20px) brightness(.45) saturate(.6)!important;}';
        document.head.appendChild(style);
    }
    return 'on';
})(__MASK__);
""".Replace("__MASK__", on);
        try
        {
            await _web.CoreWebView2.ExecuteScriptAsync(js);
            AppPaths.LogLauncher($"pc.chat.mask {(enabled ? "on" : "off")}");
        }
        catch
        {
            // 页面尚未就绪时忽略，下次导航完成会重试
        }
    }

    private void BuildOverlay()
    {
        _overlay.Dock = DockStyle.Fill;
        _overlay.BackColor = Color.FromArgb(13, 16, 22);
        _overlay.BringToFront();

        var title = new Label
        {
            Text = "SillyTavern",
            Font = new Font("Segoe UI", 20, FontStyle.Bold),
            ForeColor = Color.FromArgb(230, 233, 239),
            AutoSize = true,
            Anchor = AnchorStyles.None,
        };

        _status.Text = "正在启动…";
        _status.Font = new Font("Segoe UI", 10);
        _status.ForeColor = Color.FromArgb(139, 150, 168);
        _status.AutoSize = false;
        _status.TextAlign = ContentAlignment.MiddleCenter;
        _status.Width = 560;
        _status.Height = 60;

        var stack = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            Padding = new Padding(0, 220, 0, 0),
        };
        stack.Controls.Add(title);
        stack.Controls.Add(_status);
        _status.Margin = new Padding(0, 8, 0, 0);

        _overlay.Controls.Add(stack);
        _overlay.Resize += (_, _) =>
        {
            _status.Left = Math.Max((_overlay.Width - _status.Width) / 2, 0);
            title.Left = Math.Max((_overlay.Width - title.Width) / 2, 0);
        };
    }

    protected override async void OnShown(EventArgs e)
    {
        base.OnShown(e);
        await StartAsync();
    }

    private async Task StartAsync()
    {
        try
        {
            var progress = new Progress<string>(text => SetStatus(text));
            var environmentTask = CoreWebView2Environment.CreateAsync(null, AppPaths.WebViewDir);
            var url = await _server.StartAsync(progress, CancellationToken.None);
            SetStatus("正在加载界面…");
            await InitWebViewAsync(url, await environmentTask);
            _overlay.Visible = false;
            _web.Visible = true;
            _web.Focus();

            if (!string.Equals(Environment.GetEnvironmentVariable("ST_REMOTE"), "0", StringComparison.Ordinal))
            {
                StartMobileUi(silent: true);
            }
        }
        catch (Exception ex)
        {
            AppPaths.StartupLog($"start failed: {ex}");
            AppPaths.LogLauncher($"start failed: {ex}");
            MessageBox.Show(
                this,
                $"无法启动内置的 SillyTavern 服务。{Environment.NewLine}{Environment.NewLine}{ex.Message}{Environment.NewLine}{Environment.NewLine}日志：{AppPaths.LogPath}",
                "SillyTavern 启动失败",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
            _closing = true;
            Close();
        }
    }

    private async Task InitWebViewAsync(string url, CoreWebView2Environment environment)
    {
        await _web.EnsureCoreWebView2Async(environment);

        var core = _web.CoreWebView2;
        core.Settings.IsStatusBarEnabled = false;
        core.Settings.AreDevToolsEnabled = true;
        core.Settings.AreBrowserAcceleratorKeysEnabled = true;
        core.Settings.IsZoomControlEnabled = true;
        core.NewWindowRequested += OnNewWindowRequested;
        core.PermissionRequested += OnPermissionRequested;
        core.ProcessFailed += OnProcessFailed;
        core.NavigationStarting += OnNavigationStarting;
        core.NavigationCompleted += async (_, e) =>
        {
            if (!e.IsSuccess)
            {
                return;
            }

            await InjectRelayAsync();
            if (_chatMasked)
            {
                await ApplyChatMaskAsync(true);
            }
        };

        _uiReady = true;
        _web.Source = new Uri(url);
    }

    private static bool IsLoopback(string? value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri))
        {
            return false;
        }

        return uri.Scheme is "http" or "https"
               && uri.Host is "127.0.0.1" or "localhost" or "::1" or "[::1]";
    }

    private void OnNavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs e)
    {
        if (IsLoopback(e.Uri) || e.Uri.StartsWith("about:", StringComparison.OrdinalIgnoreCase)
            || e.Uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        e.Cancel = true;
        OpenExternal(e.Uri);
    }

    private void OnNewWindowRequested(object? sender, CoreWebView2NewWindowRequestedEventArgs e)
    {
        if (IsLoopback(e.Uri))
        {
            e.Handled = true;
            _web.CoreWebView2?.Navigate(e.Uri);
            return;
        }

        e.Handled = true;
        OpenExternal(e.Uri);
    }

    private void OnPermissionRequested(object? sender, CoreWebView2PermissionRequestedEventArgs e)
    {
        var allow = IsLoopback(e.Uri)
                    && e.PermissionKind is CoreWebView2PermissionKind.Microphone
                        or CoreWebView2PermissionKind.Camera
                        or CoreWebView2PermissionKind.ClipboardRead
                        or CoreWebView2PermissionKind.Notifications;
        e.State = allow ? CoreWebView2PermissionState.Allow : CoreWebView2PermissionState.Deny;
    }

    private void OnProcessFailed(object? sender, CoreWebView2ProcessFailedEventArgs e)
    {
        if (_closing || e.ProcessFailedKind == CoreWebView2ProcessFailedKind.BrowserProcessExited)
        {
            return;
        }

        AppPaths.LogLauncher($"webview process failed: {e.ProcessFailedKind}");
        try
        {
            _web.CoreWebView2?.Navigate(_server.Url);
        }
        catch
        {
            // 忽略
        }
    }

    private void SetStatus(string text)
    {
        if (IsDisposed || _status.IsDisposed)
        {
            return;
        }

        _status.Text = text;
        _status.Left = Math.Max((_overlay.Width - _status.Width) / 2, 0);
    }

    private void StartMobileUi(bool silent = false, bool showErrors = true)
    {
        if (_fullUi is { Running: true })
        {
            if (!silent)
            {
                ShowMobileInfo();
            }

            return;
        }

        if (_server.Port == 0)
        {
            if (!silent)
            {
                MessageBox.Show(this, "SillyTavern 还没启动完成。", "手机远控",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
            }

            return;
        }

        var pin = RemotePin.Get(AppPaths.DataRoot);
        var port = FindPort(8766);
        var proxy = new FullUiProxy(port, _server.Port, pin);
        try
        {
            proxy.Start();
        }
        catch (Exception ex)
        {
            proxy.Dispose();
            AppPaths.LogLauncher($"mobile ui start failed: {ex.Message}");
            if (showErrors)
            {
                MessageBox.Show(
                    this,
                    $"开启失败：{ex.Message}{Environment.NewLine}{Environment.NewLine}可能是防火墙拦截了端口 8766，允许后重试。",
                    "手机远控",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);
            }

            return;
        }

        _fullUi = proxy;
        var yarpPort = FindPort(8772);
        StartKestrel(proxy, yarpPort);
        StartYarp(yarpPort, proxy.BuildId, _kestrel?.Port ?? 0);
        var publicPort = _yarp is { Running: true } ? _yarp.Port : port;
        proxy.FrameProvider = () =>
        {
            EnsureScreencast();
            var snapshot = ScreenRelay.Get();
            return (snapshot.Frame, snapshot.Width, snapshot.Height, snapshot.Version);
        };
        proxy.InputHandler = HandleMirrorInputAsync;
        proxy.CoBrowseInput = HandleCoBrowseInputAsync;
        _uiUrls.Clear();
        _uiLabels.Clear();

        var endpoints = NetInfo.OrderedEndpoints();
        if (endpoints.Count == 0)
        {
            endpoints.Add(new LanEndpoint("127.0.0.1", "本机", "other", null));
        }

        foreach (var endpoint in endpoints)
        {
            _uiUrls.Add($"http://{endpoint.Ip}:{publicPort}/");
            _uiLabels.Add(EndpointLabel(endpoint));
        }

        _uiStartItem.Enabled = false;
        _uiStopItem.Enabled = true;
        Text = "SillyTavern — 手机远控已开启";
        AppPaths.LogLauncher("mobile ui on: "
                             + string.Join(" | ", _uiUrls.Zip(_uiLabels, (url, label) => $"{url} [{label}]"))
                             + $" pin={(pin.Length > 0 ? "set" : "none")}");

        BeginInvoke(new Action(async () => await InjectRelayAsync()));

        if (!silent)
        {
            ShowMobileInfo();
        }
    }

    private async Task InjectRelayAsync()
    {
        if (_web.CoreWebView2 is null)
        {
            return;
        }

        try
        {
            var port = _kestrel?.Port ?? _fullUi?.Port ?? 8766;
            await _web.CoreWebView2.ExecuteScriptAsync(RelayScripts.Pc(port));
            await _web.CoreWebView2.ExecuteScriptAsync(LiveSyncScript.Build(true, port));
            AppPaths.LogLauncher($"pc relay injected (port={port})");
        }
        catch (Exception ex)
        {
            AppPaths.LogLauncher($"pc relay inject failed: {ex.Message}");
        }
    }

    private void StartKestrel(FullUiProxy proxy, int yarpPort)
    {
        try
        {
            StopKestrel();
            var host = new KestrelHost(FindPort(8771), proxy.BuildId, proxy, new[] { yarpPort });
            host.StartAsync().GetAwaiter().GetResult();
            _kestrel = host;
            proxy.KestrelPort = host.Port;
        }
        catch (Exception ex)
        {
            AppPaths.LogLauncher($"kestrel start failed: {ex.GetBaseException().Message}");
        }
    }

    private void StopKestrel()
    {
        try
        {
            _kestrel?.DisposeAsync().AsTask().Wait(3000);
        }
        catch
        {
            // 忽略
        }

        _kestrel = null;
    }

    private void StartYarp(int yarpPort, string buildId, int kestrelPort)
    {
        try
        {
            StopYarp();
            if (_server.Port == 0)
            {
                return;
            }

            var host = new YarpHost(yarpPort, _server.Port, buildId, kestrelPort, _fullUi!);
            host.StartAsync().GetAwaiter().GetResult();
            _yarp = host;
        }
        catch (Exception ex)
        {
            AppPaths.LogLauncher($"yarp start failed: {ex.GetBaseException().Message}");
        }
    }

    private void StopYarp()
    {
        try
        {
            _yarp?.DisposeAsync().AsTask().Wait(3000);
        }
        catch
        {
            // 忽略
        }

        _yarp = null;
    }

    private void StopMobileUi()
    {
        StopKestrel();
        StopYarp();
        _fullUi?.Dispose();
        _fullUi = null;
        _uiUrls.Clear();
        _uiLabels.Clear();
        _uiStartItem.Enabled = true;
        _uiStopItem.Enabled = false;
        Text = "SillyTavern";
        AppPaths.LogLauncher("mobile ui off");
    }

    private void RestartMobileUi()
    {
        if (_fullUi is not { Running: true })
        {
            return;
        }

        StopMobileUi();
        StartMobileUi(silent: true, showErrors: false);
    }

    private void ShowMobileInfo()
    {
        if (_fullUi is not { Running: true })
        {
            MessageBox.Show(this, "手机远控没有开启。菜单：服务 → 开启手机远控。", "手机远控",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        var lines = new List<string>();
        for (var i = 0; i < _uiUrls.Count; i++)
        {
            var suffix = i == 0 ? "    ← 推荐" : string.Empty;
            lines.Add($"{_uiUrls[i]}    {_uiLabels[i]}{suffix}");
        }

        try
        {
            Clipboard.SetText(string.Join(Environment.NewLine, _uiUrls));
        }
        catch
        {
            // 剪贴板被占用时忽略
        }

        var pin = RemotePin.Get(AppPaths.DataRoot);
        var text = "手机和电脑连同一个网络，浏览器打开下面任意一条（已全部复制到剪贴板）："
                   + Environment.NewLine + Environment.NewLine
                   + string.Join(Environment.NewLine + Environment.NewLine, lines)
                   + Environment.NewLine + Environment.NewLine
                   + (pin.Length > 0
                       ? $"配对码：{pin}（手机打开后输入一次，之后自动记住）"
                       : "当前未设置配对码：同一局域网内可直接打开。建议设置一个，路径：服务 → 设置手机配对码。")
                   + Environment.NewLine + Environment.NewLine
                   + "· 打开的是完整 SillyTavern 界面，悬浮窗、Markdown、主题都在"
                   + Environment.NewLine
                   + "· 首次连接如果弹防火墙提示，选“允许访问”";

        MessageBox.Show(this, text, "手机远控已开启", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    private void ConfigurePairCode()
    {
        var current = RemotePin.Get(AppPaths.DataRoot);
        using var dialog = new Form
        {
            Text = "设置手机配对码",
            FormBorderStyle = FormBorderStyle.FixedDialog,
            StartPosition = FormStartPosition.CenterParent,
            ClientSize = new Size(400, 168),
            MaximizeBox = false,
            MinimizeBox = false,
            ShowInTaskbar = false,
            BackColor = Color.FromArgb(24, 28, 36),
            ForeColor = Color.Gainsboro,
        };

        var label = new Label
        {
            Text = "4–10 位数字或字母。留空 = 不设口令（局域网内可直接打开）。",
            Left = 16,
            Top = 12,
            Width = 368,
            Height = 38,
        };
        var input = new TextBox
        {
            Left = 16,
            Top = 60,
            Width = 368,
            MaxLength = 10,
            Text = current,
            Font = new Font("Consolas", 14),
        };
        var ok = new Button { Text = "保存", DialogResult = DialogResult.OK, Left = 216, Top = 112, Width = 80 };
        var cancel = new Button { Text = "取消", DialogResult = DialogResult.Cancel, Left = 304, Top = 112, Width = 80 };

        dialog.Controls.Add(label);
        dialog.Controls.Add(input);
        dialog.Controls.Add(ok);
        dialog.Controls.Add(cancel);
        dialog.AcceptButton = ok;
        dialog.CancelButton = cancel;

        if (dialog.ShowDialog(this) != DialogResult.OK)
        {
            return;
        }

        var pin = new string((input.Text ?? string.Empty).Trim().Where(char.IsLetterOrDigit).ToArray());
        if (pin.Length is > 0 and < 4)
        {
            MessageBox.Show(this, "配对码至少 4 位，或者留空表示不设口令。", "手机远控",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        RemotePin.Set(AppPaths.DataRoot, pin);
        RestartMobileUi();

        MessageBox.Show(
            this,
            pin.Length == 0
                ? "已取消配对码：同一局域网内可直接打开手机地址。"
                : $"配对码已设为 {pin}。手机打开地址后输入一次，之后自动记住。",
            "手机远控",
            MessageBoxButtons.OK,
            MessageBoxIcon.Information);
    }

    private static string EndpointLabel(LanEndpoint endpoint)
    {
        if (!string.IsNullOrEmpty(endpoint.Ssid))
        {
            return $"Wi-Fi：{endpoint.Ssid}（{endpoint.Name}）";
        }

        return endpoint.Kind switch
        {
            "wifi" => $"Wi-Fi 未连接（{endpoint.Name}）",
            "wired" => $"有线：{endpoint.Name}",
            _ => endpoint.Name,
        };
    }

    private static int FindPort(int preferred)
    {
        for (var port = preferred; port < preferred + 40; port++)
        {
            try
            {
                var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Any, port);
                probe.Start();
                probe.Stop();
                return port;
            }
            catch
            {
                // 占用则继续
            }
        }

        var fallback = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Any, 0);
        fallback.Start();
        var free = ((System.Net.IPEndPoint)fallback.LocalEndpoint).Port;
        fallback.Stop();
        return free;
    }

    private async Task RestartAsync()
    {
        if (!_uiReady)
        {
            return;
        }

        try
        {
            _overlay.Visible = true;
            _web.Visible = false;
            SetStatus("正在重启服务…");
            await _server.StopAsync();
            var url = await _server.StartAsync(new Progress<string>(SetStatus), CancellationToken.None);
            _web.Source = new Uri(url);
            _overlay.Visible = false;
            _web.Visible = true;

            // 端口可能变了，代理需要重建
            RestartMobileUi();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"重启失败：{ex.Message}{Environment.NewLine}{Environment.NewLine}日志：{AppPaths.LogPath}",
                "SillyTavern", MessageBoxButtons.OK, MessageBoxIcon.Error);
            _overlay.Visible = false;
            _web.Visible = true;
        }
    }

    private void ReloadPage()
    {
        _web.CoreWebView2?.Reload();
    }

    private void Zoom(double factor) => ZoomTo(_web.ZoomFactor * factor);

    private void ZoomTo(double value)
    {
        _web.ZoomFactor = Math.Clamp(value, 0.25, 3.0);
    }

    private void OpenDevTools()
    {
        _web.CoreWebView2?.OpenDevToolsWindow();
    }

    private void ToggleFullScreen()
    {
        if (FormBorderStyle == FormBorderStyle.None)
        {
            FormBorderStyle = FormBorderStyle.Sizable;
            WindowState = FormWindowState.Normal;
        }
        else
        {
            WindowState = FormWindowState.Normal;
            FormBorderStyle = FormBorderStyle.None;
            WindowState = FormWindowState.Maximized;
        }
    }

    private void OpenExternal(string url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AppPaths.LogLauncher($"open external failed: {ex.Message}");
        }
    }

    private static void OpenFolder(string path)
    {
        try
        {
            Directory.CreateDirectory(path);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
        }
        catch
        {
            // 忽略
        }
    }

    protected override async void OnResize(EventArgs e)
    {
        base.OnResize(e);
        if (_web.CoreWebView2 is not { } core)
        {
            return;
        }

        try
        {
            if (WindowState == FormWindowState.Minimized)
            {
                // 手机远控开着时页面要保持运行，否则手机端会断
                if (_fullUi is { Running: true })
                {
                    return;
                }

                await core.TrySuspendAsync();
            }
            else
            {
                core.Resume();
            }
        }
        catch
        {
            // 挂起/恢复失败不影响使用
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.KeyCode == Keys.F11)
        {
            ToggleFullScreen();
            e.Handled = true;
        }
        else if (e.KeyCode == Keys.F5)
        {
            ReloadPage();
            e.Handled = true;
        }
    }

    private void RestoreWindowState()
    {
        try
        {
            var path = AppPaths.WindowStateFile;
            if (!File.Exists(path))
            {
                return;
            }

            var state = JsonSerializer.Deserialize<WindowStateData>(File.ReadAllText(path));
            if (state is null || state.Width < 900 || state.Height < 620)
            {
                return;
            }

            var bounds = new Rectangle(state.X, state.Y, state.Width, state.Height);
            if (Screen.AllScreens.Any(screen => screen.WorkingArea.IntersectsWith(bounds)))
            {
                StartPosition = FormStartPosition.Manual;
                Bounds = bounds;
            }

            if (state.Maximized)
            {
                WindowState = FormWindowState.Maximized;
            }
        }
        catch
        {
            // 状态文件坏了就用默认位置
        }
    }

    private void SaveWindowState()
    {
        try
        {
            Directory.CreateDirectory(AppPaths.DataRoot);
            var state = new WindowStateData
            {
                X = Bounds.X,
                Y = Bounds.Y,
                Width = Bounds.Width,
                Height = Bounds.Height,
                Maximized = WindowState == FormWindowState.Maximized,
            };
            File.WriteAllText(
                AppPaths.WindowStateFile,
                JsonSerializer.Serialize(state, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch
        {
            // 忽略
        }
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!_closing)
        {
            _closing = true;
            try
            {
                _chatWatcher?.Dispose();
                _chatWatcher = null;
            }
            catch
            {
                // 忽略
            }

            SaveWindowState();
            StopKestrel();
            StopYarp();
            try
            {
                _fullUi?.Dispose();
                _fullUi = null;
            }
            catch
            {
                // 忽略
            }

            try
            {
                _server.StopBlocking();
            }
            catch (Exception ex)
            {
                AppPaths.LogLauncher($"shutdown failed: {ex}");
            }
        }

        base.OnFormClosing(e);
    }

    private sealed class WindowStateData
    {
        public int X { get; set; }

        public int Y { get; set; }

        public int Width { get; set; }

        public int Height { get; set; }

        public bool Maximized { get; set; }
    }
}

/// <summary>手机配对口令（4–10 位），存在数据目录 remote-pin.txt；空表示不设口令。</summary>
internal static class RemotePin
{
    public static string Get(string dataRoot)
    {
        try
        {
            var path = Path.Combine(dataRoot, "remote-pin.txt");
            if (!File.Exists(path))
            {
                return string.Empty;
            }

            var pin = File.ReadAllText(path).Trim();
            return pin.Length is >= 4 and <= 10 ? pin : string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    public static void Set(string dataRoot, string pin)
    {
        try
        {
            Directory.CreateDirectory(dataRoot);
            var path = Path.Combine(dataRoot, "remote-pin.txt");
            if (string.IsNullOrWhiteSpace(pin))
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            else
            {
                File.WriteAllText(path, pin.Trim());
            }
        }
        catch
        {
            // 保存失败不影响当前会话
        }
    }
}
