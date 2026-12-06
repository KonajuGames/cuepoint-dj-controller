namespace Cuepoint.Audio.Analysis;

/// <summary>
/// Works out a song's sections from how its bass, mids and treble change, four bars at a time along its beat grid:
/// <list type="bullet">
/// <item>The intro and outro are where the auto-mix finds them, the bars at either end with sparse bass.</item>
/// <item>Between them, the song's cut where its sound changes and stays changed, into stretches of eight bars or more
/// (four for a sudden change).</item>
/// <item>A stretch with its bass thinned out is a break, and with it gone altogether a breakdown; one rising into the
/// loudest is a build. A song with builds or breakdowns is dance music: its loudest are drops and the rest grooves. In
/// any other the loudest are choruses and the rest verses, but for a short one between a verse and a chorus, its
/// pre-chorus, and one late in the song that sounds unlike its verses, between two choruses: its bridge.</item>
/// </list>
/// It's a guess from the sound's levels, not its notes, and can be put right by hand.
/// </summary>
static class StructureDetector
{
    /// <summary>
    /// How many bars a block is: the smallest stretch a section is made of.
    /// </summary>
    public const int BLOCK_BARS = 4;

    /// <summary>
    /// How far a block's levels, as the sum of how many times louder or quieter each band and the whole are (in natural
    /// log), can stray from the stretch it follows before a new one starts.
    /// </summary>
    const double CHANGE = 0.7;

    /// <summary>
    /// A change this much bigger than <see cref="CHANGE"/> starts a new stretch after only one block.
    /// </summary>
    const double SUDDEN = 2;

    /// <summary>
    /// Bass under this much of the song's usual is sparse: a break. As the auto-mix judges an intro.
    /// </summary>
    const double SPARSE_BASS = 0.6;

    /// <summary>
    /// Bass under this much of the usual is gone altogether, as in dance music's breakdowns.
    /// </summary>
    const double NO_BASS = 0.3;

    /// <summary>
    /// Within this much of the loudest stretch, as a fraction of it, is as loud: a chorus or drop.
    /// </summary>
    const double LOUDEST = 0.85;

    /// <summary>
    /// How much a block's level rises from its first half to its second, as a fraction of its average, at least, for
    /// it to be rising, as a build does.
    /// </summary>
    const double RISE = 0.15;

    /// <summary>
    /// The longest a build is, in blocks.
    /// </summary>
    const int MAX_BUILD_BLOCKS = 4;

    /// <summary>
    /// The longest a pre-chorus is, in blocks.
    /// </summary>
    const int MAX_PRE_CHORUS_BLOCKS = 2;

    readonly record struct Levels(double Bass, double Mids, double Treble, double Loudness, bool Rising = false);

    sealed class Stretch
    {
        public int First;
        public int Count;
        public Levels Mean;
        public bool Rising;
        public SectionKind Kind = SectionKind.Verse;
    }

    /// <summary>
    /// The sections of a song <paramref name="duration"/> seconds long with <paramref name="grid"/>, from its sound's
    /// levels between two times in seconds (as <see cref="DetailWaveform.Between"/>). Its intro ends at
    /// <paramref name="introEnd"/> and its outro starts at <paramref name="outroStart"/>, null for none.
    /// </summary>
    public static SongStructure Detect(
        BeatGrid grid,
        double duration,
        Func<double, double, (float Peak, float Bass, float Mids, float Treble)> levels,
        double? introEnd,
        double? outroStart
    )
    {
        // Blocks of bars from the first downbeat, or the end of the intro, to the outro, or the end.
        var first = Math.Ceiling(grid.BeatNumberAt(0));
        while (!grid.IsBarStart(first))
            first++;
        var blockBeats = BLOCK_BARS * BeatGrid.BEATS_PER_BAR;
        var bodyStart = introEnd is { } intro ? Math.Round(grid.BeatNumberAt(intro)) : first;
        var bodyEnd = outroStart ?? duration;

        var starts = new List<double>();
        for (var beat = bodyStart; grid.TimeOfBeat(beat + blockBeats) <= bodyEnd + 0.01; beat += blockBeats)
            starts.Add(beat);

        var sections = new List<SongSection>();
        if (introEnd is not null)
            sections.Add(new SongSection(0, SectionKind.Intro));
        if (starts.Count > 0)
        {
            var blocks = starts.Select(beat => Measure(levels, grid.TimeOfBeat(beat), grid.TimeOfBeat(beat + blockBeats))).ToList();
            var usual = Usual(blocks);
            var normal = blocks.Select(block => Relative(block, usual)).ToList();
            var stretches = Segment(normal);
            Label(stretches);

            for (var i = 0; i < stretches.Count; i++)
            {
                // The first starts where the song does if there's no intro, taking in any bars before the first downbeat.
                var at = i == 0 && introEnd is null ? 0 : grid.TimeOfBeat(starts[stretches[i].First]);
                sections.Add(new SongSection(at, stretches[i].Kind));
            }
            // A quiet stretch at either end of a song with no intro or outro found is its intro or outro.
            if (introEnd is null && stretches.Count > 1 && IsQuiet(stretches[0].Kind) && stretches[0].Count <= 2)
                sections[0] = sections[0] with { Kind = SectionKind.Intro };
            if (outroStart is null && stretches.Count > 1 && IsQuiet(stretches[^1].Kind) && stretches[^1].Count <= 2)
                sections[^1] = sections[^1] with { Kind = SectionKind.Outro };
        }
        else if (introEnd is null)
        {
            sections.Add(new SongSection(0, SectionKind.Verse));
        }
        if (outroStart is { } outro)
            sections.Add(new SongSection(outro, SectionKind.Outro));

        return new SongStructure(Merged(sections), duration);
    }

