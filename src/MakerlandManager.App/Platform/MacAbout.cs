using System.Runtime.InteropServices;

namespace MakerlandManager.App.Platform;

/// <summary>The standard macOS About panel, named and versioned from the app rather than its bundle, which a dev build lacks.</summary>
internal static partial class MacAbout
{
    private const string ObjC = "/usr/lib/libobjc.A.dylib";

    public static void Show(string name)
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        var options = Send(objc_getClass("NSMutableDictionary"), Sel("dictionary"));
        Set(options, "ApplicationName", name);
        Set(options, "ApplicationVersion", AppVersion.Number);
        Set(options, "Version", AppVersion.Commit);
        var app = Send(objc_getClass("NSApplication"), Sel("sharedApplication"));
        Send(app, Sel("orderFrontStandardAboutPanelWithOptions:"), options);
    }

    private static void Set(nint dictionary, string key, string value) =>
        Send(dictionary, Sel("setObject:forKey:"), String(value), String(key));

    private static nint String(string value) => SendString(objc_getClass("NSString"), Sel("stringWithUTF8String:"), value);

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
    private static partial void Send(nint receiver, nint selector, nint first, nint second);

    [LibraryImport(ObjC, EntryPoint = "objc_msgSend", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint SendString(nint receiver, nint selector, string argument);
}
