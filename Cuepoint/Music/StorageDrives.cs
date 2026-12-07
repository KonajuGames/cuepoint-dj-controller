using Cue.Framework.Window;

namespace Cuepoint.Music;

/// <summary>
/// The drives music can be on, and which one a file's on, on Windows, a Mac or Linux. Windows has a drive letter for
/// each. A Mac has one tree: the startup disk is /, and every other volume (a USB stick, a second drive, a network
/// share) is mounted as a folder in /Volumes, where the startup disk also appears, as a link back to /. Linux has one
/// tree too, with what's plugged in mounted in /media/(user) or /run/media/(user), and other drives often in /mnt.
/// </summary>
static class StorageDrives
{
    const string VOLUMES = "/Volumes/";

    /// <summary>
    /// What a file or folder name mustn't have, wherever the app runs: what Windows forbids, which is more than a Mac
    /// does, since a drive (a FAT or exFAT stick, say) can be written on one and read on the other.
    /// </summary>
    public static IReadOnlySet<char> InvalidNameChars { get; } =
        Path.GetInvalidFileNameChars().Concat("<>:\"/\\|?*").Concat(Enumerable.Range(0, 32).Select(i => (char)i)).ToHashSet();

    /// <summary>
    /// A path relative to a drive, as a drive's own files keep it, made one for this computer. They're kept with
    /// Windows' separators wherever they're written, so a drive's library and playlists work on Windows and a Mac
    /// alike.
    /// </summary>
    public static string FromKept(string relative) => FromKept(relative, OperatingSystem.IsWindows());

    internal static string FromKept(string relative, bool windows) => windows ? relative : relative.Replace('\\', '/');

    /// <summary>
    /// A path relative to a drive, made as the drive's own files keep it: with Windows' separators.
    /// </summary>
    public static string ToKept(string relative) => ToKept(relative, OperatingSystem.IsWindows());

    internal static string ToKept(string relative, bool windows) => windows ? relative : relative.Replace('/', '\\');

    /// <summary>
    /// The drive the system's on: C:\ (or whichever Windows is on), or / on a Mac or Linux.
    /// </summary>
    public static string SystemRoot { get; } =
        OperatingSystem.IsWindows() ? Path.GetPathRoot(Environment.SystemDirectory) is { Length: > 0 } root ? root : "C:\\" : "/";

    /// <summary>
    /// The root of the drive <paramref name="path"/> is on, with a separator at the end; null if it has none.
    /// </summary>
    public static string? RootOf(string path)
    {
        if (string.IsNullOrEmpty(path))
            return null;
        if (OperatingSystem.IsLinux())
            return Path.IsPathRooted(path) ? LinuxRootOf(Path.GetFullPath(path), LinuxDrives()) : null;
        if (!OperatingSystem.IsMacOS())
            return Path.GetPathRoot(Path.IsPathRooted(path) ? Path.GetFullPath(path) : path) is { Length: > 0 } root ? root : null;
        return Path.IsPathRooted(path) ? MacRootOf(Path.GetFullPath(path), MacStartupName) : null;
    }

    /// <summary>
    /// The root of the Mac drive <paramref name="fullPath"/> is on: /Volumes/name/ for one in /Volumes, unless it's
    /// <paramref name="startupName"/> (the startup disk's link back to /), or / for anything else.
    /// </summary>
    internal static string MacRootOf(string fullPath, string? startupName)
    {
        if (!fullPath.StartsWith(VOLUMES, StringComparison.OrdinalIgnoreCase))
            return "/";
        var end = fullPath.IndexOf('/', VOLUMES.Length);
        var name = end < 0 ? fullPath[VOLUMES.Length..] : fullPath[VOLUMES.Length..end];
        if (name.Length == 0 || string.Equals(name, startupName, StringComparison.OrdinalIgnoreCase))
            return "/";
        return VOLUMES + name + "/";
    }

    /// <summary>
    /// The drives there are now that could hold music, by root and the name to show for each, the system's first, on a
    /// Mac or Linux, which list many more mounts of the system's own. Null on Windows, where the caller lists Windows'
    /// own.
    /// </summary>
    public static IReadOnlyList<(string Root, string Label)>? ListedDrives() =>
        OperatingSystem.IsMacOS() ? MacDrives(MacVolumes())
        : OperatingSystem.IsLinux() ? LinuxDrives().Select(drive => (drive.Root, drive.Label)).ToList()
        : null;

    /// <summary>
    /// A Linux drive: where it's mounted, with a separator at the end, its name, and whether it can be unplugged and
    /// taken away.
    /// </summary>
    internal readonly record struct LinuxDrive(string Root, string Label, bool Removable);

    /// <summary>
    /// Where Linux mounts drives a user would think of as drives: what's plugged in (udisks puts it in /media/(user)
    /// on Debian and Ubuntu, /run/media/(user) on Fedora and Arch), and what's mounted by hand in /mnt. WSL's own
    /// mounts in /mnt/wsl and /mnt/wslg aren't drives.
    /// </summary>
    static readonly string[] RemovablePlaces = ["/media/", "/run/media/"];

    /// <summary>
    /// The kinds of mount that are the system's own, not drives: memory, the kernel's views of itself, and the like.
    /// </summary>
    static readonly HashSet<string> SystemTypes =
    [
        "tmpfs", "devtmpfs", "ramfs", "proc", "sysfs", "cgroup", "cgroup2", "overlay", "squashfs", "autofs", "devpts",
        "mqueue", "debugfs", "tracefs", "securityfs", "pstore", "bpf", "configfs", "fusectl", "binfmt_misc", "hugetlbfs",
        "nsfs", "efivarfs", "rpc_pipefs", "nfsd", "fuse.portal", "fuse.gvfsd-fuse", "fuse.snapfuse",
    ];

