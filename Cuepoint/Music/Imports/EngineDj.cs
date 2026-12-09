using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using Cuepoint.Audio.Analysis;

namespace Cuepoint.Music.Imports;

/// <summary>
/// One of Engine DJ's libraries: the one in the computer's Music folder, or one Engine DJ made on a drive for its
/// players. Its playlists and its songs' cues and grids are in the shape of a Rekordbox collection, so they come in
/// the same way.
/// </summary>
/// <param name="Folder">Its Engine Library folder.</param>
/// <param name="Name">What it's called in the folder list: the computer's, or the drive's.</param>
sealed record EngineLibrary(string Folder, string Name, RekordboxCollection Collection);

/// <summary>
/// Reads Engine DJ's library (Denon DJ's and Numark's players and their software), from the SQLite database
/// <c>Database2/m.db</c> in its Engine Library folder.
/// </summary>
/// <remarks>
/// Its songs are rows of Track, each with its file's path from the Engine Library folder (as "../Music/A.mp3"), or
/// from the root of the drive; its cues and grid are blobs, in Track's own columns in newer versions and in
/// PerformanceData's, by trackId, in older ones. Most blobs are compressed as Qt does (the length, four bytes big-end
/// first, then zlib), and written big-end first:
/// <list type="bullet">
/// <item>trackData: the sample rate (a double), the number of samples, the loudness and the key.</item>
/// <item>beatData: the sample rate and number of samples (doubles), whether the grid's been set, then the grid as
/// analysed and as adjusted by hand, each a count of markers, each its place in samples, its beat number, and how many
/// beats there are to the next.</item>
/// <item>quickCues: a count of hot cues, each its name (a length byte, then the bytes), its place in samples (-1 for
/// none) and its colour as alpha, red, green and blue; then the main cue as adjusted, whether it has been, and as
/// analysed.</item>
/// <item>loops, not compressed, and little-end first: a count of loops, each its name, its start and end in samples,
/// whether each is set, and its colour.</item>
/// </list>
/// Playlists are rows of Playlist, each in its parent (parentListId, 0 for none) after the one whose nextListId it
/// is; their songs are rows of PlaylistEntity, each after the one whose nextEntityId it is.
/// </remarks>
static class EngineDj
{
    /// <summary>
    /// The folder Engine DJ keeps a library in, in the Music folder and at the root of a drive.
    /// </summary>
    public const string FOLDER = "Engine Library";

    const int HOTCUES = 8;

    /// <summary>
    /// The Engine DJ libraries there are, each read: the one in <paramref name="music"/>, and one at the root of each
    /// of <paramref name="driveRoots"/>. Any with no songs are left out.
    /// </summary>
    public static IReadOnlyList<EngineLibrary> Find(string music, IEnumerable<string> driveRoots)
    {
        var found = new List<EngineLibrary>();
        void Add(string folder, string name)
        {
            if (found.Any(known => string.Equals(known.Folder, folder, StringComparison.OrdinalIgnoreCase)))
                return;
            if (Load(folder) is { } collection && (collection.Songs.Any() || collection.Playlists.Count > 0))
                found.Add(new EngineLibrary(folder, name, collection));
        }
        if (music.Length > 0)
            Add(Path.GetFullPath(Path.Combine(music, FOLDER)), "This computer");
        foreach (var root in driveRoots)
            Add(Path.GetFullPath(Path.Combine(root, FOLDER)), DriveName(root));
        return found;
    }

    static string DriveName(string root)
    {
        var trimmed = root.TrimEnd('\\', '/');
        return OperatingSystem.IsWindows() || trimmed.Length == 0 ? (trimmed.Length > 0 ? trimmed : root) : Path.GetFileName(trimmed);
    }

    /// <summary>
    /// The database in the Engine Library folder <paramref name="folder"/>.
    /// </summary>
    public static string DatabaseIn(string folder) => Path.Combine(folder, "Database2", "m.db");

