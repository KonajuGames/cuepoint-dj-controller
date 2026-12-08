using Cuepoint.Audio;
using Cuepoint.Audio.Analysis;

namespace Cuepoint.Music;

/// <summary>
/// The ways one song can give way to the next in an auto-mix.
/// </summary>
enum TransitionKind
{
    /// <summary>
    /// Beats matched, over a long stretch, the bass swapping halfway. For songs with sparse ends to overlap.
    /// </summary>
    Blend,

    /// <summary>
    /// A shorter blend, for songs that are both full on where they meet.
    /// </summary>
    BassSwap,

    /// <summary>
    /// Beats matched, the old song filtered away as the new one comes in, so keys that clash aren't heard together for long.
    /// </summary>
    FilterSweep,

    /// <summary>
    /// The old song cut, leaving its echoes ringing as the new one starts, for tempos too far apart to match.
    /// </summary>
    EchoOut,

    /// <summary>
    /// A fade from one to the other: beats matched if it can be, for songs with nothing marking their beats or little
    /// time left; or plain, for songs not analysed.
    /// </summary>
    Crossfade,
}

/// <summary>
/// How loud a stretch of a song is, as <see cref="DetailWaveform.Between"/> says.
/// </summary>
readonly record struct BandLevels(float Peak, float Bass, float Mids, float Treble);

/// <summary>
/// What's known about a song on a deck, for planning a transition: its analysis if it has one, how long it is, its cue
/// point, how loud any stretch of it is, and where its sections start, in seconds, if they're known (see
/// <see cref="SongStructure"/>), for its phrases to be counted from.
/// </summary>
sealed record MixSong(TrackAnalysis? Analysis, double Duration, double CuePoint, Func<double, double, BandLevels> Levels, IReadOnlyList<double>? Sections = null);

/// <summary>
/// A transition, all its times in seconds through the song going out, as its own position says, so a pause can't
/// upset it. <paramref name="IncomingAt"/> is when the new song starts, from <paramref name="IncomingFrom"/> seconds
/// into it, which for matched beats is a bar before it's heard, to line up. <paramref name="BeatShift"/> is how far
/// from the old song's beat the new song's grid should be held, as a fraction of a beat, so that what's heard lands
/// together even where a grid's a little out, or on the off-beat. <paramref name="Stems"/> is whether it's mixed by
/// stems too, as both songs have them (see <see cref="TransitionPlanner.SwapsStems"/>). For matched beats,
/// <paramref name="IncomingStart"/> is where the new song should be, on a downbeat, as the old one reaches
/// <paramref name="StartAt"/>, so its bars can be kept in step with the old song's, not just its beats.
/// </summary>
sealed record MixPlan(TransitionKind Kind, int Bars, double StartAt, double EndAt, double IncomingAt, double IncomingFrom, bool BeatMatched, double BeatShift = 0, bool Stems = false, double IncomingStart = 0)
{
    /// <summary>
    /// What to call it, to show.
    /// </summary>
    public string Description =>
        (Kind switch
        {
            TransitionKind.Blend => $"Long blend, {Bars} bars",
            TransitionKind.BassSwap => $"Bass swap, {Bars} bars",
            TransitionKind.FilterSweep => $"Filter sweep, {Bars} bars",
            TransitionKind.EchoOut => "Echo out",
            _ => BeatMatched ? $"Beat-matched fade, {Bars} bars" : "Crossfade",
        }) + (Stems ? ", by stems" : "");
}

/// <summary>
/// Where each control should be partway through a transition. <see cref="Crossfade"/> goes from 0, all the old song,
/// to 1, all the new; then the two decks' EQ and filter controls, whether the old song's echo is on, and, mixing by
/// stems, the levels of the two songs' vocals and bass, from 0 to 1.
/// </summary>
readonly record struct MixMoves(
    float Crossfade,
    float OutLow = 0,
    float OutMid = 0,
    float OutHigh = 0,
    float OutFilter = 0,
    float InLow = 0,
    float InFilter = 0,
    bool Echo = false,
    float OutVocals = 1,
    float InVocals = 1,
    float OutBass = 1,
    float InBass = 1
);

