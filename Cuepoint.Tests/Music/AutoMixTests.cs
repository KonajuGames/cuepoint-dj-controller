using Cuepoint.Audio.Analysis;
using Cuepoint.Audio.Stems;
using Cuepoint.Music;
using static Cuepoint.Tests.Music.LibraryFileTests;

namespace Cuepoint.Tests.Music;

/// <summary>
/// Choosing transitions, the moves in them, and running a list through two pretend decks.
/// </summary>
public sealed class AutoMixTests
{
    static readonly MusicalKey AMinor = new(9, true);
    static readonly MusicalKey CMajor = new(0, false);
    static readonly MusicalKey DFlatMajor = new(1, false);

    const double FIRST_BEAT = 0.1;

    /// <summary>
    /// A song with a kick on every beat: bass full in its body, sparse before <paramref name="introEnd"/> and after
    /// <paramref name="outroFrom"/>, and silent from <paramref name="silentFrom"/>.
    /// </summary>
    static Func<double, double, BandLevels> Beats(double bpm, double introEnd = 0, double outroFrom = double.MaxValue, double silentFrom = double.MaxValue, double kickAt = 0)
    {
        var beat = 60 / bpm;
        return (start, end) =>
        {
            if (start >= silentFrom)
                return default;
            var middle = (start + end) / 2;
            var bass = middle < introEnd || middle > outroFrom ? 0.2f : 1f;
            if (end - start < beat * 0.5)
            {
                var phase = (start - FIRST_BEAT - kickAt * beat) / beat % 1;
                phase = phase < 0 ? phase + 1 : phase;
                bass *= phase < 0.2 || phase > 0.95 ? 1 : 0.5f;
            }
            return new BandLevels(1, bass, 0.5f, 0.3f);
        };
    }

    static MixSong Song_(double bpm, MusicalKey key, double duration = 300, Func<double, double, BandLevels>? levels = null, double cue = 0, IReadOnlyList<double>? sections = null) =>
        new(new TrackAnalysis(BeatGrid.Constant(bpm, FIRST_BEAT, duration), -9, 0.9f, key), duration, cue, levels ?? Beats(bpm), sections);

    static BeatGrid Grid(MixSong song) => song.Analysis!.Grid;

    [Fact]
    public void Sparse_ends_get_a_long_blend_starting_on_a_phrase_in_the_outro()
    {
        var outgoing = Song_(125, AMinor, levels: Beats(125, outroFrom: 220));
        var incoming = Song_(125, CMajor, levels: Beats(125, introEnd: 80));

        var plan = TransitionPlanner.Plan(outgoing, incoming, 10);

        Assert.Equal(TransitionKind.Blend, plan.Kind);
        Assert.Equal(32, plan.Bars);
        Assert.True(plan.BeatMatched);
        Assert.True(plan.StartAt >= 220);
        Assert.True(plan.EndAt <= 300);
        var beat = Grid(outgoing).BeatNumberAt(plan.StartAt);
        Assert.Equal(Math.Round(beat), beat, 6);
        Assert.Equal(0, Math.Round(beat) % 32);
    }

    [Fact]
    public void A_new_song_starts_a_bar_early_to_line_up()
    {
        var bar = 4 * 60.0 / 125;
        var outgoing = Song_(125, AMinor);
        var incoming = Song_(125, AMinor, cue: FIRST_BEAT + 4 * bar);

        var plan = TransitionPlanner.Plan(outgoing, incoming, 10);

        Assert.Equal(plan.StartAt - bar, plan.IncomingAt, 6);
        Assert.Equal(FIRST_BEAT + 4 * bar, plan.IncomingStart, 6);
        Assert.True(Grid(incoming).IsBarStart(Math.Round(Grid(incoming).BeatNumberAt(plan.IncomingFrom))));
    }

    [Fact]
    public void A_new_song_that_starts_on_its_first_downbeat_comes_in_on_it_from_the_top()
    {
        var plan = TransitionPlanner.Plan(Song_(125, AMinor), Song_(125, AMinor), 10);

        Assert.Equal(FIRST_BEAT, plan.IncomingStart, 6);
        Assert.Equal(0, plan.IncomingFrom);
        Assert.Equal(plan.StartAt - FIRST_BEAT, plan.IncomingAt, 6);
    }

    [Fact]
    public void Phrases_are_counted_from_where_the_song_s_sections_start()
    {
        var bar = 4 * 60.0 / 125;
        var outgoing = Song_(125, AMinor, levels: Beats(125, outroFrom: 220), sections: [0, FIRST_BEAT + 4 * bar]);
        var incoming = Song_(125, CMajor, levels: Beats(125, introEnd: 80));

        var plan = TransitionPlanner.Plan(outgoing, incoming, 10);

        Assert.True(plan.BeatMatched);
        var beat = Grid(outgoing).BeatNumberAt(plan.StartAt);
        Assert.Equal(Math.Round(beat), beat, 6);
        Assert.Equal(16, Math.Round(beat) % 32);
    }

    [Fact]
    public void A_new_song_with_a_pickup_comes_in_ahead_of_a_phrase_so_its_phrases_land_on_the_old_song_s()
    {
        var bar = 4 * 60.0 / 125;
        var outgoing = Song_(125, AMinor, levels: Beats(125, outroFrom: 220));
        var incoming = Song_(125, CMajor, levels: Beats(125, introEnd: 80), sections: [0, FIRST_BEAT + 2 * bar]);

        var plan = TransitionPlanner.Plan(outgoing, incoming, 10);

        Assert.Equal(TransitionKind.Blend, plan.Kind);
        Assert.Equal(34, plan.Bars);
        Assert.Equal(FIRST_BEAT, plan.IncomingStart, 6);
        // Its first phrase, two bars in, lands on one of the old song's, and the blend ends on one too.
        Assert.Equal(0, Math.Round(Grid(outgoing).BeatNumberAt(plan.StartAt + 2 * bar), 6) % 32);
        Assert.Equal(0, Math.Round(Grid(outgoing).BeatNumberAt(plan.EndAt), 6) % 32);
    }