    /// <summary>
    /// The library in the Engine Library folder <paramref name="folder"/>: its playlists, and its songs' hot cues,
    /// main cue, loops and grids; null if it hasn't one, or it can't be read.
    /// </summary>
    public static RekordboxCollection? Load(string folder)
    {
        var path = DatabaseIn(folder);
        if (!File.Exists(path) || !SqliteDatabase.IsAvailable)
            return null;
        try
        {
            using var database = SqliteDatabase.Open(path);
            var trackColumns = database.Columns("Track");
            if (!trackColumns.Contains("path"))
                return null;

            var songs = new Dictionary<long, string>();
            foreach (var row in database.Query("SELECT id, path FROM Track"))
            {
                if (row[0] is long id && row[1] is string relative && ToPath(folder, relative) is { } song)
                    songs[id] = song;
            }

            var hotcues = new Dictionary<string, IReadOnlyList<TimeSpan?>>(StringComparer.OrdinalIgnoreCase);
            var details = new Dictionary<string, IReadOnlyList<HotcueDetail?>>(StringComparer.OrdinalIgnoreCase);
            var memoryCues = new Dictionary<string, IReadOnlyList<TimeSpan>>(StringComparer.OrdinalIgnoreCase);
            var loops = new Dictionary<string, IReadOnlyList<(TimeSpan Start, TimeSpan End)>>(StringComparer.OrdinalIgnoreCase);
            var grids = new Dictionary<string, BeatGrid>(StringComparer.OrdinalIgnoreCase);
            var performance = trackColumns.Contains("quickCues") ? "SELECT id, trackData, beatData, quickCues, loops FROM Track"
                : database.Columns("PerformanceData").Contains("quickCues") ? "SELECT trackId, trackData, beatData, quickCues, loops FROM PerformanceData"
                : null;
            foreach (var row in performance is null ? [] : database.Query(performance))
            {
                if (row[0] is not long id || !songs.TryGetValue(id, out var song))
                    continue;
                var beats = Uncompress(row[2] as byte[]);
                // The sample rate the places are in, from the song's details, or its grid's.
                var rate = Uncompress(row[1] as byte[]) is { Length: >= 8 } track ? BinaryPrimitives.ReadDoubleBigEndian(track)
                    : beats is { Length: >= 8 } ? BinaryPrimitives.ReadDoubleBigEndian(beats)
                    : 0;
                if (!(rate > 0))
                    continue;
                var (pads, named, mainCue) = QuickCues(Uncompress(row[3] as byte[]), rate);
                if (pads.Any(pad => pad is not null))
                    hotcues[song] = pads;
                if (named.Any(detail => detail is not null))
                    details[song] = named;
                var saved = Loops(row[4] as byte[], rate);
                if (saved.Count > 0)
                    loops[song] = saved;
                var memory = saved.Select(loop => loop.Start).Prepend(mainCue ?? TimeSpan.MinValue).Where(cue => cue >= TimeSpan.Zero).Distinct().Order().ToList();
                if (memory.Count > 0)
                    memoryCues[song] = memory;
                if (Grid(beats, rate) is { } grid)
                    grids[song] = grid;
            }

            var playlists = Playlists(database, songs);
            return new RekordboxCollection(path, hotcues, playlists) { HotcueDetails = details, MemoryCues = memoryCues, MemoryLoops = loops, Grids = grids };
        }
        catch (Exception e) when (e is SqliteException or IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return null;
        }
    }

