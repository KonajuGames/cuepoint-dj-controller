namespace Cuepoint.Tests;

public class UserFoldersTests
{
    [Fact]
    public void The_system_s_music_folder_is_used_when_it_names_one()
    {
        Assert.Equal("/home/dj/Tunes", UserFolders.MusicOr("/home/dj/Tunes", "/home/dj"));
    }

    [Fact]
    public void Music_in_the_home_folder_is_used_when_the_system_names_none()
    {
        Assert.Equal(Path.Combine("/home/dj", "Music"), UserFolders.MusicOr("", "/home/dj"));
    }
}
