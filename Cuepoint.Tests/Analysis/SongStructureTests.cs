using Cuepoint.Audio.Analysis;

namespace Cuepoint.Tests.Analysis;

public sealed class SongStructureTests
{
    static SongStructure Three() =>
        new([new SongSection(0, SectionKind.Intro), new SongSection(10, SectionKind.Verse), new SongSection(20, SectionKind.Chorus)], 30);

    static SectionKind[] Kinds(SongStructure structure) => structure.Sections.Select(section => section.Kind).ToArray();

    [Fact]
    public void Sections_run_end_to_end_from_the_start()
    {
        var structure = new SongStructure([new SongSection(20, SectionKind.Chorus), new SongSection(3, SectionKind.Intro)], 30);

        Assert.Equal(0, structure.StartOf(0));
        Assert.Equal(20, structure.EndOf(0));
        Assert.Equal(30, structure.EndOf(1));
        Assert.Equal(1, structure.IndexAt(25));
        Assert.Equal(0, structure.IndexAt(-1));
    }

    [Fact]
    public void A_border_moves_between_its_neighbours()
    {
        var moved = Three().MoveBorder(1, 14);

        Assert.Equal(14, moved.StartOf(1));
        Assert.Equal([SectionKind.Intro, SectionKind.Verse, SectionKind.Chorus], Kinds(moved));
    }

    [Fact]
    public void A_section_dragged_to_nothing_from_its_end_is_taken_out()
    {
        // The border between the intro and verse dragged right past the chorus's: the verse is gone.
        var moved = Three().MoveBorder(1, 25);

        Assert.Equal([SectionKind.Intro, SectionKind.Chorus], Kinds(moved));
        Assert.Equal(20, moved.StartOf(1));
    }

    [Fact]
    public void A_section_dragged_to_nothing_from_its_start_is_taken_out()
    {
        // The border between the verse and chorus dragged left onto the intro's: the verse is gone, and the chorus
        // starts where it did.
        var moved = Three().MoveBorder(2, 10);

        Assert.Equal([SectionKind.Intro, SectionKind.Chorus], Kinds(moved));
        Assert.Equal(10, moved.StartOf(1));
    }

    [Fact]
    public void The_first_section_can_be_dragged_away_too()
    {
        var moved = Three().MoveBorder(1, -5);

        Assert.Equal([SectionKind.Verse, SectionKind.Chorus], Kinds(moved));
        Assert.Equal(0, moved.StartOf(0));
    }

    [Fact]
    public void The_start_of_the_song_is_not_a_border()
    {
        var structure = Three();

        Assert.Same(structure, structure.MoveBorder(0, 5));
    }

    [Fact]
    public void A_section_splits_in_two_of_its_kind()
    {
        var split = Three().SplitAt(15);

        Assert.Equal([SectionKind.Intro, SectionKind.Verse, SectionKind.Verse, SectionKind.Chorus], Kinds(split));
        Assert.Equal(15, split.StartOf(2));
        Assert.Equal(3, Three().SplitAt(10).Count);
    }

    [Fact]
    public void A_section_changes_kind()
    {
        Assert.Equal([SectionKind.Intro, SectionKind.Bridge, SectionKind.Chorus], Kinds(Three().WithKind(1, SectionKind.Bridge)));
    }

    // 120 BPM, so a bar's two seconds and a block of four bars eight.
    const double BAR = 2;

    /// <summary>
    /// A song made of stretches, each so many bars of bass, mids and treble at those levels, or rising to them from
    /// <c>From</c> over the stretch.
    /// </summary>
    static (SongStructure Structure, double Duration) Detect(double? introEnd, double? outroStart, params (int Bars, float Bass, float Mids, float Treble, float From)[] stretches)
    {
        var duration = stretches.Sum(stretch => stretch.Bars) * BAR;
        (float, float, float, float) Levels(double start, double end)
        {
            var at = (start + end) / 2;
            var from = 0.0;
            foreach (var (bars, bass, mids, treble, rise) in stretches)
            {
                var to = from + bars * BAR;
                if (at < to)
                {
                    var scale = rise > 0 ? (float)(rise + (1 - rise) * (at - from) / (to - from)) : 1;
                    return (1, bass * scale, mids * scale, treble * scale);
                }
                from = to;
            }
            return default;
        }
        return (StructureDetector.Detect(BeatGrid.Constant(120, 0, duration), duration, Levels, introEnd, outroStart), duration);
    }