    [Fact]
    public void Two_full_on_songs_get_a_short_bass_swap()
    {
        var plan = TransitionPlanner.Plan(Song_(125, AMinor), Song_(126, AMinor), 10);

        Assert.Equal(TransitionKind.BassSwap, plan.Kind);
        Assert.Equal(8, plan.Bars);
    }

    [Fact]
    public void Clashing_keys_get_a_filter_sweep()
    {
        var plan = TransitionPlanner.Plan(Song_(125, AMinor), Song_(125, DFlatMajor), 10);

        Assert.Equal(TransitionKind.FilterSweep, plan.Kind);
        Assert.True(plan.BeatMatched);
    }

    [Fact]
    public void Tempos_too_far_apart_get_an_echo_out_with_no_matching()
    {
        var plan = TransitionPlanner.Plan(Song_(125, AMinor), Song_(100, AMinor), 10);

        Assert.Equal(TransitionKind.EchoOut, plan.Kind);
        Assert.False(plan.BeatMatched);
        Assert.True(plan.IncomingAt > plan.StartAt);
    }

    [Fact]
    public void Half_time_is_close_enough_to_match()
    {
        var plan = TransitionPlanner.Plan(Song_(170, AMinor), Song_(85, AMinor, cue: FIRST_BEAT + 16 * 60.0 / 85), 10);

        Assert.True(plan.BeatMatched);
        Assert.Equal(plan.StartAt - 8 * 60.0 / 170, plan.IncomingAt, 6);
    }

    [Fact]
    public void A_tempo_that_drifts_is_still_beat_matched()
    {
        var grid = new BeatGrid([new GridMarker(0.1, 124.9), new GridMarker(60.1, 123.1), new GridMarker(76.1, 124.9)], 300);
        var drifting = new MixSong(new TrackAnalysis(grid, -9, 0.9f, AMinor), 300, 0, Beats(124.9));

        Assert.True(TransitionPlanner.Plan(drifting, Song_(126, AMinor), 10).BeatMatched);
        Assert.True(TransitionPlanner.Plan(Song_(126, AMinor), drifting, 10).BeatMatched);
    }

    [Fact]
    public void A_tempo_that_drifts_out_of_reach_where_they_d_meet_isn_t_matched()
    {
        var grid = new BeatGrid([new GridMarker(0.1, 100), new GridMarker(120.1, 125)], 300);
        var drifting = new MixSong(new TrackAnalysis(grid, -9, 0.9f, AMinor), 300, 0, Beats(125));

        Assert.False(TransitionPlanner.Plan(Song_(125, AMinor), drifting, 10).BeatMatched);
    }

    [Fact]
    public void A_grid_on_the_off_beat_is_lined_up_by_what_s_heard()
    {
        var outgoing = Song_(125, AMinor);
        var incoming = Song_(125, AMinor, levels: Beats(125, kickAt: 0.5));

        var plan = TransitionPlanner.Plan(outgoing, incoming, 10);

        Assert.True(plan.BeatMatched);
        Assert.Equal(0.5, Math.Abs(plan.BeatShift), 1);
    }

    [Fact]
    public void The_kicks_are_lined_up_ahead_of_the_hi_hats()
    {
        BandLevels Off(double start, double end, double kickAt, double hatAt)
        {
            var beat = 60.0 / 125;
            float Hit(double at)
            {
                var phase = ((start - FIRST_BEAT) / beat - at) % 1;
                phase = phase < 0 ? phase + 1 : phase;
                return phase < 0.15 ? 1 : 0.2f;
            }
            return end - start < beat * 0.5 ? new BandLevels(1, Hit(kickAt), 0.5f, Hit(hatAt)) : new BandLevels(1, 1, 0.5f, 0.5f);
        }
        var outgoing = Song_(125, AMinor, levels: (a, b) => Off(a, b, 0, 0.5));
        var incoming = Song_(125, AMinor, levels: (a, b) => Off(a, b, 0.5, 0.75));

        var plan = TransitionPlanner.Plan(outgoing, incoming, 10);

        Assert.Equal(0.5, Math.Abs(plan.BeatShift), 1);
    }

    [Fact]
    public void Grids_that_agree_with_what_s_heard_are_left_alone()
    {
        var plan = TransitionPlanner.Plan(Song_(125, AMinor), Song_(125, AMinor), 10);

        Assert.Equal(0, plan.BeatShift, 2);
    }

    [Fact]
    public void Songs_with_nothing_to_go_by_are_not_shifted()
    {
        var flat = Song_(125, AMinor, levels: (_, _) => new BandLevels(0.6f, 0.4f, 0.5f, 0.2f));

        Assert.Equal(0, TransitionPlanner.Plan(Song_(125, AMinor), flat, 10).BeatShift);
    }

    [Fact]
    public void A_song_not_analysed_gets_a_crossfade()
    {
        var unknown = new MixSong(null, 300, 0, Beats(120));

        var plan = TransitionPlanner.Plan(Song_(125, AMinor), unknown, 10);

        Assert.Equal(TransitionKind.Crossfade, plan.Kind);
        Assert.False(plan.BeatMatched);
    }

    [Fact]
    public void A_song_with_nothing_marking_its_beats_gets_a_beat_matched_fade()
    {
        var ballad = Song_(80, AMinor, levels: (_, _) => new BandLevels(0.6f, 0.4f, 0.5f, 0.2f));

        var plan = TransitionPlanner.Plan(ballad, Song_(80, AMinor), 10);

        Assert.Equal(TransitionKind.Crossfade, plan.Kind);
        Assert.True(plan.BeatMatched);
    }

