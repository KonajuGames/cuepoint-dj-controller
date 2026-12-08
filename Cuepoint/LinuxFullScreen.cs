using Brutal.GlfwApi;
using Brutal.Numerics;

namespace Cuepoint;

/// <summary>
/// The window full screen on Linux, on the screen it's mostly on, at that screen's own resolution, so the display isn't
/// switched to another mode. The desktop takes its frame away while it's there (X11's _NET_WM_STATE_FULLSCREEN, or
/// Wayland's xdg_toplevel full screen, as GLFW asks), so the title bar's own buttons stand in for its buttons. Coming
/// back puts the window where it was, and as big, maximised again if it was; on Wayland the desktop says where.
/// </summary>
sealed class LinuxFullScreen(GlfwWindow window)
{
    int2 _position, _size;
    bool _wasMaximised;

    /// <summary>
    /// Whether the window is full screen.
    /// </summary>
    public bool Is => window.Monitor.NativeHandle != 0;

    /// <summary>
    /// Takes the window full screen, or back out of it.
    /// </summary>
    public void Toggle()
    {
        if (Is)
        {
            window.SetWindowed(_position, _size);
            if (_wasMaximised)
                window.Maximize();
            return;
        }
        _wasMaximised = window.IsMaximised;
        if (_wasMaximised)
            window.Restore();
        (_position, _size) = (window.Position, window.Size);
        var monitor = ScreenUnder(window.Position + window.Size / 2);
        var mode = monitor.VideoMode;
        window.SetFullscreen(monitor, new int2(mode.Width, mode.Height), mode.RefreshRate);
    }

    /// <summary>
    /// The screen <paramref name="point"/> (in screen coordinates) is on; the primary one if it's on none, as on
    /// Wayland, which doesn't say where a window is.
    /// </summary>
    static GlfwMonitor ScreenUnder(int2 point)
    {
        foreach (var monitor in Glfw.GetMonitors())
        {
            var (at, mode) = (monitor.Position, monitor.VideoMode);
            if (point.X >= at.X && point.Y >= at.Y && point.X < at.X + mode.Width && point.Y < at.Y + mode.Height)
                return monitor;
        }
        return Glfw.PrimaryMonitor;
    }
}