/// <summary>
/// Chooses how and when one song should give way to the next, from their beat grids, keys and how their energy changes
/// over time. There's no knowing a song's genre from these, so it goes by what they can say: how close their tempos are
/// where they'd meet, whether their keys mix, and whether the ends that would overlap are sparse. Beats are matched
/// whenever both songs are analysed and their tempos are in reach, drifting tempos included, and with them bars and
/// phrases: the new song's downbeats fall on the old one's, and a phrase of it starts where one of the old one's does,
/// so the two change together.
/// </summary>
static class TransitionPlanner
{
    /// <summary>
    /// How far a song's tempo can be moved to match the one going out.
    /// </summary>
    public const double MAX_STRETCH = 0.08;

    const int PHRASE_BARS = 8;
    const int BEATS_PER_PHRASE = PHRASE_BARS * BeatGrid.BEATS_PER_BAR;
    const int ECHO_BARS = 3;
    const double CROSSFADE_SECONDS = 8;

    // A bar with less bass than this, against the song's usual, is sparse; how much a beat's hit has to stand out from
    // between the beats for a song to have a beat at all; and the level below which the song has ended.
    const float SPARSE_BASS = 0.6f;
    const double RHYTHM_CONTRAST = 1.15;
    const float SILENCE = 0.03f;

    /// <param name="earliest">How soon, in seconds through the song going out, anything can start happening.</param>
    /// <param name="cut">How many seconds sooner than its end the song going out should be mixed out by, to keep to a
    /// set's end time; never so many that the mix would have to start before <paramref name="earliest"/>.</param>
    public static MixPlan Plan(MixSong outgoing, MixSong incoming, double earliest, double cut = 0)
    {
        var end = AudibleEnd(outgoing);
        if (cut > 0)
            end = Math.Max(Math.Min(end, earliest + CROSSFADE_SECONDS * 2), end - cut);
        if (outgoing.Analysis is not { } outAnalysis || incoming.Analysis is not { } inAnalysis)
            return Crossfade(incoming, end, earliest);

        var (outGrid, inGrid) = (outAnalysis.Grid, inAnalysis.Grid);
        var ratio = Deck.MasterBeatsPerBeat(inGrid.MainBpm, outGrid.MainBpm);
        var inBeat = IncomingBeat(incoming, inGrid);
        var outroBars = OutroBars(outgoing, outGrid, end);
        var introBars = IntroBars(incoming, inGrid, inBeat);
        (TransitionKind Kind, int Bars)[] choices =
            !HasBeat(outgoing, outGrid) || !HasBeat(incoming, inGrid) ? [(TransitionKind.Crossfade, 8), (TransitionKind.Crossfade, 4), (TransitionKind.Crossfade, 2)]
            : !outAnalysis.Key.MixesWith(inAnalysis.Key) ? [(TransitionKind.FilterSweep, 8), (TransitionKind.FilterSweep, 4), (TransitionKind.Crossfade, 2)]
            : Math.Min(outroBars, introBars) >= 32 ? [(TransitionKind.Blend, 32), (TransitionKind.Blend, 16), (TransitionKind.BassSwap, 8), (TransitionKind.BassSwap, 4), (TransitionKind.Crossfade, 2)]
            : Math.Min(outroBars, introBars) >= 8 ? [(TransitionKind.Blend, 16), (TransitionKind.BassSwap, 8), (TransitionKind.BassSwap, 4), (TransitionKind.Crossfade, 2)]
            : [(TransitionKind.BassSwap, 8), (TransitionKind.BassSwap, 4), (TransitionKind.Crossfade, 2)];

        var bar = BarSeconds(outGrid);
        // It starts a bar early to line up, or from its very start if it hasn't a bar before the downbeat it comes in
        // on: never a bar in, which would put its phrases a bar out from the old song's.
        var (inStart, inFrom) = (inGrid.TimeOfBeat(inBeat), Math.Max(0, inGrid.TimeOfBeat(inBeat - BeatGrid.BEATS_PER_BAR)));
        var preroll = (inBeat - inGrid.BeatNumberAt(inFrom)) * ratio * 60 / outGrid.MainBpm;

        // Coming in partway through a phrase, at a cue or after a pickup, it starts that many bars ahead of a phrase of
        // the old song, so the next of its own lands on it; and runs that much longer, to end on a phrase as well.
        var inPhrase = PhraseStarts(incoming, inGrid).FirstOrDefault(beat => beat >= inBeat - 1e-6, inBeat);
        var leadBars = (int)Math.Round((inPhrase - inBeat) * ratio / BeatGrid.BEATS_PER_BAR);
        var outPhrases = PhraseStarts(outgoing, outGrid);
        foreach (var (kind, bars) in choices)
        {
            var seconds = (bars + leadBars) * bar;
            if (seconds > (incoming.Duration - inStart) / 2)
                continue;
            if (
                FindStart(outGrid, outPhrases, earliest + preroll, end - seconds, end - outroBars * bar, leadBars) is not { } start
                || !InReach(outGrid, inGrid, start, inStart, seconds, ratio)
            )
                continue;
            return new MixPlan(kind, bars + leadBars, start, start + seconds, start - preroll, inFrom, true, BeatShift(outgoing, incoming, outGrid, inGrid, start, inStart, seconds, ratio), IncomingStart: inStart);
        }
        return EchoOut(outgoing, incoming, outGrid, inGrid, end, earliest) ?? Crossfade(incoming, end, earliest);
    }