    [Fact]
    public void Silence_at_the_end_isn_t_mixed_into()
    {
        var outgoing = Song_(125, AMinor, levels: Beats(125, silentFrom: 270));

        var plan = TransitionPlanner.Plan(outgoing, Song_(125, AMinor), 10);

        Assert.True(plan.EndAt <= 270.3, $"Ends at {plan.EndAt}");
    }

    [Fact]
    public void Nothing_happens_before_the_earliest_it_can()
    {
        var plan = TransitionPlanner.Plan(Song_(125, AMinor), Song_(125, AMinor), 280);

        Assert.True(plan.IncomingAt >= 280);
        Assert.True(plan.EndAt <= 300.01);
    }

    [Fact]
    public void Left_too_late_it_settles_for_a_quick_fade()
    {
        var plan = TransitionPlanner.Plan(Song_(125, AMinor), Song_(125, AMinor), 298);

        Assert.Equal(TransitionKind.Crossfade, plan.Kind);
        Assert.True(plan.EndAt > plan.StartAt);
    }

    [Fact]
    public void A_short_new_song_isn_t_taken_up_by_the_transition()
    {
        var plan = TransitionPlanner.Plan(Song_(125, AMinor, levels: Beats(125, outroFrom: 220)), Song_(125, AMinor, duration: 40, levels: Beats(125, introEnd: 40)), 10);

        Assert.True(plan.EndAt - plan.StartAt <= 20);
    }

    [Fact]
    public void A_new_song_comes_in_at_the_downbeat_nearest_its_cue()
    {
        var bar = 4 * 60.0 / 125;
        var incoming = Song_(125, AMinor, cue: FIRST_BEAT + 8 * bar + 0.05);

        var plan = TransitionPlanner.Plan(Song_(125, AMinor), incoming, 10);

        Assert.Equal(FIRST_BEAT + 7 * bar, plan.IncomingFrom, 6);
    }

    [Theory]
    [InlineData("Blend")]
    [InlineData("BassSwap")]
    [InlineData("FilterSweep")]
    [InlineData("EchoOut")]
    [InlineData("Crossfade")]
    public void Every_transition_goes_from_the_old_song_to_the_new_and_never_back(string name)
    {
        var kind = Enum.Parse<TransitionKind>(name);
        Assert.Equal(0, TransitionPlanner.At(kind, 0).Crossfade);
        Assert.Equal(1, TransitionPlanner.At(kind, 1).Crossfade);
        var last = 0f;
        for (var p = 0.0; p <= 1; p += 0.01)
        {
            var fade = TransitionPlanner.At(kind, p).Crossfade;
            Assert.True(fade >= last);
            last = fade;
        }
    }

    [Fact]
    public void In_a_blend_the_basses_are_never_both_up()
    {
        Assert.Equal(-1, TransitionPlanner.At(TransitionKind.Blend, 0).InLow);
        Assert.Equal(0, TransitionPlanner.At(TransitionKind.Blend, 1).InLow);
        Assert.Equal(-1, TransitionPlanner.At(TransitionKind.Blend, 1).OutLow);
        for (var p = 0.0; p <= 1; p += 0.01)
        {
            var moves = TransitionPlanner.At(TransitionKind.Blend, p);
            Assert.Equal(-1, moves.OutLow + moves.InLow, 3);
        }
    }

    [Theory]
    [InlineData((int)TransitionKind.Blend)]
    [InlineData((int)TransitionKind.BassSwap)]
    [InlineData((int)TransitionKind.FilterSweep)]
    [InlineData((int)TransitionKind.Crossfade)]
    public void By_stems_two_songs_vocals_are_never_in_at_once_and_their_bass_lines_change_places(int which)
    {
        var kind = (TransitionKind)which;
        var start = TransitionPlanner.At(kind, 0, stems: true);
        Assert.Equal((1f, 0f, 1f, 0f), (start.OutVocals, start.InVocals, start.OutBass, start.InBass));
        var end = TransitionPlanner.At(kind, 1, stems: true);
        Assert.Equal((0f, 1f, 0f, 1f), (end.OutVocals, end.InVocals, end.OutBass, end.InBass));
        for (var p = 0.0; p <= 1; p += 0.005)
        {
            var moves = TransitionPlanner.At(kind, p, stems: true);
            Assert.True(moves.OutVocals == 0 || moves.InVocals == 0, $"both vocals in at {p}");
            Assert.Equal(1, moves.OutBass + moves.InBass, 3);
            // The stems are a layer on top: the EQ moves as it would without them.
            Assert.Equal(TransitionPlanner.At(kind, p) with { OutVocals = moves.OutVocals, InVocals = moves.InVocals, OutBass = moves.OutBass, InBass = moves.InBass }, moves);
        }
    }

    [Fact]
    public void Without_stems_or_in_an_echo_out_every_stem_stays_full()
    {
        foreach (var moves in new[] { TransitionPlanner.At(TransitionKind.Blend, 0.5), TransitionPlanner.At(TransitionKind.EchoOut, 0.5, stems: true) })
            Assert.Equal((1f, 1f, 1f, 1f), (moves.OutVocals, moves.InVocals, moves.OutBass, moves.InBass));
    }

    [Fact]
    public void An_echo_out_cuts_the_sound_and_leaves_the_echo()
    {
        Assert.Equal(0, TransitionPlanner.At(TransitionKind.EchoOut, 0.2).OutMid);
        var cut = TransitionPlanner.At(TransitionKind.EchoOut, 0.5);
        Assert.Equal(-1, cut.OutLow);
        Assert.Equal(-1, cut.OutMid);
        Assert.Equal(-1, cut.OutHigh);
        Assert.True(cut.Echo);
    }

