using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using Cuepoint.Music;
using Cuepoint.Music.Imports;

namespace Cuepoint.Tests.Music;

/// <summary>
/// Engine DJ's library read as a Rekordbox collection: its songs' cues, loops and grids, and its playlists, from a
/// database made as Engine DJ makes one.
/// </summary>
public sealed class EngineDjTests : IDisposable
{
    readonly TempFolder _folder = new();

    public void Dispose() => _folder.Dispose();

    const double RATE = 44100;

    string Library => Path.Combine(_folder.Path, "Music", EngineDj.FOLDER);
    string One => Path.GetFullPath(Path.Combine(_folder.Path, "Music", "A Song.mp3"));
    string Two => Path.GetFullPath(Path.Combine(_folder.Path, "Music", "Sets", "Two.flac"));

    /// <summary>
    /// Writes an Engine DJ database: as Engine DJ 2 and later do, with the cues in Track, or as the first versions of
    /// Engine DJ 2 did, in PerformanceData.
    /// </summary>
    void Make(bool performanceData = false)
    {
        var path = EngineDj.DatabaseIn(Library);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var database = SqliteDatabase.Open(path, write: true);
        var cues = "trackData BLOB, beatData BLOB, quickCues BLOB, loops BLOB";
        database.Execute($"""
            CREATE TABLE Track (id INTEGER PRIMARY KEY, path TEXT, filename TEXT{(performanceData ? "" : ", " + cues)});
            CREATE TABLE Playlist (id INTEGER PRIMARY KEY, title TEXT, parentListId INTEGER, isPersisted BOOLEAN, nextListId INTEGER);
            CREATE TABLE PlaylistEntity (id INTEGER PRIMARY KEY, listId INTEGER, trackId INTEGER, nextEntityId INTEGER);
            {(performanceData ? $"CREATE TABLE PerformanceData (trackId INTEGER PRIMARY KEY, {cues});" : "")}
            """);
        database.Execute("""
            INSERT INTO Track (id, path, filename) VALUES (1, '../A Song.mp3', 'A Song.mp3');
            INSERT INTO Track (id, path, filename) VALUES (2, '../Sets/Two.flac', 'Two.flac');
            INSERT INTO Track (id, path, filename) VALUES (3, '../Three.mp3', 'Three.mp3');
            """);
        var table = performanceData ? "PerformanceData" : "Track";
        var key = performanceData ? "trackId" : "id";
        void Set(int track, byte[] trackData, byte[] beatData, byte[] quickCues, byte[] loops)
        {
            if (performanceData)
                database.Execute($"INSERT INTO PerformanceData (trackId) VALUES ({track})");
            database.Execute($"UPDATE {table} SET trackData = {Hex(trackData)}, beatData = {Hex(beatData)}, quickCues = {Hex(quickCues)}, loops = {Hex(loops)} WHERE {key} = {track}");
        }

        // One: hot cues on A, B and D, the second named and coloured; the main cue moved to a second in; two loops,
        // one with no end; a steady grid at 128, its first marker the second beat of a bar, moved by hand.
        Set(
            1,
            Compress(TrackData()),
            Compress(BeatData(analysed: [(0, -4, 512), (240 * RATE, 508, 0)], adjusted: [(0.5 * RATE, -3, 512), (240.5 * RATE, 509, 0)])),
            Compress(QuickCues([Cue("", 0.5), Cue("Drop", 64.5, (255, 255, 0, 0)), Cue(null, -1), Cue("", 120)], mainCue: (1, true, 0.25))),
            Loops([("Break", 32.5, 36.25, true), ("Half", 100, 104, false)])
        );
        // Two: a grid that changes tempo, from 100 to 120, as analysed; no cues.
        Set(
            2,
            Compress(TrackData()),
            Compress(BeatData(analysed: [(1.5 * RATE, 0, 100), (61.5 * RATE, 100, 120), (121.5 * RATE, 220, 0)], adjusted: [])),
            Compress(QuickCues([], mainCue: (-1, false, -1))),
            Loops([])
        );

        // Playlists, written out of order, linked in order: Gigs (a folder with Friday in it, and songs of its own),
        // then Warm up; one Engine doesn't keep is left out.
        database.Execute("""
            INSERT INTO Playlist VALUES (10, 'Warm up', 0, 1, 0);
            INSERT INTO Playlist VALUES (11, 'Friday', 12, 1, 0);
            INSERT INTO Playlist VALUES (12, 'Gigs', 0, 1, 10);
            INSERT INTO Playlist VALUES (13, 'Gone', 0, 0, 0);
            INSERT INTO PlaylistEntity VALUES (100, 11, 1, 0);
            INSERT INTO PlaylistEntity VALUES (101, 11, 2, 100);
            INSERT INTO PlaylistEntity VALUES (102, 12, 1, 0);
            INSERT INTO PlaylistEntity VALUES (103, 11, 99, 0);
            """);
    }

