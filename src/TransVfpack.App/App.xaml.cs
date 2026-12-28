using System.Windows;
using System.Windows.Threading;

namespace TransVfpack.App;

public partial class App : Application
{
    internal string? SmokeTestImagePath { get; private set; }

    protected override void OnStartup(StartupEventArgs e)
    {
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        var smokeIndex = Array.FindIndex(e.Args, argument =>
            string.Equals(argument, "--smoke-test", StringComparison.OrdinalIgnoreCase));
        if (smokeIndex >= 0)
        {
            if (smokeIndex + 1 >= e.Args.Length || string.IsNullOrWhiteSpace(e.Args[smokeIndex + 1]))
            {
                MessageBox.Show("请在 --smoke-test 后指定 PNG 文件路径。", "帧舟 VFPack", MessageBoxButton.OK, MessageBoxImage.Warning);
                Shutdown(2);
                return;
            }
            SmokeTestImagePath = e.Args[smokeIndex + 1];
        }
        base.OnStartup(e);
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        if (e.Exception is OutOfMemoryException or AccessViolationException) return;
        e.Handled = true;
        if (MainWindow is MainWindow window) window.ReportUnexpectedException(e.Exception);
        else
        {
            MessageBox.Show($"程序遇到错误：{e.Exception.Message}", "帧舟 VFPack", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
        if (SmokeTestImagePath is not null) Shutdown(1);
    }
}
