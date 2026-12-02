using System.Text;

namespace SillyTavernPC;

/// <summary>所有路径的唯一来源。数据目录可用环境变量 ST_DESKTOP_USER_DATA 覆盖。</summary>
internal static class AppPaths
{
    public static string BaseDir => AppContext.BaseDirectory;

    public static string DataRoot { get; } = ResolveDataRoot();

    public static string ServerRoot => Path.Combine(BaseDir, "server");

    /// <summary>随程序分发的 SillyTavern 模板。</summary>
    public static string TemplateDir => Path.Combine(ServerRoot, "st");

    /// <summary>随程序分发的 Node 运行时。</summary>
    public static string NodeDir => Path.Combine(ServerRoot, "node");

    /// <summary>可写的 SillyTavern 安装副本。</summary>
    public static string InstallDir => Path.Combine(DataRoot, "st");

    public static string DataDir => Path.Combine(InstallDir, "data");

    public static string LogDir => Path.Combine(DataRoot, "logs");

    public static string LogPath => Path.Combine(LogDir, "server.log");

    public static string LauncherLogPath => Path.Combine(LogDir, "launcher.log");

    public static string PortFile => Path.Combine(DataRoot, "port.json");

    public static string WindowStateFile => Path.Combine(DataRoot, "window-state.json");

    public static string WebViewDir => Path.Combine(DataRoot, "webview");

    public static void EnsureLayout()
    {
        // 目录创建失败不在这里中断：真正常用的目录会在后续步骤暴露更明确的错误
        foreach (var path in new[] { DataRoot, LogDir, InstallDir, DataDir })
        {
            try
            {
                Directory.CreateDirectory(path);
            }
            catch
            {
                // 忽略；例如受限令牌或杀软临时锁
            }
        }
    }

    public static void LogLauncher(string message)
    {
        try
        {
            Directory.CreateDirectory(LogDir);
            File.AppendAllText(
                LauncherLogPath,
                $"{DateTime.Now:O} {message}{Environment.NewLine}",
                Encoding.UTF8);
        }
        catch
        {
            // 日志写不进去不能影响启动
        }
    }

    private static string ResolveDataRoot()
    {
        var overridden = Environment.GetEnvironmentVariable("ST_DESKTOP_USER_DATA");
        if (!string.IsNullOrWhiteSpace(overridden))
        {
            try
            {
                var explicitRoot = Path.GetFullPath(overridden);
                StartupLog($"data root (env): {explicitRoot}");
                return explicitRoot;
            }
            catch
            {
                // 非法路径退回默认
            }
        }

        var candidates = new[]
        {
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "SillyTavern"),
            Path.Combine(AppContext.BaseDirectory, "userdata"),
            Path.Combine(Path.GetTempPath(), "SillyTavern"),
        };

        foreach (var candidate in candidates)
        {
            if (IsWritable(candidate))
            {
                StartupLog($"data root (writable): {candidate}");
                return candidate;
            }

            StartupLog($"data root not writable: {candidate}");
        }

        return candidates[^1];
    }

    private static bool IsWritable(string directory)
    {
        try
        {
            Directory.CreateDirectory(directory);
            var probe = Path.Combine(directory, ".write-probe");
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static void StartupLog(string message)
    {
        try
        {
            File.AppendAllText(
                Path.Combine(Path.GetTempPath(), "SillyTavern-startup.log"),
                $"{DateTime.Now:O} {message}{Environment.NewLine}",
                Encoding.UTF8);
        }
        catch
        {
            // 日志写不进去也不能影响启动
        }
    }
}
