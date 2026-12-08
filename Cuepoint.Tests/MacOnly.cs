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

/// <summary>
/// A test of what macOS asks the user before allowing (Apple Music's library), skipped elsewhere and on a CI runner,
/// where no one's there to answer and the asking never ends.
/// </summary>
public sealed class MacAskingFactAttribute : FactAttribute
{
    public MacAskingFactAttribute()
    {
        if (!OperatingSystem.IsMacOS())
            Skip = "Needs a Mac";
        else if (Environment.GetEnvironmentVariable("CI") is { Length: > 0 })
            Skip = "macOS asks first, and no one's there to answer on a CI runner";
    }
}
