using System.Globalization;
using System.Xml;
using System.Xml.Linq;
using Cuepoint.Audio.Analysis;

namespace Cuepoint.Music.Imports;

/// <summary>
/// Reads Traktor's collection, <c>collection.nml</c>, into the same shape as a Rekordbox one: its playlists in their
/// folders, and its songs' hot cues, loops, memory cues and beat grids, by file.
/// </summary>
/// <remarks>
/// Its songs are ENTRYs in COLLECTION, each with a LOCATION (VOLUME, DIR and FILE, the folders in DIR each after a
/// "/:", as "/:Users/:dj/:Music/:"), a TEMPO's BPM, and CUE_V2s: START and LEN in milliseconds, TYPE 0 a cue, 3 a load
/// marker, 4 a beat marker, 5 a loop (1 and 2 fade markers), HOTCUE 0 to 7 its pad or -1 for none, NAME "n.n." for no
/// name. A beat marker is a bar's first beat; the grid runs at the TEMPO from each. Playlists are NODEs under
/// PLAYLISTS, from one named $ROOT: TYPE FOLDER with SUBNODES, TYPE PLAYLIST with a PLAYLIST of ENTRYs, each a
/// PRIMARYKEY whose KEY is the song's VOLUME, DIR and FILE run together.
/// </remarks>
static class TraktorNml
{
    const int HOTCUES = 8;

    // CUE_V2 TYPEs.
    const int CUE = 0;
    const int LOAD = 3;
    const int GRID = 4;
    const int LOOP = 5;

    /// <summary>
    /// Traktor's own lists, of loops and recordings it made, which aren't sets of songs.
    /// </summary>
    static readonly HashSet<string> OwnLists = new(StringComparer.OrdinalIgnoreCase) { "_LOOPS", "_RECORDINGS" };

    static readonly XmlReaderSettings Settings = new() { DtdProcessing = DtdProcessing.Prohibit, IgnoreWhitespace = true, IgnoreComments = true };

    /// <summary>
    /// The newest version of Traktor's collection in <paramref name="documents"/> (Documents\Native Instruments, a
    /// folder for each version of Traktor, as "Traktor 3.11.1"); null if there's none.
    /// </summary>
    public static string? Find(string documents)
    {
        try
        {
            var folder = Path.Combine(documents, "Native Instruments");
            if (!Directory.Exists(folder))
                return null;
            return Directory.EnumerateDirectories(folder, "Traktor*")
                .Select(version => Path.Combine(version, "collection.nml"))
                .Where(File.Exists)
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .FirstOrDefault();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Whether Traktor's installed in the Mac's Applications folder (in Native Instruments, the shared one or the
    /// user's own); true elsewhere, where looking in Documents asks nobody.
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
                var makers = Path.Combine(folder, "Native Instruments");
                return Directory.Exists(makers) && Directory.EnumerateDirectories(makers, "Traktor*").Any();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        });
    }

    /// <summary>
    /// Reads the collection at <paramref name="path"/>, a song at a time so a big one doesn't fill memory; null if it
    /// can't be read or isn't one. Its songs' places are read for the kind of computer this is: a Mac's collection
    /// read on Windows, or the other way round, has none.
    /// </summary>
    public static RekordboxCollection? Load(string path) => Load(path, OperatingSystem.IsWindows(), BootVolume);

