using Cuepoint.Music;

namespace Cuepoint.Tests.Music;

public class VirtualFoldersTests : IDisposable
{
    readonly TempFolder _folder = new();
    readonly MusicLibrary _library;

    public VirtualFoldersTests()
    {
        Directory.CreateDirectory(System);
        Directory.CreateDirectory(DriveF);
        _folder.File("F", "Music", "a.mp3");
        _folder.File("F", "Music", "b.mp3");
        _folder.File("F", "Music", "c.mp3");
        _folder.File("C", "Music", "d.mp3");
        _library = new MusicLibrary(_folder["F", "Music"]);
    }

    public void Dispose()
    {
        _library.Dispose();
        _folder.Dispose();
    }

    string System => _folder["C"] + Path.DirectorySeparatorChar;
    string DriveF => _folder["F"] + Path.DirectorySeparatorChar;
    string AppFolder => _folder["C", "AppData", "VirtualFolders"];

    VirtualFolders Open(params string[] otherDrives) =>
        new(
            _library,
            AppFolder,
            () => [new StorageDrive(System, "C:", true), .. otherDrives.Select(root => new StorageDrive(root, root, true))],
            System
        );

    Song SongAt(params string[] parts) => _library.Find(_folder[parts]) ?? _library.SongsIn(Path.GetDirectoryName(_folder[parts])!).First(song => song.Path == _folder[parts]);

    [Fact]
    public void A_new_folder_is_saved_straight_away_and_found_again()
    {
        var folders = Open(DriveF);
        var made = folders.Create("Warm up");
        folders.Add(made, [SongAt("F", "Music", "a.mp3"), SongAt("C", "Music", "d.mp3")]);

        var reopened = Assert.Single(Open(DriveF).All);

        Assert.Equal("Warm up", reopened.Name);
        Assert.True(File.Exists(Path.Combine(AppFolder, "Warm up.m3u8")));
        Assert.Equal(new[] { _folder["F", "Music", "a.mp3"], _folder["C", "Music", "d.mp3"] }, reopened.Paths);
    }

    [Fact]
    public void Adding_a_song_twice_adds_it_once()
    {
        var folders = Open();
        var made = folders.Create("Set");
        var a = SongAt("F", "Music", "a.mp3");

        Assert.Equal(1, folders.Add(made, [a]).Added);
        Assert.Equal(0, folders.Add(made, [a]).Added);
        Assert.Single(made.Paths);
    }

    [Fact]
    public void A_song_added_after_another_goes_just_after_it_once_and_is_saved()
    {
        var folders = Open();
        var made = folders.Create("Set");
        folders.Add(made, [SongAt("F", "Music", "a.mp3"), SongAt("F", "Music", "b.mp3")]);
        var edit = _folder["F", "Music", "a (DJ Edit).flac"];

        Assert.Equal((true, (string?)null), folders.AddAfter(made, edit, _folder["F", "Music", "a.mp3"]));
        Assert.Equal((false, (string?)null), folders.AddAfter(made, edit, _folder["F", "Music", "a.mp3"]));

        string[] expected = [_folder["F", "Music", "a.mp3"], edit, _folder["F", "Music", "b.mp3"]];
        Assert.Equal(expected, made.Paths);
        Assert.Equal(expected, Assert.Single(Open().All).Paths);
    }

    [Fact]
    public void A_song_added_after_one_not_there_goes_at_the_end_and_none_go_in_a_deleted_folder()
    {
        var folders = Open();
        var made = folders.Create("Set");
        folders.Add(made, [SongAt("F", "Music", "a.mp3")]);

        folders.AddAfter(made, _folder["F", "Music", "c.mp3"], _folder["F", "Music", "b.mp3"]);
        Assert.Equal(new[] { _folder["F", "Music", "a.mp3"], _folder["F", "Music", "c.mp3"] }, made.Paths);

        folders.Delete(made);
        Assert.False(folders.AddAfter(made, _folder["F", "Music", "b.mp3"], _folder["F", "Music", "a.mp3"]).Added);
    }

