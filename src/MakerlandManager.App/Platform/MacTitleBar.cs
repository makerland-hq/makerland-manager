using System.Runtime.InteropServices;
using Avalonia.Controls;

namespace MakerlandManager.App.Platform;

/// <summary>
/// Gives a macOS window an empty unified toolbar, so its title bar is 52 points tall with the traffic lights in the
/// middle. Avalonia removes a window's toolbar when it extends the client area, so call this once the window has opened.
/// In full screen the system draws the toolbar as an opaque strip over the content, so the window has none there.
/// </summary>
internal static partial class MacTitleBar
{
    private const string ObjC = "/usr/lib/libobjc.A.dylib";
    private const nint NSWindowToolbarStyleUnified = 3;

    internal static void Attach(Window window)
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        // Only entering and leaving full screen change the toolbar; minimizing or zooming leaves it be.
        bool? fullScreen = null;
        void Update()
        {
            var now = window.WindowState == WindowState.FullScreen;
            if (now != fullScreen && Apply(window, now))
            {
                fullScreen = now;
            }
        }

        window.Opened += (_, _) => Update();
        window.PropertyChanged += (_, e) =>
        {
            if (e.Property == Window.WindowStateProperty)
            {
                Update();
            }
        };
        Update();
    }

    /// <returns>Whether the window had a native handle to change yet.</returns>
    private static bool Apply(Window window, bool fullScreen)
    {
        if (window.TryGetPlatformHandle() is not { HandleDescriptor: "NSWindow", Handle: var nsWindow and not 0 })
        {
            return false;
        }

        if (fullScreen)
        {
            Send(nsWindow, Sel("setToolbar:"), 0);
            return true;
        }

        var toolbar = Send(Send(objc_getClass("NSToolbar"), Sel("alloc")), Sel("init"));
        SendBool(toolbar, Sel("setShowsBaselineSeparator:"), false);
        Send(nsWindow, Sel("setToolbar:"), toolbar);
        Send(nsWindow, Sel("setToolbarStyle:"), NSWindowToolbarStyleUnified);
        Send(toolbar, Sel("release"));
        return true;
    }

    private static nint Sel(string name) => sel_registerName(name);

    [LibraryImport(ObjC, StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint objc_getClass(string name);

    [LibraryImport(ObjC, StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint sel_registerName(string name);

    [LibraryImport(ObjC, EntryPoint = "objc_msgSend")]
    private static partial nint Send(nint receiver, nint selector);

    [LibraryImport(ObjC, EntryPoint = "objc_msgSend")]
    private static partial void Send(nint receiver, nint selector, nint argument);

    [LibraryImport(ObjC, EntryPoint = "objc_msgSend")]
    private static partial void SendBool(nint receiver, nint selector, [MarshalAs(UnmanagedType.I1)] bool argument);
}
