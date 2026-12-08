using System.Xml.Linq;
using Cuepoint.Audio.Analysis;
using Cuepoint.Music;
using Cuepoint.Music.Imports;
using static Cuepoint.Tests.Music.LibraryFileTests;

namespace Cuepoint.Tests.Music;

/// <summary>
/// Writing a collection for Rekordbox, read back as Rekordbox's own are.
/// </summary>
public sealed class RekordboxXmlExportTests : IDisposable
{
    readonly TempFolder _folder = new();

    public void Dispose() => _folder.Dispose();

    static readonly bool Windows = OperatingSystem.IsWindows();

    // A path for this computer, as the import reads them only for the kind of computer it's on.
    static string Here(string name) => Windows ? $@"C:\Music\{name}" : $"/Users/dj/Music/{name}";

    static readonly TimeSpan?[] NoHotcues = new TimeSpan?[8];

    static RekordboxTrack Plain(Song song) => new(song, NoHotcues, [], [], [], null);

    static uint Pad(int index) => 0x101010u * (uint)(index + 1);

    RekordboxCollection RoundTrip(IReadOnlyList<RekordboxTrack> tracks, IReadOnlyList<(string, IReadOnlyList<string>)>? playlists = null)
    {
        var path = _folder["Cuepoint.xml"];
        Assert.Null(RekordboxXmlExport.Save(RekordboxXmlExport.Write(tracks, playlists ?? [], Pad, "1.6.0", Windows), path));
        Assert.True(RekordboxXml.IsCollection(path));
        Assert.True(RekordboxXml.IsCuepointExport(path));
        return RekordboxXml.Load(path)!;
    }

    [Fact]
    public void Hot_cues_with_their_names_colours_and_loops_come_back()
    {
        var song = Song(Here("A Song.mp3"));
        var hotcues = new TimeSpan?[8];
        hotcues[0] = TimeSpan.FromSeconds(64.5);
        hotcues[1] = TimeSpan.FromSeconds(120);
        hotcues[3] = TimeSpan.FromSeconds(96.125);
        var details = new HotcueDetail?[8];
        details[0] = new HotcueDetail(64.5, "Drop", 0x28E214, null);
        details[1] = new HotcueDetail(120, null, null, 128);
        // Said of where the cue was before it moved: no longer its.
        details[3] = new HotcueDetail(90, "Old", 0xFF0000, null);

        var collection = RoundTrip([new RekordboxTrack(song, hotcues, details, [], [], null)]);

        Assert.Equal(hotcues, collection.Hotcues[song.Path]);
        var back = collection.HotcueDetails[song.Path];
        Assert.Equal(new HotcueDetail(64.5, "Drop", 0x28E214, null), back[0]);
        Assert.Equal(new HotcueDetail(120, null, Pad(1), 128), back[1]);
        Assert.Equal(new HotcueDetail(96.125, null, Pad(3), null), back[3]);
    }

    [Fact]
    public void Memory_cues_and_loops_come_back_with_the_cue_point_among_them()
    {
        var song = Song(Here("Two.flac"));
        var track = new RekordboxTrack(
            song,
            NoHotcues,
            [],
            [TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(80)],
            [(TimeSpan.FromSeconds(32.5), TimeSpan.FromSeconds(36.25))],
            TimeSpan.FromSeconds(0.25)
        );

        var collection = RoundTrip([track]);

        Assert.Equal([0.25, 10, 32.5, 80], collection.MemoryCues[song.Path].Select(cue => cue.TotalSeconds));
        Assert.Equal([(TimeSpan.FromSeconds(32.5), TimeSpan.FromSeconds(36.25))], collection.MemoryLoops[song.Path]);
    }

    [Fact]
    public void A_cue_point_on_a_memory_cue_isn_t_written_twice()
    {
        var song = Song(Here("Three.mp3"));
        var collection = RoundTrip([new RekordboxTrack(song, NoHotcues, [], [TimeSpan.FromSeconds(4)], [], TimeSpan.FromSeconds(4))]);

        Assert.Equal([TimeSpan.FromSeconds(4)], collection.MemoryCues[song.Path]);
    }