    /// <summary>
    /// Whether the two songs' tempos stay close enough to match all through the stretch where they overlap, as a tempo
    /// that drifts may not.
    /// </summary>
    static bool InReach(BeatGrid outGrid, BeatGrid inGrid, double outStart, double inStart, double seconds, double ratio)
    {
        const int SAMPLES = 8;
        for (var i = 0; i < SAMPLES; i++)
        {
            var along = seconds * i / (SAMPLES - 1);
            if (Math.Abs(outGrid.BpmAt(outStart + along) / (inGrid.BpmAt(inStart + along) * ratio) - 1) > MAX_STRETCH)
                return false;
        }
        return true;
    }

    /// <summary>
    /// How far the new song's grid should be from the old one's, as a fraction of a beat (of the shorter beat, for half
    /// time), for what's heard in the two to land together. The sound is laid out across the beat, band by band, over
    /// the stretch that'll overlap, and the new song slid round to where the two match best, the kicks above all. Zero if either has nothing
    /// to go by. A grid can be right but for the off-beat, particularly in an intro with only hi-hats to hear.
    /// </summary>
    static double BeatShift(MixSong outgoing, MixSong incoming, BeatGrid outGrid, BeatGrid inGrid, double outStart, double inStart, double seconds, double ratio)
    {
        var units = Math.Max(ratio, 1);
        var span = Math.Max(seconds, 16 * 60 / outGrid.BpmAt(outStart));
        var heard = Profile(outgoing, outGrid, outStart, outStart + span, units / ratio);
        var coming = Profile(incoming, inGrid, inStart, inStart + span, units);

        var (best, bestScore) = (0, 0.0);
        for (var shift = 0; shift < PROFILE_BINS; shift++)
        {
            var score = 0.0;
            for (var band = 0; band < PROFILE_BANDS; band++)
            {
                for (var bin = 0; bin < PROFILE_BINS; bin++)
                    score += BandWeights[band] * heard[band, bin] * coming[band, (bin + shift) % PROFILE_BINS];
            }
            if (score > bestScore)
                (best, bestScore) = (shift, score);
        }

        // Each band counts for its weight at a perfect match, so this much of a match across them says something.
        if (bestScore / BandWeights.Sum() < MIN_PROFILE_MATCH)
            return 0;
        var fraction = (double)best / PROFILE_BINS;
        return fraction >= 0.5 ? fraction - 1 : fraction;
    }

    const int PROFILE_BINS = 32;
    const int PROFILE_BANDS = 3;
    const double MIN_PROFILE_MATCH = 0.15;

    // The kicks are what's heard as the beat, so the bass counts most, and hi-hats, which can as well be off the beat,
    // least.
    static readonly double[] BandWeights = [3, 1, 0.5];

