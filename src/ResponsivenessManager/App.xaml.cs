using Microsoft.UI.Xaml;

namespace ResponsivenessManager;

public partial class App : Application
{
    private MainWindow? window;

    public App()
    {
        InitializeComponent();
        UnhandledException += (_, args) =>
        {
            LogCrash(args.Exception);
            // After startup, a failed handler (often an async void click) should not take the whole monitor down.
            if (window is not null && args.Exception is not (LayoutCycleException or OutOfMemoryException)) args.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) => { if (args.ExceptionObject is Exception exception) LogCrash(exception); };
        TaskScheduler.UnobservedTaskException += (_, args) => LogCrash(args.Exception);
    }

    /// <summary>Appends unhandled exceptions (UI, background threads, unobserved tasks) to crash.log next to settings.json.</summary>
    private static void LogCrash(Exception exception)
    {
        try
        {
            var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ResponsivenessManager");
            Directory.CreateDirectory(directory);
            File.AppendAllText(Path.Combine(directory, "crash.log"), $"{DateTime.Now:O}\n{exception}\n\n");
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        try
        {
            if (Core.Updates.UpdateInstaller.StartPendingRecovery(AppContext.BaseDirectory))
            {
                Exit();
                return;
            }
        }
        catch (Exception exception)
        {
            LogCrash(exception);
            RecoveryMessage(IntPtr.Zero, "An interrupted update could not be recovered automatically.\n\n" +
                exception.Message + "\n\nUse recover.ps1 from the protected update job in a trusted administrator PowerShell session. " +
                "The app will not continue with a potentially mixed installation.", "Responsiveness Manager recovery", 0x10);
            Exit();
            return;
        }
        window = new MainWindow();
        window.Activate();
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, EntryPoint = "MessageBoxW")]
    private static extern int RecoveryMessage(IntPtr window, string text, string title, uint type);
}
