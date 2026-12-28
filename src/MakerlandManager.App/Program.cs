using System.Diagnostics;
using Avalonia;
using MakerlandManager.App.Platform;
using MakerlandManager.App.Services;

namespace MakerlandManager.App;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        using var log = new FileLog(FileLog.DefaultDirectory);
        Trace.Listeners.Add(log);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Trace.TraceError($"Crashed: {e.ExceptionObject}");
        TaskScheduler.UnobservedTaskException += (_, e) => Trace.TraceWarning($"Unobserved: {e.Exception}");
        Trace.TraceInformation($"Makerland Manager {AppVersion.Full} on {Environment.OSVersion}");

        using var instance = OperatingSystem.IsMacOS() ? null : SingleInstance.Claim($"makerland-manager-{Process.GetCurrentProcess().SessionId}");
        if (instance is null && !OperatingSystem.IsMacOS())
        {
            return 0;
        }

        if (OperatingSystem.IsWindows())
        {
            HiddenConsole.Attach();
        }

        return AppBuilder.Configure(() => new App(instance)).UsePlatformDetect().LogToTrace().StartWithClassicDesktopLifetime(args);
    }

    /// <summary>For the designer.</summary>
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>().UsePlatformDetect().LogToTrace();
}