    static string Hex(byte[] bytes) => $"X'{Convert.ToHexString(bytes)}'";

    /// <summary>
    /// Compressed as Qt does: the length, then zlib.
    /// </summary>
    static byte[] Compress(byte[] bytes)
    {
        var packed = new MemoryStream();
        var length = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(length, bytes.Length);
        packed.Write(length);
        using (var zlib = new ZLibStream(packed, CompressionLevel.Optimal, leaveOpen: true))
            zlib.Write(bytes);
        return packed.ToArray();
    }

    sealed class Writer(bool bigEnd)
    {
        readonly MemoryStream _bytes = new();

        public Writer Double(double value)
        {
            var bytes = new byte[8];
            if (bigEnd)
                BinaryPrimitives.WriteDoubleBigEndian(bytes, value);
            else
                BinaryPrimitives.WriteDoubleLittleEndian(bytes, value);
            _bytes.Write(bytes);
            return this;
        }

        public Writer Int64(long value)
        {
            var bytes = new byte[8];
            if (bigEnd)
                BinaryPrimitives.WriteInt64BigEndian(bytes, value);
            else
                BinaryPrimitives.WriteInt64LittleEndian(bytes, value);
            _bytes.Write(bytes);
            return this;
        }

        public Writer Int32(int value)
        {
            var bytes = new byte[4];
            if (bigEnd)
                BinaryPrimitives.WriteInt32BigEndian(bytes, value);
            else
                BinaryPrimitives.WriteInt32LittleEndian(bytes, value);
            _bytes.Write(bytes);
            return this;
        }

        public Writer Bytes(params byte[] bytes)
        {
            _bytes.Write(bytes);
            return this;
        }

        public Writer Label(string text)
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            return Bytes((byte)bytes.Length).Bytes(bytes);
        }

