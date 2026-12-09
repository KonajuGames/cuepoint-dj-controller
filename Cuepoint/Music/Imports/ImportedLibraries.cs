using System.Text.Json;

namespace Cuepoint.Music.Imports;

/// <summary>
/// What other DJ software has that Cuepoint can use: Rekordbox collections exported as XML, Traktor's collection, Serato's crates, grouped
/// by the _Serato_ folder they're in (one per drive with any), and VirtualDJ's virtual folders and hot cues, by the
/// VirtualDJ folder they're in (its home, and one per drive with any); and on a Mac, Apple Music's playlists.
/// </summary>
sealed class ImportedLibraries
{
    /// <summary>
    /// The Rekordbox collections found or chosen, one for each file. UI thread only.
    /// </summary>
    public List<RekordboxCollection> Rekordbox { get; init; } = [];

    /// <summary>
    /// Takes <paramref name="collection"/> in place of the one from the same file, or as well as the rest.
    /// </summary>
    public void Put(RekordboxCollection collection)
    {
        var at = Rekordbox.FindIndex(known => string.Equals(known.FilePath, collection.FilePath, StringComparison.OrdinalIgnoreCase));
        if (at >= 0)
            Rekordbox[at] = collection;
        else
            Rekordbox.Add(collection);
    }

    /// <summary>
    /// Traktor's collection, if there is one: its newest version's, in the shape of a Rekordbox one.
    /// </summary>
    public IReadOnlyList<RekordboxCollection> Traktor { get; init; } = [];

    /// <summary>
    /// Engine DJ's libraries: the computer's, in the Music folder, and any on a drive, made for Denon DJ's players.
    /// </summary>
    public IReadOnlyList<EngineLibrary> Engine { get; init; } = [];

    /// <summary>
    /// Serato's crates, by the drive their _Serato_ folder is for, as "C:".
    /// </summary>
    public IReadOnlyList<(string Drive, IReadOnlyList<SeratoCrate> Crates)> Serato { get; init; } = [];

    /// <summary>
    /// VirtualDJ's folders: its home on this computer, and the VirtualDJ folder on each drive with one.
    /// </summary>
    public IReadOnlyList<VirtualDjHome> VirtualDj { get; init; } = [];

    /// <summary>
    /// The playlists made in Apple Music, in their folders, on a Mac.
    /// </summary>
    public IReadOnlyList<AppleMusicPlaylist> AppleMusic { get; init; } = [];

    public bool IsEmpty => Rekordbox.Count == 0 && Traktor.Count == 0 && Engine.Count == 0 && Serato.Count == 0 && VirtualDj.Count == 0 && AppleMusic.Count == 0;

    /// <summary>
    /// Looks for Rekordbox collections in the folders an export usually goes (Documents, Music, Desktop, Downloads,
    /// Rekordbox's own, and <paramref name="libraryFolder"/>), as well as those <paramref name="chosen"/> to import,
    /// for Serato's crates in the Music folder and at the root of each of <paramref name="driveRoots"/>, and for
    /// VirtualDJ's folders in <paramref name="virtualDjHomes"/> (where VirtualDJ keeps its home, if not given) and at
    /// the root of each drive, and for Traktor's collection in <paramref name="documents"/> (Documents, if not given,
    /// as below), and for Engine DJ's libraries in the Music folder (or <paramref name="engineMusic"/>) and at the root
    /// of each drive.
    /// Without <paramref name="personalFolders"/>, Documents, the Desktop and Downloads are left alone, as a Mac asks
    /// the user before an app looks in each: only Documents' VirtualDJ and Native Instruments folders are looked in,
    /// and only if VirtualDJ or Traktor is installed. With <paramref name="appleMusic"/>, on a Mac, Apple Music's playlists come
    /// too.
    /// </summary>
    public static ImportedLibraries Find(string libraryFolder, IEnumerable<string> driveRoots, IEnumerable<string>? chosen = null, IEnumerable<string>? virtualDjHomes = null, bool personalFolders = true, bool appleMusic = false, string? documents = null, string? engineMusic = null)
    {
        driveRoots = driveRoots.ToList();
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var music = UserFolders.Music;
        string[] personal = personalFolders
            ? [Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), Path.Combine(home, "Downloads")]
            : [];
        string[] places =
        [
            .. personal,
            music,
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Pioneer", "rekordbox"),
            libraryFolder,
        ];
        var rekordbox = places
            .Where(place => place.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .SelectMany(XmlFilesIn)
            // Cuepoint's own, made for Rekordbox, isn't Rekordbox's: only if it's chosen.
            .Where(path => !RekordboxXml.IsCuepointExport(path))
            .Concat((chosen ?? []).Where(File.Exists))
            .Select(Path.GetFullPath)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(RekordboxXml.IsCollection)
            .Select(RekordboxXml.Load)
            .OfType<RekordboxCollection>()
            .ToList();

        var systemRoot = StorageDrives.SystemRoot;
        var serato = SeratoCrates.Folders(music, systemRoot, driveRoots)
            .Select(found => (Drive: StorageDrives.RootOf(found.Root)?.TrimEnd('\\', '/') is { Length: > 0 } drive ? drive : found.Root,Crates: SeratoCrates.Load(found.Folder, found.Root)))
            .Where(found => found.Crates.Count > 0)
            .Select(found => (found.Drive, (IReadOnlyList<SeratoCrate>)found.Crates))
            .ToList();

        var virtualDj = Imports.VirtualDj.Find(virtualDjHomes ?? Imports.VirtualDj.HomeFolders(personalFolders || Imports.VirtualDj.IsInstalled()), systemRoot, driveRoots);

        var appleMusicPlaylists = appleMusic && OperatingSystem.IsMacOS() ? AppleMusicLibrary.Playlists() : [];

        var traktorFile = documents is not null ? TraktorNml.Find(documents)
            : personalFolders || TraktorNml.IsInstalled() ? TraktorNml.Find(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments))
            : null;
        IReadOnlyList<RekordboxCollection> traktor = traktorFile is not null && TraktorNml.Load(traktorFile) is { } collection ? [collection] : [];

