using System.Windows;
using System.Threading;
using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace AudioDsp.Desktop;

public partial class App : Application
{
    private Mutex? instance;

    protected override void OnStartup(StartupEventArgs args)
    {
        base.OnStartup(args);
        instance = new Mutex(true, @"Local\AudioDSP.SingleInstance.8F1D0CF9", out var first);
        if (!first)
        {
            EventWaitHandle.TryOpenExisting(@"Local\AudioDSP.Show.8F1D0CF9", out var existing);
            existing?.Set();
            existing?.Dispose();
            Shutdown();
            return;
        }
        AppDomain.CurrentDomain.UnhandledException += (_, error) => SettingsStore.Log(error.ExceptionObject.ToString() ?? "应用异常");
        try
        {
            var window = new MainWindow();
            MainWindow = window;
            window.Show();
            if (args.Args.Contains("--tray"))
                window.Hide();
        }
        catch (Exception error)
        {
            SettingsStore.Log(error.ToString());
            MessageBox.Show(error.GetBaseException().Message, "AudioDSP 启动失败", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    protected override void OnExit(ExitEventArgs args)
    {
        instance?.Dispose();
        base.OnExit(args);
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr handle, int attribute, ref int value, int size);

    internal static void DarkTitle(Window window)
    {
        window.SourceInitialized += (_, _) =>
        {
            int enabled = 1;
            DwmSetWindowAttribute(new WindowInteropHelper(window).Handle, 20, ref enabled, sizeof(int));
        };
    }
}