        public byte[] ToArray() => _bytes.ToArray();
    }

    static byte[] TrackData() => new Writer(bigEnd: true).Double(RATE).Int64((long)(245.25 * RATE)).Double(0.5).Int32(1).ToArray();

    static byte[] BeatData((double At, long Beat, int Beats)[] analysed, (double At, long Beat, int Beats)[] adjusted)
    {
        var write = new Writer(bigEnd: true).Double(RATE).Double(245.25 * RATE).Bytes(1);
        foreach (var markers in new[] { analysed, adjusted })
        {
            write.Int64(markers.Length);
            foreach (var (at, beat, beats) in markers)
                write.Double(at).Int64(beat).Int32(beats).Int32(0);
        }
        return write.ToArray();
    }

    static byte[] QuickCues((string? Name, double Seconds, (byte A, byte R, byte G, byte B) Color)[] cues, (double Adjusted, bool IsAdjusted, double Analysed) mainCue)
    {
        var write = new Writer(bigEnd: true).Int64(8);
        for (var i = 0; i < 8; i++)
        {
            var (name, seconds, (a, r, g, b)) = i < cues.Length ? cues[i] : (null, -1, default);
            write.Label(name ?? "").Double(seconds < 0 ? -1 : seconds * RATE).Bytes(a, r, g, b);
        }
        return write.Double(mainCue.Adjusted < 0 ? -1 : mainCue.Adjusted * RATE).Bytes(mainCue.IsAdjusted ? (byte)1 : (byte)0).Double(mainCue.Analysed < 0 ? -1 : mainCue.Analysed * RATE).ToArray();
    }

    static (string?, double, (byte, byte, byte, byte)) Cue(string? name, double seconds, (byte, byte, byte, byte) color = default) => (name, seconds, color);

    static byte[] Loops((string Name, double Start, double End, bool EndSet)[] loops)
    {
        var write = new Writer(bigEnd: false).Int64(loops.Length);
        foreach (var (name, start, end, endSet) in loops)
            write.Label(name).Double(start * RATE).Double(end * RATE).Bytes(1, endSet ? (byte)1 : (byte)0).Bytes(255, 0, 128, 255);
        return write.ToArray();
    }

    RekordboxCollection Load(bool performanceData = false)
    {
        Make(performanceData);
        return EngineDj.Load(Library)!;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Hot_cues_come_in_on_their_pads_with_names_and_colours(bool performanceData)
    {
        var collection = Load(performanceData);

        Assert.Equal([0.5, 64.5, null, 120.0, null, null, null, null], collection.Hotcues[One].Select(pad => pad?.TotalSeconds));
        var details = collection.HotcueDetails[One];
        Assert.Null(details[0]);
        Assert.Equal(new HotcueDetail(64.5, "Drop", 0xFF0000, null), details[1]);
        Assert.Null(details[3]);
    }

    [Fact]
    public void The_main_cue_and_loops_are_memory_cues_and_loops_need_an_end()
    {
        var collection = Load();

        Assert.Equal([1, 32.5], collection.MemoryCues[One].Select(cue => cue.TotalSeconds));
        Assert.Equal([(TimeSpan.FromSeconds(32.5), TimeSpan.FromSeconds(36.25))], collection.MemoryLoops[One]);
        Assert.False(collection.Hotcues.ContainsKey(Two));
        Assert.False(collection.MemoryCues.ContainsKey(Two));
    }

    [Fact]
    public void The_grid_as_moved_by_hand_wins_and_its_bars_start_where_Engine_s_do()
    {
        var grid = Load().Grids[One];

        Assert.Equal(128, grid.MainBpm, 3);
        Assert.Equal(0.5, grid.Markers[0].Time, 6);
        // Its first marker is beat -3, a beat after a bar's start at -4: the bar starts at 0.5 + 3 beats.
        Assert.False(grid.IsBarStart(grid.BeatNumberAt(0.5)));
        Assert.True(grid.IsBarStart(grid.BeatNumberAt(0.5 + 3 * 60 / 128.0)));
        Assert.Equal(245.25, grid.Duration, 3);
    }

    [Fact]
    public void A_grid_that_changes_tempo_has_a_marker_for_each_stretch()
    {
        var grid = Load().Grids[Two];

        Assert.Equal([1.5, 61.5], grid.Markers.Select(marker => marker.Time));
        Assert.Equal([100, 120], grid.Markers.Select(marker => Math.Round(marker.Bpm, 6)));
        Assert.True(grid.IsBarStart(grid.BeatNumberAt(1.5)));
    }

    [Fact]
    public void Playlists_come_in_their_order_and_folders()
    {
        var playlists = Load().Playlists;

        Assert.Equal(["Gigs", "Warm up"], playlists.Select(node => node.Name));
        var gigs = playlists[0];
        Assert.True(gigs.IsFolder);
        // Its own songs a playlist of its name, first; Friday's in order, a song not in the library left out.
        Assert.Equal(["Gigs", "Friday"], gigs.Children.Select(node => node.Name));
        Assert.Equal([One], gigs.Children[0].Paths);
        Assert.Equal([Two, One], gigs.Children[1].Paths);
        Assert.False(playlists[1].IsFolder);
        Assert.Empty(playlists[1].Paths);
    }

    [Fact]
    public void It_s_found_in_the_Music_folder_and_on_drives()
    {
        Make();
        var drive = Path.Combine(_folder.Path, "Drive");
        Directory.CreateDirectory(Path.Combine(drive, "Elsewhere"));

        var found = EngineDj.Find(Path.Combine(_folder.Path, "Music"), [drive, Path.Combine(_folder.Path, "Music")]);

        var library = Assert.Single(found);
        Assert.Equal("This computer", library.Name);
        Assert.Equal(Path.GetFullPath(Library), library.Folder);
    }

    [Fact]
    public void Songs_on_a_drive_are_from_its_root()
    {
        var folder = Path.Combine(_folder.Path, "Drive", EngineDj.FOLDER);
        var root = Path.GetPathRoot(_folder.Path)!;

        Assert.Equal(Path.Combine(_folder.Path, "Drive", "Music", "A.mp3"), EngineDj.ToPath(folder, "../Music/A.mp3"));
        Assert.Equal(Path.Combine(root, "Music", "A.mp3"), EngineDj.ToPath(folder, OperatingSystem.IsWindows() ? root.Replace('\\', '/') + "Music/A.mp3" : "/Music/A.mp3"));
        Assert.Null(EngineDj.ToPath(folder, ""));
    }

    [Fact]
    public void Nothing_comes_from_a_folder_with_no_database_or_a_database_that_isn_t_Engine_s()
    {
        Assert.Null(EngineDj.Load(Library));

        var path = EngineDj.DatabaseIn(Library);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using (var database = SqliteDatabase.Open(path, write: true))
            database.Execute("CREATE TABLE Other (id INTEGER);");
        Assert.Null(EngineDj.Load(Library));

        File.WriteAllText(path, "not a database");
        Assert.Null(EngineDj.Load(Library));
    }

    [Fact]
    public void It_comes_in_with_the_other_libraries()
    {
        Make();

        var found = ImportedLibraries.Find(_folder["nothing"], [], virtualDjHomes: [], personalFolders: false, documents: _folder["nothing"], engineMusic: Path.Combine(_folder.Path, "Music"));

        Assert.False(found.IsEmpty);
        var engine = Assert.Single(found.Engine);
        Assert.Equal(["Gigs", "Warm up"], engine.Collection.Playlists.Select(node => node.Name));
    }
}