    /// <summary>
    /// How the bass, mids and treble fall across the beat from <paramref name="from"/> to <paramref name="to"/>, each
    /// band taken from its average and scaled so it counts the same as the others; all zeros for a band that doesn't
    /// change across the beat. A beat here is <paramref name="unitsPerBeat"/> to one of the grid's.
    /// </summary>
    static double[,] Profile(MixSong song, BeatGrid grid, double from, double to, double unitsPerBeat)
    {
        var profile = new double[PROFILE_BANDS, PROFILE_BINS];
        var last = grid.BeatNumberAt(Math.Min(to, song.Duration)) * unitsPerBeat;
        for (var unit = Math.Ceiling(grid.BeatNumberAt(from) * unitsPerBeat); unit + 1 <= last; unit++)
        {
            for (var bin = 0; bin < PROFILE_BINS; bin++)
            {
                var levels = song.Levels(grid.TimeOfBeat((unit + (double)bin / PROFILE_BINS) / unitsPerBeat), grid.TimeOfBeat((unit + (bin + 1.0) / PROFILE_BINS) / unitsPerBeat));
                profile[0, bin] += levels.Bass;
                profile[1, bin] += levels.Mids;
                profile[2, bin] += levels.Treble;
            }
        }
        for (var band = 0; band < PROFILE_BANDS; band++)
        {
            var mean = Enumerable.Range(0, PROFILE_BINS).Average(bin => profile[band, bin]);
            var size = Math.Sqrt(Enumerable.Range(0, PROFILE_BINS).Sum(bin => (profile[band, bin] - mean) * (profile[band, bin] - mean)));
            for (var bin = 0; bin < PROFILE_BINS; bin++)
                profile[band, bin] = size > 1e-6 && size > mean * 0.2 ? (profile[band, bin] - mean) / size : 0;
        }
        return profile;
    }

    static MixPlan Crossfade(MixSong incoming, double end, double earliest)
    {
        var seconds = Math.Clamp(end - earliest, 1, CROSSFADE_SECONDS);
        var start = Math.Max(earliest, end - seconds);
        return new MixPlan(TransitionKind.Crossfade, 0, start, start + seconds, start, incoming.CuePoint > 0.01 ? incoming.CuePoint : FirstAudible(incoming), false);
    }

    static MixPlan? EchoOut(MixSong outgoing, MixSong incoming, BeatGrid outGrid, BeatGrid inGrid, double end, double earliest)
    {
        var bar = BarSeconds(outGrid);
        var seconds = ECHO_BARS * bar;
        return FindStart(outGrid, PhraseStarts(outgoing, outGrid), earliest, end - seconds, end) is { } start
            ? new MixPlan(TransitionKind.EchoOut, ECHO_BARS, start, start + seconds, start + bar, inGrid.TimeOfBeat(IncomingBeat(incoming, inGrid)), false)
            : null;
    }

    /// <summary>
    /// Where to start between <paramref name="soonest"/> and <paramref name="latest"/>: <paramref name="leadBars"/>
    /// ahead of the first of <paramref name="phrases"/> (beats) once the outro's begun, or failing that of the last
    /// phrase there's time for, or failing that the last bar.
    /// </summary>
    static double? FindStart(BeatGrid grid, IReadOnlyList<double> phrases, double soonest, double latest, double outroStart, int leadBars = 0)
    {
        if (latest < soonest)
            return null;
        var first = FirstDownbeat(grid);
        double? lastPhrase = null;
        foreach (var beat in phrases)
        {
            var time = grid.TimeOfBeat(beat - leadBars * BeatGrid.BEATS_PER_BAR);
            if (time > latest)
                break;
            if (time < soonest)
                continue;
            if (time >= outroStart)
                return time;
            lastPhrase = time;
        }
        if (lastPhrase is { } phrase)
            return phrase;
        var bars = Math.Floor((grid.BeatNumberAt(latest) - first) / BeatGrid.BEATS_PER_BAR);
        var lastBar = grid.TimeOfBeat(first + bars * BeatGrid.BEATS_PER_BAR);
        return lastBar >= soonest ? lastBar : null;
    }

    static double BarSeconds(BeatGrid grid) => BeatGrid.BEATS_PER_BAR * 60 / grid.MainBpm;