    sealed class FakeDeck(string name, float end) : IMixDeck
    {
        public string Name => name;
        public float CrossfaderEnd => end;
        public string? FilePath { get; set; }
        public bool IsLoading { get; set; }
        public bool IsPlaying { get; set; }
        public bool IsAudible { get; set; }
        public double Seconds { get; set; }
        public TimeSpan Position => TimeSpan.FromSeconds(Seconds);
        public TimeSpan Duration { get; set; }
        public TrackAnalysis? Analysis { get; set; }
        public TimeSpan CuePoint => TimeSpan.Zero;
        public IReadOnlyList<double>? SectionStarts { get; set; }
        public double Tempo { get; set; }
        public float Volume { get; set; } = 0.5f;
        public bool KeyLocked { get; set; }
        public float Low { get; set; }
        public float Mid { get; set; }
        public float High { get; set; }
        public float Filter { get; set; }
        public bool Echo { get; private set; }
        public int Syncs { get; private set; }
        public int Follows { get; private set; }
        public int LetGo { get; private set; }
        public Func<double, double, BandLevels> Levels { get; set; } = (_, _) => default;
        public FakeDeck? Master { get; set; }

        public bool HasStems { get; set; }
        public float[] Stems { get; } = [1, 1, 1, 1];
        public int StemSets { get; private set; }
        public bool WantsStems { get; set; }

        public float StemLevel(Stem stem) => HasStems ? Stems[(int)stem] : 1;

        public void SetStemLevel(Stem stem, float level)
        {
            if (!HasStems)
                return;
            Stems[(int)stem] = level;
            StemSets++;
        }

        public BandLevels LevelsBetween(double start, double finish) => Levels(start, finish);
        public void SetEcho(bool on) => Echo = on;
        public void Play() => IsPlaying = true;
        public void Pause() => IsPlaying = false;
        public void Seek(TimeSpan position) => Seconds = position.TotalSeconds;

        public void FollowBeat(double beatShift) => Follows++;
        public void StopFollowing() => LetGo++;

        public bool Sync(double beatShift)
        {
            Syncs++;
            if (Master?.Analysis is { } master && Analysis is { } own)
                Tempo = master.Bpm * (1 + Master.Tempo) / own.Bpm - 1;
            return true;
        }

        public void Fail(string path) => LoadFailed?.Invoke(path);

        public event Action<string>? LoadFailed;
    }

    sealed class Rig
    {
        public readonly FakeDeck A = new("A", 0);
        public readonly FakeDeck B = new("B", 1);
        public float Crossfader;
        public readonly AutoMix Mix;
        public readonly List<string> Logged = [];
        public readonly List<(Song Song, FakeDeck Deck)> Loads = [];
        public Func<Song, bool> WillLoad = _ => true;
        public Func<Song, (TrackAnalysis? Analysis, double Seconds)> Describe = _ => (Analysed(125), 300);
        public Func<Song, bool> Separated = _ => false;

        public static TrackAnalysis Analysed(double bpm, double seconds = 300) => new(BeatGrid.Constant(bpm, FIRST_BEAT, seconds), -9, 0.9f, AMinor);

        public Rig(int songs = 3)
        {
            (A.Master, B.Master) = (B, A);
            Mix = new AutoMix([A, B], () => Crossfader, value => Crossfader = value, (song, deck) => Load(song, (FakeDeck)deck));
            Mix.Log += Logged.Add;
            var list = Enumerable.Range(1, songs).Select(i => Song($@"C:\Music\{i}.mp3", title: $"Song {i}")).ToList();
            foreach (var song in list)
                song.Duration = TimeSpan.FromSeconds(300);
            Mix.Open("Set", list);
        }

        void Load(Song song, FakeDeck deck)
        {
            Loads.Add((song, deck));
            if (!WillLoad(song))
            {
                deck.Fail(song.Path);
                return;
            }
            var (analysis, seconds) = Describe(song);
            (deck.FilePath, deck.Analysis, deck.Duration, deck.Seconds, deck.Levels) = (song.Path, analysis, TimeSpan.FromSeconds(seconds), 0, Beats(analysis?.Bpm ?? 125));
            deck.HasStems = Separated(song);
            Array.Fill(deck.Stems, 1f);
        }

        /// <summary>
        /// Runs for <paramref name="seconds"/> in fortieths of a second, the decks moving on as the audio would.
        /// </summary>
        public void Run(double seconds)
        {
            const double STEP = 0.025;
            for (var t = 0.0; t < seconds; t += STEP)
            {
                foreach (var deck in new[] { A, B })
                {
                    if (!deck.IsPlaying)
                        continue;
                    deck.Seconds += STEP * (1 + deck.Tempo);
                    if (deck.Seconds >= deck.Duration.TotalSeconds)
                        (deck.IsPlaying, deck.Seconds) = (false, deck.Duration.TotalSeconds);
                }
                Mix.Update(STEP);
            }
        }

        public Rig Started()
        {
            Assert.Null(Mix.Start());
            Mix.Update(0.025);
            return this;
        }
    }

    [Fact]
    public void Ordering_for_mixing_leaves_what_s_played_and_playing_and_orders_what_s_to_come_after_it()
    {
        static Song Keyed(string title, int pitch, int energy)
        {
            var song = Song($@"C:\Music\{title}.mp3", title: title);
            (song.Duration, song.Analysis) = (TimeSpan.FromSeconds(300), new TrackAnalysis(BeatGrid.Constant(125, FIRST_BEAT, 300), -9, 0.9f, new MusicalKey(pitch, true), energy));
            return song;
        }
        var rig = new Rig();
        // A minor (8A) first, then D# minor (2A) that clashes, E minor (9A) and B minor (10A).
        rig.Mix.Open("Set", [Keyed("8A", 9, 6), Keyed("2A", 3, 6), Keyed("10A", 11, 8), Keyed("9A", 4, 7)]);
        rig.Started();

        var before = rig.Mix.Order(SongOrder.Mixing);

        Assert.Equal(["8A", "9A", "10A", "2A"], rig.Mix.Songs.Select(song => song.Title));
        rig.Mix.PutBack(before!);
        Assert.Equal(["8A", "2A", "10A", "9A"], rig.Mix.Songs.Select(song => song.Title));
    }

