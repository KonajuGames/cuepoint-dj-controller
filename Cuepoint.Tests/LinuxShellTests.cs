using Cue.Framework.Window;
using Cuepoint.Music;
using Cuepoint.Streaming;

namespace Cuepoint.Tests;

/// <summary>
/// Linux's dialogs, Trash, mounts, keeping awake and keyring, through <see cref="LinuxShell"/> and the app's own uses
/// of it. What doesn't need Linux runs everywhere.
/// </summary>
public sealed class LinuxShellTests : IDisposable
{
    readonly TempFolder _folder = new();

    public void Dispose() => _folder.Dispose();

    [Theory]
    [InlineData("*.xml", "*.xml *.XML")]
    [InlineData("*.wav;*.cue", "*.wav *.WAV *.cue *.CUE")]
    [InlineData("*.*", "*")]
    public void A_filter_s_patterns_are_spaced_out_and_in_both_cases(string patterns, string expected) =>
        Assert.Equal(expected, LinuxShell.FilterPatterns(patterns));

    [Fact]
    public void Zenity_is_asked_for_a_file_of_the_type_or_any_starting_in_the_folder()
    {
        var arguments = LinuxShell.ZenityOpenArguments("Choose a collection", "Rekordbox XML", "*.xml", _folder.Path);

        Assert.Equal(
            ["--file-selection", "--title=Choose a collection", "--filename=" + _folder.Path + "/", "--file-filter=Rekordbox XML | *.xml *.XML", "--file-filter=All files | *"],
            arguments
        );
    }

    [Fact]
    public void Zenity_is_asked_where_to_save_with_each_type_and_the_name_in_the_folder()
    {
        var arguments = LinuxShell.ZenitySaveArguments("Export", [("M3U playlist", "*.m3u8"), ("Text", "*.txt")], "Friday.m3u8", _folder.Path);

        Assert.Equal(
            [
                "--file-selection", "--save", "--confirm-overwrite", "--title=Export", "--filename=" + Path.Combine(_folder.Path, "Friday.m3u8"),
                "--file-filter=M3U playlist | *.m3u8 *.M3U8", "--file-filter=Text | *.txt *.TXT",
            ],
            arguments
        );
    }

    [Fact]
    public void A_folder_that_isn_t_there_isn_t_started_in()
    {
        var arguments = LinuxShell.ZenityOpenArguments("Choose", "Any", "*.*", _folder["gone"]);

        Assert.DoesNotContain(arguments, argument => argument.StartsWith("--filename="));
    }

    [Fact]
    public void Mounts_are_read_as_proc_lists_them_with_spaces_unescaped()
    {
        var mounts = LinuxShell.ParseMounts(
            "/dev/sda2 / ext4 rw,relatime 0 0\n"
                + "/dev/sdb1 /media/me/DJ\\040Stick vfat rw,nosuid 0 0\n"
                + "/dev/sr0 /media/me/CD iso9660 ro,nosuid 0 0\n"
        );

        Assert.Equal(
            [new("/", "ext4", false), new("/media/me/DJ Stick", "vfat", false), new("/media/me/CD", "iso9660", true)],
            mounts
        );
    }

    [Theory]
    [InlineData("/home/me/Music/a.mp3", "/")]
    [InlineData("/media/me/DJ Stick/Music/a.mp3", "/media/me/DJ Stick")]
    [InlineData("/media/me/DJ Stick", "/media/me/DJ Stick")]
    [InlineData("/media/me/DJ Sticker/a.mp3", "/media")]
    public void A_path_is_on_the_mount_whose_point_starts_it_most(string path, string point)
    {
        var mounts = LinuxShell.ParseMounts("a / ext4 rw 0 0\nb /media/me/DJ\\040Stick vfat rw 0 0\nc /media ext4 rw 0 0\n");

        Assert.Equal(point, LinuxShell.MountOf(path, mounts)?.Point);
    }

