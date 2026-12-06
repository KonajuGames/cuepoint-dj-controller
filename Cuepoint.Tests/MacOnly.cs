namespace Cuepoint.Tests;

/// <summary>
/// A test of what only a Mac has (Core Audio, its command-line tools), skipped elsewhere.
/// </summary>
public sealed class MacFactAttribute : FactAttribute
{
    public MacFactAttribute()
    {
        if (!OperatingSystem.IsMacOS())
            Skip = "Needs a Mac";
    }
}

/// <summary>
/// A theory of what only a Mac has, skipped elsewhere; see <see cref="MacFactAttribute"/>.
/// </summary>
public sealed class MacTheoryAttribute : TheoryAttribute
{
    public MacTheoryAttribute()
    {
        if (!OperatingSystem.IsMacOS())
            Skip = "Needs a Mac";
    }
}

/// <summary>
/// A test of what Windows and the Mac each do their own way (reading songs' tags), skipped elsewhere.
/// </summary>
public sealed class WindowsOrMacFactAttribute : FactAttribute
{
    public WindowsOrMacFactAttribute()
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsMacOS())
            Skip = "Needs Windows or a Mac";
    }
}