    /// <summary>
    /// Network file systems, which are drives but can't be unplugged.
    /// </summary>
    static readonly HashSet<string> NetworkTypes = ["nfs", "nfs4", "cifs", "smb3", "smbfs", "fuse.sshfs", "afs", "ceph", "fuse.rclone", "davfs", "fuse.davfs"];

    /// <summary>
    /// The drives in <paramref name="mounts"/>: / as "Computer", then those in /media, /run/media and /mnt, by where
    /// they are, each named as its folder is.
    /// </summary>
    internal static IReadOnlyList<LinuxDrive> LinuxDrives(IEnumerable<LinuxShell.Mount> mounts)
    {
        var drives = new List<LinuxDrive> { new("/", "Computer", false) };
        foreach (var mount in mounts.OrderBy(mount => mount.Point, StringComparer.Ordinal))
        {
            var root = mount.Point.TrimEnd('/') + "/";
            var removable = RemovablePlaces.Any(place => root.StartsWith(place, StringComparison.Ordinal) && root.Length > place.Length);
            var mounted = root.StartsWith("/mnt/", StringComparison.Ordinal) && root.Length > 5 && !root.StartsWith("/mnt/wsl/", StringComparison.Ordinal) && !root.StartsWith("/mnt/wslg/", StringComparison.Ordinal);
            if ((!removable && !mounted) || SystemTypes.Contains(mount.Type) || drives.Any(drive => drive.Root == root))
                continue;
            var label = Path.GetFileName(root.TrimEnd('/'));
            // WSL mounts Windows' drives as /mnt/c and on, which are better known by their letters.
            if (mount.Type is "9p" or "drvfs" && root.Length == 7 && root.StartsWith("/mnt/", StringComparison.Ordinal) && char.IsAsciiLetter(label[0]))
                label = char.ToUpperInvariant(label[0]) + ":";
            drives.Add(new(root, label, removable && !NetworkTypes.Contains(mount.Type)));
        }
        return drives;
    }

    /// <summary>
    /// The root of the drive <paramref name="fullPath"/> is on, of <paramref name="drives"/>: the one that starts it
    /// most, or / for anything else.
    /// </summary>
    internal static string LinuxRootOf(string fullPath, IReadOnlyList<LinuxDrive> drives)
    {
        var best = "/";
        foreach (var drive in drives)
        {
            var inside = fullPath.StartsWith(drive.Root, StringComparison.Ordinal) || fullPath == drive.Root.TrimEnd('/');
            if (inside && drive.Root.Length > best.Length)
                best = drive.Root;
        }
        return best;
    }

    /// <summary>
    /// Whether the Linux drive at <paramref name="root"/> can be unplugged and taken away.
    /// </summary>
    public static bool IsLinuxRemovable(string root) =>
        LinuxDrives().Any(drive => drive.Removable && drive.Root == root.TrimEnd('/') + "/");

    static readonly object LinuxLock = new();
    static IReadOnlyList<LinuxDrive> _linuxDrives = [];
    static long? _linuxDrivesAt;

    /// <summary>
    /// The Linux drives now, read from /proc/self/mounts at most once a second, as a file's drive is asked for often.
    /// </summary>
    static IReadOnlyList<LinuxDrive> LinuxDrives()
    {
        lock (LinuxLock)
        {
            var now = Environment.TickCount64;
            if (_linuxDrivesAt is not { } at || now - at >= 1000)
            {
                string table;
                try
                {
                    table = File.ReadAllText("/proc/self/mounts");
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    table = "";
                }
                _linuxDrives = LinuxDrives(LinuxShell.ParseMounts(table));
                _linuxDrivesAt = now;
            }
            return _linuxDrives;
        }
    }

    /// <summary>
    /// The drives for the folders found in /Volumes (by name, and where each links to if it's a link): / under the
    /// startup disk's name (the one linking to /), then the rest by name. Hidden ones (starting with a dot) are left
    /// out.
    /// </summary>
    internal static IReadOnlyList<(string Root, string Label)> MacDrives(IEnumerable<(string Name, string? LinkTarget)> volumes)
    {
        var list = volumes.Where(volume => volume.Name.Length > 0 && volume.Name[0] != '.').ToList();
        var startup = list.FirstOrDefault(volume => volume.LinkTarget == "/").Name;
        // A startup disk named with nothing but spaces would otherwise show with no name at all.
        var drives = new List<(string Root, string Label)> { ("/", string.IsNullOrWhiteSpace(startup) ? "Macintosh HD" : startup) };
        drives.AddRange(
            list.Where(volume => volume.LinkTarget != "/")
                .OrderBy(volume => volume.Name, StringComparer.OrdinalIgnoreCase)
                .Select(volume => (VOLUMES + volume.Name + "/", volume.Name))
        );
        return drives;
    }

    /// <summary>
    /// The startup disk's name, as its link in /Volumes has it; null if there's no such link.
    /// </summary>
    static string? MacStartupName => MacVolumes().FirstOrDefault(volume => volume.LinkTarget == "/").Name;

    static IEnumerable<(string Name, string? LinkTarget)> MacVolumes()
    {
        DirectoryInfo[] folders;
        try
        {
            folders = new DirectoryInfo(VOLUMES).GetDirectories();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return [];
        }
        return folders.Select(folder => (folder.Name, folder.LinkTarget));
    }
}
