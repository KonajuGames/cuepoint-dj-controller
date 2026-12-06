using Brutal.Numerics;
using Cue.Framework.UI;

namespace Cuepoint;

/// <summary>
/// How big the app's drawn and how small its window can go, from the size chosen and the screen.
/// <para>
/// A window is measured in the screen's own units: on Windows its pixels, and on a Mac points, which a Retina screen
/// draws with two pixels each (<see cref="PixelsPerPoint"/>), its size told in points too. The size chosen,
/// <see cref="Chosen"/>, is a share of the size the app's designed at in those units, so 100% on a Mac is the size
/// everything else on it is, Retina or not; <see cref="Pixels"/> is how many of the window's pixels that makes each of
/// the UI's units, for drawing.
/// </para>
/// </summary>
/// <param name="Chosen">The size drawn at, as a share of the designed size: what the options show.</param>
/// <param name="Largest">The biggest share the screen has room for.</param>
/// <param name="PixelsPerPoint">The window's pixels to each of its units: 2 on a Retina screen, otherwise 1.</param>
/// <param name="MinimumWindow">The smallest the window can go, in its own units.</param>
readonly record struct WindowSizing(float Chosen, float Largest, float PixelsPerPoint, int2 MinimumWindow)
{
    /// <summary>
    /// The smallest the app lays out in without drawing the decks and mixer over each other, in the UI's units.
    /// </summary>
    public static readonly float2 Smallest = new(1280, 720);

    /// <summary>
    /// The window's pixels to each of the UI's units.
    /// </summary>
    public float Pixels => Chosen * PixelsPerPoint;

    /// <summary>
    /// The sizing for a screen <paramref name="screen"/> big in the window's units, whose system scale is
    /// <paramref name="contentScale"/> (GLFW's: Windows' scale setting, or a Mac's pixels to a point), with
    /// <paramref name="chosen"/> picked in the options or none for the system's own.
    /// </summary>
    public static WindowSizing For(float? chosen, float contentScale, int2 screen, bool mac)
    {
        // A Mac's scale is already in its points: its own look is 100%, drawn on as many pixels as it has for each.
        var pixelsPerPoint = mac && contentScale > 1 && float.IsFinite(contentScale) ? contentScale : 1;
        var systemScale = mac ? 1 : contentScale;
        var largest = ScreenScale.Largest(screen.X, screen.Y, Smallest);
        var drawn = ScreenScale.Use(chosen, systemScale, largest);
        var minimum = new int2((int)MathF.Min(Smallest.X * drawn, screen.X), (int)MathF.Min(Smallest.Y * drawn, screen.Y));
        return new WindowSizing(drawn, largest, pixelsPerPoint, minimum);
    }

    /// <summary>
    /// What "as the system has it" is, for the options to name.
    /// </summary>
    public static float SystemScale(float contentScale, bool mac) => mac ? 1 : contentScale;
}
