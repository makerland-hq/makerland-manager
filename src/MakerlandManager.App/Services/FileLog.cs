using System.Diagnostics;
using System.Globalization;
using MakerlandManager.Core.Settings;

namespace MakerlandManager.App.Services;

/// <summary>Everything the app traces, in one file that is set aside once it's large. Safe from any thread.</summary>
public sealed class FileLog : TraceListener
{
    private const long MaxBytes = 2 << 20;

    private readonly Lock gate = new();
    private readonly StreamWriter? writer;
    private bool midLine;

    public FileLog(string directory)
    {
        try
        {
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, "app.log");
            if (File.Exists(path) && new FileInfo(path).Length > MaxBytes)
            {
                File.Move(path, Path.Combine(directory, "app.previous.log"), overwrite: true);
            }

            writer = new StreamWriter(new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite)) { AutoFlush = true };
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // The app works without its log.
        }
    }

    public static string DefaultDirectory =>
        OperatingSystem.IsMacOS()
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Logs", "Makerland Manager")
            : Path.Combine(Path.GetDirectoryName(ClientSettings.CacheDirectory)!, "Logs");

    public override bool IsThreadSafe => true;

    public override void Write(string? message)
    {
        lock (gate)
        {
            if (!midLine)
            {
                writer?.Write(DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss.fff zzz ", CultureInfo.InvariantCulture));
            }

            writer?.Write(message);
            midLine = true;
        }
    }

    public override void WriteLine(string? message)
    {
        lock (gate)
        {
            Write(message);
            writer?.WriteLine();
            midLine = false;
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            writer?.Dispose();
        }

        base.Dispose(disposing);
    }
}
