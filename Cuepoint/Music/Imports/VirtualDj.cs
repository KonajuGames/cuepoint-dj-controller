using System.Globalization;
using System.Xml;
using System.Xml.Linq;

namespace Cuepoint.Music.Imports;

/// <summary>
/// A VirtualDJ virtual folder, or a folder of them: a folder has <see cref="Children"/>, a virtual folder
/// <see cref="Paths"/>, its songs' files in order.
/// </summary>
/// <param name="IsFolder">Whether it's a folder of virtual folders, even an empty one, rather than a virtual folder.</param>
sealed record VirtualDjList(string Name, bool IsFolder, IReadOnlyList<VirtualDjList> Children, IReadOnlyList<string> Paths);

/// <summary>
/// One of VirtualDJ's folders: its home folder on the computer, or the VirtualDJ folder at the root of a drive. It has
/// the virtual folders in its MyLists folder, and the hot cues in its database.xml, in the same shape as a Rekordbox
/// collection's so they come in the same way (with no playlists of its own: those are <see cref="Lists"/>).
/// </summary>
/// <param name="Drive">The drive it's for, as "C:".</param>
sealed record VirtualDjHome(string Folder, string Drive, IReadOnlyList<VirtualDjList> Lists, RekordboxCollection? Cues);

/// <summary>
/// Reads VirtualDJ's library. Its database.xml is a VirtualDJ_Database of Songs, each with its file as FilePath and a
/// Poi for each place marked in it: Type "cue" (or no Type, as older versions wrote them) a hot cue, numbered by Num
/// from 1, at Pos seconds, with a Name and a Color (as "#RRGGBB" or "#AARRGGBB", or a number holding 0xAARRGGBB).
/// Its virtual folders are .vdjfolder files in its MyLists folder and the folders inside it: a VirtualFolder of songs,
/// each a song with its file as path, in order (or by idx, where every song has one). A filter folder, a FilterFolder,
/// has no songs of its own and is left out.
/// A database or list on a drive names songs on that drive, by the drive letter it had when it was written, or by
/// none; either way they're taken to be on the drive as it is now.
/// </summary>
static class VirtualDj
{
    /// <summary>
    /// How many hot cues come in, A to H, as Cuepoint has.
    /// </summary>
    const int HOTCUES = 8;

    static readonly XmlReaderSettings Settings = new() { DtdProcessing = DtdProcessing.Prohibit, IgnoreWhitespace = true, IgnoreComments = true };

