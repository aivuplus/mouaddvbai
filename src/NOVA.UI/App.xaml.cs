using System.IO;
using System.Windows;
using System.Windows.Threading;
using NOVA.Logging;

namespace NOVA.UI;

public partial class App : Application
{
    public static string DataDir { get; } = DataFolder.Path;   // %LOCALAPPDATA%\YOURINADVB (moved from MouadDVB once)

    protected override void OnStartup(StartupEventArgs e)
    {
        string? migrated = MigrateFromNova();
        Directory.CreateDirectory(DataDir);
        Log.Init(DataDir, "app");
        Log.Info("YOURINADVB starting");
        if (DataFolder.Note.Length > 0) Log.Info(DataFolder.Note);
        if (migrated != null) Log.Info(migrated);
        DispatcherUnhandledException += OnUiError;
        AppDomain.CurrentDomain.UnhandledException += (_, a) => Log.Error("Unhandled", a.ExceptionObject as Exception);
        base.OnStartup(e);
    }

    /// <summary>First start on a PC that ran NOVA DVB Studio: channels, satellites and settings are copied over.</summary>
    private static string? MigrateFromNova()
    {
        try
        {
            var old = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NOVA DVB Studio");
            var db = Path.Combine(old, "nova.db");
            if (Directory.Exists(DataDir) && File.Exists(Path.Combine(DataDir, "nova.db"))) return null;
            if (!File.Exists(db)) return null;
            Directory.CreateDirectory(DataDir);
            foreach (var f in Directory.GetFiles(old, "nova.db*")) File.Copy(f, Path.Combine(DataDir, Path.GetFileName(f)), false);
            return "Channels and settings copied from NOVA DVB Studio (" + old + ")";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return "Copy from NOVA DVB Studio failed: " + ex.Message; }
    }

    private static void OnUiError(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Log.Error("UI error", e.Exception);
        e.Handled = true;
    }
}