    [Fact]
    public void Names_must_be_new_and_usable()
    {
        var folders = Open();
        folders.Create("New folder");

        Assert.NotNull(folders.CheckName("new FOLDER"));
        Assert.NotNull(folders.CheckName(""));
        Assert.NotNull(folders.CheckName("a/b"));
        Assert.Null(folders.CheckName("Peak time"));
        Assert.Equal("New folder 2", folders.UnusedName());
        Assert.Throws<InvalidOperationException>(() => folders.Create("New folder"));
    }

    [Fact]
    public void Renaming_renames_its_file()
    {
        var folders = Open();
        var made = folders.Create("Old");

        folders.Rename(made, "New");

        Assert.Equal("New", made.Name);
        Assert.False(File.Exists(Path.Combine(AppFolder, "Old.m3u8")));
        Assert.True(File.Exists(Path.Combine(AppFolder, "New.m3u8")));
    }

    [Fact]
    public void Kept_on_a_drive_its_songs_there_are_written_relative_and_found_under_another_letter()
    {
        var folders = Open(DriveF);
        var made = folders.Create("Gig");
        folders.Add(made, [SongAt("F", "Music", "a.mp3"), SongAt("C", "Music", "d.mp3")]);

        folders.MoveToDrive(made, DriveF);

        var file = Path.Combine(DriveF, "Cuepoint", "VirtualFolders", "Gig.m3u8");
        Assert.Equal(file, made.FilePath);
        Assert.False(File.Exists(Path.Combine(AppFolder, "Gig.m3u8")));
        var lines = File.ReadAllLines(file);
        // With Windows' separators on any computer, so the drive's playlists work on both.
        Assert.Contains(@"..\..\Music\a.mp3", lines);
        Assert.Contains(_folder["C", "Music", "d.mp3"], lines);

        // The drive comes back as G.
        var driveG = _folder["G"] + Path.DirectorySeparatorChar;
        Directory.Move(DriveF, driveG);
        var moved = Assert.Single(Open(driveG).All);

        Assert.Equal(driveG, moved.Drive);
        Assert.Equal(new[] { _folder["G", "Music", "a.mp3"], _folder["C", "Music", "d.mp3"] }, moved.Paths);
    }

    [Fact]
    public void A_drive_taken_out_takes_its_folders_with_it_and_brings_them_back()
    {
        var plugged = true;
        var folders = new VirtualFolders(
            _library,
            AppFolder,
            () => plugged ? [new StorageDrive(System, "C:", true), new StorageDrive(DriveF, "F:", true)] : [new StorageDrive(System, "C:", true)],
            System
        );
        folders.MoveToDrive(folders.Create("Gig"), DriveF);

        plugged = false;
        Assert.True(folders.Rescan());
        Assert.Empty(folders.All);

        plugged = true;
        Assert.True(folders.Rescan());
        Assert.Equal("Gig", Assert.Single(folders.All).Name);
        Assert.False(folders.Rescan());
    }

    [Fact]
    public void Songs_move_and_come_out_in_their_new_order()
    {
        var folders = Open();
        var made = folders.Create("Order");
        Song a = SongAt("F", "Music", "a.mp3"), b = SongAt("F", "Music", "b.mp3"), c = SongAt("F", "Music", "c.mp3");
        folders.Add(made, [a, b, c]);

        folders.Move(made, [c], 0);
        Assert.Equal(new[] { c, a, b }, folders.SongsIn(made));

        folders.Move(made, [c, a], 3);
        Assert.Equal(new[] { b, c, a }, folders.SongsIn(made));

        folders.Remove(made, [c]);
        Assert.Equal(new[] { b, a }, folders.SongsIn(made));
        Assert.Equal(2, Assert.Single(Open().All).Paths.Count);
    }

    [Fact]
    public void A_song_whose_file_has_gone_is_left_out_of_the_list_but_kept_in_the_folder()
    {
        var folders = Open();
        var made = folders.Create("Gone");
        folders.Add(made, [SongAt("F", "Music", "a.mp3"), SongAt("F", "Music", "b.mp3")]);

        File.Delete(_folder["F", "Music", "a.mp3"]);

        Assert.Equal(new[] { _folder["F", "Music", "b.mp3"] }, folders.SongsIn(made).Select(song => song.Path));
        Assert.Equal(2, made.Paths.Count);
    }

