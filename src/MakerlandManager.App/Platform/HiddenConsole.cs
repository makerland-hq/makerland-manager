using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace MakerlandManager.App.Platform;

/// <summary>
/// Gives the app a console with no window. PowerShell remoting starts <c>ssh</c> to inherit its parent's console, with
/// no option to hide it, so from a process without one every session opens a console window.
/// </summary>
[SupportedOSPlatform("windows")]
public static partial class HiddenConsole
{
    private const int AlreadyAttached = 5;

    public static void Attach()
    {
        // AllocConsole would flash a window. A console outlives the process it was made for while another is attached.
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/d /c \"echo ready& set /p _=\"")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        try
        {
            using var owner = Process.Start(start)!;
            // Its console exists once it has written something.
            owner.StandardOutput.ReadLine();
            if (!AttachConsole(owner.Id) && Marshal.GetLastPInvokeError() is var error and not AlreadyAttached)
            {
                Trace.TraceWarning($"Couldn't attach a hidden console, so ssh will show windows: {Marshal.GetPInvokeErrorMessage(error)}");
            }

            owner.StandardInput.Close();
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException)
        {
            Trace.TraceWarning($"Couldn't make a hidden console, so ssh will show windows: {e.Message}");
        }
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AttachConsole(int processId);
}