        var engine = EngineDj.Find(engineMusic ?? music, driveRoots);

        return new ImportedLibraries { Rekordbox = rekordbox, Traktor = traktor, Engine = engine, Serato = serato, VirtualDj = virtualDj, AppleMusic = appleMusicPlaylists };
    }

    static IEnumerable<string> XmlFilesIn(string folder)
    {
        try
        {
            return Directory.Exists(folder) ? Directory.EnumerateFiles(folder, "*.xml").ToList() : [];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }
}

/// <summary>
/// What's been imported already, so it isn't again: each Rekordbox collection, until it's exported afresh, Traktor's
/// collection, until Traktor writes it again, each Engine DJ library, until Engine DJ writes it again, each
/// VirtualDJ database, until VirtualDJ writes it again, and each song's Serato hot cues, until its file changes. Without it, hot cues cleared in Cuepoint would come back the next
/// time. Kept beside the settings.
/// </summary>
sealed class ImportRecord
{
    static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true };

    /// <summary>
    /// Each Rekordbox collection imported, by path, with when it was last written then, in UTC.
    /// </summary>
    public Dictionary<string, DateTime> Rekordbox { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Traktor's collection imported, by path, with when it was last written then, in UTC.
    /// </summary>
    public Dictionary<string, DateTime> Traktor { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Each Engine DJ database imported, by path, with when it was last written then, in UTC.
    /// </summary>
    public Dictionary<string, DateTime> Engine { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Each song looked in for Serato's hot cues, by path, with when it was last written then, in UTC.
    /// </summary>
    public Dictionary<string, DateTime> Serato { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Each VirtualDJ database imported, by path, with when it was last written then, in UTC.
    /// </summary>
    public Dictionary<string, DateTime> VirtualDj { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Whether <paramref name="path"/> is new to <paramref name="record"/>, or changed since; and if so, notes it as it
    /// is now.
    /// </summary>
    public static bool IsNew(Dictionary<string, DateTime> record, string path)
    {
        DateTime written;
        try
        {
            written = File.GetLastWriteTimeUtc(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
        if (record.TryGetValue(path, out var seen) && seen == written)
            return false;
        record[path] = written;
        return true;
    }

    public static ImportRecord Load(string path)
    {
        try
        {
            var loaded = File.Exists(path) ? JsonSerializer.Deserialize<ImportRecord>(File.ReadAllText(path), JsonOptions) : null;
            if (loaded is null)
                return new();
            // Paths are told apart ignoring case, as Windows does, which the file can't say.
            return new()
            {
                Rekordbox = new(loaded.Rekordbox, StringComparer.OrdinalIgnoreCase),
                Traktor = new(loaded.Traktor, StringComparer.OrdinalIgnoreCase),
                Engine = new(loaded.Engine ?? [], StringComparer.OrdinalIgnoreCase),
                Serato = new(loaded.Serato, StringComparer.OrdinalIgnoreCase),
                VirtualDj = new(loaded.VirtualDj, StringComparer.OrdinalIgnoreCase),
            };
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return new();
        }
    }

    /// <summary>
    /// Writes it to a temporary file then swaps it in. Returns why it couldn't, if it couldn't.
    /// </summary>
    public string? Save(string path)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temporary = path + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(this, JsonOptions));
            File.Move(temporary, path, overwrite: true);
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return e.Message;
        }
    }
}