    [Fact]
    public void Ordering_for_mixing_needs_two_songs_still_to_come()
    {
        var rig = new Rig(songs: 2).Started();
        rig.Run(1);

        Assert.Null(rig.Mix.Order(SongOrder.Title));
    }

    [Fact]
    public void Hot_cues_are_suggested_at_the_start_drop_breakdown_second_drop_and_outro()
    {
        // At 120 BPM a bar's two seconds: sparse bass for the first 16 bars, a breakdown in bars 48 to 56, and from 120.
        var song = Song_(120, AMinor, duration: 260, levels: (start, end) =>
        {
            var middle = (start + end) / 2;
            var sparse = middle < 32 || (middle >= 96 && middle < 112) || middle >= 240;
            return new BandLevels(1, sparse ? 0.2f : 1f, 0.5f, 0.3f);
        });

        var cues = TransitionPlanner.CuePoints(song);

        Assert.Equal(["Start", "Drop", "Breakdown", "Drop 2", "Outro"], cues.Select(cue => cue.Name));
        Assert.Equal([0.1, 32.1, 96.1, 112.1, 240.1], cues.Select(cue => Math.Round(cue.At, 1)));
    }

    [Fact]
    public void A_song_full_all_through_gets_only_its_start()
    {
        var song = Song_(120, AMinor, duration: 260, levels: (_, _) => new BandLevels(1, 1, 0.5f, 0.3f));

        Assert.Equal(["Start"], TransitionPlanner.CuePoints(song).Select(cue => cue.Name));
    }

    [Theory]
    [InlineData("23:30", "2026-11-22 23:30")]
    [InlineData("9:05", "2026-11-23 09:05")]
    [InlineData("+45", "2026-11-22 22:45")]
    [InlineData(" ", null)]
    public void An_end_time_is_a_time_of_day_tomorrow_if_it_s_gone_or_minutes_from_now(string typed, string? end)
    {
        var now = new DateTime(2026, 11, 22, 22, 0, 0);
        Assert.True(AutoMix.TryParseEnd(typed, now, out var parsed));
        Assert.Equal(end is null ? null : DateTime.Parse(end, System.Globalization.CultureInfo.InvariantCulture), parsed);
        Assert.False(AutoMix.TryParseEnd("soon", now, out _));
    }

    static MixPlan PlanOf(Rig rig)
    {
        for (var i = 0; i < 600 && rig.Mix.Plan is null; i++)
            rig.Run(0.5);
        return rig.Mix.Plan!;
    }

    [Fact]
    public void Running_over_its_end_time_it_mixes_each_song_out_sooner()
    {
        var now = new DateTime(2026, 11, 22, 22, 0, 0);
        var free = new Rig().Started();
        var timed = new Rig();
        timed.Mix.Now = () => now;
        timed.Started();
        // Three five-minute songs in ten minutes: about a minute and a half over, shared between them.
        timed.Mix.EndAt = now.AddMinutes(10);
        Assert.True(timed.Mix.Over > 60);

        var (freePlan, timedPlan) = (PlanOf(free), PlanOf(timed));

        Assert.True(timedPlan.StartAt < freePlan.StartAt - 20, $"{timedPlan.StartAt} against {freePlan.StartAt}");
    }

    [Fact]
    public void Far_over_its_end_time_it_leaves_out_songs_from_the_end()
    {
        var now = new DateTime(2026, 11, 22, 22, 0, 0);
        var rig = new Rig(songs: 5);
        rig.Mix.Now = () => now;
        rig.Started();
        // Twenty-five minutes of songs in six: even halving them all isn't enough.
        rig.Mix.EndAt = now.AddMinutes(6);
        var logged = rig.Logged.Count;

        PlanOf(rig);

        Assert.True(rig.Mix.Songs.Count < 5);
        Assert.Contains(rig.Logged.Skip(logged), line => line.StartsWith("Left out the last"));
    }

    [Fact]
    public void Playing_puts_the_first_song_on_deck_A_with_the_mixer_set_straight()
    {
        var rig = new Rig();
        (rig.Crossfader, rig.A.Low, rig.B.Filter) = (0.7f, -0.5f, 0.4f);

        rig.Started();

        Assert.Equal(0, rig.Crossfader);
        Assert.Equal(0, rig.A.Low);
        Assert.Equal(0, rig.B.Filter);
        Assert.Equal(1, rig.A.Volume);
        Assert.Equal(1, rig.B.Volume);
        Assert.Equal(rig.Mix.Songs[0], rig.Loads[0].Song);
        Assert.Equal(rig.A, rig.Loads[0].Deck);
        Assert.True(rig.A.IsPlaying);
        Assert.Equal(0, rig.Mix.CurrentIndex);
    }

    [Fact]
    public void It_won_t_start_over_a_deck_being_heard()
    {
        var rig = new Rig();
        rig.B.IsAudible = true;

        Assert.Contains("Deck B", rig.Mix.Start());
        Assert.False(rig.Mix.IsRunning);
        Assert.Empty(rig.Loads);
    }

    [Fact]
    public void The_next_song_goes_on_the_other_deck_straight_away()
    {
        var rig = new Rig().Started();
        rig.Run(0.1);

        Assert.Equal(rig.Mix.Songs[1], rig.Loads[1].Song);
        Assert.Equal(rig.B, rig.Loads[1].Deck);
        Assert.False(rig.B.IsPlaying);
    }

    [Fact]
    public void A_transition_hands_over_and_leaves_the_mixer_straight_for_the_next()
    {
        var rig = new Rig(2).Started();
        rig.Run(300);

        Assert.Equal(1, rig.Mix.CurrentIndex);
        Assert.Equal(1, rig.Crossfader);
        Assert.True(rig.B.IsPlaying);
        Assert.False(rig.A.IsPlaying);
        Assert.Equal(0, rig.A.Low);
        Assert.Equal(0, rig.B.Low);
        Assert.Equal(0, rig.A.Tempo);
        Assert.True(rig.B.Syncs >= 2);
        Assert.True(rig.B.Follows > 100);
        Assert.True(rig.B.LetGo > 0);
    }

