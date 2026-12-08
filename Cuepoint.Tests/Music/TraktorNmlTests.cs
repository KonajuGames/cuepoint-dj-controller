using Cuepoint.Music;
using Cuepoint.Music.Imports;

namespace Cuepoint.Tests.Music;

/// <summary>
/// Traktor's collection read as a Rekordbox one: its songs' cues, loops and grids, and its playlists.
/// </summary>
public sealed class TraktorNmlTests : IDisposable
{
    readonly TempFolder _folder = new();

    public void Dispose() => _folder.Dispose();

    const string Collection = """
        <?xml version="1.0" encoding="UTF-8" standalone="no" ?>
        <NML VERSION="19"><HEAD COMPANY="www.native-instruments.com" PROGRAM="Traktor"></HEAD>
        <MUSICFOLDERS></MUSICFOLDERS>
        <COLLECTION ENTRIES="3">
        <ENTRY MODIFIED_DATE="2026/11/2" TITLE="One" ARTIST="A">
        <LOCATION DIR="/:Users/:dj/:Music/:" FILE="A Song.mp3" VOLUME="C:" VOLUMEID="c4c0e1a4"></LOCATION>
        <INFO BITRATE="320000" GENRE="House" PLAYTIME="245" PLAYTIME_FLOAT="245.250000"></INFO>
        <TEMPO BPM="128.000000" BPM_QUALITY="100.000000"></TEMPO>
        <CUE_V2 NAME="AutoGrid" DISPL_ORDER="0" TYPE="4" START="25.000000" LEN="0.000000" REPEATS="-1" HOTCUE="0"></CUE_V2>
        <CUE_V2 NAME="Drop" DISPL_ORDER="0" TYPE="0" START="64500.000000" LEN="0.000000" REPEATS="-1" HOTCUE="1"></CUE_V2>
        <CUE_V2 NAME="n.n." DISPL_ORDER="0" TYPE="5" START="120000.000000" LEN="8000.000000" REPEATS="-1" HOTCUE="3"></CUE_V2>
        <CUE_V2 NAME="n.n." DISPL_ORDER="0" TYPE="3" START="1000.000000" LEN="0.000000" REPEATS="-1" HOTCUE="-1"></CUE_V2>
        <CUE_V2 NAME="n.n." DISPL_ORDER="0" TYPE="5" START="32500.000000" LEN="3750.000000" REPEATS="-1" HOTCUE="-1"></CUE_V2>
        <CUE_V2 NAME="n.n." DISPL_ORDER="0" TYPE="1" START="200000.000000" LEN="0.000000" REPEATS="-1" HOTCUE="-1"></CUE_V2>
        </ENTRY>
        <ENTRY TITLE="Two">
        <LOCATION DIR="/:Sets/:" FILE="Two.flac" VOLUME="D:"></LOCATION>
        <INFO PLAYTIME="240"></INFO>
        <TEMPO BPM="100.000000"></TEMPO>
        <CUE_V2 NAME="Beat" TYPE="4" START="1500.000000" LEN="0" HOTCUE="-1"></CUE_V2>
        <CUE_V2 NAME="Beat" TYPE="4" START="61620.000000" LEN="0" HOTCUE="-1"></CUE_V2>
        </ENTRY>
        <ENTRY TITLE="No tempo">
        <LOCATION DIR="/:Music/:" FILE="Three.mp3" VOLUME="C:"></LOCATION>
        <CUE_V2 NAME="AutoGrid" TYPE="4" START="500" LEN="0" HOTCUE="-1"></CUE_V2>
        </ENTRY>
        </COLLECTION>
        <SETS ENTRIES="0"></SETS>
        <PLAYLISTS>
        <NODE TYPE="FOLDER" NAME="$ROOT"><SUBNODES COUNT="4">
        <NODE TYPE="PLAYLIST" NAME="_LOOPS"><PLAYLIST ENTRIES="0" TYPE="LIST" UUID="1"></PLAYLIST></NODE>
        <NODE TYPE="FOLDER" NAME="Gigs"><SUBNODES COUNT="1">
        <NODE TYPE="PLAYLIST" NAME="Friday"><PLAYLIST ENTRIES="3" TYPE="LIST" UUID="2">
        <ENTRY><PRIMARYKEY TYPE="TRACK" KEY="D:/:Sets/:Two.flac"></PRIMARYKEY></ENTRY>
        <ENTRY><PRIMARYKEY TYPE="TRACK" KEY="C:/:Users/:dj/:Music/:A Song.mp3"></PRIMARYKEY></ENTRY>
        <ENTRY><PRIMARYKEY TYPE="TRACK" KEY="E:/:Gone.mp3"></PRIMARYKEY></ENTRY>
        </PLAYLIST></NODE>
        </SUBNODES></NODE>
        <NODE TYPE="SMARTLIST" NAME="Recent"><SMARTLIST UUID="3"></SMARTLIST></NODE>
        <NODE TYPE="PLAYLIST" NAME="Warm up"><PLAYLIST ENTRIES="0" TYPE="LIST" UUID="4"></PLAYLIST></NODE>
        </SUBNODES></NODE>
        </PLAYLISTS>
        </NML>
        """;

    const string One = @"C:\Users\dj\Music\A Song.mp3";
    const string Two = @"D:\Sets\Two.flac";

    RekordboxCollection Load()
    {
        var path = _folder["collection.nml"];
        File.WriteAllText(path, Collection);
        return TraktorNml.Load(path, windows: true, _ => true)!;
    }