    [Fact]
    public void Dance_music_has_drops_after_its_breakdown_and_build()
    {
        var (structure, _) = Detect(
            16 * BAR,
            112 * BAR,
            (16, 0.1f, 0.3f, 0.4f, 0),
            (32, 1f, 0.8f, 0.6f, 0),
            (16, 0.05f, 0.5f, 0.3f, 0),
            (8, 0.7f, 0.6f, 0.5f, 0.3f),
            (40, 1f, 0.8f, 0.6f, 0),
            (16, 0.1f, 0.3f, 0.4f, 0)
        );

        Assert.Equal([SectionKind.Intro, SectionKind.Drop, SectionKind.Breakdown, SectionKind.Build, SectionKind.Drop, SectionKind.Outro], Kinds(structure));
        Assert.Equal([0, 16 * BAR, 48 * BAR, 64 * BAR, 72 * BAR, 112 * BAR], structure.Sections.Select(section => section.Start));
    }

    [Fact]
    public void Dance_music_grooves_between_its_drops_and_breaks()
    {
        var (structure, _) = Detect(
            16 * BAR,
            128 * BAR,
            (16, 0.1f, 0.3f, 0.4f, 0),
            (16, 1f, 0.4f, 0.3f, 0),
            (32, 1f, 1f, 0.8f, 0),
            (16, 0.45f, 0.5f, 0.5f, 0),
            (16, 0.05f, 0.5f, 0.3f, 0),
            (32, 1f, 1f, 0.8f, 0),
            (16, 0.1f, 0.3f, 0.4f, 0)
        );

        Assert.Equal(
            [SectionKind.Intro, SectionKind.Groove, SectionKind.Drop, SectionKind.Break, SectionKind.Breakdown, SectionKind.Drop, SectionKind.Outro],
            Kinds(structure)
        );
    }

    [Fact]
    public void A_song_has_a_pre_chorus_between_verse_and_chorus()
    {
        var (structure, _) = Detect(
            null,
            null,
            (16, 0.8f, 0.5f, 0.3f, 0),
            (8, 0.8f, 0.8f, 0.7f, 0),
            (16, 1f, 1.2f, 0.9f, 0),
            (16, 0.8f, 0.5f, 0.3f, 0),
            (8, 0.8f, 0.8f, 0.7f, 0),
            (16, 1f, 1.2f, 0.9f, 0)
        );

        Assert.Equal(
            [SectionKind.Verse, SectionKind.PreChorus, SectionKind.Chorus, SectionKind.Verse, SectionKind.PreChorus, SectionKind.Chorus],
            Kinds(structure)
        );
    }

    [Fact]
    public void Kinds_are_shown_as_djs_name_them()
    {
        Assert.Equal("Pre-Chorus", SongStructure.Name(SectionKind.PreChorus));
        Assert.Equal("Post-Chorus", SongStructure.Name(SectionKind.PostChorus));
        Assert.Equal("Buildup", SongStructure.Name(SectionKind.Build));
        Assert.Equal("Breakdown", SongStructure.Name(SectionKind.Breakdown));
    }

    [Fact]
    public void Every_kind_has_a_colour_of_its_own()
    {
        var colours = Enum.GetValues<SectionKind>().Select(Cuepoint.UI.AppTheme.SectionColor).ToList();

        Assert.Equal(colours.Count, colours.Distinct().Count());
    }

    [Fact]
    public void Sections_saved_by_name_load_whatever_the_order()
    {
        var json = """[{"Start":0,"Kind":"Intro"},{"Start":10,"Kind":"Build"},{"Start":20,"Kind":"Outro"}]""";

        var sections = System.Text.Json.JsonSerializer.Deserialize<SongSection[]>(json)!;

        Assert.Equal([SectionKind.Intro, SectionKind.Build, SectionKind.Outro], sections.Select(section => section.Kind));
    }

    [Fact]
    public void A_song_has_verses_choruses_and_a_bridge()
    {
        var (structure, _) = Detect(
            null,
            null,
            (16, 0.8f, 0.5f, 0.3f, 0),
            (16, 1f, 1f, 0.6f, 0),
            (16, 0.8f, 0.5f, 0.3f, 0),
            (16, 1f, 1f, 0.6f, 0),
            (8, 0.7f, 0.3f, 0.9f, 0),
            (16, 1f, 1f, 0.6f, 0)
        );

        Assert.Equal(
            [SectionKind.Verse, SectionKind.Chorus, SectionKind.Verse, SectionKind.Chorus, SectionKind.Bridge, SectionKind.Chorus],
            Kinds(structure)
        );
    }

    /// <summary>
    /// As <see cref="Detect"/>, with its vocals from its stems: each stretch's vocal level too.
    /// </summary>
    static SongStructure DetectWithVocals(double? introEnd, double? outroStart, params (int Bars, float Bass, float Mids, float Treble, float Vocals)[] stretches)
    {
        var duration = stretches.Sum(stretch => stretch.Bars) * BAR;
        (int Bars, float Bass, float Mids, float Treble, float Vocals) At(double start, double end)
        {
            var at = (start + end) / 2;
            var from = 0.0;
            foreach (var stretch in stretches)
            {
                from += stretch.Bars * BAR;
                if (at < from)
                    return stretch;
            }
            return default;
        }
        return StructureDetector.Detect(
            BeatGrid.Constant(120, 0, duration),
            duration,
            (start, end) => At(start, end) is var s ? (1, s.Bass, s.Mids, s.Treble) : default,
            introEnd,
            outroStart,
            (start, end) => At(start, end).Vocals
        );
    }