    /// <summary>
    /// The downbeats that start the song's phrases, as beat numbers, in order: every <see cref="PHRASE_BARS"/> bars,
    /// counted from the start of each of its sections where they're known, as a section needn't be a whole number of
    /// phrases long (and back from the first one, over any pickup before it), or from its first downbeat where they
    /// aren't.
    /// </summary>
    static List<double> PhraseStarts(MixSong song, BeatGrid grid)
    {
        var first = FirstDownbeat(grid);
        var last = grid.BeatNumberAt(song.Duration);
        var anchors = (song.Sections ?? [])
            .Select(start => first + Math.Round((grid.BeatNumberAt(start) - first) / BeatGrid.BEATS_PER_BAR) * BeatGrid.BEATS_PER_BAR)
            .Where(beat => beat > first && beat < last)
            .Distinct()
            .Order()
            .ToList();
        if (anchors.Count == 0)
            anchors.Add(first);
        var starts = new List<double>();
        for (var beat = anchors[0] - BEATS_PER_PHRASE; beat >= first; beat -= BEATS_PER_PHRASE)
            starts.Insert(0, beat);
        for (var i = 0; i < anchors.Count; i++)
        {
            var until = i + 1 < anchors.Count ? anchors[i + 1] : last;
            for (var beat = anchors[i]; beat < until; beat += BEATS_PER_PHRASE)
                starts.Add(beat);
        }
        return starts;
    }

    /// <summary>
    /// Where a song's intro ends and its outro starts, in seconds: the bars at either end with sparse bass, as a
    /// transition looks for, to mix in and out over. Null for an end that hasn't one, and for both if the song's sparse
    /// all through, or not analysed.
    /// </summary>
    public static (double? IntroEnd, double? OutroStart) Sections(MixSong song)
    {
        if (song.Analysis is not { } analysis)
            return (null, null);
        var grid = analysis.Grid;
        var first = FirstDownbeat(grid);
        var intro = IntroBars(song, grid, first);
        var end = AudibleEnd(song);
        var outro = OutroBars(song, grid, end);
        var lastBar = first + Math.Floor((grid.BeatNumberAt(end) - first) / BeatGrid.BEATS_PER_BAR) * BeatGrid.BEATS_PER_BAR;
        var introEnd = grid.TimeOfBeat(first + intro * BeatGrid.BEATS_PER_BAR);
        var outroStart = grid.TimeOfBeat(lastBar - outro * BeatGrid.BEATS_PER_BAR);
        if (introEnd >= outroStart)
            return (null, null);
        return (intro > 0 ? introEnd : null, outro > 0 ? outroStart : null);
    }

    /// <summary>
    /// How many bars of sparse bass in the song's body make a breakdown.
    /// </summary>
    const int BREAKDOWN_BARS = 4;

    /// <summary>
    /// Places in the song worth a hot cue, in order through it, from the same look at its bass as the intro and
    /// outro: its first downbeat (Start), where the intro ends (Drop), the first breakdown in its body, where the bass
    /// falls away for <see cref="BREAKDOWN_BARS"/> bars or more (Breakdown), where it comes back (Drop 2), and where
    /// the outro starts (Outro). Any of them a song hasn't is left out; none at all for a song not analysed.
    /// </summary>
    public static IReadOnlyList<(string Name, double At)> CuePoints(MixSong song)
    {
        if (song.Analysis is not { } analysis)
            return [];
        var grid = analysis.Grid;
        var first = FirstDownbeat(grid);
        var cues = new List<(string, double)>();
        if (grid.TimeOfBeat(first) is >= 0 and var start)
            cues.Add(("Start", start));
        var (introEnd, outroStart) = Sections(song);
        if (introEnd is { } drop)
            cues.Add(("Drop", drop));

        // The body, bar by bar from the drop (or the start) to the outro (or the end), for the first stretch of
        // sparse bass long enough to be a breakdown.
        var limit = BodyBass(song, grid) * SPARSE_BASS;
        var bodyEnd = outroStart ?? AudibleEnd(song);
        var sparse = 0;
        for (var beat = grid.BeatNumberAt(introEnd ?? grid.TimeOfBeat(first)); grid.TimeOfBeat(beat + BeatGrid.BEATS_PER_BAR) <= bodyEnd; beat += BeatGrid.BEATS_PER_BAR)
        {
            var bar = song.Levels(grid.TimeOfBeat(beat), grid.TimeOfBeat(beat + BeatGrid.BEATS_PER_BAR));
            if (bar.Bass < limit)
            {
                sparse++;
                continue;
            }
            if (sparse >= BREAKDOWN_BARS)
            {
                cues.Add(("Breakdown", grid.TimeOfBeat(beat - sparse * BeatGrid.BEATS_PER_BAR)));
                cues.Add(("Drop 2", grid.TimeOfBeat(beat)));
                break;
            }
            sparse = 0;
        }
        if (outroStart is { } outro)
            cues.Add(("Outro", outro));
        return cues;
    }