    /// <summary>
    /// The folders VirtualDJ keeps its home in on this computer: in Documents, as it always has, and in the local
    /// application data folder (on a Mac, Application Support), where newer versions put it. Documents is left out
    /// without <paramref name="documents"/>.
    /// </summary>
    public static IEnumerable<string> HomeFolders(bool documents = true)
    {
        if (documents)
            yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "VirtualDJ");
        yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VirtualDJ");
        if (OperatingSystem.IsMacOS())
            yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Application Support", "VirtualDJ");
    }

    /// <summary>
    /// Whether VirtualDJ is installed in the Mac's Applications folder, either the shared one or the user's own; true
    /// elsewhere, where looking in its folders asks nobody.
    /// </summary>
    public static bool IsInstalled()
    {
        if (!OperatingSystem.IsMacOS())
            return true;
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return new[] { "/Applications", Path.Combine(home, "Applications") }.Any(folder =>
        {
            try
            {
                return Directory.Exists(folder) && Directory.EnumerateDirectories(folder, "VirtualDJ*.app").Any();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        });
    }

    /// <summary>
    /// The VirtualDJ folders there are, each read: those of <paramref name="homes"/>, for songs anywhere, and one at
    /// the root of each of <paramref name="driveRoots"/>, for songs on it. Any with neither virtual folders nor hot
    /// cues are left out.
    /// </summary>
    public static IReadOnlyList<VirtualDjHome> Find(IEnumerable<string> homes, string systemRoot, IEnumerable<string> driveRoots)
    {
        var found = new List<VirtualDjHome>();
        void Add(string folder, string? driveRoot)
        {
            if (!Directory.Exists(folder) || found.Any(known => string.Equals(known.Folder, folder, StringComparison.OrdinalIgnoreCase)))
                return;
            var lists = LoadLists(Path.Combine(folder, "MyLists"), driveRoot);
            var cues = LoadDatabase(Path.Combine(folder, "database.xml"), driveRoot);
            if (lists.Count == 0 && cues is not { Hotcues.Count: > 0 })
                return;
            var drive = (driveRoot ?? systemRoot).TrimEnd('\\', '/');
            found.Add(new VirtualDjHome(folder, drive.Length > 0 ? drive : driveRoot ?? systemRoot, lists, cues));
        }
        foreach (var home in homes.Where(home => home.Length > 0))
            Add(Path.GetFullPath(home), null);
        foreach (var root in driveRoots)
            Add(Path.Combine(root, "VirtualDJ"), root);
        return found;
    }

    /// <summary>
    /// The virtual folders in <paramref name="folder"/> and the folders inside it, by name; folders with none
    /// anywhere inside them are left out. Those on a drive, <paramref name="driveRoot"/>, are taken to name songs on it.
    /// </summary>
    internal static IReadOnlyList<VirtualDjList> LoadLists(string folder, string? driveRoot)
    {
        if (!Directory.Exists(folder))
            return [];
        List<string> folders, files;
        try
        {
            folders = Directory.EnumerateDirectories(folder).ToList();
            files = Directory.EnumerateFiles(folder, "*.vdjfolder").ToList();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return [];
        }

        var lists = new List<VirtualDjList>();
        foreach (var inside in folders.Order(StringComparer.CurrentCultureIgnoreCase))
        {
            if (LoadLists(inside, driveRoot) is { Count: > 0 } children)
                lists.Add(new VirtualDjList(Path.GetFileName(inside), IsFolder: true, children, []));
        }
        foreach (var file in files.Order(StringComparer.CurrentCultureIgnoreCase))
        {
            if (LoadList(file, driveRoot) is { } paths)
                lists.Add(new VirtualDjList(Path.GetFileNameWithoutExtension(file), IsFolder: false, [], paths));
        }
        return lists;
    }

    /// <summary>
    /// The songs in the virtual folder at <paramref name="path"/>, in order; null if it can't be read or isn't one (a
    /// filter folder, say).
    /// </summary>
    internal static IReadOnlyList<string>? LoadList(string path, string? driveRoot)
    {
        try
        {
            var root = XDocument.Load(XmlReader.Create(path, Settings)).Root;
            if (root?.Name.LocalName != "VirtualFolder")
                return null;
            var songs = root.Elements().Where(song => song.Name.LocalName == "song").ToList();
            // In idx order where every song has one, as VirtualDJ shows them; otherwise as they're written.
            var indices = songs.Select(song => int.TryParse((string?)song.Attribute("idx"), out var idx) ? idx : (int?)null).ToList();
            var ordered = indices.All(idx => idx is not null)
                ? songs.Zip(indices).OrderBy(pair => pair.Second).Select(pair => pair.First)
                : songs;
            return ordered
                .Select(song => ToPath((string?)song.Attribute("path"), driveRoot))
                .OfType<string>()
                .ToList();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or XmlException)
        {
            return null;
        }
    }

    /// <summary>
    /// The hot cues in the database at <paramref name="path"/>, by song, read a song at a time so a big one doesn't
    /// fill memory; null if it can't be read or isn't one.
    /// </summary>
    internal static RekordboxCollection? LoadDatabase(string path, string? driveRoot)
    {
        if (!File.Exists(path))
            return null;
        try
        {
            using var reader = XmlReader.Create(path, Settings);
            if (reader.MoveToContent() != XmlNodeType.Element || reader.Name != "VirtualDJ_Database")
                return null;

            var hotcues = new Dictionary<string, IReadOnlyList<TimeSpan?>>(StringComparer.OrdinalIgnoreCase);
            var details = new Dictionary<string, IReadOnlyList<HotcueDetail?>>(StringComparer.OrdinalIgnoreCase);
            while (reader.Read())
            {
                if (reader.NodeType != XmlNodeType.Element || reader.Name != "Song")
                    continue;
                var song = XElement.Load(reader.ReadSubtree());
                if (ToPath((string?)song.Attribute("FilePath"), driveRoot) is not { } file)
                    continue;
                var (cues, detail) = Hotcues(song);
                if (cues is null)
                    continue;
                hotcues[file] = cues;
                if (detail is not null)
                    details[file] = detail;
            }
            return new RekordboxCollection(path, hotcues, []) { HotcueDetails = details };
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or XmlException)
        {
            return null;
        }
    }

    /// <summary>
    /// A song's hot cues A to H, from its cue Pois numbered 1 to 8, and their names and colours; null for either if it
    /// has none.
    /// </summary>
    static (IReadOnlyList<TimeSpan?>? Cues, IReadOnlyList<HotcueDetail?>? Details) Hotcues(XElement song)
    {
        var cues = new TimeSpan?[HOTCUES];
        var details = new HotcueDetail?[HOTCUES];
        var (any, anyDetail) = (false, false);
        foreach (var poi in song.Elements("Poi"))
        {
            if ((string?)poi.Attribute("Type") is { } type && !type.Equals("cue", StringComparison.OrdinalIgnoreCase))
                continue;
            if (!int.TryParse((string?)poi.Attribute("Num"), out var number) || number < 1 || number > HOTCUES)
                continue;
            if (!double.TryParse((string?)poi.Attribute("Pos"), NumberStyles.Float, CultureInfo.InvariantCulture, out var at) || !double.IsFinite(at) || at < 0)
                continue;
            cues[number - 1] = TimeSpan.FromSeconds(at);
            any = true;
            var name = (string?)poi.Attribute("Name") is { Length: > 0 } text ? text : null;
            var color = Color((string?)poi.Attribute("Color"));
            if (name is null && color is null)
                continue;
            details[number - 1] = new HotcueDetail(at, name, color, null);
            anyDetail = true;
        }
        return (any ? cues : null, anyDetail ? details : null);
    }

    /// <summary>
    /// A colour as 0xRRGGBB, from "#RRGGBB", "#AARRGGBB" or a number holding 0xAARRGGBB (which may be written
    /// negative, as a signed number); null for anything else.
    /// </summary>
    internal static uint? Color(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        text = text.Trim();
        if (text.StartsWith('#'))
            return text.Length is 7 or 9 && uint.TryParse(text[1..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var hex) ? hex & 0xFFFFFF : null;
        return long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) ? (uint)(number & 0xFFFFFF) : null;
    }

    /// <summary>
    /// A song's path as VirtualDJ wrote it, as a path here. One from a database or list on a drive,
    /// <paramref name="driveRoot"/>, is on that drive, whatever letter it had then, or with none.
    /// </summary>
    internal static string? ToPath(string? path, string? driveRoot) => ToPath(path, driveRoot, OperatingSystem.IsWindows());

    internal static string? ToPath(string? path, string? driveRoot, bool windows)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;
        if (!windows)
        {
            if (path.StartsWith('/'))
                return path;
            // On a drive, a path written on Windows, with its letter or none, is on the drive as it is now.
            if (driveRoot is null || path.StartsWith(@"\\"))
                return null;
            var relative = path.Replace('\\', '/');
            if (relative.Length >= 2 && relative[1] == ':')
                relative = relative[2..];
            return driveRoot.TrimEnd('/') + "/" + relative.TrimStart('/');
        }

        path = path.Replace('/', '\\');
        var hasLetter = path.Length >= 3 && path[1] == ':' && path[2] == '\\';
        if (driveRoot is null)
            return hasLetter || path.StartsWith(@"\\") ? path : null;
        var root = driveRoot.EndsWith('\\') ? driveRoot : driveRoot + "\\";
        if (hasLetter)
            return root + path[3..];
        return path.StartsWith(@"\\") ? path : root + path.TrimStart('\\');
    }
}