    [Fact]
    public void A_new_song_that_starts_a_beat_out_is_put_back_on_its_bar_before_it_s_heard()
    {
        var rig = new Rig(2).Started();
        var plan = PlanOf(rig);
        rig.B.Seconds += 60.0 / 125;
        while (!rig.B.IsPlaying)
            rig.Run(0.025);

        var (outGrid, inGrid) = (rig.A.Analysis!.Grid, rig.B.Analysis!.Grid);
        var expected = inGrid.BeatNumberAt(plan.IncomingStart) + outGrid.BeatNumberAt(rig.A.Seconds) - outGrid.BeatNumberAt(plan.StartAt);
        Assert.True(Math.Abs(inGrid.BeatNumberAt(rig.B.Seconds) - expected) < 0.1);
        rig.Run(300);
        Assert.Equal(1, rig.Mix.CurrentIndex);
    }

    [Fact]
    public void Decks_take_turns()
    {
        var rig = new Rig().Started();
        rig.Run(600);

        Assert.Equal(2, rig.Mix.CurrentIndex);
        Assert.Equal([rig.A, rig.B, rig.A], rig.Loads.Select(load => load.Deck));
        Assert.Equal(0, rig.Crossfader);
    }

    [Fact]
    public void The_new_song_glides_back_to_its_own_tempo()
    {
        var rig = new Rig(2);
        rig.Describe = song => (Rig.Analysed(song == rig.Mix.Songs[0] ? 125 : 122), 300);
        rig.Started();
        while (rig.Mix.CurrentIndex == 0)
            rig.Run(1);
        var matched = rig.B.Tempo;
        Assert.True(matched > 0.01);

        rig.Run(10);
        Assert.InRange(rig.B.Tempo, 0.0001, matched);

        rig.Run(60);
        Assert.Equal(0, rig.B.Tempo);
    }

    [Fact]
    public void An_echo_out_uses_the_old_deck_s_echo_and_puts_it_back()
    {
        var rig = new Rig(2);
        rig.Describe = song => (Rig.Analysed(song == rig.Mix.Songs[0] ? 125 : 100), 300);
        rig.Started();
        var sawEcho = false;
        while (rig.Mix.CurrentIndex == 0)
        {
            rig.Run(0.5);
            sawEcho |= rig.A.Echo;
        }

        Assert.True(sawEcho);
        Assert.False(rig.A.Echo);
        Assert.True(rig.B.IsPlaying);
    }

    [Fact]
    public void An_echo_out_starts_the_new_song_partway_through()
    {
        var rig = new Rig(2);
        rig.Describe = song => (Rig.Analysed(song == rig.Mix.Songs[0] ? 125 : 100), 300);
        rig.Started();
        while (!rig.A.Echo)
            rig.Run(0.025);
        Assert.False(rig.B.IsPlaying);

        rig.Run(3);

        Assert.True(rig.B.IsPlaying);
        Assert.Equal(0, rig.Mix.CurrentIndex);
    }

    [Fact]
    public void The_last_song_plays_out_and_it_finishes()
    {
        var rig = new Rig(1).Started();
        rig.Run(301);

        Assert.False(rig.Mix.IsRunning);
        Assert.Equal("Finished", rig.Mix.Status);
    }

    [Fact]
    public void A_song_that_won_t_load_is_passed_over()
    {
        var rig = new Rig();
        rig.WillLoad = song => song != rig.Mix.Songs[1];
        rig.Started();
        rig.Run(300);

        Assert.Equal(2, rig.Mix.CurrentIndex);
        Assert.Contains(rig.Logged, line => line.Contains("Song 2"));
    }

    [Fact]
    public void A_last_song_that_won_t_load_leaves_the_one_before_to_play_out()
    {
        var rig = new Rig(2);
        rig.WillLoad = song => song != rig.Mix.Songs[1];
        rig.Started();
        rig.Run(1);
        Assert.Equal(2, rig.Loads.Count);

        rig.Run(300);

        Assert.False(rig.Mix.IsRunning);
        Assert.Equal("Finished", rig.Mix.Status);
    }

    [Fact]
    public void When_no_songs_will_load_it_says_so()
    {
        var rig = new Rig(2);
        rig.WillLoad = _ => false;
        Assert.Null(rig.Mix.Start());
        rig.Run(0.2);

        Assert.False(rig.Mix.IsRunning);
    }

    [Fact]
    public void Pausing_stops_the_mixing_with_the_song_playing_on_and_play_carries_on_from_it()
    {
        var rig = new Rig(3).Started();
        rig.Run(5);

        rig.Mix.Stop("Paused");
        rig.A.IsAudible = true;
        rig.Run(10);

        Assert.True(rig.A.IsPlaying);
        Assert.False(rig.Mix.IsRunning);

        Assert.Null(rig.Mix.Start());
        rig.Run(1);

        Assert.True(rig.Mix.IsRunning);
        Assert.True(rig.A.IsPlaying);
        Assert.Equal(0, rig.Mix.CurrentIndex);
        Assert.Equal(rig.Mix.Songs[1], rig.Loads[^1].Song);
        Assert.Equal(rig.B, rig.Loads[^1].Deck);
    }

    [Fact]
    public void Play_won_t_carry_on_over_a_song_it_didn_t_leave_playing()
    {
        var rig = new Rig(3).Started();
        rig.Run(5);
        rig.Mix.Stop("Paused");
        rig.A.IsAudible = rig.B.IsAudible = true;

        Assert.Contains("Deck", rig.Mix.Start());
        Assert.False(rig.Mix.IsRunning);
    }

    public static TheoryData<string> Interference =>
        new() { "crossfader", "fader", "eq", "filter", "tempo", "pause", "seek", "load", "other deck playing" };