    [Fact]
    public void A_steady_grid_comes_back_with_its_downbeat()
    {
        var song = Song(Here("Steady.mp3"));
        song.Analysis = Analysed(124);
        song.Duration = TimeSpan.FromSeconds(200);

        var grid = RoundTrip([Plain(song)]).Grids[song.Path];

        var mine = song.Analysis.Grid;
        Assert.Equal(124, grid.MainBpm, 2);
        foreach (var beat in new[] { 0, 1, 2, 3, 37, 101 })
        {
            var at = mine.TimeOfBeat(beat);
            Assert.Equal(at, grid.TimeOfBeat(Math.Round(grid.BeatNumberAt(at))), 3);
            Assert.Equal(mine.IsBarStart(beat), grid.IsBarStart(Math.Round(grid.BeatNumberAt(at))));
        }
    }

    [Fact]
    public void A_grid_starting_before_the_song_is_written_from_its_first_beat_in_it()
    {
        // At 120, a beat every half second from -0.3: the first in the song at 0.2, the second beat of its bar.
        var grid = new BeatGrid([new GridMarker(-0.3, 120)], 100).WithDownbeat(0);

        var tempo = Assert.Single(RekordboxXmlExport.Tempos(grid));

        Assert.Equal("0.200", (string?)tempo.Attribute("Inizio"));
        Assert.Equal("2", (string?)tempo.Attribute("Battito"));
    }

    [Fact]
    public void A_drifting_grid_comes_back_tempo_by_tempo()
    {
        var song = Song(Here("Live.mp3"));
        var drifting = new BeatGrid([new GridMarker(1.5, 100), new GridMarker(61.5, 102.5)], 240).WithDownbeat(1);
        song.Analysis = new TrackAnalysis(drifting, -9, 0.9f, new MusicalKey(9, true));

        var grid = RoundTrip([Plain(song)]).Grids[song.Path];

        Assert.Equal([(1.5, 100.0), (61.5, 102.5)], grid.Markers.Select(marker => (marker.Time, marker.Bpm)));
        foreach (var beat in new[] { 0, 5, 99, 100, 101, 150 })
            Assert.Equal(drifting.IsBarStart(beat), grid.IsBarStart(beat));
    }

    [Fact]
    public void Virtual_folders_come_back_as_playlists_of_their_songs_in_order()
    {
        var one = Song(Here("One.mp3"));
        var two = Song(Here("Two.mp3"));
        var playlists = new List<(string, IReadOnlyList<string>)> { ("Friday", [two.Path, one.Path]), ("Empty", []), ("Gone", [Here("Missing.mp3")]) };

        var collection = RoundTrip([Plain(one), Plain(two), Plain(one)], playlists);

        Assert.Equal(["Friday", "Empty", "Gone"], collection.Playlists.Select(node => node.Name));
        Assert.All(collection.Playlists, node => Assert.False(node.IsFolder));
        Assert.Equal([two.Path, one.Path], collection.Playlists[0].Paths);
        Assert.Empty(collection.Playlists[2].Paths);
    }

