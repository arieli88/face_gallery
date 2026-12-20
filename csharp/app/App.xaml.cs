using System.IO;
using System.Windows;
using FaceGallery.Core;
using FaceGallery.UI;

namespace FaceGallery;

public partial class App : Application
{
    /// <summary>Index, names, likes and log. Outside the program folder, so replacing the program keeps them.</summary>
    public static readonly string DataDir = Environment.GetEnvironmentVariable("FACEGALLERY_DATA")
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FaceGallery");
    static readonly Lock LogGate = new();

    public static void Log(string line)
    {
        try
        {
            lock (LogGate)
            {
                var file = Path.Combine(DataDir, "log.txt");
                if (new FileInfo(file) is { Exists: true, Length: > 5 << 20 }) File.Move(file, file + ".old", true);
                File.AppendAllText(file, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {line}{Environment.NewLine}");
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* a log that cannot be written must not stop the app */ }
    }

    /// <summary>When started through dotnet.exe, a console window comes along; let go of it so it closes.</summary>
    [System.Runtime.InteropServices.DllImport("kernel32.dll")] static extern bool FreeConsole();

    protected override void OnStartup(StartupEventArgs e)
    {
        FreeConsole();
        base.OnStartup(e);
        DispatcherUnhandledException += (_, x) =>
        {
            Log(x.Exception.ToString());
            MessageBox.Show($"הפעולה נכשלה: {x.Exception.Message}", "גלריית פנים", MessageBoxButton.OK, MessageBoxImage.Warning, MessageBoxResult.OK, MessageBoxOptions.RtlReading | MessageBoxOptions.RightAlign);
            x.Handled = true;
        };
        try
        {
            Directory.CreateDirectory(DataDir);
            MainWindow = new MainWindow(new Db(Path.Combine(DataDir, "library.db")));
            MainWindow.Show();
        }
        catch (Exception x)
        {
            Log(x.ToString());
            MessageBox.Show($"התוכנה לא הצליחה לעלות: {x.Message}", "גלריית פנים");
            Shutdown(1);
        }
    }
}
