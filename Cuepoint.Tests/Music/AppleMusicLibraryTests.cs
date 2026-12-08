using System.Text;
using Cuepoint.Music;

namespace Cuepoint.Tests.Music;

/// <summary>
/// Apple Music's own library on a Mac: its covers, found by the song's path, and its playlists.
/// </summary>
[System.Runtime.Versioning.SupportedOSPlatform("macos")]
public sealed class AppleMusicLibraryTests
{
    [MacFact]
    public void A_path_is_found_however_its_name_is_composed_or_cased()
    {
        var composed = "/Users/someone/Music/Beyoncé/Song.m4a";
        var decomposed = "/Users/someone/Music/beyoncé/song.M4A";

        Assert.Equal(AppleMusicLibrary.Key(composed), AppleMusicLibrary.Key(decomposed.Normalize(NormalizationForm.FormD)));
        Assert.NotEqual(AppleMusicLibrary.Key(composed), AppleMusicLibrary.Key("/Users/someone/Music/Beyonce/Song.m4a"));
    }

    [MacFact]
    public void A_song_not_in_the_library_has_no_cover_from_it()
    {
        using var folder = new TempFolder();

        Assert.Null(AppleMusicLibrary.FindCover(folder["not in the library.m4a"]));
    }

    [MacAskingFact]
    public void Its_playlists_leave_out_Apple_Music_s_own()
    {
        AppleMusicLibrary.InUse = true;
        // Whatever's in this Mac's library, none of Music's own lists comes through as a playlist made in it.
        Assert.DoesNotContain(AppleMusicLibrary.Playlists(), playlist => playlist.Name is "Library" or "Music" or "Purchased" or "Music Videos");
    }
}