    [Theory]
    [MemberData(nameof(Interference))]
    public void Anything_moved_by_hand_stops_it_with_the_music_playing(string what)
    {
        var rig = new Rig().Started();
        rig.Run(5);

        switch (what)
        {
            case "crossfader":
                rig.Crossfader = 0.3f;
                break;
            case "fader":
                rig.A.Volume = 0.6f;
                break;
            case "eq":
                rig.B.High = -0.4f;
                break;
            case "filter":
                rig.A.Filter = 0.2f;
                break;
            case "tempo":
                rig.A.Tempo = 0.02;
                break;
            case "pause":
                rig.A.Pause();
                break;
            case "seek":
                rig.A.Seconds += 20;
                break;
            case "load":
                rig.B.FilePath = @"C:\Music\other.mp3";
                break;
            case "other deck playing":
                rig.B.Play();
                break;
        }
        rig.Run(0.05);

        Assert.False(rig.Mix.IsRunning);
        Assert.Equal("You took over", rig.Mix.Status);
        Assert.Equal(what != "pause", rig.A.IsPlaying);
    }

    [Fact]
    public void Left_alone_a_long_run_is_never_taken_for_interference()
    {
        var rig = new Rig().Started();
        rig.Run(850);

        Assert.DoesNotContain(rig.Logged, line => line.Contains("took over"));
    }

    [Fact]
    public void Stopping_puts_the_decks_key_lock_back()
    {
        var rig = new Rig();
        (rig.A.KeyLocked, rig.B.KeyLocked) = (false, true);
        rig.Started();
        Assert.True(rig.A.KeyLocked);

        rig.Mix.Stop("Stopped");

        Assert.False(rig.A.KeyLocked);
        Assert.True(rig.B.KeyLocked);
    }

    static Rig FilterSweepReady()
    {
        var rig = new Rig(2);
        rig.Describe = song => (song == rig.Mix.Songs[0] ? Rig.Analysed(125) : new TrackAnalysis(BeatGrid.Constant(126, FIRST_BEAT, 300), -9, 0.9f, DFlatMajor), 300);
        rig.Started();
        Assert.Equal(TransitionKind.FilterSweep, PlanOf(rig).Kind);
        Assert.NotEqual(0, rig.B.Filter);
        Assert.NotEqual(0, rig.B.Tempo);
        Assert.False(rig.B.IsPlaying);
        return rig;
    }

    [Fact]
    public void Stopping_before_a_transition_sets_straight_what_was_ready_for_it()
    {
        var rig = FilterSweepReady();

        rig.Mix.Stop("Stopped");

        Assert.Equal(0, rig.B.Filter);
        Assert.Equal(0, rig.B.Low);
        Assert.Equal(0, rig.B.Tempo);
        Assert.True(rig.A.IsPlaying);
    }

    [Fact]
    public void Taking_over_before_a_transition_sets_straight_what_was_ready_but_keeps_what_was_moved()
    {
        var rig = FilterSweepReady();

        rig.B.High = -0.4f;
        rig.Run(0.05);

        Assert.Equal("You took over", rig.Mix.Status);
        Assert.Equal(0, rig.B.Filter);
        Assert.Equal(-0.4f, rig.B.High);
    }

    [Fact]
    public void The_clock_runs_on_and_the_total_comes_down_once_a_transition_s_planned()
    {
        var rig = new Rig(2);
        Assert.Equal(TimeSpan.Zero, rig.Mix.Elapsed);
        rig.Started();
        rig.Run(10);

        Assert.InRange(rig.Mix.Elapsed.TotalSeconds, 9.9, 10.1);
        Assert.True(rig.Mix.Total.TotalSeconds < 600);
        Assert.True(rig.Mix.Total.TotalSeconds > 300);
    }

    static string Titles(AutoMix mix) => string.Join(" ", mix.Songs.Select(song => song.Title.Replace("Song ", "")));

    static Song Extra(string name) => Song($@"C:\Music\{name}.mp3", title: $"Song {name}");

    [Fact]
    public void Before_it_starts_the_list_can_be_added_to_reordered_and_cut()
    {
        var rig = new Rig(4);

        rig.Mix.Add([Extra("x")], before: 1);
        Assert.Equal("1 x 2 3 4", Titles(rig.Mix));
        rig.Mix.Move([3, 4], 0);
        Assert.Equal("3 4 1 x 2", Titles(rig.Mix));
        // Moving down counts the rows in their old places: before the 2, which is now last.
        rig.Mix.Move([0], 4);
        Assert.Equal("4 1 x 3 2", Titles(rig.Mix));
        Assert.Equal(2, rig.Mix.Remove([1, 2]));
        Assert.Equal("4 3 2", Titles(rig.Mix));
    }

    [Fact]
    public void While_it_runs_what_s_playing_and_loaded_next_stays_put()
    {
        var rig = new Rig(4).Started();
        rig.Run(0.1);

        // Song 1 is playing and song 2 is loaded on deck B, so they stay where they are.
        Assert.Equal(1, rig.Mix.Locked);
        Assert.Equal(0, rig.Mix.Remove([0, 1]));
        rig.Mix.Move([3], 0);
        Assert.Equal("1 2 4 3", Titles(rig.Mix));
        rig.Mix.Add([Extra("x")], before: 0);
        Assert.Equal("1 2 x 4 3", Titles(rig.Mix));

        // And the mix carries on in the new order.
        rig.Run(300);
        Assert.Equal("Song x", rig.Loads[^1].Song.Title);
    }

    [Fact]
    public void Songs_added_to_nothing_make_up_next()
    {
        var mix = new Rig(0).Mix;
        mix.Open("", []);
        mix.Add([Extra("x"), Extra("y")]);
        Assert.Equal(AutoMix.UP_NEXT, mix.Name);
        Assert.Equal("x y", Titles(mix));
    }

