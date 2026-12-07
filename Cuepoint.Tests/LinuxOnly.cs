namespace Cuepoint.Tests;

/// <summary>
/// A test of what only the Linux build has (stb_image, ALSA), skipped elsewhere.
/// </summary>
public sealed class LinuxFactAttribute : FactAttribute
{
    public LinuxFactAttribute()
    {
        if (!OperatingSystem.IsLinux())
            Skip = "Needs Linux";
    }
}
