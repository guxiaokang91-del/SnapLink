using Velopack;

namespace SnapLink;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        VelopackApp.Build().Run();
        ApplicationConfiguration.Initialize();
        using var instance = new Mutex(true, @"Local\SnapLink.Desktop", out bool first);
        if (!first)
        {
            MessageBox.Show("截图与外链已经在运行。双击任务栏右下角的托盘图标可打开主窗口。", "截图与外链");
            return;
        }
        var history = new CaptureHistory(Path.Combine(KeySettings.DirectoryPath, "Captures"));
        Application.Run(new MainWindow(history, startInTray: args.Contains("--start-in-tray", StringComparer.Ordinal)));
    }
}