    /// <summary>
    /// Whether a stretch of this kind at either end of a song is quiet enough to be its intro or outro.
    /// </summary>
    static bool IsQuiet(SectionKind kind) => kind is SectionKind.Verse or SectionKind.Groove or SectionKind.Break or SectionKind.Breakdown;

    /// <summary>
    /// A block's levels, and whether it's rising: louder in its second half than its first.
    /// </summary>
    static Levels Measure(Func<double, double, (float Peak, float Bass, float Mids, float Treble)> levels, double from, double to)
    {
        static double Loudness(float bass, float mids, float treble) => Math.Sqrt(bass * bass + mids * mids + treble * treble);
        var (_, bass, mids, treble) = levels(from, to);
        var loudness = Loudness(bass, mids, treble);
        var middle = (from + to) / 2;
        var (_, b1, m1, t1) = levels(from, middle);
        var (_, b2, m2, t2) = levels(middle, to);
        var rising = loudness > 1e-6 && (Loudness(b2, m2, t2) - Loudness(b1, m1, t1)) / loudness >= RISE;
        return new Levels(bass, mids, treble, loudness, rising);
    }

    /// <summary>
    /// Each band's middle level across the blocks.
    /// </summary>
    static Levels Usual(List<Levels> blocks)
    {
        static double Middle(IEnumerable<double> values)
        {
            var sorted = values.Order().ToList();
            return Math.Max(1e-6, sorted[sorted.Count / 2]);
        }
        return new Levels(Middle(blocks.Select(b => b.Bass)), Middle(blocks.Select(b => b.Mids)), Middle(blocks.Select(b => b.Treble)), Middle(blocks.Select(b => b.Loudness)));
    }

    static Levels Relative(Levels block, Levels usual) =>
        new(block.Bass / usual.Bass, block.Mids / usual.Mids, block.Treble / usual.Treble, block.Loudness / usual.Loudness, block.Rising);

    /// <summary>
    /// How different two blocks' levels are: how many times louder or quieter each band and the whole is, in natural
    /// log, added up. Near silence counts as a little sound, so it doesn't count as endlessly different.
    /// </summary>
    static double Distance(Levels a, Levels b)
    {
        static double Ratio(double x, double y) => Math.Abs(Math.Log((x + 0.05) / (y + 0.05)));
        return Ratio(a.Bass, b.Bass) + Ratio(a.Mids, b.Mids) + Ratio(a.Treble, b.Treble) + Ratio(a.Loudness, b.Loudness);
    }

    static Levels Mean(List<Levels> blocks, int first, int count)
    {
        double bass = 0, mids = 0, treble = 0, loudness = 0;
        for (var i = first; i < first + count; i++)
            (bass, mids, treble, loudness) = (bass + blocks[i].Bass, mids + blocks[i].Mids, treble + blocks[i].Treble, loudness + blocks[i].Loudness);
        return new Levels(bass / count, mids / count, treble / count, loudness / count);
    }