    internal static RekordboxCollection? Load(string path, bool windows, Func<string, bool> isBootVolume)
    {
        try
        {
            using var reader = XmlReader.Create(path, Settings);
            if (reader.MoveToContent() != XmlNodeType.Element || reader.Name != "NML")
                return null;

            var hotcues = new Dictionary<string, IReadOnlyList<TimeSpan?>>(StringComparer.OrdinalIgnoreCase);
            var memoryCues = new Dictionary<string, IReadOnlyList<TimeSpan>>(StringComparer.OrdinalIgnoreCase);
            var grids = new Dictionary<string, BeatGrid>(StringComparer.OrdinalIgnoreCase);
            var details = new Dictionary<string, IReadOnlyList<HotcueDetail?>>(StringComparer.OrdinalIgnoreCase);
            var loops = new Dictionary<string, IReadOnlyList<(TimeSpan Start, TimeSpan End)>>(StringComparer.OrdinalIgnoreCase);
            var byKey = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            XElement? playlists = null;
            var inCollection = false;
            while (reader.Read())
            {
                if (reader.NodeType == XmlNodeType.EndElement && reader.Name == "COLLECTION")
                    inCollection = false;
                if (reader.NodeType != XmlNodeType.Element)
                    continue;
                switch (reader.Name)
                {
                    case "COLLECTION":
                        inCollection = !reader.IsEmptyElement;
                        break;
                    case "ENTRY" when inCollection:
                        var entry = XElement.Load(reader.ReadSubtree());
                        if (entry.Element("LOCATION") is not { } location)
                            break;
                        var (volume, dir, file) = ((string?)location.Attribute("VOLUME") ?? "", (string?)location.Attribute("DIR") ?? "", (string?)location.Attribute("FILE") ?? "");
                        if (ToPath(volume, dir, file, windows, isBootVolume) is not { } song)
                            break;
                        byKey[volume + dir + file] = song;
                        var cues = Cues(entry).ToList();
                        if (Hotcues(cues) is { } pads)
                            hotcues[song] = pads;
                        if (Details(cues) is { } named)
                            details[song] = named;
                        if (MemoryCues(cues) is { } memory)
                            memoryCues[song] = memory;
                        if (MemoryLoops(cues) is { } loop)
                            loops[song] = loop;
                        if (Grid(entry, cues) is { } grid)
                            grids[song] = grid;
                        break;
                    case "PLAYLISTS":
                        playlists = XElement.Load(reader.ReadSubtree());
                        break;
                }
            }

            // The tree's top node is $ROOT, a folder holding the rest.
            var root = playlists?.Element("NODE");
            var nodes = root is null ? [] : Children(root).Select(node => Node(node, byKey)).OfType<RekordboxNode>().ToList();
            return new RekordboxCollection(path, hotcues, nodes) { MemoryCues = memoryCues, Grids = grids, HotcueDetails = details, MemoryLoops = loops };
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or XmlException)
        {
            return null;
        }
    }

    readonly record struct Cue(int Type, double Start, double Length, int Hotcue, string? Name);

    /// <summary>
    /// An entry's cues, in seconds; those whose place can't be read are left out.
    /// </summary>
    static IEnumerable<Cue> Cues(XElement entry)
    {
        foreach (var cue in entry.Elements("CUE_V2"))
        {
            if (Number(cue, "START") is not { } start || start < 0 || !int.TryParse((string?)cue.Attribute("TYPE"), out var type))
                continue;
            var length = Number(cue, "LEN") is { } len && len > 0 ? len / 1000 : 0;
            var hotcue = int.TryParse((string?)cue.Attribute("HOTCUE"), out var pad) ? pad : -1;
            var name = (string?)cue.Attribute("NAME") is { Length: > 0 } text && text != "n.n." ? text : null;
            yield return new Cue(type, start / 1000, length, hotcue, name);
        }
    }

    /// <summary>
    /// The hot cues A to H, whatever kind of cue each is on; null if there are none.
    /// </summary>
    static IReadOnlyList<TimeSpan?>? Hotcues(IEnumerable<Cue> cues)
    {
        var pads = new TimeSpan?[HOTCUES];
        var any = false;
        foreach (var cue in cues.Where(cue => cue.Hotcue is >= 0 and < HOTCUES))
        {
            pads[cue.Hotcue] = TimeSpan.FromSeconds(cue.Start);
            any = true;
        }
        return any ? pads : null;
    }

    /// <summary>
    /// The hot cues' names and loops (Traktor colours a cue by its kind, so there's no colour to bring); null if
    /// none has either.
    /// </summary>
    static IReadOnlyList<HotcueDetail?>? Details(IEnumerable<Cue> cues)
    {
        var details = new HotcueDetail?[HOTCUES];
        var any = false;
        foreach (var cue in cues.Where(cue => cue.Hotcue is >= 0 and < HOTCUES))
        {
            var name = cue.Type == GRID && cue.Name == "AutoGrid" ? null : cue.Name;
            double? end = cue.Type == LOOP && cue.Length > 0 ? cue.Start + cue.Length : null;
            if (name is null && end is null)
                continue;
            details[cue.Hotcue] = new HotcueDetail(cue.Start, name, null, end);
            any = true;
        }
        return any ? details : null;
    }

    /// <summary>
    /// The cues, load markers and loops not on a pad, in order, a loop by its start; null if there are none.
    /// </summary>
    static IReadOnlyList<TimeSpan>? MemoryCues(IEnumerable<Cue> cues)
    {
        var memory = cues.Where(cue => cue.Hotcue < 0 && cue.Type is CUE or LOAD or LOOP)
            .Select(cue => cue.Start)
            .Distinct()
            .Order()
            .Select(TimeSpan.FromSeconds)
            .ToList();
        return memory.Count > 0 ? memory : null;
    }