    [Fact]
    public void A_track_has_its_tags_key_rating_comment_and_colour()
    {
        var song = Song(Here("Tagged.mp3"), size: 5_000_000, title: "Night & Day", artist: "Mira \"Vale\"", album: "<Live>");
        song.Genre = "House";
        song.Duration = TimeSpan.FromSeconds(245.6);
        song.Analysis = Analysed(124);
        song.Notes = new SongNotes(Rating: 4, Comment: "Big room", Color: "purple");

        var track = RekordboxXmlExport.Write([Plain(song)], [], Pad, "1.6.0", Windows).Root!.Element("COLLECTION")!.Element("TRACK")!;

        Assert.Equal("Night & Day", (string?)track.Attribute("Name"));
        Assert.Equal("Mira \"Vale\"", (string?)track.Attribute("Artist"));
        Assert.Equal("<Live>", (string?)track.Attribute("Album"));
        Assert.Equal("House", (string?)track.Attribute("Genre"));
        Assert.Equal("MP3 File", (string?)track.Attribute("Kind"));
        Assert.Equal("5000000", (string?)track.Attribute("Size"));
        Assert.Equal("246", (string?)track.Attribute("TotalTime"));
        Assert.Equal("124.00", (string?)track.Attribute("AverageBpm"));
        Assert.Equal("Am", (string?)track.Attribute("Tonality"));
        Assert.Equal("204", (string?)track.Attribute("Rating"));
        Assert.Equal("Big room", (string?)track.Attribute("Comments"));
        Assert.Equal("0x660099", (string?)track.Attribute("Colour"));
    }

    [Theory]
    [InlineData(@"C:\Music\A Song #1.mp3", true, "file://localhost/C:/Music/A%20Song%20%231.mp3")]
    [InlineData(@"D:\Sets\Ünïcode & more.flac", true, "file://localhost/D:/Sets/%C3%9Cn%C3%AFcode%20%26%20more.flac")]
    [InlineData("/Users/dj/Music/A Song.mp3", false, "file://localhost/Users/dj/Music/A%20Song.mp3")]
    public void Locations_are_the_import_s_in_reverse(string path, bool windows, string location)
    {
        Assert.Equal(location, RekordboxXmlExport.ToLocation(path, windows));
        Assert.Equal(path, RekordboxXml.ToPath(location, windows));
    }

    [Fact]
    public void Saving_where_it_can_t_says_why_and_leaves_nothing_behind()
    {
        var path = _folder["No such folder", "Cuepoint.xml"];

        Assert.NotNull(RekordboxXmlExport.Save(RekordboxXmlExport.Write([], [], Pad, "1.6.0", Windows), path));
        Assert.False(File.Exists(path + ".part"));
    }

    [Fact]
    public void Rekordbox_s_own_isn_t_taken_for_Cuepoint_s()
    {
        var path = _folder["rekordbox.xml"];
        File.WriteAllText(path, """<?xml version="1.0" encoding="UTF-8"?><DJ_PLAYLISTS Version="1.0.0"><PRODUCT Name="rekordbox" Version="6.8.5"/><COLLECTION Entries="0"/></DJ_PLAYLISTS>""");

        Assert.True(RekordboxXml.IsCollection(path));
        Assert.False(RekordboxXml.IsCuepointExport(path));
    }

    [Fact]
    public void Cuepoint_s_own_export_is_found_only_if_it_s_chosen()
    {
        var rekordbox = _folder["rekordbox.xml"];
        File.WriteAllText(rekordbox, """<?xml version="1.0" encoding="UTF-8"?><DJ_PLAYLISTS Version="1.0.0"><PRODUCT Name="rekordbox" Version="6.8.5"/><COLLECTION Entries="0"/></DJ_PLAYLISTS>""");
        var ours = _folder["Cuepoint for Rekordbox.xml"];
        Assert.Null(RekordboxXmlExport.Save(RekordboxXmlExport.Write([], [], Pad, "1.6.0", Windows), ours));

        var found = ImportedLibraries.Find(_folder.Path, [], personalFolders: false);
        // The computer's own Music folder is looked in too, whatever it has.
        Assert.Equal([rekordbox], found.Rekordbox.Select(collection => collection.FilePath).Where(path => path.StartsWith(_folder.Path, StringComparison.OrdinalIgnoreCase)));

        var chosen = ImportedLibraries.Find(_folder.Path, [], chosen: [ours], personalFolders: false);
        Assert.Contains(ours, chosen.Rekordbox.Select(collection => collection.FilePath));
    }
}
