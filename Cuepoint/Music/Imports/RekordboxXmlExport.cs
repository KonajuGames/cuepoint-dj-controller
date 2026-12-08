using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Cuepoint.Audio.Analysis;

namespace Cuepoint.Music.Imports;

/// <summary>
/// A song as it's written out for Rekordbox: the song, and its hot cues, their names, colours and loops, its memory
/// cues and loops, and its cue point.
/// </summary>
sealed record RekordboxTrack(
    Song Song,
    IReadOnlyList<TimeSpan?> Hotcues,
    IReadOnlyList<HotcueDetail?> Details,
    IReadOnlyList<TimeSpan> MemoryCues,
    IReadOnlyList<(TimeSpan Start, TimeSpan End)> MemoryLoops,
    TimeSpan? CuePoint
);

/// <summary>
/// Writes a collection in Rekordbox's XML format, the reverse of <see cref="RekordboxXml"/>, for Rekordbox to import
/// (File &gt; Import Collection, or the XML in its browser): each song a TRACK with its tags, tempo, key, rating,
/// comment and colour; its beat grid as TEMPOs, each a marker's first beat with the beat of the bar it is; its hot cues
/// as POSITION_MARKs numbered 0 to 7, named and coloured, a hot loop with its end; and its memory cues and loops
/// numbered -1, the cue point among them, so a CDJ starts there. Playlists go under PLAYLISTS, each its songs by
/// TrackID.
/// </summary>
static class RekordboxXmlExport
{
    const int HOTCUES = 8;

    /// <summary>
    /// The PRODUCT it's written as, so Cuepoint can tell its own from Rekordbox's.
    /// </summary>
    public const string PRODUCT = "Cuepoint";

    // Rekordbox's own track colours, by the names Cuepoint tags songs with.
    static readonly Dictionary<string, string> TrackColors = new()
    {
        ["pink"] = "0xFF007F",
        ["red"] = "0xFF0000",
        ["orange"] = "0xFFA500",
        ["yellow"] = "0xFFFF00",
        ["green"] = "0x00FF00",
        ["blue"] = "0x0000FF",
        ["purple"] = "0x660099",
    };

    /// <summary>
    /// The collection: <paramref name="tracks"/>, and <paramref name="playlists"/> of them by path, a song in a
    /// playlist but not among the tracks left out of it. <paramref name="padColor"/> is a hot cue's colour as 0xRRGGBB
    /// where it hasn't been given one, by its pad. Locations are written for Windows if <paramref name="windows"/>,
    /// for a Mac or Linux if not.
    /// </summary>
    public static XDocument Write(
        IReadOnlyList<RekordboxTrack> tracks,
        IReadOnlyList<(string Name, IReadOnlyList<string> Paths)> playlists,
        Func<int, uint> padColor,
        string version,
        bool windows
    )
    {
        var ids = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var collection = new XElement("COLLECTION");
        foreach (var track in tracks)
        {
            if (ids.ContainsKey(track.Song.Path))
                continue;
            var id = ids.Count + 1;
            ids[track.Song.Path] = id;
            collection.Add(Track(track, id, padColor, windows));
        }
        collection.SetAttributeValue("Entries", ids.Count);

        var root = new XElement("NODE", new XAttribute("Type", 0), new XAttribute("Name", "ROOT"), new XAttribute("Count", playlists.Count));
        foreach (var (name, paths) in playlists)
        {
            var keys = paths.Select(path => ids.GetValueOrDefault(path)).Where(id => id > 0).ToList();
            root.Add(
                new XElement(
                    "NODE",
                    new XAttribute("Name", name),
                    new XAttribute("Type", 1),
                    new XAttribute("KeyType", 0),
                    new XAttribute("Entries", keys.Count),
                    keys.Select(key => new XElement("TRACK", new XAttribute("Key", key)))
                )
            );
        }

        return new XDocument(
            new XDeclaration("1.0", "UTF-8", null),
            new XElement(
                "DJ_PLAYLISTS",
                new XAttribute("Version", "1.0.0"),
                new XElement("PRODUCT", new XAttribute("Name", PRODUCT), new XAttribute("Version", version), new XAttribute("Company", "")),
                collection,
                new XElement("PLAYLISTS", root)
            )
        );
    }

    /// <summary>
    /// Writes <paramref name="document"/> to <paramref name="path"/>, by way of a file beside it so a failure part way
    /// leaves what was there; returns why it couldn't, or null.
    /// </summary>
    public static string? Save(XDocument document, string path)
    {
        var partial = path + ".part";
        try
        {
            using (var writer = XmlWriter.Create(partial, new XmlWriterSettings { Encoding = new UTF8Encoding(false), Indent = true }))
                document.Save(writer);
            File.Move(partial, path, overwrite: true);
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            try
            {
                File.Delete(partial);
            }
            catch (Exception) { }
            return e.Message;
        }
    }