    /// <summary>
    /// The number of the first downbeat in the song.
    /// </summary>
    static double FirstDownbeat(BeatGrid grid)
    {
        var beat = Math.Ceiling(grid.BeatNumberAt(0));
        while (!grid.IsBarStart(beat))
            beat++;
        return beat;
    }

    /// <summary>
    /// The downbeat a song comes in on: the one nearest its cue point, or its first.
    /// </summary>
    static double IncomingBeat(MixSong song, BeatGrid grid)
    {
        var first = FirstDownbeat(grid);
        return song.CuePoint > 0.01 ? first + Math.Max(0, Math.Round((grid.BeatNumberAt(song.CuePoint) - first) / BeatGrid.BEATS_PER_BAR)) * BeatGrid.BEATS_PER_BAR : first;
    }

    /// <summary>
    /// Where the music stops, ignoring any silence at the end.
    /// </summary>
    static double AudibleEnd(MixSong song)
    {
        for (var end = song.Duration; end > 0.25; end -= 0.25)
        {
            if (song.Levels(end - 0.25, end).Peak > SILENCE)
                return end;
        }
        return song.Duration;
    }

    static double FirstAudible(MixSong song)
    {
        for (var start = 0.0; start < song.Duration; start += 0.25)
        {
            if (song.Levels(start, start + 0.25).Peak > SILENCE)
                return start;
        }
        return 0;
    }

    /// <summary>
    /// Whether something in the sound hits with <paramref name="grid"/>: some band differs on the beats from between
    /// them. A ballad with no drums has beats counted but nothing marking them, so it's given a gentle fade.
    /// </summary>
    static bool HasBeat(MixSong song, BeatGrid grid)
    {
        var beat = 60 / grid.MainBpm;
        var (from, to) = (grid.BeatNumberAt(song.Duration * 0.25), grid.BeatNumberAt(song.Duration * 0.75));
        double onBass = 0, offBass = 0, onMids = 0, offMids = 0, onTreble = 0, offTreble = 0;
        for (var n = Math.Ceiling(from); n < to; n += Math.Max(1, Math.Floor((to - from) / 64)))
        {
            var time = grid.TimeOfBeat(n);
            var on = song.Levels(time, time + beat * 0.12);
            var off = song.Levels(time + beat * 0.4, time + beat * 0.6);
            (onBass, offBass, onMids, offMids, onTreble, offTreble) = (onBass + on.Bass, offBass + off.Bass, onMids + on.Mids, offMids + off.Mids, onTreble + on.Treble, offTreble + off.Treble);
        }
        return Stands(onBass, offBass) || Stands(onMids, offMids) || Stands(onTreble, offTreble);

        static bool Stands(double on, double off) => on > 0 && off > 0 ? Math.Max(on / off, off / on) >= RHYTHM_CONTRAST : on != off;
    }

    /// <summary>
    /// The song's usual bass, from its middle half, bar by bar: the middle one.
    /// </summary>
    static float BodyBass(MixSong song, BeatGrid grid)
    {
        var bars = new List<float>();
        var first = FirstDownbeat(grid);
        for (var beat = first; grid.TimeOfBeat(beat) < song.Duration * 0.75; beat += BeatGrid.BEATS_PER_BAR)
        {
            var time = grid.TimeOfBeat(beat);
            if (time >= song.Duration * 0.25)
                bars.Add(song.Levels(time, grid.TimeOfBeat(beat + BeatGrid.BEATS_PER_BAR)).Bass);
        }
        if (bars.Count == 0)
            return 0;
        bars.Sort();
        return bars[bars.Count / 2];
    }

