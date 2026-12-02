using System.Text;

namespace SillyTavernPC;

internal static class Program
{
    private static Mutex? _mutex;

    [STAThread]
    private static void Main()
    {
        ApplicationConfiguration.Initialize();
        AppPaths.StartupLog($"startup: sdk={Environment.Version} os={Environment.OSVersion} base={AppContext.BaseDirectory}");

        var instanceName = Environment.GetEnvironmentVariable("ST_INSTANCE");
        if (string.IsNullOrWhiteSpace(instanceName))
        {
            instanceName = "SillyTavernPC.SingleInstance";
        }

        _mutex = new Mutex(true, @"Local\" + instanceName, out var createdNew);
        if (!createdNew)
        {
            MessageBox.Show(
                "SillyTavern 已经在运行了。",
                "SillyTavern",
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);
            return;
        }

        Application.ThreadException += (_, e) => WriteCrash(e.Exception, "ThreadException");
        AppDomain.CurrentDomain.UnhandledException += (_, e) => WriteCrash(e.ExceptionObject as Exception, "UnhandledException");

        try
        {
            Application.Run(new MainForm());
        }
        catch (Exception ex)
        {
            WriteCrash(ex, "Main");
            MessageBox.Show(
                $"启动失败：{ex.Message}{Environment.NewLine}{Environment.NewLine}日志：{AppPaths.LauncherLogPath}",
                "SillyTavern",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
        }
    }

    private static void WriteCrash(Exception? exception, string source)
    {
        AppPaths.StartupLog($"{source}: {exception}");
        try
        {
            Directory.CreateDirectory(AppPaths.LogDir);
            File.AppendAllText(
                AppPaths.LauncherLogPath,
                $"{DateTime.Now:O} {source}: {exception}{Environment.NewLine}",
                Encoding.UTF8);
        }
        catch
        {
            // 忽略
        }
    }
}