    static XElement Track(RekordboxTrack track, int id, Func<int, uint> padColor, bool windows)
    {
        var song = track.Song;
        var analysis = song.Analysis;
        var element = new XElement(
            "TRACK",
            new XAttribute("TrackID", id),
            new XAttribute("Name", song.Title),
            new XAttribute("Artist", song.Artist),
            new XAttribute("Album", song.Album),
            new XAttribute("Genre", song.Genre),
            new XAttribute("Kind", Kind(song.Path)),
            new XAttribute("Size", song.Size),
            new XAttribute("TotalTime", (int)Math.Round(Seconds(song))),
            new XAttribute("AverageBpm", Number(analysis?.Grid.MainBpm ?? 0, 2)),
            new XAttribute("Rating", Math.Clamp(song.Notes.Rating, 0, SongNotes.MAX_RATING) * 51),
            new XAttribute("Location", ToLocation(song.Path, windows))
        );
        if (analysis is not null)
            element.Add(new XAttribute("Tonality", analysis.Key.ShortName));
        if (song.Notes.Comment is { Length: > 0 } comment)
            element.Add(new XAttribute("Comments", comment));
        if (song.Notes.Color is { } color && TrackColors.TryGetValue(color, out var colour))
            element.Add(new XAttribute("Colour", colour));

        if (analysis?.Grid is { } grid)
            element.Add(Tempos(grid));

        for (var i = 0; i < Math.Min(HOTCUES, track.Hotcues.Count); i++)
        {
            if (track.Hotcues[i] is not { } at)
                continue;
            var detail = i < track.Details.Count && track.Details[i] is { } given && Math.Abs(given.At - at.TotalSeconds) < 0.002 ? given : null;
            var mark = Mark(at.TotalSeconds, detail?.LoopEnd, i, detail?.Name ?? "");
            var rgb = detail?.Color ?? padColor(i);
            mark.Add(new XAttribute("Red", rgb >> 16 & 0xFF), new XAttribute("Green", rgb >> 8 & 0xFF), new XAttribute("Blue", rgb & 0xFF));
            element.Add(mark);
        }

        // Memory cues and loops in order through the song, the cue point among them unless one's there already.
        var memory = track.MemoryCues.Select(cue => (Start: cue.TotalSeconds, End: (double?)null))
            .Concat(track.MemoryLoops.Select(loop => (Start: loop.Start.TotalSeconds, End: (double?)loop.End.TotalSeconds)))
            .ToList();
        if (track.CuePoint is { } cuePoint && !memory.Any(cue => Math.Abs(cue.Start - cuePoint.TotalSeconds) < 0.002))
            memory.Add((cuePoint.TotalSeconds, null));
        foreach (var (start, end) in memory.OrderBy(cue => cue.Start))
            element.Add(Mark(start, end, -1, ""));
        return element;
    }

    static XElement Mark(double start, double? end, int number, string name)
    {
        var mark = new XElement(
            "POSITION_MARK",
            new XAttribute("Name", name),
            new XAttribute("Type", end is null ? 0 : 4),
            new XAttribute("Start", Number(start, 3))
        );
        if (end is { } until)
            mark.Add(new XAttribute("End", Number(until, 3)));
        mark.Add(new XAttribute("Num", number));
        return mark;
    }

    /// <summary>
    /// A grid's TEMPOs: one for each marker, at its first beat in the song, with the tempo from there and where that
    /// beat falls in its bar (Battito, 1 to 4). A marker before the song's start is moved on to its first beat in it.
    /// </summary>
    internal static IEnumerable<XElement> Tempos(BeatGrid grid)
    {
        var markers = grid.Markers;
        for (var i = 0; i < markers.Count; i++)
        {
            var time = markers[i].Time;
            var beat = Math.Round(grid.BeatNumberAt(time));
            if (time < 0)
            {
                beat = Math.Ceiling(grid.BeatNumberAt(0) - 1e-9);
                time = grid.TimeOfBeat(beat);
                if (i + 1 < markers.Count && time >= markers[i + 1].Time)
                    continue;
            }
            yield return new XElement(
                "TEMPO",
                new XAttribute("Inizio", Number(Math.Max(0, time), 3)),
                new XAttribute("Bpm", Number(markers[i].Bpm, 2)),
                new XAttribute("Metro", "4/4"),
                new XAttribute("Battito", grid.BarPosition(beat) + 1)
            );
        }
    }

    static double Seconds(Song song) => song.Duration?.TotalSeconds ?? song.Analysis?.Grid.Duration ?? 0;

    static string Number(double value, int decimals) => value.ToString("F" + decimals, CultureInfo.InvariantCulture);

    static string Kind(string path) =>
        Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".mp3" => "MP3 File",
            ".wav" => "WAV File",
            ".aif" or ".aiff" => "AIFF File",
            ".flac" => "FLAC File",
            ".m4a" or ".aac" or ".mp4" => "M4A File",
            ".ogg" => "OGG File",
            var other => other.TrimStart('.').ToUpperInvariant() + " File",
        };

    /// <summary>
    /// Rekordbox's URL for a file, the reverse of <see cref="RekordboxXml.ToPath(string?, bool)"/>:
    /// "file://localhost/C:/Music/A%20Song.mp3" for a Windows path, "file://localhost/Users/dj/A%20Song.mp3" for one
    /// from a Mac or Linux.
    /// </summary>
    internal static string ToLocation(string path, bool windows)
    {
        var parts = (windows ? path.Replace('\\', '/') : path).TrimStart('/').Split('/');
        var escaped = parts.Select((part, i) => i == 0 && windows && part.Length == 2 && part[1] == ':' ? part : Uri.EscapeDataString(part));
        return "file://localhost/" + string.Join('/', escaped);
    }
}