    [Fact]
    public void Deleting_removes_its_file_but_not_its_songs()
    {
        var folders = Open();
        var made = folders.Create("Temp");
        folders.Add(made, [SongAt("F", "Music", "a.mp3")]);

        folders.Delete(made);

        Assert.Empty(folders.All);
        Assert.False(File.Exists(made.FilePath));
        Assert.True(File.Exists(_folder["F", "Music", "a.mp3"]));
    }

    [Fact]
    public void A_change_is_undone_by_putting_its_songs_back_in_their_order()
    {
        var folders = Open(DriveF);
        var made = folders.Create("Warm up");
        folders.Add(made, [SongAt("F", "Music", "a.mp3"), SongAt("F", "Music", "b.mp3"), SongAt("F", "Music", "c.mp3")]);
        var before = made.Paths.ToList();

        folders.Remove(made, [SongAt("F", "Music", "b.mp3")]);
        Assert.Null(folders.Restore(made, before));

        Assert.Equal(before, Assert.Single(Open(DriveF).All).Paths);
    }

    [Fact]
    public void A_deleted_folder_comes_back_on_its_drive_with_its_songs()
    {
        var folders = Open(DriveF);
        var made = folders.Create("Warm up");
        folders.MoveToDrive(made, DriveF);
        folders.Add(made, [SongAt("F", "Music", "c.mp3"), SongAt("F", "Music", "a.mp3")]);
        var (paths, drive) = (made.Paths.ToList(), made.Drive);
        folders.Delete(made);

        var back = folders.Recreate("Warm up", drive, paths);

        Assert.Equal(("Warm up", drive), (back.Name, back.Drive));
        Assert.Equal(paths, back.Paths);
        // Nothing happens to one deleted since.
        folders.Delete(back);
        Assert.Null(folders.Restore(back, []));
        Assert.Empty(folders.All);
    }

    [Fact]
    public void Duplicating_copies_its_songs_under_a_numbered_name_on_the_same_drive()
    {
        var folders = Open(DriveF);
        var made = folders.Create("Gig");
        folders.Add(made, [SongAt("F", "Music", "b.mp3"), SongAt("F", "Music", "a.mp3")]);
        folders.MoveToDrive(made, DriveF);

        var copy = folders.Duplicate(made);
        var again = folders.Duplicate(made);
        var ofCopy = folders.Duplicate(copy);

        Assert.Equal("Gig (2)", copy.Name);
        Assert.Equal("Gig (3)", again.Name);
        Assert.Equal("Gig (4)", ofCopy.Name);
        Assert.Equal(DriveF, copy.Drive);
        Assert.Equal(made.Paths, copy.Paths);
        Assert.True(File.Exists(Path.Combine(DriveF, "Cuepoint", "VirtualFolders", "Gig (2).m3u8")));

        // Changing the copy leaves the original alone.
        folders.Remove(copy, [SongAt("F", "Music", "a.mp3")]);
        Assert.Equal(2, made.Paths.Count);
        Assert.Equal(4, Open(DriveF).All.Count);
    }

    [Fact]
    public void A_playlist_from_elsewhere_becomes_a_virtual_folder_of_its_songs_in_order_each_once()
    {
        var folders = Open();
        var a = _folder["F", "Music", "a.mp3"];
        var c = _folder["F", "Music", "c.mp3"];

        var first = folders.CreateFrom("Crate: Disco", [c, a, c]);
        var second = folders.CreateFrom("Crate: Disco", [a]);

        Assert.Equal("Crate- Disco", first.Name);
        Assert.Equal(new[] { c, a }, first.Paths);
        Assert.Equal("Crate- Disco (2)", second.Name);
        Assert.Null(first.Drive);
        Assert.Equal(new[] { c, a }, Open().All.Single(folder => folder.Name == "Crate- Disco").Paths);
    }
}
