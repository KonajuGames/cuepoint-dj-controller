using Cuepoint.Audio;
using Cuepoint.Audio.Analysis;
using Cuepoint.Audio.Stems;
using Cuepoint.Music;

namespace Cuepoint.Tests.Audio;

/// <summary>
/// Asking to download the stem model before STEMS is turned on, or a DJ edit made, that needs it.
/// </summary>
[Collection(AudioEngineTests.NAME)]
public sealed class StemModelPromptTests : IDisposable
{
    readonly TempFolder _folder = new();
    readonly AudioEngine _engine = new();

    public void Dispose()
    {
        _engine.Dispose();
        _folder.Dispose();
    }

    // A download that can't get anywhere, never started unless a test says yes.
    StemSeparator Separator() =>
        new(new StemCache(_folder["stems"]), _folder["models/htdemucs.onnx"], new StemModelDownload(_folder["models/htdemucs.onnx"], new Uri("http://localhost:1/none"), "00", 1));

    [Fact]
    public void Stems_is_turned_on_only_once_the_download_is_agreed_to()
    {
        using var separator = Separator();
        Action? yes = null;
        separator.AskToDownload = then => yes = then;
        var pads = new StemPads(_engine.CreateDeck("A"), separator);

        pads.TurnOn();
        Assert.NotNull(yes);
        Assert.False(pads.Active);

        yes!();
        Assert.True(pads.Active);
    }

    [Fact]
    public void Nothing_is_asked_once_the_model_is_there()
    {
        using var separator = Separator();
        Directory.CreateDirectory(_folder["models"]);
        File.WriteAllText(separator.ModelPath, "model");
        var asked = false;
        separator.AskToDownload = _ => asked = true;
        var pads = new StemPads(_engine.CreateDeck("A"), separator);

        pads.TurnOn();
        Assert.False(asked);
        Assert.True(pads.Active);
        Assert.False(separator.MustDownload);
    }

    [Fact]
    public void A_dj_edit_needing_the_model_can_be_made_once_it_is_downloaded()
    {
        using var separator = Separator();
        var edits = new DjEdits(separator);
        var song = new Song(_folder.File("song.mp3"), 1, default, "Song", "Artist", "Album")
        {
            Analysis = new TrackAnalysis(BeatGrid.Constant(120, 0, 30), -14, 0.5f, new MusicalKey(9, true)),
        };

        Assert.Null(edits.WhyNot(song));
        Assert.True(edits.NeedsDownload(song));

        using var noDownload = new StemSeparator(new StemCache(_folder["stems"]), _folder["models/htdemucs.onnx"]);
        Assert.Equal("needs the stem model", new DjEdits(noDownload).WhyNot(song));
        Assert.False(new DjEdits(noDownload).NeedsDownload(song));
    }
}
