using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Brutal.GlfwApi;
using Brutal.GlfwApi.Cocoa;

namespace Cuepoint;

/// <summary>
/// The Mac's own full screen for the window, in a Space of its own, as its green button does: unlike GLFW's
/// full-screen mode, it leaves the display as it is, so Cmd + Tab, other displays and notifications carry on as usual.
/// </summary>
[SupportedOSPlatform("macos")]
static partial class MacFullScreen
{
    // NSWindowStyleMaskFullScreen.
    const ulong FULL_SCREEN = 1 << 14;

    const string OBJC = "/usr/lib/libobjc.A.dylib";

    /// <summary>
    /// Whether the window is full screen, or on its way there.
    /// </summary>
    public static bool Is(GlfwWindow window) =>
        window.GetCocoaWindow() is var nsWindow && nsWindow != 0 && (SendULong(nsWindow, sel_registerName("styleMask")) & FULL_SCREEN) != 0;

    /// <summary>
    /// Takes the window full screen, or out of it, easing across as the Mac does.
    /// </summary>
    public static void Toggle(GlfwWindow window)
    {
        if (window.GetCocoaWindow() is var nsWindow && nsWindow != 0)
            Send(nsWindow, sel_registerName("toggleFullScreen:"), 0);
    }

    [LibraryImport(OBJC, StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint sel_registerName(string name);

    [LibraryImport(OBJC, EntryPoint = "objc_msgSend")]
    private static partial ulong SendULong(nint receiver, nint selector);

    [LibraryImport(OBJC, EntryPoint = "objc_msgSend")]
    private static partial void Send(nint receiver, nint selector, nint argument);
}
