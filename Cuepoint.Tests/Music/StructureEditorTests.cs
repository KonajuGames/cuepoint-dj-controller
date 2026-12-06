using Brutal.Numerics;
using Cuepoint.Audio;
using Cuepoint.Audio.Analysis;
using Cuepoint.Music;

namespace Cuepoint.Tests.Music;

/// <summary>
/// A deck's song's sections changed by hand, kept with the song and taken back; with the other tests that make an
/// audio engine.
/// </summary>
[Collection(AudioEngineTests.NAME)]
public sealed class StructureEditorTests : IDisposable
{
    readonly TempFolder _folder = new();
    readonly AudioEngine _engine = new();
    readonly Deck _deck;
    readonly LibraryDatabase _database;
    readonly StructureEditor _editor;
    readonly string _path;

    public StructureEditorTests()
    {
        _path = _folder["song.wav"];
        Wav(_path, seconds: 40);
        _deck = _engine.CreateDeck("A");
        _deck.Load(_path);
        // 120 BPM: a beat every half second.
        _deck.Analysis = new TrackAnalysis(BeatGrid.Constant(120, 0, 40), -14, 0.5f, new MusicalKey(9, true));
        _database = LibraryDatabase.Load(_folder["library.json"], _folder.Path, _ => _folder.Path);
        _database.SetStructure(_path, [new SongSection(0, SectionKind.Intro), new SongSection(10, SectionKind.Verse), new SongSection(20, SectionKind.Chorus)]);
        _editor = new StructureEditor(_deck, _database);
    }

    public void Dispose()
    {
        _deck.Dispose();
        _engine.Dispose();
        _folder.Dispose();
    }

    static void Wav(string path, double seconds)
    {
        const int rate = 8000;
        var samples = (int)(rate * seconds);
        using var writer = new BinaryWriter(File.Create(path));
        writer.Write("RIFF"u8);
        writer.Write(36 + samples * 2);
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)1);
        writer.Write(rate);
        writer.Write(rate * 2);
        writer.Write((short)2);
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write(samples * 2);
        for (var i = 0; i < samples; i++)
            writer.Write((short)(i % 16 < 8 ? 12000 : -12000));
    }

    SectionKind[] Kinds() => _editor.Structure!.Sections.Select(section => section.Kind).ToArray();

    [Fact]
    public void Sections_are_worked_out_again_once_the_song_s_stems_are_on_the_deck()
    {
        _database.SetStructure(_path, null);
        var before = _editor.Structure;
        Assert.NotNull(before);
        Assert.Same(before, _editor.Structure);

        var audio = _deck.SongAudio!;
        var silent = new float[audio.Frames * audio.Channels];
        Assert.True(_deck.AttachStems(_path, new Cuepoint.Audio.Stems.SongStems(silent, silent.ToArray(), silent.ToArray(), audio.Channels, audio.SampleRate)));

        // Worked out again, with vocals to go by; none here, so as it was.
        var after = _editor.Structure;
        Assert.NotSame(before, after);
        Assert.True(after!.SameAs(before));
    }

    [Fact]
    public void Sections_are_locked_until_unlocked()
    {
        var asked = false;
        _editor.MenuRequested += (_, _, _) => asked = true;

        Assert.False(_editor.BeginDrag(1));
        _editor.RequestMenu(12, new float2(0, 0));
        Assert.False(asked);

        _editor.Unlocked = true;
        Assert.True(_editor.BeginDrag(1));
        _editor.RequestMenu(12, new float2(0, 0));
        Assert.True(asked);
    }

    [Fact]
    public void A_dragged_border_lands_on_a_beat_and_is_saved_when_let_go()
    {
        _editor.Unlocked = true;
        _editor.BeginDrag(1);
        _editor.DragTo(13.3);

        // Shown where it'd be, but not saved yet.
        Assert.Equal(13.5, _editor.Structure!.StartOf(1), 3);
        Assert.Equal(10, _database.GetStructure(_path)![1].Start);

        _editor.EndDrag();
        Assert.Equal(13.5, _database.GetStructure(_path)![1].Start, 3);
    }

    [Fact]
    public void A_section_dragged_to_nothing_is_gone()
    {
        _editor.Unlocked = true;
        _editor.BeginDrag(2);
        _editor.DragTo(5);
        _editor.EndDrag();

        Assert.Equal([SectionKind.Intro, SectionKind.Chorus], Kinds());
        Assert.Equal(10, _editor.Structure!.StartOf(1));
    }

    [Fact]
    public void A_section_changes_kind_and_splits_on_the_beat()
    {
        _editor.SetKind(15, SectionKind.Build);
        _editor.Split(25.2);

        Assert.Equal([SectionKind.Intro, SectionKind.Build, SectionKind.Chorus, SectionKind.Chorus], Kinds());
        Assert.Equal(25, _editor.Structure!.StartOf(3), 3);
    }

    [Fact]
    public void Changes_are_taken_back_and_reset_goes_back_to_as_analysed()
    {
        using var library = new MusicLibrary(_folder.Path);
        var history = new EditHistory(_database, library, [_deck]);
        _editor.Edited += history.RecordStructure;

        _editor.SetKind(15, SectionKind.Bridge);
        Assert.Equal(SectionKind.Bridge, Kinds()[1]);
        Assert.Contains("sections", history.Undo());
        Assert.Equal(SectionKind.Verse, Kinds()[1]);

        _editor.Reset();
        Assert.False(_editor.IsEdited);
        Assert.Null(_database.GetStructure(_path));
        Assert.NotNull(_editor.Structure);
        history.Undo();
        Assert.True(_editor.IsEdited);
    }

    [Fact]
    public void Sections_set_by_hand_are_kept_in_the_library_file()
    {
        _database.Save();

        var again = LibraryDatabase.Load(_folder["library.json"], _folder.Path, _ => _folder.Path);

        Assert.Equal([SectionKind.Intro, SectionKind.Verse, SectionKind.Chorus], again.GetStructure(_path)!.Select(section => section.Kind));
        Assert.Equal(20, again.GetStructure(_path)![2].Start);
        Assert.Contains("\"Chorus\"", File.ReadAllText(_folder["library.json"]));
    }
}
