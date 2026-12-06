namespace Cuepoint;

/// <summary>
/// The user's own folders, as the system names them.
/// </summary>
static class UserFolders
{
    /// <summary>
    /// The user's Music folder. On Linux .NET takes it from the desktop's XDG user-dirs settings, and gives nothing
    /// where there are none (a server, WSL, a bare window manager), so it's ~/Music there, as the XDG default has it.
    /// </summary>
    public static string Music => MusicOr(Environment.GetFolderPath(Environment.SpecialFolder.MyMusic), Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));

    internal static string MusicOr(string system, string home) => system.Length > 0 ? system : Path.Combine(home, "Music");
}