    [Fact]
    public void A_trash_note_says_where_it_came_from_escaped_and_when()
    {
        var note = LinuxShell.TrashInfo("/home/me/Song #1 (Ünïcode).mp3", new DateTime(2026, 12, 8, 21, 5, 9));

        Assert.Equal("[Trash Info]\nPath=/home/me/Song%20%231%20%28%C3%9Cn%C3%AFcode%29.mp3\nDeletionDate=2026-12-08T21:05:09\n", note);
    }

    [Fact]
    public void A_file_goes_into_the_trash_with_a_note_and_a_second_of_its_name_takes_another()
    {
        var trash = _folder["Trash"];
        var first = _folder.File("Music", "Song.mp3");

        Assert.Null(LinuxShell.MoveToTrash(first, trash, "/music/Song.mp3", new DateTime(2026, 12, 8)));
        var second = _folder.File("Music", "Song.mp3");
        Assert.Null(LinuxShell.MoveToTrash(second, trash, "/music/Song.mp3", new DateTime(2026, 12, 8)));

        Assert.False(File.Exists(first));
        Assert.True(File.Exists(Path.Combine(trash, "files", "Song.mp3")));
        Assert.True(File.Exists(Path.Combine(trash, "files", "Song.2.mp3")));
        Assert.Contains("Path=/music/Song.mp3\n", File.ReadAllText(Path.Combine(trash, "info", "Song.2.mp3.trashinfo")));
    }

    [Fact]
    public void A_name_taken_in_the_trash_without_its_note_is_left_be()
    {
        var trash = _folder["Trash"];
        Directory.CreateDirectory(Path.Combine(trash, "files"));
        File.WriteAllText(Path.Combine(trash, "files", "Song.mp3"), "someone else's");

        Assert.Null(LinuxShell.MoveToTrash(_folder.File("Song.mp3"), trash, "/Song.mp3", DateTime.Now));

        Assert.Equal("someone else's", File.ReadAllText(Path.Combine(trash, "files", "Song.mp3")));
        Assert.False(File.Exists(Path.Combine(trash, "info", "Song.mp3.trashinfo")));
        Assert.True(File.Exists(Path.Combine(trash, "files", "Song.2.mp3")));
    }

    [Fact]
    public void A_file_that_won_t_move_leaves_no_note()
    {
        var trash = _folder["Trash"];

        Assert.NotNull(LinuxShell.MoveToTrash(_folder["not there.mp3"], trash, "/not there.mp3", DateTime.Now));

        Assert.Empty(Directory.GetFiles(Path.Combine(trash, "info")));
    }

    [LinuxFact]
    public void Linux_deletes_to_the_user_s_own_trash_on_the_home_drive()
    {
        var data = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
        Environment.SetEnvironmentVariable("XDG_DATA_HOME", _folder["data"]);
        try
        {
            var song = _folder.File("Song.mp3");

            Assert.Equal("Trash", FileDeletion.BinName);
            Assert.True(FileDeletion.WouldRecycle(song));
            Assert.Null(FileDeletion.Delete(song, recycle: true));

            Assert.False(File.Exists(song));
            Assert.True(File.Exists(_folder["data", "Trash", "files", "Song.mp3"]));
            Assert.Contains("Path=" + LinuxShell.EncodePath(song) + "\n", File.ReadAllText(_folder["data", "Trash", "info", "Song.mp3.trashinfo"]));
        }
        finally
        {
            Environment.SetEnvironmentVariable("XDG_DATA_HOME", data);
        }
    }

    [LinuxFact]
    public void The_root_drive_can_be_written() => Assert.False(WindowsShell.IsReadOnlyVolume("/"));

    [LinuxFact]
    public void Keeping_awake_and_letting_go_again_never_throws()
    {
        WindowsShell.KeepAwake(true);
        WindowsShell.KeepAwake(false);

        Assert.False(WindowsShell.IsKeepingAwake);
    }

    [LinuxFact]
    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    public void A_password_never_saved_isn_t_found_whether_or_not_a_keyring_is_running() =>
        // An account of its own, so a real keyring's Cuepoint password is never touched.
        Assert.Null(new LinuxKeyring("Never saved " + Guid.NewGuid()).Load());
}