    /// <summary>
    /// A song's file from its path in the database: from the Engine Library folder, unless it's from the root of a
    /// drive ("D:/Music/A.mp3", or "/Users/dj/A.mp3"); null if it has none.
    /// </summary>
    internal static string? ToPath(string folder, string path)
    {
        if (path.Length == 0)
            return null;
        var native = path.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
        try
        {
            var hasLetter = path.Length >= 3 && path[1] == ':' && path[2] is '/' or '\\';
            if (hasLetter)
                return OperatingSystem.IsWindows() ? Path.GetFullPath(native) : null;
            return Path.GetFullPath(Path.IsPathRooted(native) ? native : Path.Combine(folder, native));
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    /// <summary>
    /// A blob compressed as Qt does: four bytes of its length, big-end first, then zlib. Null for none, or empty.
    /// </summary>
    internal static byte[]? Uncompress(byte[]? blob)
    {
        if (blob is not { Length: > 4 })
            return null;
        var length = BinaryPrimitives.ReadInt32BigEndian(blob);
        if (length <= 0)
            return null;
        using var zlib = new ZLibStream(new MemoryStream(blob, 4, blob.Length - 4), CompressionMode.Decompress);
        var bytes = new byte[length];
        zlib.ReadExactly(bytes);
        return bytes;
    }

    /// <summary>
    /// Reads Engine's blobs, big-end first or not.
    /// </summary>
    ref struct Reader(ReadOnlySpan<byte> bytes, bool bigEnd)
    {
        ReadOnlySpan<byte> _rest = bytes;

        public readonly bool Has(int count) => _rest.Length >= count;

        public byte Byte()
        {
            var value = _rest[0];
            _rest = _rest[1..];
            return value;
        }

        public long Int64()
        {
            var value = bigEnd ? BinaryPrimitives.ReadInt64BigEndian(_rest) : BinaryPrimitives.ReadInt64LittleEndian(_rest);
            _rest = _rest[8..];
            return value;
        }

        public int Int32()
        {
            var value = bigEnd ? BinaryPrimitives.ReadInt32BigEndian(_rest) : BinaryPrimitives.ReadInt32LittleEndian(_rest);
            _rest = _rest[4..];
            return value;
        }

        public double Double()
        {
            var value = bigEnd ? BinaryPrimitives.ReadDoubleBigEndian(_rest) : BinaryPrimitives.ReadDoubleLittleEndian(_rest);
            _rest = _rest[8..];
            return value;
        }

        public string Label()
        {
            var length = Byte();
            var text = Encoding.UTF8.GetString(_rest[..length]);
            _rest = _rest[length..];
            return text;
        }

        public uint Color()
        {
            var (alpha, red, green, blue) = (Byte(), Byte(), Byte(), Byte());
            return alpha == 0 && red == 0 && green == 0 && blue == 0 ? uint.MaxValue : (uint)(red << 16 | green << 8 | blue);
        }
    }

    /// <summary>
    /// The hot cues A to H, their names and colours, and the main cue, as adjusted if it has been.
    /// </summary>
    static (TimeSpan?[] Pads, HotcueDetail?[] Details, TimeSpan? MainCue) QuickCues(byte[]? blob, double rate)
    {
        var pads = new TimeSpan?[HOTCUES];
        var details = new HotcueDetail?[HOTCUES];
        if (blob is null)
            return (pads, details, null);
        var read = new Reader(blob, bigEnd: true);
        var count = read.Int64();
        for (var i = 0; i < count; i++)
        {
            var name = read.Label();
            var at = read.Double();
            var color = read.Color();
            if (i >= HOTCUES || !(at >= 0))
                continue;
            var seconds = at / rate;
            pads[i] = TimeSpan.FromSeconds(seconds);
            var label = name.Length > 0 ? name : null;
            uint? colour = color == uint.MaxValue ? null : color;
            if (label is not null || colour is not null)
                details[i] = new HotcueDetail(seconds, label, colour, null);
        }
        TimeSpan? main = null;
        if (read.Has(17))
        {
            var adjusted = read.Double();
            var isAdjusted = read.Byte() != 0;
            var analysed = read.Double();
            var cue = isAdjusted ? adjusted : analysed;
            if (cue >= 0)
                main = TimeSpan.FromSeconds(cue / rate);
        }
        return (pads, details, main);
    }

    /// <summary>
    /// The saved loops, those with a start and an end, in order through the song.
    /// </summary>
    static IReadOnlyList<(TimeSpan Start, TimeSpan End)> Loops(byte[]? blob, double rate)
    {
        if (blob is not { Length: >= 8 })
            return [];
        var read = new Reader(blob, bigEnd: false);
        var count = read.Int64();
        var loops = new List<(TimeSpan, TimeSpan)>();
        for (var i = 0; i < count && read.Has(1); i++)
        {
            read.Label();
            var (start, end) = (read.Double(), read.Double());
            var (startSet, endSet) = (read.Byte() != 0, read.Byte() != 0);
            read.Color();
            if (startSet && endSet && start >= 0 && end > start)
                loops.Add((TimeSpan.FromSeconds(start / rate), TimeSpan.FromSeconds(end / rate)));
        }
        return loops.OrderBy(loop => loop.Item1).ToList();
    }

    /// <summary>
    /// The beat grid, as adjusted if it has been, otherwise as analysed: a marker at each of its markers but the last,
    /// at the tempo that fits its beats into the stretch to the next. Bars start on beat numbers that are multiples
    /// of four. Null for one with fewer than two markers.
    /// </summary>
    static BeatGrid? Grid(byte[]? blob, double rate)
    {
        if (blob is not { Length: >= 17 })
            return null;
        var read = new Reader(blob, bigEnd: true);
        read.Double();
        var samples = read.Double();
        read.Byte();
        var analysed = Markers(ref read);
        var adjusted = read.Has(8) ? Markers(ref read) : [];
        var markers = adjusted.Count >= 2 ? adjusted : analysed;
        if (markers.Count < 2)
            return null;

        var grid = new List<GridMarker>();
        long first = 0;
        for (var i = 0; i + 1 < markers.Count; i++)
        {
            var (at, beat, beats) = markers[i];
            var seconds = (markers[i + 1].At - at) / rate;
            if (beats <= 0 || seconds <= 0)
                continue;
            if (grid.Count == 0)
                first = beat;
            grid.Add(new GridMarker(at / rate, beats * 60 / seconds));
        }
        if (grid.Count == 0)
            return null;
        var duration = samples > 0 ? samples / rate : grid[^1].Time + grid[^1].BeatSeconds;
        // Beat 0 here is the first marker's beat; a bar starts where Engine's count is a multiple of four.
        return new BeatGrid(grid, Math.Max(duration, grid[^1].Time + grid[^1].BeatSeconds)).WithDownbeat((int)(-first % BeatGrid.BEATS_PER_BAR));
    }

    static List<(double At, long Beat, int Beats)> Markers(ref Reader read)
    {
        var markers = new List<(double, long, int)>();
        var count = read.Int64();
        for (var i = 0; i < count && read.Has(24); i++)
        {
            var at = read.Double();
            var beat = read.Int64();
            var beats = read.Int32();
            read.Int32();
            markers.Add((at, beat, beats));
        }
        return markers;
    }

    /// <summary>
    /// The playlists in their parents, in order. One with playlists inside it is a folder, its own songs, if any, a
    /// playlist of its name first in it.
    /// </summary>
    static IReadOnlyList<RekordboxNode> Playlists(SqliteDatabase database, IReadOnlyDictionary<long, string> songs)
    {
        var columns = database.Columns("Playlist");
        if (!columns.Contains("parentListId") || !database.Columns("PlaylistEntity").Contains("nextEntityId"))
            return [];
        var persisted = columns.Contains("isPersisted") ? " WHERE isPersisted <> 0" : "";
        var lists = database.Query($"SELECT id, title, parentListId, nextListId FROM Playlist{persisted}")
            .Select(row => (Id: row[0] as long? ?? 0, Title: row[1] as string ?? "", Parent: row[2] as long? ?? 0, Next: row[3] as long? ?? 0))
            .ToList();
        var entries = database.Query("SELECT id, listId, trackId, nextEntityId FROM PlaylistEntity")
            .Select(row => (Id: row[0] as long? ?? 0, List: row[1] as long? ?? 0, Track: row[2] as long? ?? 0, Next: row[3] as long? ?? 0))
            .GroupBy(entry => entry.List)
            .ToDictionary(group => group.Key, group => InOrder(group.ToList(), entry => entry.Id, entry => entry.Next));

        RekordboxNode Node((long Id, string Title, long Parent, long Next) list)
        {
            var paths = entries.TryGetValue(list.Id, out var inList) ? inList.Select(entry => songs.GetValueOrDefault(entry.Track)).OfType<string>().ToList() : [];
            var children = Children(list.Id);
            if (children.Count == 0)
                return new RekordboxNode(list.Title, IsFolder: false, [], paths);
            IReadOnlyList<RekordboxNode> inside = paths.Count > 0 ? [new RekordboxNode(list.Title, IsFolder: false, [], paths), .. children] : children;
            return new RekordboxNode(list.Title, IsFolder: true, inside, []);
        }
        List<RekordboxNode> Children(long parent) =>
            InOrder(lists.Where(list => list.Parent == parent && list.Id != parent).ToList(), list => list.Id, list => list.Next).Select(Node).ToList();
        return Children(0);
    }

    /// <summary>
    /// Items in the order their links say: the first is the one no other's next, and each is followed by its next.
    /// Any the links miss, as a broken chain would, follow in their own order.
    /// </summary>
    static List<T> InOrder<T>(List<T> items, Func<T, long> id, Func<T, long> next)
    {
        var byId = new Dictionary<long, T>();
        foreach (var item in items)
            byId.TryAdd(id(item), item);
        var pointedTo = items.Select(next).ToHashSet();
        var ordered = new List<T>();
        var seen = new HashSet<long>();
        foreach (var start in items.Where(item => !pointedTo.Contains(id(item))))
        {
            for (var at = start; seen.Add(id(at)); )
            {
                ordered.Add(at);
                if (!byId.TryGetValue(next(at), out var following))
                    break;
                at = following;
            }
        }
        ordered.AddRange(items.Where(item => seen.Add(id(item))));
        return ordered;
    }
}
