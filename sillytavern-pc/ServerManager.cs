using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;

namespace SillyTavernPC;

/// <summary>
/// 管理内置的 SillyTavern 服务：复制模板、选端口、拉起 node、探活、退出时清进程树。
/// </summary>
internal sealed class ServerManager
{
    private const int DefaultPort = 8000;
    private const int PortScanSpan = 50;
    private static readonly TimeSpan ReadyTimeout = TimeSpan.FromSeconds(180);
    private static readonly HashSet<string> PreservedTopLevel = new(StringComparer.OrdinalIgnoreCase)
    {
        "data",
        "config.yaml",
        ".git",
    };
    private readonly List<string> _tail = new();
    private readonly object _tailLock = new();
    private Process? _child;
    private bool _stopping;

    public int Port { get; private set; }

    public string Url => $"http://127.0.0.1:{Port}/";

    public bool IsRunning => _child is { HasExited: false };

    public string RecentLog
    {
        get
        {
            lock (_tailLock)
            {
                return string.Join(Environment.NewLine, _tail.TakeLast(60));
            }
        }
    }

    public async Task<string> StartAsync(IProgress<string> status, CancellationToken cancellationToken)
    {
        _stopping = false;
        AppPaths.EnsureLayout();

        status.Report("检查程序文件…");
        await SyncTemplateAsync(status, cancellationToken);

        status.Report("选择本地端口…");
        Port = PickPort(ReadLastPort());
        WriteLastPort(Port);
        PatchConfig(Port);

        status.Report($"启动 SillyTavern（127.0.0.1:{Port}）…");
        SpawnServer();
        await WaitUntilReadyAsync(cancellationToken);

        // 首次启动时 config.yaml 由 SillyTavern 生成，就绪后再同步一次端口
        PatchConfig(Port);
        return Url;
    }

    public Task StopAsync() => Task.Run(StopBlocking);

    public void StopBlocking()
    {
        _stopping = true;
        var child = _child;
        _child = null;
        if (child is null)
        {
            return;
        }

        try
        {
            if (!child.HasExited)
            {
                using var killer = Process.Start(new ProcessStartInfo
                {
                    FileName = "taskkill",
                    Arguments = $"/pid {child.Id} /t /f",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                });
                killer?.WaitForExit(10_000);
            }

            if (!child.HasExited)
            {
                child.Kill(entireProcessTree: true);
            }

            child.WaitForExit(5_000);
        }
        catch (Exception ex)
        {
            AppPaths.LogLauncher($"stop failed: {ex}");
        }
        finally
        {
            child.Dispose();
        }
    }

    private string TemplateVersion()
    {
        try
        {
            var pkg = Path.Combine(AppPaths.TemplateDir, "package.json");
            var text = File.ReadAllText(pkg);
            var match = Regex.Match(text, "\"version\"\\s*:\\s*\"([^\"]+)\"");
            if (match.Success)
            {
                return match.Groups[1].Value;
            }
            return File.GetLastWriteTimeUtc(pkg).Ticks.ToString();
        }
        catch
        {
            return "unknown";
        }
    }

    private async Task SyncTemplateAsync(IProgress<string> status, CancellationToken cancellationToken)
    {
        if (!Directory.Exists(AppPaths.TemplateDir))
        {
            throw new InvalidOperationException($"缺少 SillyTavern 模板目录：{AppPaths.TemplateDir}");
        }

        var version = TemplateVersion();
        var markerPath = Path.Combine(AppPaths.InstallDir, ".st-desktop.json");
        var installed = File.Exists(Path.Combine(AppPaths.InstallDir, "server.js"));
        if (installed && File.Exists(markerPath))
        {
            try
            {
                var marker = File.ReadAllText(markerPath);
                if (marker.Contains($"\"templateVersion\": \"{version}\"", StringComparison.Ordinal))
                {
                    return;
                }
            }
            catch
            {
                // 标记损坏就重新同步
            }
        }

        status.Report(installed ? "更新 SillyTavern 文件…" : "首次安装，正在复制文件（约几秒）…");
        await CopyTreeAsync(AppPaths.TemplateDir, AppPaths.InstallDir, status, cancellationToken);
        await LinkNodeModulesAsync(status, cancellationToken);
        File.WriteAllText(
            markerPath,
            $"{{\n  \"templateVersion\": \"{version}\",\n  \"appVersion\": \"1.0.0\",\n  \"syncedAt\": \"{DateTime.Now:O}\"\n}}\n");
    }

