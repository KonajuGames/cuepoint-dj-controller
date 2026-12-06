using System.Text;
using Cuepoint.Audio;

namespace Cuepoint.Tests.Audio;

/// <summary>
/// Covers from Apple Music's own library on a Mac, found by the song's path.
/// </summary>
[System.Runtime.Versioning.SupportedOSPlatform("macos")]
public sealed class AppleMusicCoversTests
{
    [MacFact]
    public void A_path_is_found_however_its_name_is_composed_or_cased()
    {
        var composed = "/Users/someone/Music/Beyoncé/Song.m4a";
        var decomposed = "/Users/someone/Music/beyoncé/song.M4A";

        Assert.Equal(AppleMusicCovers.Key(composed), AppleMusicCovers.Key(decomposed.Normalize(NormalizationForm.FormD)));
        Assert.NotEqual(AppleMusicCovers.Key(composed), AppleMusicCovers.Key("/Users/someone/Music/Beyonce/Song.m4a"));
    }

    [MacFact]
    public void A_song_not_in_the_library_has_no_cover_from_it()
    {
        using var folder = new TempFolder();

        Assert.Null(AppleMusicCovers.Find(folder["not in the library.m4a"]));
    }
}
