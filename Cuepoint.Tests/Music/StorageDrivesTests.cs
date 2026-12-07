using Cuepoint.Music;

namespace Cuepoint.Tests.Music;

public class StorageDrivesTests
{
    [Fact]
    public void A_Mac_s_drives_are_the_startup_disk_by_its_name_then_the_other_volumes_by_name()
    {
        var drives = StorageDrives.MacDrives([("USB Stick", null), ("Macintosh HD", "/"), (".timemachine", null), ("Archive", null)]);

        Assert.Equal([("/", "Macintosh HD"), ("/Volumes/Archive/", "Archive"), ("/Volumes/USB Stick/", "USB Stick")], drives);
    }

    [Fact]
    public void A_startup_disk_named_with_only_spaces_is_called_Macintosh_HD()
    {
        Assert.Equal([("/", "Macintosh HD"), ("/Volumes/USB Stick/", "USB Stick")], StorageDrives.MacDrives([("   ", "/"), ("USB Stick", null)]));
    }

    [Fact]
    public void A_Mac_without_a_link_to_its_startup_disk_still_lists_it()
    {
        Assert.Equal([("/", "Macintosh HD")], StorageDrives.MacDrives([]));
    }

    [Fact]
    public void A_drive_s_files_keep_paths_with_Windows_separators_so_either_computer_reads_them()
    {
        Assert.Equal(@"Music\Set\a.mp3", StorageDrives.ToKept("Music/Set/a.mp3", windows: false));
        Assert.Equal("Music/Set/a.mp3", StorageDrives.FromKept(@"Music\Set\a.mp3", windows: false));
        Assert.Equal(@"Music\Set\a.mp3", StorageDrives.FromKept(@"Music\Set\a.mp3", windows: true));
        Assert.Equal(@"Music\Set\a.mp3", StorageDrives.ToKept(@"Music\Set\a.mp3", windows: true));
    }

    [Fact]
    public void Names_leave_out_what_Windows_won_t_have_wherever_they_re_made()
    {
        foreach (var c in "<>:\"/\\|?*\0\t")
            Assert.Contains(c, StorageDrives.InvalidNameChars);
        Assert.DoesNotContain('-', StorageDrives.InvalidNameChars);
        Assert.Equal("Friday- late-night", DriveExport.SafeName("Friday: late/night"));
    }

    [Theory]
    [InlineData("file://localhost/Users/dj/Music/A%20Song%20%26%20B.mp3", "/Users/dj/Music/A Song & B.mp3")]
    [InlineData("file:///Volumes/USB/Set/x.mp3", "/Volumes/USB/Set/x.mp3")]
    [InlineData("file://localhost/C:/Music/x.mp3", null)]
    public void A_Mac_s_Rekordbox_locations_are_paths_from_the_root(string location, string? path)
    {
        Assert.Equal(path, Cuepoint.Music.Imports.RekordboxXml.ToPath(location, windows: false));
    }

    [Theory]
    [InlineData("/Users/dj/Music/song.mp3", "/")]
    [InlineData("/Volumes/USB Stick/Music/song.mp3", "/Volumes/USB Stick/")]
    [InlineData("/Volumes/USB Stick", "/Volumes/USB Stick/")]
    [InlineData("/volumes/usb stick/song.mp3", "/Volumes/usb stick/")]
    [InlineData("/Volumes/Macintosh HD/Users/dj/song.mp3", "/")]
    [InlineData("/Volumes/", "/")]
    public void A_Mac_file_s_drive_is_the_volume_it_s_on(string path, string root)
    {
        Assert.Equal(root, StorageDrives.MacRootOf(path, "Macintosh HD"));
    }

    static readonly string LinuxMounts =
        """
        /dev/nvme0n1p2 / ext4 rw,relatime 0 0
        proc /proc proc rw,nosuid 0 0
        /dev/nvme0n1p1 /boot/efi vfat rw 0 0
        /dev/nvme0n1p3 /home ext4 rw 0 0
        tmpfs /run/user/1000 tmpfs rw 0 0
        /dev/sdb1 /media/dj/DJ\040STICK vfat rw,nosuid 0 0
        /dev/sdc1 /run/media/dj/Archive exfat rw 0 0
        //nas/music /media/dj/nas cifs rw 0 0
        /dev/sdd1 /mnt/music ext4 rw 0 0
        none /mnt/wsl tmpfs rw 0 0
        drvfs /mnt/wslg/distro 9p rw 0 0
        F:\134 /mnt/f 9p rw 0 0
        """;

    [Fact]
    public void Linux_s_drives_are_the_computer_then_what_s_in_media_and_mnt_by_where_they_are()
    {
        var drives = StorageDrives.LinuxDrives(Cue.Framework.Window.LinuxShell.ParseMounts(LinuxMounts));

        Assert.Equal(
            [
                new("/", "Computer", false),
                new("/media/dj/DJ STICK/", "DJ STICK", true),
                new("/media/dj/nas/", "nas", false),
                new("/mnt/f/", "F:", false),
                new("/mnt/music/", "music", false),
                new("/run/media/dj/Archive/", "Archive", true),
            ],
            drives
        );
    }

    [Theory]
    [InlineData("/home/dj/Music/Song.mp3", "/")]
    [InlineData("/media/dj/DJ STICK/Music/Song.mp3", "/media/dj/DJ STICK/")]
    [InlineData("/media/dj/DJ STICK", "/media/dj/DJ STICK/")]
    [InlineData("/media/dj/DJ STICKER/Song.mp3", "/")]
    [InlineData("/run/media/dj/Archive/a/b.flac", "/run/media/dj/Archive/")]
    [InlineData("/mnt/wsl/Song.mp3", "/")]
    public void A_Linux_file_s_drive_is_the_one_it_s_mounted_in(string path, string root)
    {
        var drives = StorageDrives.LinuxDrives(Cue.Framework.Window.LinuxShell.ParseMounts(LinuxMounts));

        Assert.Equal(root, StorageDrives.LinuxRootOf(path, drives));
    }

    [LinuxFact]
    public void Linux_lists_the_computer_first_and_its_root_is_the_system_s()
    {
        Assert.Equal(("/", "Computer"), StorageDrives.ListedDrives()![0]);
        Assert.Equal("/", StorageDrives.RootOf("/tmp/song.mp3"));
        Assert.Equal(StorageDrives.SystemRoot, StorageDrives.RootOf(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)));
    }
}
