using System.IO.Pipes;
using System.Runtime.InteropServices;

namespace MakerlandManager.App.Platform;

/// <summary>
/// Keeps the app to one process per user, as macOS does for a bundled app by itself. A second launch asks the first to
/// open another window, and should then exit.
/// </summary>
public sealed partial class SingleInstance : IDisposable
{
    private readonly CancellationTokenSource closing = new();
    private readonly NamedPipeServerStream pipe;

    private SingleInstance(NamedPipeServerStream pipe)
    {
        this.pipe = pipe;
        _ = ListenAsync();
    }

    /// <summary>Raised on a thread-pool thread when the app is launched again.</summary>
    public event EventHandler? LaunchedAgain;

    /// <summary>Claims <paramref name="name"/>, or returns null after telling the process that holds it.</summary>
    public static SingleInstance? Claim(string name)
    {
        try
        {
            return new SingleInstance(new NamedPipeServerStream(
                name, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly | PipeOptions.FirstPipeInstance));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            try
            {
                if (OperatingSystem.IsWindows())
                {
                    AllowSetForegroundWindow(AnyProcess);
                }

                using var first = new NamedPipeClientStream(".", name, PipeDirection.Out, PipeOptions.CurrentUserOnly);
                first.Connect(TimeSpan.FromSeconds(3));
            }
            catch (Exception failure) when (failure is IOException or TimeoutException or UnauthorizedAccessException)
            {
                System.Diagnostics.Trace.TraceWarning($"Makerland Manager is running but didn't answer: {failure.Message}");
            }

            return null;
        }
    }

    private async Task ListenAsync()
    {
        try
        {
            while (true)
            {
                await pipe.WaitForConnectionAsync(closing.Token);
                // Ends when the client closes: disconnecting sooner fails its check of who owns the pipe.
                await pipe.ReadAsync(new byte[1], closing.Token);
                pipe.Disconnect();
                LaunchedAgain?.Invoke(this, EventArgs.Empty);
            }
        }
        catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException)
        {
        }
        catch (Exception e)
        {
            System.Diagnostics.Trace.TraceError($"Stopped listening for other launches: {e}");
        }
    }

    public void Dispose()
    {
        closing.Cancel();
        pipe.Dispose();
        closing.Dispose();
    }

    private const int AnyProcess = -1;

    // Without it Windows only flashes the first instance's taskbar button.
    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AllowSetForegroundWindow(int processId);
}