    [Fact]
    public void A_song_loaded_by_hand_comes_off_the_list()
    {
        var rig = new Rig(3);
        Assert.Equal("Song 1", rig.Mix.NextWaiting?.Title);
        Assert.True(rig.Mix.TakeLoaded(@"C:\Music\1.mp3"));
        Assert.Equal("2 3", Titles(rig.Mix));
        Assert.False(rig.Mix.TakeLoaded(@"C:\Music\nowhere.mp3"));
    }

    [Fact]
    public void Started_again_after_a_stop_with_nothing_picked_it_starts_from_the_top()
    {
        var rig = new Rig(3).Started();
        rig.Mix.Stop("Stopped");
        rig.A.IsAudible = rig.A.IsPlaying = false;

        Assert.True(rig.Mix.IsWaiting(1));
        Assert.False(rig.Mix.IsWaiting(0));
        Assert.Null(rig.Mix.Start());
        Assert.Equal(0, rig.Mix.CurrentIndex);
        Assert.Equal("Song 1", rig.Loads[^1].Song.Title);
    }

    [Fact]
    public void It_starts_from_the_song_picked()
    {
        var rig = new Rig(3);

        Assert.Null(rig.Mix.Start(1));

        Assert.Equal(1, rig.Mix.CurrentIndex);
        Assert.Equal("Song 2", rig.Loads[^1].Song.Title);
        Assert.Equal(rig.A, rig.Loads[^1].Deck);
    }

    [Fact]
    public void Carrying_on_from_a_song_still_playing_it_mixes_into_the_song_picked_next()
    {
        var rig = new Rig(3).Started();
        rig.Run(5);
        rig.Mix.Stop("Paused");
        rig.A.IsAudible = true;

        Assert.Null(rig.Mix.Start(2));
        rig.Run(1);

        Assert.Equal(0, rig.Mix.CurrentIndex);
        Assert.True(rig.A.IsPlaying);
        Assert.Equal("Song 3", rig.Loads[^1].Song.Title);
        Assert.Equal(rig.B, rig.Loads[^1].Deck);
    }

    [Fact]
    public void A_song_s_intro_and_outro_are_its_sparse_ends_to_the_bar()
    {
        var bar = 4 * 60.0 / 125;
        var (introEnd, outroStart) = TransitionPlanner.Sections(Song_(125, AMinor, levels: Beats(125, introEnd: 80, outroFrom: 220)));

        Assert.InRange(introEnd!.Value, 80 - bar, 80 + bar);
        Assert.InRange(outroStart!.Value, 220 - bar, 220 + bar);
        // Each on a downbeat.
        var grid = BeatGrid.Constant(125, FIRST_BEAT, 300);
        Assert.True(grid.IsBarStart(Math.Round(grid.BeatNumberAt(introEnd.Value))));
        Assert.True(grid.IsBarStart(Math.Round(grid.BeatNumberAt(outroStart.Value))));
    }

    [Fact]
    public void A_song_full_on_from_end_to_end_has_no_intro_or_outro()
    {
        Assert.Equal((null, null), TransitionPlanner.Sections(Song_(125, AMinor)));
        Assert.Equal((null, null), TransitionPlanner.Sections(new MixSong(null, 300, 0, Beats(125))));
    }

    [Fact]
    public void Where_both_songs_have_stems_it_mixes_by_them_and_puts_them_back_after()
    {
        var rig = new Rig(2) { Separated = _ => true }.Started();
        Assert.True(rig.A.WantsStems);
        Assert.True(rig.B.WantsStems);

        var plan = PlanOf(rig);
        Assert.True(plan.Stems);
        Assert.EndsWith("by stems", plan.Description);
        Assert.Equal(0, rig.B.StemLevel(Stem.Vocals));
        Assert.Equal(0, rig.B.StemLevel(Stem.Bass));

        var outWent = false;
        while (rig.Mix.CurrentIndex == 0)
        {
            rig.Run(0.025);
            if (rig.Mix.CurrentIndex != 0)
                break;
            Assert.True(rig.A.StemLevel(Stem.Vocals) == 0 || rig.B.StemLevel(Stem.Vocals) == 0);
            outWent |= rig.A.StemLevel(Stem.Vocals) == 0;
        }

        Assert.True(outWent);
        Assert.True(rig.Mix.IsRunning);
        Assert.All(new[] { rig.A, rig.B }, deck => Assert.Equal([1f, 1f, 1f, 1f], deck.Stems));
        // In steps, not every frame.
        Assert.InRange(rig.A.StemSets + rig.B.StemSets, 4, 40);

        rig.Mix.Stop("Stopped");
        Assert.False(rig.A.WantsStems);
        Assert.False(rig.B.WantsStems);
    }

    [Fact]
    public void Stems_ready_after_the_plan_still_mix_by_them()
    {
        var rig = new Rig(2).Started();
        rig.A.HasStems = true;
        var plan = PlanOf(rig);
        Assert.False(plan.Stems);

        rig.B.HasStems = true;
        rig.Run(0.1);

        Assert.True(rig.Mix.Plan!.Stems);
        Assert.Equal(0, rig.B.StemLevel(Stem.Vocals));
        Assert.True(rig.Mix.IsRunning);
    }

    [Fact]
    public void Without_stems_on_both_it_mixes_by_EQ_alone()
    {
        var rig = new Rig(2) { Separated = song => song.Title == "Song 1" }.Started();

        Assert.False(PlanOf(rig).Stems);
        while (rig.Mix.CurrentIndex == 0)
            rig.Run(0.5);
        Assert.Equal(0, rig.A.StemSets);
    }

    [Fact]
    public void A_stem_turned_down_by_hand_takes_it_over()
    {
        var rig = new Rig(2) { Separated = _ => true }.Started();
        rig.Run(1);

        rig.A.SetStemLevel(Stem.Drums, 0);
        rig.Run(0.025);

        Assert.False(rig.Mix.IsRunning);
        Assert.Equal("You took over", rig.Mix.Status);
    }
}
