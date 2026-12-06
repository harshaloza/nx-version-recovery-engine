using System.IO;
using System.Windows;
using System.Windows.Threading;

namespace NxRecovery.Desktop;

public partial class App : Application
{
    public static string ErrorLog { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NxRecovery", "ui-errors.log");

    bool _showing;
    string? _lastError;
    int _repeats;
    const long MaxLogBytes = 5 * 1024 * 1024;

    protected override void OnStartup(StartupEventArgs e)
    {
        DispatcherUnhandledException += OnUnhandled;
        base.OnStartup(e);
    }

    /// <summary>
    /// Every UI exception is written to the UI error log. Only one message box is shown at a time:
    /// a modal box pumps messages, so a repeating error must not open boxes inside boxes.
    /// </summary>
    void OnUnhandled(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        e.Handled = true;
        // A repeating error is written once (then counted), and the log never grows past MaxLogBytes.
        string key = e.Exception.GetType().FullName + ": " + e.Exception.Message;
        _repeats = key == _lastError ? _repeats + 1 : 0;
        _lastError = key;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(ErrorLog)!);
            bool full = File.Exists(ErrorLog) && new FileInfo(ErrorLog).Length > MaxLogBytes;
            if (!full && _repeats == 0) File.AppendAllText(ErrorLog, $"{DateTime.Now:O} {e.Exception}\n\n");
            else if (!full && (_repeats & (_repeats - 1)) == 0) File.AppendAllText(ErrorLog, $"{DateTime.Now:O} (same error repeated {_repeats} times)\n");
        }
        catch { /* logging must not throw */ }
        if (_showing || _repeats > 0) return;
        _showing = true;
        try { MessageBox.Show(e.Exception.Message + "\n\nDetails: " + ErrorLog, "NX Version Recovery", MessageBoxButton.OK, MessageBoxImage.Error); }
        finally { _showing = false; }
    }
}