    /// <summary>
    /// How many bars at the end of the song, counting back from where it stops, are sparse.
    /// </summary>
    static int OutroBars(MixSong song, BeatGrid grid, double end)
    {
        var limit = BodyBass(song, grid) * SPARSE_BASS;
        var first = FirstDownbeat(grid);
        var beat = first + Math.Floor((grid.BeatNumberAt(end) - first) / BeatGrid.BEATS_PER_BAR) * BeatGrid.BEATS_PER_BAR - BeatGrid.BEATS_PER_BAR;
        var bars = 0;
        for (; beat >= first && song.Levels(grid.TimeOfBeat(beat), grid.TimeOfBeat(beat + BeatGrid.BEATS_PER_BAR)).Bass < limit; beat -= BeatGrid.BEATS_PER_BAR)
            bars++;
        return bars;
    }

    /// <summary>
    /// How many bars from <paramref name="from"/> are sparse.
    /// </summary>
    static int IntroBars(MixSong song, BeatGrid grid, double from)
    {
        var limit = BodyBass(song, grid) * SPARSE_BASS;
        var bars = 0;
        for (var beat = from; grid.TimeOfBeat(beat + BeatGrid.BEATS_PER_BAR) < song.Duration && song.Levels(grid.TimeOfBeat(beat), grid.TimeOfBeat(beat + BeatGrid.BEATS_PER_BAR)).Bass < limit; beat += BeatGrid.BEATS_PER_BAR)
            bars++;
        return bars;
    }

    /// <summary>
    /// Whether a transition of this kind is mixed by stems as well, where both songs have them: all but an echo-out,
    /// which has the new song come in only once the old one's sound has gone.
    /// </summary>
    public static bool SwapsStems(TransitionKind kind) => kind != TransitionKind.EchoOut;

    /// <summary>
    /// Where each control should be <paramref name="progress"/> (0 to 1) of the way through a transition, mixing by
    /// stems if <paramref name="stems"/> and the kind <see cref="SwapsStems"/>: then the old song's vocals go out
    /// before the middle and the new song's only come in after it, so two singers are never heard at once, and the
    /// bass lines change places in the middle, as the EQ's basses do in a bass swap, so two never clash.
    /// </summary>
    public static MixMoves At(TransitionKind kind, double progress, bool stems = false)
    {
        var moves = EqMoves(kind, progress);
        if (!stems || !SwapsStems(kind))
            return moves;
        var p = Math.Clamp(progress, 0, 1);
        var swap = Ramp(p, 0.46, 0.54);
        return moves with { OutVocals = 1 - Ramp(p, 0.3, 0.45), InVocals = Ramp(p, 0.55, 0.7), OutBass = 1 - swap, InBass = swap };
    }

    static MixMoves EqMoves(TransitionKind kind, double progress)
    {
        var p = Math.Clamp(progress, 0, 1);
        switch (kind)
        {
            case TransitionKind.Blend:
            case TransitionKind.BassSwap:
                // In to the middle, held there, and out; the basses change places in the hold, so they're never both up.
                var swap = Ramp(p, 0.46, 0.54);
                var fade = p < 0.5 ? Ramp(p, 0, 0.4) * 0.5f : 0.5f + Ramp(p, 0.6, 1) * 0.5f;
                return new MixMoves(fade, OutLow: -swap, InLow: swap - 1);
            case TransitionKind.FilterSweep:
                return new MixMoves(Ramp(p, 0, 1), OutFilter: 0.85f * Ramp(p, 0, 0.9), InFilter: -0.7f * (1 - Ramp(p, 0.35, 0.95)));
            case TransitionKind.EchoOut:
                // A bar of echoes over the song, then its sound cut ahead of the echo, so only the repeats ring on.
                var cut = -Ramp(p, 0.33, 0.37);
                return new MixMoves(Ramp(p, 0.33, 0.75), cut, cut, cut, Echo: true);
            default:
                return new MixMoves(Ramp(p, 0, 1));
        }
    }

    static float Ramp(double p, double from, double to) => (float)Math.Clamp((p - from) / (to - from), 0, 1);
}