    [Fact]
    public void A_song_with_stems_has_an_instrumental_where_no_one_sings()
    {
        // The solo sounds like a verse but for its singing, so it's only told apart by the vocals.
        var structure = DetectWithVocals(
            null,
            null,
            (16, 0.8f, 0.5f, 0.3f, 0.3f),
            (16, 1f, 1f, 0.6f, 0.4f),
            (16, 0.8f, 0.5f, 0.3f, 0.3f),
            (16, 0.8f, 0.5f, 0.3f, 0.002f),
            (16, 1f, 1f, 0.6f, 0.4f)
        );

        Assert.Equal([SectionKind.Verse, SectionKind.Chorus, SectionKind.Verse, SectionKind.Instrumental, SectionKind.Chorus], Kinds(structure));
    }

    [Fact]
    public void A_loud_stretch_with_no_singing_is_an_instrumental_not_a_chorus()
    {
        var structure = DetectWithVocals(
            null,
            null,
            (16, 0.8f, 0.5f, 0.3f, 0.3f),
            (16, 1f, 1f, 0.6f, 0.4f),
            (16, 0.8f, 0.5f, 0.3f, 0.3f),
            (16, 1f, 1f, 0.6f, 0.4f),
            (16, 1f, 1f, 0.6f, 0.002f),
            (16, 1f, 1f, 0.6f, 0.4f)
        );

        Assert.Equal(
            [SectionKind.Verse, SectionKind.Chorus, SectionKind.Verse, SectionKind.Chorus, SectionKind.Instrumental, SectionKind.Chorus],
            Kinds(structure)
        );
    }

    [Fact]
    public void A_song_with_no_singing_in_its_stems_is_worked_out_as_without_them()
    {
        var structure = DetectWithVocals(
            null,
            null,
            (16, 0.8f, 0.5f, 0.3f, 0.001f),
            (16, 1f, 1f, 0.6f, 0.002f),
            (16, 0.8f, 0.5f, 0.3f, 0.001f),
            (16, 1f, 1f, 0.6f, 0.002f),
            (8, 0.7f, 0.3f, 0.9f, 0.001f),
            (16, 1f, 1f, 0.6f, 0.002f)
        );

        Assert.Equal(
            [SectionKind.Verse, SectionKind.Chorus, SectionKind.Verse, SectionKind.Chorus, SectionKind.Bridge, SectionKind.Chorus],
            Kinds(structure)
        );
    }

    [Fact]
    public void Dance_music_with_stems_has_no_instrumentals()
    {
        var structure = DetectWithVocals(
            16 * BAR,
            112 * BAR,
            (16, 0.1f, 0.3f, 0.4f, 0),
            (32, 1f, 0.8f, 0.6f, 0.3f),
            (16, 0.05f, 0.5f, 0.3f, 0),
            (8, 0.7f, 0.6f, 0.5f, 0),
            (40, 1f, 0.8f, 0.6f, 0),
            (16, 0.1f, 0.3f, 0.4f, 0)
        );

        Assert.DoesNotContain(SectionKind.Instrumental, Kinds(structure));
        Assert.Contains(SectionKind.Breakdown, Kinds(structure));
        Assert.Contains(SectionKind.Drop, Kinds(structure));
    }

    [Fact]
    public void Vocal_levels_are_the_stems_vocals_root_mean_square()
    {
        // A second of silence, then a second at half, in stereo at 1000 frames a second.
        var vocals = Enumerable.Range(0, 4000).Select(i => i < 2000 ? 0f : 0.5f).ToArray();
        var levels = new Cuepoint.Audio.Stems.VocalLevels(new Cuepoint.Audio.Stems.SongStems(vocals, new float[4000], new float[4000], 2, 1000));

        Assert.Equal(0, levels.Between(0, 1), 3);
        Assert.Equal(0.5, levels.Between(1, 2), 3);
        Assert.Equal(Math.Sqrt(0.125), levels.Between(0.5, 1.5), 3);
        Assert.Equal(0, levels.Between(5, 6));
    }

    [Fact]
    public void A_short_song_is_one_section()
    {
        var (structure, duration) = Detect(null, null, (2, 1f, 1f, 1f, 0));

        Assert.Single(structure.Sections);
        Assert.Equal(duration, structure.EndOf(0));
    }
}
