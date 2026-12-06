using Cuepoint.Audio;
using Cuepoint.Music;
using Cuepoint.Music.Imports;

namespace Cuepoint.Tests.Music;

public class VirtualDjTests : IDisposable
{
    readonly TempFolder _folder = new();

    public void Dispose() => _folder.Dispose();

    string Write(string text, params string[] parts)
    {
        var path = _folder[parts];
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    /// <summary>
    /// A song's file on this computer: under C:\ on Windows, under / elsewhere.
    /// </summary>
    static string Song(params string[] parts) => Path.Combine([OperatingSystem.IsWindows() ? @"C:\" : "/", .. parts]);

    static string Folder(params string[] paths) =>
        $"""<?xml version="1.0" encoding="UTF-8"?><VirtualFolder noDuplicates="yes">{string.Concat(paths.Select(path => $"<song path=\"{path}\" size=\"1\"/>"))}</VirtualFolder>""";

    [Fact]
    public void Documents_can_be_left_out_of_where_VirtualDJ_is_looked_for()
    {
        // On Linux without XDG folders, Documents is the home folder, which the others are in too, so it's the
        // VirtualDJ folder in Documents that's looked for.
        var inDocuments = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "VirtualDJ");

        Assert.Contains(inDocuments, VirtualDj.HomeFolders());
        Assert.DoesNotContain(inDocuments, VirtualDj.HomeFolders(documents: false));
        Assert.NotEmpty(VirtualDj.HomeFolders(documents: false));
    }

    [Fact]
    public void A_virtual_folder_lists_its_songs_in_order()
    {
        var path = Write(Folder(Song("Music", "b.mp3"), Song("Music", "a.mp3")), "Warm up.vdjfolder");

        Assert.Equal(new[] { Song("Music", "b.mp3"), Song("Music", "a.mp3") }, VirtualDj.LoadList(path, null));
    }

    [Fact]
    public void Songs_are_put_in_idx_order_when_every_one_has_one()
    {
        var path = Write($"""<VirtualFolder><song path="{Song("b.mp3")}" idx="1"/><song path="{Song("a.mp3")}" idx="0"/></VirtualFolder>""", "Set.vdjfolder");

        Assert.Equal(new[] { Song("a.mp3"), Song("b.mp3") }, VirtualDj.LoadList(path, null));
    }

    [Fact]
    public void A_filter_folder_or_broken_file_is_not_a_virtual_folder()
    {
        Assert.Null(VirtualDj.LoadList(Write("""<FilterFolder filter="bpm > 120"/>""", "Fast.vdjfolder"), null));
        Assert.Null(VirtualDj.LoadList(Write("<VirtualFolder><song", "Broken.vdjfolder"), null));
    }

    [Fact]
    public void Lists_come_in_their_folders_and_empty_folders_are_left_out()
    {
        Write(Folder(Song("a.mp3")), "MyLists", "Gigs", "Friday.vdjfolder");
        Write(Folder(Song("b.mp3")), "MyLists", "Warm up.vdjfolder");
        Write("""<FilterFolder filter="bpm > 120"/>""", "MyLists", "Filters", "Fast.vdjfolder");

        var lists = VirtualDj.LoadLists(_folder["MyLists"], null);

        Assert.Equal(new[] { "Gigs", "Warm up" }, lists.Select(list => list.Name));
        Assert.True(lists[0].IsFolder);
        Assert.Equal("Friday", Assert.Single(lists[0].Children).Name);
        Assert.Equal(new[] { Song("b.mp3") }, lists[1].Paths);
    }

    [Theory]
    [InlineData(@"C:\Music\a.mp3", null, @"C:\Music\a.mp3")]
    [InlineData(@"\\nas\music\a.mp3", null, @"\\nas\music\a.mp3")]
    [InlineData(@"Music\a.mp3", null, null)]
    // On a drive, whatever letter it had when written, or none.
    [InlineData(@"E:\Sets\a.mp3", @"F:\", @"F:\Sets\a.mp3")]
    [InlineData(@"\Sets\a.mp3", @"F:\", @"F:\Sets\a.mp3")]
    [InlineData("Sets/a.mp3", @"F:\", @"F:\Sets\a.mp3")]
    [InlineData("", null, null)]
    public void Paths_on_Windows(string written, string? drive, string? expected) => Assert.Equal(expected, VirtualDj.ToPath(written, drive, windows: true));

    [Theory]
    [InlineData("/Users/dj/Music/a.mp3", null, "/Users/dj/Music/a.mp3")]
    [InlineData(@"C:\Music\a.mp3", null, null)]
    [InlineData("Music/a.mp3", null, null)]
    // On a drive, a path written on Windows, with whatever letter it had then or none, or one written here.
    [InlineData(@"E:\Sets\a.mp3", "/Volumes/USB", "/Volumes/USB/Sets/a.mp3")]
    [InlineData(@"\Sets\a.mp3", "/Volumes/USB/", "/Volumes/USB/Sets/a.mp3")]
    [InlineData("Sets/a.mp3", "/Volumes/USB", "/Volumes/USB/Sets/a.mp3")]
    [InlineData(@"\\nas\music\a.mp3", "/Volumes/USB", null)]
    public void Paths_elsewhere(string written, string? drive, string? expected) => Assert.Equal(expected, VirtualDj.ToPath(written, drive, windows: false));

    [Theory]
    [InlineData("#FF0000", 0xFF0000u)]
    [InlineData("#8000FF00", 0x00FF00u)]
    [InlineData("-16776961", 0x0000FFu)]
    [InlineData("16711680", 0xFF0000u)]
    [InlineData("red", null)]
    [InlineData("#12", null)]
    [InlineData(null, null)]
    public void Colours(string? text, uint? expected) => Assert.Equal(expected, VirtualDj.Color(text));

    [Fact]
    public void A_database_gives_each_song_its_hot_cues_with_their_names_and_colours()
    {
        var (a, b) = (Song("Music", "a.mp3"), Song("Music", "b.mp3"));
        var path = Write(
            $"""
            <?xml version="1.0" encoding="UTF-8"?>
            <VirtualDJ_Database Version="8.5">
             <Song FilePath="{a}" FileSize="1">
              <Tags Author="A" Title="One"/>
              <Poi Pos="0.5" Type="beatgrid"/>
              <Poi Name="Drop" Pos="64.5" Num="1" Type="cue" Color="#FF28E214"/>
              <Poi Pos="96.125" Num="4" Type="cue"/>
              <Poi Pos="12" Num="9" Type="cue"/>
              <Poi Pos="30" Type="automix" Point="realStart"/>
             </Song>
             <Song FilePath="{b}"><Poi Pos="5" Num="2"/></Song>
             <Song FilePath="{Song("Music", "c.mp3")}"><Poi Pos="5" Type="beatgrid"/></Song>
            </VirtualDJ_Database>
            """,
            "database.xml"
        );

        var cues = VirtualDj.LoadDatabase(path, null)!;

        Assert.Equal(new[] { a, b }, cues.Hotcues.Keys.Order());
        var first = cues.Hotcues[a];
        Assert.Equal(TimeSpan.FromSeconds(64.5), first[0]);
        Assert.Equal(TimeSpan.FromSeconds(96.125), first[3]);
        Assert.Equal(2, first.Count(cue => cue is not null));
        Assert.Equal(new HotcueDetail(64.5, "Drop", 0x28E214, null), cues.HotcueDetails[a][0]);
        // Older versions wrote cues without a Type.
        Assert.Equal(TimeSpan.FromSeconds(5), cues.Hotcues[b][1]);
        Assert.False(cues.HotcueDetails.ContainsKey(b));
    }

    [Fact]
    public void Something_else_is_not_a_database()
    {
        Assert.Null(VirtualDj.LoadDatabase(Write("<DJ_PLAYLISTS/>", "rekordbox.xml"), null));
        Assert.Null(VirtualDj.LoadDatabase(_folder["missing.xml"], null));
    }

    [Fact]
    public void Its_home_and_each_drive_with_a_VirtualDJ_folder_are_found()
    {
        Write(Folder(Song("a.mp3")), "Home", "MyLists", "Warm up.vdjfolder");
        Write(Folder(@"X:\Sets\b.mp3"), "Drive", "VirtualDJ", "MyLists", "Gig.vdjfolder");
        // A drive with an empty VirtualDJ folder has nothing to show.
        Directory.CreateDirectory(_folder["Empty", "VirtualDJ"]);

        var found = VirtualDj.Find([_folder["Home"], _folder["Missing"]], @"C:\", [_folder["Drive"], _folder["Empty"]]);

        Assert.Equal(2, found.Count);
        Assert.Equal("C:", found[0].Drive);
        Assert.Equal("Warm up", Assert.Single(found[0].Lists).Name);
        // The drive's songs are on it as it is now.
        Assert.Equal(Path.Combine(_folder["Drive"], "Sets", "b.mp3"), Assert.Single(Assert.Single(found[1].Lists).Paths));
    }
}

public class VirtualDjNodeTests : IDisposable
{
    readonly TempFolder _folder = new();
    readonly MusicLibrary _library;

    public VirtualDjNodeTests()
    {
        Directory.CreateDirectory(_folder["C"]);
        Directory.CreateDirectory(_folder["Music"]);
        _library = new MusicLibrary(_folder["Music"]);
    }

    public void Dispose()
    {
        _library.Dispose();
        _folder.Dispose();
    }

    List<LibraryNode> Build(ImportedLibraries imports)
    {
        var folders = new VirtualFolders(_library, _folder["C", "VirtualFolders"], () => [new StorageDrive(_folder["C"] + "\\", "C:", true)], _folder["C"] + "\\");
        return LibraryTree.Build(_library, Array.Empty<Deck>(), [], folders, _ => false, imports);
    }

    static VirtualDjList List(string name) => new(name, false, [], []);

    [Fact]
    public void VirtualDJ_lists_its_virtual_folders_in_their_folders()
    {
        var home = new VirtualDjHome("home", "C:", [new("Gigs", true, [List("Friday")], []), List("Warm up")], null);
        var nodes = Build(new ImportedLibraries { VirtualDj = [home] });

        Assert.Equal(new[] { "Gigs", "Warm up" }, LibraryTree.Find(nodes, ["VirtualDJ"])!.Children.Select(node => node.Name));
        Assert.Equal(LibraryNodeKind.Imported, LibraryTree.Find(nodes, ["VirtualDJ", "Gigs", "Friday"])!.Kind);
    }

    [Fact]
    public void More_than_one_VirtualDJ_folder_goes_under_each_drive_and_one_with_only_cues_is_not_listed()
    {
        var cuesOnly = new VirtualDjHome("other", "D:", [], null);
        var nodes = Build(new ImportedLibraries { VirtualDj = [new("home", "C:", [List("Warm up")], null), new("E:\\VirtualDJ", "E:", [List("Gig")], null), cuesOnly] });

        Assert.Equal(new[] { "C:", "E:" }, LibraryTree.Find(nodes, ["VirtualDJ"])!.Children.Select(node => node.Name));
        Assert.NotNull(LibraryTree.Find(nodes, ["VirtualDJ", "E:", "Gig"]));
    }

    [Fact]
    public void Only_cues_shows_no_VirtualDJ_node()
    {
        var nodes = Build(new ImportedLibraries { VirtualDj = [new("home", "C:", [], null)] });

        Assert.Null(LibraryTree.Find(nodes, ["VirtualDJ"]));
    }
}