    /// <summary>
    /// The loops not on a pad, in order; null if there are none.
    /// </summary>
    static IReadOnlyList<(TimeSpan Start, TimeSpan End)>? MemoryLoops(IEnumerable<Cue> cues)
    {
        var loops = cues.Where(cue => cue.Hotcue < 0 && cue.Type == LOOP && cue.Length > 0)
            .OrderBy(cue => cue.Start)
            .Select(cue => (TimeSpan.FromSeconds(cue.Start), TimeSpan.FromSeconds(cue.Start + cue.Length)))
            .ToList();
        return loops.Count > 0 ? loops : null;
    }

    /// <summary>
    /// The beat grid: from each beat marker, a bar's first beat, at the song's tempo; null without a marker or a
    /// tempo.
    /// </summary>
    static BeatGrid? Grid(XElement entry, IEnumerable<Cue> cues)
    {
        if (Number(entry.Element("TEMPO"), "BPM") is not { } bpm || bpm <= 0)
            return null;
        var markers = cues.Where(cue => cue.Type == GRID).Select(cue => cue.Start).Distinct().Order().Select(start => new GridMarker(start, bpm)).ToList();
        if (markers.Count == 0)
            return null;
        var info = entry.Element("INFO");
        var duration = Number(info, "PLAYTIME_FLOAT") ?? Number(info, "PLAYTIME") ?? 0;
        if (duration <= markers[^1].Time)
            duration = markers[^1].Time + markers[^1].BeatSeconds;
        return new BeatGrid(markers, duration).WithDownbeat(0);
    }

    static double? Number(XElement? element, string attribute) =>
        element is not null && double.TryParse((string?)element.Attribute(attribute), NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && double.IsFinite(value) ? value : null;

    static IEnumerable<XElement> Children(XElement node) => node.Element("SUBNODES")?.Elements("NODE") ?? [];

    /// <summary>
    /// A folder or playlist; null for a smart list, or one of Traktor's own.
    /// </summary>
    static RekordboxNode? Node(XElement node, IReadOnlyDictionary<string, string> byKey)
    {
        var name = (string?)node.Attribute("NAME") ?? "";
        switch ((string?)node.Attribute("TYPE"))
        {
            case "FOLDER":
                return new RekordboxNode(name, IsFolder: true, Children(node).Select(child => Node(child, byKey)).OfType<RekordboxNode>().ToList(), []);
            case "PLAYLIST" when !OwnLists.Contains(name):
                var paths = (node.Element("PLAYLIST")?.Elements("ENTRY") ?? [])
                    .Select(entry => (string?)entry.Element("PRIMARYKEY")?.Attribute("KEY"))
                    .Select(key => key is null ? null : byKey.GetValueOrDefault(key))
                    .OfType<string>()
                    .ToList();
                return new RekordboxNode(name, IsFolder: false, [], paths);
            default:
                return null;
        }
    }

    /// <summary>
    /// A song's path from its LOCATION: on Windows, the drive (VOLUME, "C:") and folders; on a Mac or Linux, the
    /// folders from the root if VOLUME is the disk the computer starts from, or under /Volumes if it's another. Null
    /// if it's for the other kind of computer.
    /// </summary>
    internal static string? ToPath(string volume, string dir, string file, bool windows, Func<string, bool> isBootVolume)
    {
        if (file.Length == 0)
            return null;
        var folders = dir.Split("/:", StringSplitOptions.RemoveEmptyEntries);
        var isDrive = volume.Length == 2 && volume[1] == ':' && char.IsAsciiLetter(volume[0]);
        if (windows)
            return isDrive ? string.Join('\\', [volume, .. folders, file]) : null;
        if (isDrive || volume.Length == 0)
            return null;
        string[] parts = isBootVolume(volume) ? ["", .. folders, file] : ["", "Volumes", volume, .. folders, file];
        return string.Join('/', parts);
    }

    /// <summary>
    /// Whether <paramref name="volume"/> is the disk the Mac starts from: its entry in /Volumes is a link to the root.
    /// One not there at all is taken to be it, as a disk that's away can't be told from it.
    /// </summary>
    static bool BootVolume(string volume)
    {
        try
        {
            var entry = new DirectoryInfo(Path.Combine("/Volumes", volume));
            return !entry.Exists || entry.LinkTarget is "/";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }
}
