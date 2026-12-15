using System;
using System.Threading;
using System.Windows.Forms;

namespace WindowsSQM;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        using var mutex = new Mutex(true, @"Global\WindowsSQM_SingleInstance_v2", out bool isNewInstance);
        if (!isNewInstance)
        {
            MessageBox.Show(
                "WindowsSQM is already running (check your system tray).",
                "WindowsSQM",
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);
            return;
        }

        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);

        Application.ThreadException += (_, e) =>
            MessageBox.Show($"UI Error: {e.Exception.Message}", "WindowsSQM Error", MessageBoxButtons.OK, MessageBoxIcon.Error);

        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            if (e.ExceptionObject is Exception ex)
                MessageBox.Show($"Fatal Error: {ex.Message}", "WindowsSQM Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
        };

        Application.Run(new MainForm());
    }
}
