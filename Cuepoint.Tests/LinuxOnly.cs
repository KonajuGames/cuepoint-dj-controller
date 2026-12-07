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

/// <summary>
/// A theory about what only the Linux build has, skipped elsewhere.
/// </summary>
public sealed class LinuxTheoryAttribute : TheoryAttribute
{
    public LinuxTheoryAttribute()
    {
        if (!OperatingSystem.IsLinux())
            Skip = "Needs Linux";
    }
}