    /// <summary>
    /// The blocks in stretches that sound alike: a new one starts at a block unlike the stretch so far when the one
    /// after it is unlike it too (so a single odd block, a fill, doesn't), once the stretch is two blocks long, or one
    /// for a sudden change. Rising blocks, always changing, are a stretch of their own, however much they change.
    /// </summary>
    static List<Stretch> Segment(List<Levels> blocks)
    {
        var stretches = new List<Stretch>();
        var start = 0;
        for (var i = 1; i <= blocks.Count; i++)
        {
            if (i < blocks.Count)
            {
                var mean = Mean(blocks, start, i - start);
                var change = Distance(blocks[i], mean);
                var lasts = i + 1 >= blocks.Count || Distance(blocks[i + 1], mean) > CHANGE * 0.7;
                var cut = blocks[i].Rising != blocks[i - 1].Rising
                    || !blocks[i].Rising && lasts && (change > CHANGE * SUDDEN || change > CHANGE && i - start >= 2);
                if (!cut)
                    continue;
            }
            var count = i - start;
            stretches.Add(
                new Stretch
                {
                    First = start,
                    Count = count,
                    Mean = Mean(blocks, start, count),
                    Rising = blocks[start].Rising,
                }
            );
            start = i;
        }
        return stretches;
    }

    static void Label(List<Stretch> stretches)
    {
        var loudest = stretches.Max(stretch => stretch.Mean.Loudness);
        bool IsLoud(Stretch stretch) => stretch.Mean.Loudness >= loudest * LOUDEST && stretch.Mean.Bass >= SPARSE_BASS;

        for (var i = 0; i < stretches.Count; i++)
        {
            var stretch = stretches[i];
            var next = i + 1 < stretches.Count ? stretches[i + 1] : null;
            if (IsLoud(stretch))
                stretch.Kind = SectionKind.Chorus;
            else if (next is not null && IsLoud(next) && stretch.Count <= MAX_BUILD_BLOCKS && stretch.Rising)
                stretch.Kind = SectionKind.Build;
            else if (stretch.Mean.Bass < NO_BASS)
                stretch.Kind = SectionKind.Breakdown;
            else if (stretch.Mean.Bass < SPARSE_BASS)
                stretch.Kind = SectionKind.Break;
            else
                stretch.Kind = SectionKind.Verse;
        }

        // Dance music builds to drops, and drops its bass altogether in its breakdowns, grooving in between; songs have
        // verses and choruses.
        var dance = stretches.Any(stretch => stretch.Kind is SectionKind.Build or SectionKind.Breakdown);
        if (dance)
        {
            foreach (var stretch in stretches)
            {
                stretch.Kind = stretch.Kind switch
                {
                    SectionKind.Chorus => SectionKind.Drop,
                    SectionKind.Verse => SectionKind.Groove,
                    var kind => kind,
                };
            }
            return;
        }

        // A pre-chorus: a short stretch, unlike the verse it follows, leading into a chorus.
        for (var i = 1; i + 1 < stretches.Count; i++)
        {
            if (
                stretches[i].Kind == SectionKind.Verse
                && stretches[i].Count <= MAX_PRE_CHORUS_BLOCKS
                && stretches[i - 1].Kind == SectionKind.Verse
                && stretches[i + 1].Kind == SectionKind.Chorus
            )
                stretches[i].Kind = SectionKind.PreChorus;
        }

        // A bridge: the verse most unlike the others, after the second chorus and before another, if it's unlike them.
        var choruses = stretches.Select((stretch, i) => (stretch, i)).Where(pair => pair.stretch.Kind == SectionKind.Chorus).Select(pair => pair.i).ToList();
        if (choruses.Count < 3)
            return;
        var verses = stretches.Where(stretch => stretch.Kind == SectionKind.Verse).ToList();
        if (verses.Count < 2)
            return;
        Stretch? bridge = null;
        var most = CHANGE;
        foreach (var candidate in stretches.Where((stretch, i) => stretch.Kind == SectionKind.Verse && i > choruses[1] && i < choruses[^1]))
        {
            var others = verses.Where(verse => verse != candidate).ToList();
            var usual = new Levels(others.Average(v => v.Mean.Bass), others.Average(v => v.Mean.Mids), others.Average(v => v.Mean.Treble), others.Average(v => v.Mean.Loudness));
            var unlike = Distance(candidate.Mean, usual);
            if (unlike > most)
                (bridge, most) = (candidate, unlike);
        }
        if (bridge is not null)
            bridge.Kind = SectionKind.Bridge;
    }

    /// <summary>
    /// Sections next to each other of the same kind as one.
    /// </summary>
    static List<SongSection> Merged(List<SongSection> sections)
    {
        var merged = new List<SongSection>();
        foreach (var section in sections)
        {
            if (merged.Count == 0 || merged[^1].Kind != section.Kind)
                merged.Add(section);
        }
        return merged;
    }
}