    [Fact]
    public void Hot_cues_come_in_on_their_pads_with_names_and_loops()
    {
        var collection = Load();

        var pads = collection.Hotcues[One];
        Assert.Equal([0.025, 64.5, null, 120.0, null, null, null, null], pads.Select(pad => pad?.TotalSeconds));
        var details = collection.HotcueDetails[One];
        // A beat marker on a pad is a cue there too; Traktor's own name for it isn't a name.
        Assert.Null(details[0]);
        Assert.Equal(new HotcueDetail(64.5, "Drop", null, null), details[1]);
        Assert.Equal(new HotcueDetail(120, null, null, 128), details[3]);
    }

    [Fact]
    public void Cues_and_loops_off_the_pads_are_memory_cues_and_fades_aren_t()
    {
        var collection = Load();

        Assert.Equal([1, 32.5], collection.MemoryCues[One].Select(cue => cue.TotalSeconds));
        Assert.Equal([(TimeSpan.FromSeconds(32.5), TimeSpan.FromSeconds(36.25))], collection.MemoryLoops[One]);
        Assert.False(collection.MemoryCues.ContainsKey(Two));
    }

    [Fact]
    public void A_beat_marker_starts_a_bar_at_the_song_s_tempo()
    {
        var grid = Load().Grids[One];

        Assert.Equal(128, grid.MainBpm, 3);
        Assert.Equal(0.025, grid.Markers[0].Time, 6);
        Assert.True(grid.IsBarStart(grid.BeatNumberAt(0.025)));
        Assert.Equal(245.25, grid.Duration, 3);
    }

    [Fact]
    public void Each_beat_marker_starts_the_grid_again()
    {
        var grid = Load().Grids[Two];

        Assert.Equal([1.5, 61.62], grid.Markers.Select(marker => marker.Time));
        Assert.All(grid.Markers, marker => Assert.Equal(100, marker.Bpm));
    }

    [Fact]
    public void A_song_without_a_tempo_has_no_grid()
    {
        var collection = Load();

        Assert.False(collection.Grids.ContainsKey(@"C:\Music\Three.mp3"));
    }

    [Fact]
    public void Playlists_come_in_their_folders_without_Traktor_s_own_or_smart_lists()
    {
        var playlists = Load().Playlists;

        Assert.Equal(["Gigs", "Warm up"], playlists.Select(node => node.Name));
        var friday = Assert.Single(playlists[0].Children);
        Assert.Equal("Friday", friday.Name);
        // In order, a song not in the collection left out.
        Assert.Equal([Two, One], friday.Paths);
        Assert.False(playlists[1].IsFolder);
        Assert.Empty(playlists[1].Paths);
    }

    [Theory]
    [InlineData("C:", "/:Users/:dj/:Music/:", "A Song.mp3", true, true, @"C:\Users\dj\Music\A Song.mp3")]
    [InlineData("Macintosh HD", "/:Users/:dj/:Music/:", "A Song.mp3", true, true, null)]
    [InlineData("Macintosh HD", "/:Users/:dj/:Music/:", "A Song.mp3", false, true, "/Users/dj/Music/A Song.mp3")]
    [InlineData("GIGS", "/:Music/:", "Two.mp3", false, false, "/Volumes/GIGS/Music/Two.mp3")]
    [InlineData("C:", "/:Music/:", "Two.mp3", false, true, null)]
    [InlineData("C:", "/:Music/:", "", true, true, null)]
    public void Places_are_for_the_kind_of_computer_it_is(string volume, string dir, string file, bool windows, bool boot, string? expected) =>
        Assert.Equal(expected, TraktorNml.ToPath(volume, dir, file, windows, _ => boot));

    [Fact]
    public void The_newest_version_s_collection_is_found()
    {
        var older = _folder.File("Native Instruments", "Traktor 3.10.0", "collection.nml");
        var newer = _folder.File("Native Instruments", "Traktor 3.11.1", "collection.nml");
        _folder.File("Native Instruments", "Kontakt", "collection.nml");
        File.SetLastWriteTimeUtc(older, DateTime.UtcNow.AddDays(-30));

        Assert.Equal(newer, TraktorNml.Find(_folder.Path));
        Assert.Null(TraktorNml.Find(_folder["Nowhere"]));
    }

    [Fact]
    public void Anything_else_isn_t_a_collection()
    {
        var path = _folder["collection.nml"];
        File.WriteAllText(path, "<DJ_PLAYLISTS/>");
        Assert.Null(TraktorNml.Load(path));
        File.WriteAllText(path, "not xml");
        Assert.Null(TraktorNml.Load(path));
    }

    [Fact]
    public void Its_playlists_show_under_Traktor()
    {
        var path = _folder["collection.nml"];
        File.WriteAllText(path, Collection);
        var documents = _folder["Documents"];
        Directory.CreateDirectory(Path.Combine(documents, "Native Instruments", "Traktor 3.11.1"));
        File.Copy(path, Path.Combine(documents, "Native Instruments", "Traktor 3.11.1", "collection.nml"));

        var found = ImportedLibraries.Find(_folder["Library"], [], personalFolders: false, documents: documents);

        Assert.Single(found.Traktor);
        var nodes = LibraryTree.ImportedNodes(new MusicLibrary(_folder.Path, false, scan: false), found).ToList();
        var traktor = Assert.Single(nodes, node => node.Name == LibraryTree.TRAKTOR);
        Assert.Equal(["Gigs", "Warm up"], traktor.Children.Select(node => node.Name));
    }
}