    private static async Task CopyTreeAsync(
        string source,
        string destination,
        IProgress<string> status,
        CancellationToken cancellationToken)
    {
        var files = new List<(string Source, string Relative)>();
        var queue = new Stack<(string Dir, string Relative)>();
        queue.Push((source, string.Empty));

        while (queue.Count > 0)
        {
            var (dir, relative) = queue.Pop();
            foreach (var file in Directory.EnumerateFiles(dir))
            {
                var rel = Path.Combine(relative, Path.GetFileName(file));
                if (PreservedTopLevel.Contains(FirstSegment(rel)) || rel.StartsWith("node_modules" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                files.Add((file, rel));
            }

            foreach (var sub in Directory.EnumerateDirectories(dir))
            {
                var rel = Path.Combine(relative, Path.GetFileName(sub));
                if (PreservedTopLevel.Contains(FirstSegment(rel)) || FirstSegment(rel).Equals("node_modules", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                queue.Push((sub, rel));
            }
        }

        Directory.CreateDirectory(destination);
        var done = 0;
        foreach (var (src, rel) in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var target = Path.Combine(destination, rel);
            var targetDir = Path.GetDirectoryName(target);
            if (!string.IsNullOrEmpty(targetDir))
            {
                Directory.CreateDirectory(targetDir);
            }
            File.Copy(src, target, overwrite: true);

            done++;
            if (done % 500 == 0)
            {
                status.Report($"正在安装文件 {done}/{files.Count}…");
                await Task.Yield();
            }
        }
    }

    private static string FirstSegment(string relative)
    {
        var index = relative.IndexOf(Path.DirectorySeparatorChar);
        return index < 0 ? relative : relative[..index];
    }

    /// <summary>
    /// 依赖目录（约 280 MB）不复制：用目录联接指向随包的原始 node_modules，
    /// 节省磁盘和首启时间；不支持联接的环境退回真实复制。
    /// </summary>
    private async Task LinkNodeModulesAsync(IProgress<string> status, CancellationToken cancellationToken)
    {
        var target = Path.Combine(AppPaths.TemplateDir, "node_modules");
        var link = Path.Combine(AppPaths.InstallDir, "node_modules");
        if (!Directory.Exists(target))
        {
            return;
        }

        if (Directory.Exists(link) && File.Exists(Path.Combine(link, "express", "package.json")))
        {
            var info = new DirectoryInfo(link);
            var resolvesToTarget = info.LinkTarget is not null
                && string.Equals(Path.GetFullPath(info.LinkTarget), Path.GetFullPath(target), StringComparison.OrdinalIgnoreCase);
            if (resolvesToTarget)
            {
                return;
            }
        }

        status.Report("链接依赖目录…");
        await Task.Run(() =>
        {
            try
            {
                if (Directory.Exists(link))
                {
                    // 只删除联接本身，不能递归删（会删到模板里的真实文件）
                    using var rmdir = Process.Start(new ProcessStartInfo("cmd.exe", $"/c rmdir \"{link}\"")
                    {
                        UseShellExecute = false,
                        CreateNoWindow = true,
                    });
                    rmdir?.WaitForExit(10_000);
                }

                using var mklink = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                });
                mklink?.WaitForExit(15_000);

                if (!File.Exists(Path.Combine(link, "express", "package.json")))
                {
                    if (Directory.Exists(link))
                    {
                        using var rmdir2 = Process.Start(new ProcessStartInfo("cmd.exe", $"/c rmdir \"{link}\"")
                        {
                            UseShellExecute = false,
                            CreateNoWindow = true,
                        });
                        rmdir2?.WaitForExit(10_000);
                    }
                    CopyDirectory(target, link);
                }
            }
            catch (Exception ex)
            {
                AppPaths.LogLauncher($"link node_modules failed: {ex.Message}");
            }
        }, cancellationToken);
    }

    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.EnumerateFiles(source))
        {
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)), overwrite: true);
        }

        foreach (var dir in Directory.EnumerateDirectories(source))
        {
            CopyDirectory(dir, Path.Combine(destination, Path.GetFileName(dir)));
        }
    }

    private static int ReadLastPort()
    {
        try
        {
            var text = File.ReadAllText(AppPaths.PortFile);
            var match = Regex.Match(text, "\"port\"\\s*:\\s*(\\d+)");
            if (match.Success && int.TryParse(match.Groups[1].Value, out var port) && port is > 1024 and < 65535)
            {
                return port;
            }
        }
        catch
        {
            // 首次运行没有记录
        }

        return DefaultPort;
    }

    private static void WriteLastPort(int port)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.DataRoot);
            File.WriteAllText(
                AppPaths.PortFile,
                $"{{\n  \"port\": {port},\n  \"savedAt\": \"{DateTime.Now:O}\"\n}}\n");
        }
        catch
        {
            // 端口记录失败不影响启动
        }
    }

    private static int PickPort(int preferred)
    {
        for (var offset = 0; offset < PortScanSpan; offset++)
        {
            var candidate = preferred + offset;
            if (candidate > 65535)
            {
                break;
            }
            if (IsPortFree(candidate))
            {
                return candidate;
            }
        }

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static bool IsPortFree(int port)
    {
        try
        {
            using var listener = new TcpListener(IPAddress.Loopback, port);
            listener.Start();
            listener.Stop();
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
        catch
        {
            return false;
        }
    }

    private void PatchConfig(int port)
    {
        var configPath = Path.Combine(AppPaths.InstallDir, "config.yaml");
        if (!File.Exists(configPath))
        {
            // SillyTavern 首次启动会从 default/config.yaml 生成完整配置，端口由命令行参数覆盖
            return;
        }

        try
        {
            var text = File.ReadAllText(configPath);
            var pattern = new Regex("^port\\s*:[^\\n]*$", RegexOptions.Multiline);
            if (pattern.IsMatch(text))
            {
                var patched = pattern.Replace(text, $"port: {port}", 1);
                if (patched != text)
                {
                    File.WriteAllText(configPath, patched);
                }
            }
        }
        catch (Exception ex)
        {
            AppPaths.LogLauncher($"patch config failed: {ex.Message}");
        }
    }

    private void SpawnServer()
    {
        var nodeExe = Path.Combine(AppPaths.NodeDir, OperatingSystem.IsWindows() ? "node.exe" : "bin/node");
        if (!File.Exists(nodeExe))
        {
            throw new FileNotFoundException($"缺少内置 Node：{nodeExe}");
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = nodeExe,
            Arguments = $"server.js --port={Port} --listen=false --browserLaunchEnabled=false",
            WorkingDirectory = AppPaths.InstallDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };

        var path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        startInfo.Environment["PATH"] = AppPaths.NodeDir + Path.PathSeparator + path;
        startInfo.Environment["NODE_ENV"] = "production";
        startInfo.Environment["FORCE_COLOR"] = "0";
        startInfo.Environment["SILLYTAVERN_DESKTOP"] = "1";

        Directory.CreateDirectory(AppPaths.InstallDir);
        StreamWriter? log = null;
        try
        {
            Directory.CreateDirectory(AppPaths.LogDir);
            log = new StreamWriter(Path.Combine(AppPaths.LogDir, "server.log"), append: true, Encoding.UTF8)
            {
                AutoFlush = true,
            };
            log.WriteLine($"--- start {DateTime.Now:O} port={Port} ---");
        }
        catch (Exception ex)
        {
            AppPaths.LogLauncher($"open server log failed: {ex.Message}");
        }

        var child = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        child.OutputDataReceived += (_, e) => WriteLine(log, e.Data, "out");
        child.ErrorDataReceived += (_, e) => WriteLine(log, e.Data, "err");
        child.Exited += (_, _) =>
        {
            if (!_stopping)
            {
                WriteLine(log, $"--- exit code={SafeExitCode(child)} ---", "sys");
            }
            try
            {
                log?.Flush();
                log?.Dispose();
            }
            catch
            {
                // 忽略
            }
        };

        if (!child.Start())
        {
            throw new InvalidOperationException("无法启动 node 进程");
        }

        child.BeginOutputReadLine();
        child.BeginErrorReadLine();
        _child = child;
        WriteLine(log, $"--- pid={child.Id} node={nodeExe} ---", "sys");
    }

    private static int? SafeExitCode(Process process)
    {
        try
        {
            return process.HasExited ? process.ExitCode : null;
        }
        catch
        {
            return null;
        }
    }

    private void WriteLine(StreamWriter? log, string? line, string tag)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return;
        }

        var clean = Regex.Replace(line, "\\x1B\\[[0-9;]*[A-Za-z]", string.Empty).TrimEnd();
        if (clean.Length == 0)
        {
            return;
        }

        lock (_tailLock)
        {
            _tail.Add(clean);
            if (_tail.Count > 400)
            {
                _tail.RemoveRange(0, _tail.Count - 400);
            }
        }

        try
        {
            log?.WriteLine($"{DateTime.Now:HH:mm:ss} [{tag}] {clean}");
        }
        catch
        {
            // 忽略写日志失败
        }
    }

    private async Task WaitUntilReadyAsync(CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + ReadyTimeout;
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };

        while (DateTime.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_child is { HasExited: true })
            {
                throw new InvalidOperationException(
                    $"SillyTavern 进程已退出。{Environment.NewLine}最近日志：{Environment.NewLine}{RecentLog}");
            }

            try
            {
                using var response = await client.GetAsync(Url, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                if ((int)response.StatusCode is >= 200 and < 500)
                {
                    return;
                }
            }
            catch
            {
                // 服务还没起来
            }

            await Task.Delay(400, cancellationToken);
        }

        throw new TimeoutException($"等待 SillyTavern 就绪超时（{ReadyTimeout.TotalSeconds:0} 秒）。日志：{AppPaths.LogPath}");
    }
}
