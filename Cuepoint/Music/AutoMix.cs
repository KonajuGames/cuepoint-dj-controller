using Cuepoint.Audio;
using Cuepoint.Audio.Analysis;
using Cuepoint.Audio.Stems;

namespace Cuepoint.Music;

/// <summary>
/// What an auto-mix needs of a deck.
/// </summary>
interface IMixDeck
{
    string Name { get; }

    /// <summary>
    /// The crossfader's position for this deck alone: 0 or 1.
    /// </summary>
    float CrossfaderEnd { get; }

    string? FilePath { get; }
    bool IsLoading { get; }
    bool IsPlaying { get; }
    bool IsAudible { get; }
    TimeSpan Position { get; }
    TimeSpan Duration { get; }
    TrackAnalysis? Analysis { get; }
    TimeSpan CuePoint { get; }

    /// <summary>
    /// Where the sections of the song on it start, in seconds, if they're known: for its phrases to be counted from.
    /// </summary>
    IReadOnlyList<double>? SectionStarts { get; }

    double Tempo { get; set; }
    float Volume { get; set; }
    bool KeyLocked { get; set; }
    float Low { get; set; }
    float Mid { get; set; }
    float High { get; set; }
    float Filter { get; set; }

    /// <summary>
    /// Whether the song on it has been separated into its stems, so <see cref="SetStemLevel"/> does something.
    /// </summary>
    bool HasStems { get; }

    /// <summary>
    /// A stem's level, from 0 to 1; 1 while the song has no stems.
    /// </summary>
    float StemLevel(Stem stem);

    void SetStemLevel(Stem stem, float level);

    /// <summary>
    /// Asks for its songs to be separated into stems, or stops asking, for a mix by stems; they're separated as they're
    /// loaded, if there's a stem model to do it with.
    /// </summary>
    bool WantsStems { set; }

    /// <summary>
    /// How loud a stretch of the song on it is.
    /// </summary>
    BandLevels LevelsBetween(double start, double end);

    /// <summary>
    /// Turns its echo on for an echo-out, keeping what it was set to, or off again, putting that back.
    /// </summary>
    void SetEcho(bool on);

    void Play();
    void Pause();
    void Seek(TimeSpan position);

    /// <summary>
    /// Matches its tempo and beat to the other deck's once, the beat <paramref name="beatShift"/> of a beat from it.
    /// </summary>
    bool Sync(double beatShift);

    /// <summary>
    /// Keeps it on the other deck's beat without a jump; call once a frame.
    /// </summary>
    void FollowBeat(double beatShift);

    void StopFollowing();

    /// <summary>
    /// A song couldn't be loaded: its path.
    /// </summary>
    event Action<string>? LoadFailed;
}

/// <summary>
/// A real deck, for an auto-mix.
/// </summary>
sealed class MixDeck : IMixDeck
{
    public Deck Deck { get; }
    (DeckEffect Kind, bool On, float Level, double Beats)? _keptEffect;

    readonly StemPads? _stemPads;
    readonly StructureEditor? _structure;

    public MixDeck(Deck deck, float crossfaderEnd, StemPads? stemPads = null, StructureEditor? structure = null)
    {
        Deck = deck;
        _stemPads = stemPads;
        _structure = structure;
        CrossfaderEnd = crossfaderEnd;
        deck.LoadFailed += (_, path, _) => LoadFailed?.Invoke(path);
    }

    public string Name => Deck.Name;
    public float CrossfaderEnd { get; }
    public string? FilePath => Deck.FilePath;
    public bool IsLoading => Deck.LoadingName is not null;
    public bool IsPlaying => Deck.IsPlaying;
    public bool IsAudible => Deck.IsAudible;
    public TimeSpan Position => Deck.Position;
    public TimeSpan Duration => Deck.Duration;
    public TrackAnalysis? Analysis => Deck.Analysis;
    public TimeSpan CuePoint => Deck.CuePoint;
    public IReadOnlyList<double>? SectionStarts => _structure?.Structure?.Sections.Select(section => section.Start).ToList();

    public double Tempo
    {
        get => Deck.Tempo;
        set => Deck.Tempo = value;
    }

    public float Volume
    {
        get => Deck.Volume;
        set => Deck.Volume = value;
    }

    public bool KeyLocked
    {
        get => Deck.KeyLocked;
        set => Deck.KeyLocked = value;
    }

    public float Low
    {
        get => Deck.Equalizer.Low;
        set => Deck.Equalizer.Low = value;
    }

    public float Mid
    {
        get => Deck.Equalizer.Mid;
        set => Deck.Equalizer.Mid = value;
    }

    public float High
    {
        get => Deck.Equalizer.High;
        set => Deck.Equalizer.High = value;
    }

    public float Filter
    {
        get => Deck.Equalizer.Filter;
        set => Deck.Equalizer.Filter = value;
    }

    public bool HasStems => Deck.HasStems;
    public float StemLevel(Stem stem) => Deck.StemLevel(stem);
    public void SetStemLevel(Stem stem, float level) => Deck.SetStemLevel(stem, level);

    public bool WantsStems
    {
        set
        {
            if (_stemPads is not null)
                _stemPads.ForMix = value;
        }
    }

    public BandLevels LevelsBetween(double start, double end)
    {
        if (Deck.Detail is not { } detail)
            return default;
        var (peak, bass, mids, treble) = detail.Between(start, end);
        return new BandLevels(peak, bass, mids, treble);
    }

    public void SetEcho(bool on)
    {
        var effects = Deck.Effects;
        if (on && _keptEffect is null)
        {
            _keptEffect = (effects.Kind, effects.On, effects.Level, effects.BeatsOf(DeckEffect.Echo));
            effects.Kind = DeckEffect.Echo;
            effects.SetBeats(DeckEffect.Echo, 0.5);
            effects.Level = 0.8f;
            effects.On = true;
        }
        else if (!on && _keptEffect is { } kept)
        {
            effects.On = kept.On;
            effects.Kind = kept.Kind;
            effects.Level = kept.Level;
            effects.SetBeats(DeckEffect.Echo, kept.Beats);
            _keptEffect = null;
        }
    }

    public void Play() => Deck.Play();
    public void Pause() => Deck.Pause();
    public void Seek(TimeSpan position) => Deck.Seek(position);
    public bool Sync(double beatShift) => Deck.Sync(beatShift);
    public void FollowBeat(double beatShift) => Deck.FollowBeat(beatShift);
    public void StopFollowing() => Deck.StopFollowing();

    public event Action<string>? LoadFailed;
}

/// <summary>
/// Plays a list of songs by itself, on two decks: the first on the first deck, then each next one loaded onto the
/// other as soon as that's free, and at a good moment the mixer's worked by hand as a DJ would, from one to the other.
/// <see cref="TransitionPlanner"/> chooses the moment and the kind of transition. Anything moved by anyone else, by
/// mouse, keyboard or controller, stops it where it is, the music playing on: it's noticed by each control not being
/// where it was left. UI thread only; call <see cref="Update"/> once a frame.
/// </summary>
sealed class AutoMix
{
    // How long before the end of a song to settle for what's known, how much notice a transition needs, how long the
    // new song takes to come back to its own tempo, and how close to the end a stopped song counts as having finished.
    const double PLAN_DEADLINE_SECONDS = 25;
    const double NOTICE_SECONDS = 2;
    const int GLIDE_BARS = 16;
    const double NEAR_END_SECONDS = 1;

    // How far off a control or a song's position can be and still be as it was left, and how long after a song
    // starts before its position can be judged.
    const float TOLERANCE = 0.002f;
    const double SEEK_TOLERANCE = 0.3;
    const double SEEK_GRACE_SECONDS = 1;
    const double LONGEST_FRAME_SECONDS = 0.5;

    // How finely a stem's level is moved through a transition: setting one rewrites the song's mix, so it's done in
    // steps rather than every frame.
    const int STEM_STEPS = 8;

    enum Phase
    {
        Stopped,
        LoadingFirst,
        Playing,
        Mixing,
    }

    readonly record struct LeftAs(float Volume, float Low, float Mid, float High, float Filter, double Tempo, string? File, bool Playing, double Position, float Vocals, float Drums, float Bass, float Instruments);

    readonly IReadOnlyList<IMixDeck> _decks;
    readonly Func<float> _getCrossfader;
    readonly Action<float> _setCrossfader;
    readonly Action<Song, IMixDeck> _load;
    readonly Dictionary<IMixDeck, LeftAs> _left = [];
    readonly Dictionary<IMixDeck, bool> _keyLocks = [];
    readonly Dictionary<IMixDeck, string> _loading = [];
    readonly Queue<string> _failed = [];

    float _crossfaderLeft;
    Phase _phase;
    IMixDeck _current;
    IMixDeck _other;
    int _next = -1;
    int _nextToTry;
    bool _nextAsked;
    MixPlan? _plan;

    /// <summary>
    /// The transition planned, for tests.
    /// </summary>
    internal MixPlan? Plan => _plan;
    bool _incomingPlaying;
    bool _resynced;
    bool _currentEnded;
    double _sinceStart;
    double _played;
    double _glideLeft;
    double _glidePerSecond;

    public AutoMix(IReadOnlyList<IMixDeck> decks, Func<float> getCrossfader, Action<float> setCrossfader, Action<Song, IMixDeck> load)
    {
        _decks = decks;
        _getCrossfader = getCrossfader;
        _setCrossfader = setCrossfader;
        _load = load;
        _current = decks[0];
        _other = decks[1];
        foreach (var deck in decks)
            deck.LoadFailed += _failed.Enqueue;
    }

    /// <summary>
    /// What's being mixed, to show.
    /// </summary>
    public string Name { get; private set; } = "";

    public IReadOnlyList<Song> Songs { get; private set; } = [];

    /// <summary>
    /// Which of <see cref="Songs"/> is the main one playing; -1 before it's started.
    /// </summary>
    public int CurrentIndex { get; private set; } = -1;

    public bool IsRunning => _phase != Phase.Stopped;

    /// <summary>
    /// What's happening, to show: the transition under way or coming up, or why it stopped.
    /// </summary>
    public string Status { get; private set; } = "";

    /// <summary>
    /// News for the status line.
    /// </summary>
    public event Action<string>? Log;

    /// <summary>
    /// How long it's been playing.
    /// </summary>
    public TimeSpan Elapsed => TimeSpan.FromSeconds(_played);

    /// <summary>
    /// When the set should end, if it should: each song's mixed out sooner to finish by then, and songs at the end
    /// of the list left out if that's not enough. Null for no end.
    /// </summary>
    public DateTime? EndAt { get; set; }

    /// <summary>
    /// The time now, for <see cref="EndAt"/>; the computer's clock unless a test says otherwise.
    /// </summary>
    public Func<DateTime> Now { get; set; } = () => DateTime.Now;

    /// <summary>
    /// An end time as it's typed: a time of day, as "23:30" (tomorrow if that's gone today), or minutes from
    /// <paramref name="now"/>, as "+45"; blank for none. False if it's none of those.
    /// </summary>
    public static bool TryParseEnd(string text, DateTime now, out DateTime? end)
    {
        end = null;
        text = text.Trim();
        if (text.Length == 0)
            return true;
        if (text[0] == '+' && int.TryParse(text[1..], System.Globalization.CultureInfo.InvariantCulture, out var minutes) && minutes is > 0 and <= 24 * 60)
        {
            end = now.AddMinutes(minutes);
            return true;
        }
        if (TimeOnly.TryParseExact(text, ["H:mm", "HH:mm", "H.mm", "HHmm"], System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var time))
        {
            var today = now.Date + time.ToTimeSpan();
            end = today > now ? today : today.AddDays(1);
            return true;
        }
        return false;
    }

    /// <summary>
    /// The most of a song that's cut to keep to the end time: half of it.
    /// </summary>
    const double MOST_CUT = 0.5;

    /// <summary>
    /// When the list will finish, at the pace it's going.
    /// </summary>
    public DateTime FinishesAt => Now() + (Total - Elapsed);

    /// <summary>
    /// How far past <see cref="EndAt"/> the list would finish, in seconds; none if it's on time, or there's no end.
    /// </summary>
    public double Over => EndAt is { } end ? Math.Max(0, (FinishesAt - end).TotalSeconds) : 0;

    /// <summary>
    /// How many seconds sooner the song playing should be mixed out, to keep to the end time: what's over, shared
    /// across it and the songs still to come, at most <see cref="MOST_CUT"/> of what's left of it.
    /// </summary>
    double PaceCut(double position)
    {
        var over = Over;
        if (over <= 0 || CurrentIndex < 0)
            return 0;
        var songs = Math.Max(1, Songs.Count - CurrentIndex);
        return Math.Min(over / songs, MOST_CUT * Math.Max(0, _current.Duration.TotalSeconds - position));
    }

    /// <summary>
    /// Leaves out songs from the end of the list, while even cutting every song left by as much as it can be wouldn't
    /// end it on time. Returns how many it left out.
    /// </summary>
    int LeaveOutToEndOnTime()
    {
        var left = 0;
        while (Over is > 0 and var over && Songs.Count - 1 > Math.Max(CurrentIndex, Locked) + 1 && over > Songs.Skip(Math.Max(0, CurrentIndex)).Sum(LengthOf) * MOST_CUT)
        {
            Changed([.. Songs.Take(Songs.Count - 1)]);
            left++;
        }
        return left;
    }

    /// <summary>
    /// How long the whole thing will have taken: what's played and what's left, knowing each transition's overlap once
    /// it's been planned.
    /// </summary>
    public TimeSpan Total
    {
        get
        {
            if (CurrentIndex < 0)
                return TimeSpan.FromSeconds(Songs.Sum(LengthOf));
            var rest = Songs.Skip(CurrentIndex + 1).Sum(LengthOf);
            var position = _current.Position.TotalSeconds;
            var left = Math.Max(0, (_plan?.EndAt ?? _current.Duration.TotalSeconds) - position);
            if (_plan is { } plan)
                rest -= Math.Min(rest, plan.IncomingFrom + (plan.EndAt - plan.IncomingAt));
            return TimeSpan.FromSeconds(_played + left + rest);
        }
    }

    static double LengthOf(Song song) => (song.Duration ?? TimeSpan.FromSeconds(song.Analysis?.Grid.Duration ?? 0)).TotalSeconds;

    /// <summary>
    /// What the list is called when songs are added to it before anything's opened: it's a queue to load by hand, or
    /// to mix.
    /// </summary>
    public const string UP_NEXT = "Up next";

    /// <summary>
    /// The last song in the list that can't be moved or taken out, as it's played, playing or loaded to come in next;
    /// -1 while it isn't running, when any can.
    /// </summary>
    public int Locked => !IsRunning ? -1 : Math.Max(CurrentIndex, _nextAsked ? _next : _nextToTry - 1);

    /// <summary>
    /// Whether the song at <paramref name="index"/> is still to come: not played, playing or loaded to come in next.
    /// Before it's started, they all are; once it's stopped, those after where it got to.
    /// </summary>
    public bool IsWaiting(int index) => index > Math.Max(Locked, IsRunning ? -1 : CurrentIndex);

    /// <summary>
    /// Raised whenever the list changes, by an edit or by opening another.
    /// </summary>
    public event Action? SongsChanged;

    /// <summary>
    /// Puts <paramref name="songs"/> in the list before <paramref name="before"/> (at the end if null), though never
    /// ahead of what's playing or loaded next, which it carries on with first.
    /// </summary>
    public void Add(IReadOnlyList<Song> songs, int? before = null)
    {
        if (songs.Count == 0)
            return;
        var at = Math.Clamp(before ?? Songs.Count, Locked + 1, Songs.Count);
        var list = Songs.ToList();
        list.InsertRange(at, songs);
        if (Name.Length == 0)
            Name = UP_NEXT;
        Changed(list);
    }

    /// <summary>
    /// Takes the songs at <paramref name="indices"/> out of the list, but not one that's played, playing or loaded to
    /// come in next. Returns how many it took.
    /// </summary>
    public int Remove(IEnumerable<int> indices)
    {
        var gone = indices.Where(i => i > Locked && i < Songs.Count).ToHashSet();
        if (gone.Count == 0)
            return 0;
        // Where it got to stays with its song, past one taken out ahead of it after a stop.
        if (!IsRunning && CurrentIndex >= 0)
            CurrentIndex -= gone.Count(i => i < CurrentIndex);
        Changed(Songs.Where((_, i) => !gone.Contains(i)).ToList());
        return gone.Count;
    }

    /// <summary>
    /// Moves the songs at <paramref name="indices"/>, in their order, to before the song now at
    /// <paramref name="before"/> (the end for <see cref="Songs"/>' count), keeping clear of those that can't move.
    /// </summary>
    public void Move(IReadOnlyList<int> indices, int before)
    {
        var moving = indices.Where(i => i > Locked && i < Songs.Count).Distinct().Order().ToList();
        if (moving.Count == 0)
            return;
        var at = Math.Clamp(before, Locked + 1, Songs.Count) - moving.Count(i => i < before);
        var list = Songs.Where((_, i) => !moving.Contains(i)).ToList();
        list.InsertRange(Math.Clamp(at, Locked + 1, list.Count), moving.Select(i => Songs[i]));
        Changed(list);
    }

    /// <summary>
    /// The first song still to come, for loading by hand; null if there's none.
    /// </summary>
    public Song? NextWaiting => Enumerable.Range(0, Songs.Count).Where(IsWaiting).Select(i => Songs[i]).FirstOrDefault();

    /// <summary>
    /// Takes the first of the songs still to come at <paramref name="path"/> out of the list, as it's been loaded by
    /// hand. Returns whether there was one.
    /// </summary>
    public bool TakeLoaded(string path)
    {
        var index = Enumerable.Range(0, Songs.Count).FirstOrDefault(i => IsWaiting(i) && string.Equals(Songs[i].Path, path, StringComparison.OrdinalIgnoreCase), -1);
        return index >= 0 && Remove([index]) > 0;
    }

    /// <summary>
    /// Puts the songs still to come in the order <paramref name="how"/> says (see <see cref="MixOrder.Sort"/>): to mix
    /// them in, after the one playing or loaded to come in next, if there is one, or by title, tempo and the rest.
    /// Returns the order they were in, to put back, or null if there weren't two to put in order.
    /// </summary>
    public IReadOnlyList<Song>? Order(SongOrder how, Random? random = null)
    {
        var first = Enumerable.Range(0, Songs.Count).FirstOrDefault(IsWaiting, -1);
        if (first < 0 || Songs.Count - first < 2)
            return null;
        var before = Songs.Skip(first).ToList();
        var after = first > 0 ? Songs[first - 1] : null;
        Changed([.. Songs.Take(first), .. MixOrder.Sort(before, how, after, random)]);
        return before;
    }

    /// <summary>
    /// Puts the songs still to come back in the order <paramref name="order"/> had them, as far as they're still to
    /// come; any not in it keep their places after those that are.
    /// </summary>
    public void PutBack(IReadOnlyList<Song> order)
    {
        var first = Enumerable.Range(0, Songs.Count).FirstOrDefault(IsWaiting, -1);
        if (first < 0)
            return;
        var waiting = Songs.Skip(first).ToList();
        var back = order.Where(waiting.Remove).ToList();
        Changed([.. Songs.Take(first), .. back, .. waiting]);
    }

    void Changed(IReadOnlyList<Song> songs)
    {
        Songs = songs;
        SongsChanged?.Invoke();
    }

    /// <summary>
    /// Makes <paramref name="songs"/> what's to be mixed, from the top. Not while one's running.
    /// </summary>
    public void Open(string name, IReadOnlyList<Song> songs)
    {
        if (IsRunning)
            throw new InvalidOperationException("Auto-Mix is running");
        (Name, CurrentIndex, Status, _played) = (name, -1, "", 0);
        Changed(songs);
    }

    /// <summary>
    /// Starts from the song at <paramref name="from"/>, or the top if that's null: the mixer set straight and that
    /// song on the first deck. If it was stopped with its song still playing, carries on from that instead, leaving it
    /// to play as it is and mixing into the song at <paramref name="from"/> next, or the one after it if that's null.
    /// Returns why it can't, if it can't, leaving everything as it was.
    /// </summary>
    public string? Start(int? from = null)
    {
        if (IsRunning)
            return null;
        if (Songs.Count == 0)
            return "There are no songs to mix";
        if (from is { } at && (at < 0 || at >= Songs.Count))
            from = null;
        var audible = _decks.Where(deck => deck.IsAudible).ToList();
        if (audible is [var still] && still.IsPlaying && CurrentIndex >= 0 && CurrentIndex < Songs.Count && IsLoaded(still, Songs[CurrentIndex]))
        {
            CarryOn(still, from is { } picked && picked != CurrentIndex ? picked : CurrentIndex + 1);
            return null;
        }
        if (audible.Count > 0)
            return $"Deck {audible[0].Name} is playing. Stop it or turn it down first";

        var first = from ?? 0;
        foreach (var deck in _decks)
        {
            deck.Pause();
            _keyLocks[deck] = deck.KeyLocked;
            deck.KeyLocked = true;
            deck.Volume = 1;
            deck.Tempo = 0;
            FlatEq(deck);
            FullStems(deck);
            deck.WantsStems = true;
        }
        (_current, _other) = (_decks[0], _decks[1]);
        _setCrossfader(_current.CrossfaderEnd);
        (CurrentIndex, _next, _nextToTry, _nextAsked, _plan, _incomingPlaying, _resynced, _currentEnded, _played, _glideLeft) = (first, -1, first + 1, false, null, false, false, false, 0, 0);
        _failed.Clear();
        _loading.Clear();
        Status = "Loading the first song";
        _phase = Phase.LoadingFirst;
        LoadOnto(_current, Songs[first]);
        LeaveAsIs();
        return null;
    }

    /// <summary>
    /// Takes up mixing again from the song still playing on <paramref name="deck"/>, where it was stopped: that deck
    /// left as it's playing, the other made ready for the song at <paramref name="next"/>.
    /// </summary>
    void CarryOn(IMixDeck deck, int next)
    {
        (_current, _other) = (deck, _decks.First(other => other != deck));
        _keyLocks[_current] = _current.KeyLocked;
        _other.Pause();
        _keyLocks[_other] = _other.KeyLocked;
        _other.KeyLocked = true;
        _other.Volume = 1;
        _other.Tempo = 0;
        FlatEq(_other);
        FullStems(_other);
        foreach (var each in _decks)
            each.WantsStems = true;
        (_next, _nextToTry, _nextAsked, _plan, _incomingPlaying, _resynced, _currentEnded, _played, _glideLeft, _sinceStart) = (-1, next, false, null, false, false, false, 0, 0, 0);
        _failed.Clear();
        _loading.Clear();
        Status = "";
        _phase = Phase.Playing;
        LeaveAsIs();
        Log?.Invoke($"Auto-Mix: carrying on from {Songs[CurrentIndex].Title}");
    }

    /// <summary>
    /// Stops mixing where it is, whatever's playing playing on, saying <paramref name="why"/>.
    /// </summary>
    public void Stop(string why)
    {
        if (!IsRunning)
            return;
        if (_phase == Phase.Playing && _plan is not null)
            UnreadyNext();
        _phase = Phase.Stopped;
        foreach (var deck in _decks)
        {
            deck.StopFollowing();
            deck.SetEcho(false);
            deck.WantsStems = false;
            if (_keyLocks.TryGetValue(deck, out var locked))
                deck.KeyLocked = locked;
        }
        Status = why;
        Log?.Invoke($"Auto-Mix: {why}");
    }

    /// <summary>
    /// Sets straight what was made ready on the deck to come in, for a transition that hadn't begun: its EQ and filter,
    /// and the tempo it was matched to if it isn't playing yet. Anything moved by hand since is left as it was put.
    /// </summary>
    void UnreadyNext()
    {
        var deck = _other;
        if (!_left.TryGetValue(deck, out var left))
            return;
        static bool AsLeft(float now, float was) => MathF.Abs(now - was) <= TOLERANCE;
        if (AsLeft(deck.Low, left.Low))
            deck.Low = 0;
        if (AsLeft(deck.Mid, left.Mid))
            deck.Mid = 0;
        if (AsLeft(deck.High, left.High))
            deck.High = 0;
        if (AsLeft(deck.Filter, left.Filter))
            deck.Filter = 0;
        if (AsLeft(deck.StemLevel(Stem.Vocals), left.Vocals))
            SetStem(deck, Stem.Vocals, 1);
        if (AsLeft(deck.StemLevel(Stem.Bass), left.Bass))
            SetStem(deck, Stem.Bass, 1);
        if (!deck.IsPlaying && Math.Abs(deck.Tempo - left.Tempo) <= TOLERANCE)
            deck.Tempo = 0;
    }

    public void Update(double elapsed)
    {
        if (!IsRunning)
            return;
        if (TakenOver(elapsed))
        {
            Stop("You took over");
            return;
        }
        HandleFailures();
        if (IsRunning)
            Step(elapsed);
        if (IsRunning)
            LeaveAsIs();
    }

    void Step(double elapsed)
    {
        _sinceStart += elapsed;
        if (_decks.Any(deck => deck.IsPlaying))
            _played += elapsed;
        switch (_phase)
        {
            case Phase.LoadingFirst:
                if (IsLoaded(_current, Songs[CurrentIndex]))
                {
                    _current.Play();
                    _sinceStart = 0;
                    _phase = Phase.Playing;
                    Status = "";
                }
                break;
            case Phase.Playing:
                StepPlaying(elapsed);
                break;
            case Phase.Mixing:
                StepMixing();
                break;
        }
    }

    bool IsLoaded(IMixDeck deck, Song song) => !deck.IsLoading && string.Equals(deck.FilePath, song.Path, StringComparison.OrdinalIgnoreCase);

    bool NextIsReady => _nextAsked && IsLoaded(_other, Songs[_next]);

    bool HasNext => _nextAsked || _nextToTry < Songs.Count;

    void LoadOnto(IMixDeck deck, Song song)
    {
        _loading[deck] = song.Path;
        _load(song, deck);
    }

    void StepPlaying(double elapsed)
    {
        var position = _current.Position.TotalSeconds;
        Glide(elapsed);

        if (!_nextAsked && _nextToTry < Songs.Count)
        {
            (_next, _nextAsked) = (_nextToTry, true);
            LoadOnto(_other, Songs[_next]);
        }

        if (_plan is null && NextIsReady && (_current.Analysis is not null && _other.Analysis is not null || _current.Duration.TotalSeconds - position <= PLAN_DEADLINE_SECONDS || _currentEnded))
            MakePlan(position);

        if (_currentEnded)
        {
            // It's run out with nothing lined up: straight on to the next, once there is one.
            if (NextIsReady)
                Cut();
            else if (!HasNext)
                Stop("Finished");
            return;
        }

        if (_plan is null)
            return;
        MixByStemsIfReady();
        var plan = _plan!;
        Status = $"Next: {plan.Description} in {Clock(Math.Max(0, plan.StartAt - position))}";

        StartIncomingIfDue(plan, position);
        KeepOnBar(plan, position);

        // Once more just before it's heard, as the deck going out may have been gliding when it started.
        if (_incomingPlaying && plan.BeatMatched && !_resynced && position >= plan.StartAt - 60 / (_current.Analysis?.Grid.MainBpm ?? 120))
        {
            _other.Sync(plan.BeatShift);
            _resynced = true;
        }
        Follow(plan);

        if (position >= plan.StartAt)
        {
            _phase = Phase.Mixing;
            Status = plan.Description;
            if (TransitionPlanner.At(plan.Kind, 0).Echo)
                _current.SetEcho(true);
        }
    }

    /// <summary>
    /// Starts the new song when it's time: before the transition if its beats are to be lined up, partway through for
    /// an echo-out.
    /// </summary>
    void StartIncomingIfDue(MixPlan plan, double position)
    {
        if (_incomingPlaying || position < plan.IncomingAt)
            return;
        _glideLeft = 0;
        _other.Play();
        _incomingPlaying = true;
        _sinceStart = 0;
        if (plan.BeatMatched)
            _other.Sync(plan.BeatShift);
    }

    /// <summary>
    /// Puts the new song back on the right beat of its bar, while it's still not heard, if it's slipped a whole beat or
    /// more from where the plan has it (as starting it a frame late, or a hitch, can do): holding it on the old song's
    /// beat only keeps it to the nearest beat, and its bars and phrases are to fall on the old song's.
    /// </summary>
    void KeepOnBar(MixPlan plan, double position)
    {
        if (!_incomingPlaying || !plan.BeatMatched || position >= plan.StartAt || _current.Analysis?.Grid is not { } outGrid || _other.Analysis?.Grid is not { } inGrid)
            return;
        // Counted in the shorter of the two songs' beats, as the beat's held, and from where it's held, a little off
        // the old song's beat as the plan may have it.
        var ratio = Deck.MasterBeatsPerBeat(inGrid.MainBpm, outGrid.MainBpm);
        var units = Math.Max(ratio, 1);
        var expected = inGrid.BeatNumberAt(plan.IncomingStart) + (outGrid.BeatNumberAt(position) - outGrid.BeatNumberAt(plan.StartAt)) / ratio;
        var actual = inGrid.BeatNumberAt(_other.Position.TotalSeconds);
        var off = Math.Round((actual - expected) * units - plan.BeatShift);
        if (off == 0)
            return;
        _other.Seek(TimeSpan.FromSeconds(inGrid.TimeOfBeat(actual - off / units)));
        _other.Sync(plan.BeatShift);
        _sinceStart = 0;
    }

    /// <summary>
    /// Holds the new song on the old one's beat, from when it starts until it's taken over.
    /// </summary>
    void Follow(MixPlan plan)
    {
        if (_incomingPlaying && plan.BeatMatched)
            _other.FollowBeat(plan.BeatShift);
    }

    void MakePlan(double position)
    {
        if (LeaveOutToEndOnTime() is > 0 and var leftOut)
            Log?.Invoke($"Left out the last {(leftOut == 1 ? "song" : $"{leftOut} songs")} of {Name} to end at {EndAt:HH:mm}");
        var plan = TransitionPlanner.Plan(Describe(_current), Describe(_other), position + NOTICE_SECONDS, PaceCut(position));
        plan = plan with { Stems = TransitionPlanner.SwapsStems(plan.Kind) && BothHaveStems };
        _plan = plan;
        _other.Seek(TimeSpan.FromSeconds(plan.IncomingFrom));
        if (plan.BeatMatched)
            _other.Sync(plan.BeatShift);
        else
            _other.Tempo = 0;
        Apply(plan, 0);
        _setCrossfader(_current.CrossfaderEnd);
    }

    /// <summary>
    /// Whether both songs have their stems now, so a transition can be mixed by them.
    /// </summary>
    bool BothHaveStems => _current.HasStems && _other.HasStems;

    /// <summary>
    /// Has the transition coming up mixed by stems, if it can be and both songs have them now, as the new song's may
    /// only be ready after the transition's been planned: its vocals and bass held back from then on.
    /// </summary>
    void MixByStemsIfReady()
    {
        if (_plan is not { Stems: false } plan || !TransitionPlanner.SwapsStems(plan.Kind) || !BothHaveStems)
            return;
        _plan = plan with { Stems = true };
        Apply(_plan, 0);
        Log?.Invoke($"Auto-Mix: mixing into {Songs[_next].Title} by stems");
    }

    static MixSong Describe(IMixDeck deck) => new(deck.Analysis, deck.Duration.TotalSeconds, deck.CuePoint.TotalSeconds, deck.LevelsBetween, deck.SectionStarts);

    void StepMixing()
    {
        var plan = _plan!;
        var position = _current.Position.TotalSeconds;
        StartIncomingIfDue(plan, position);
        Follow(plan);
        var progress = (position - plan.StartAt) / (plan.EndAt - plan.StartAt);
        Status = $"{plan.Description}, {Math.Clamp(progress, 0, 1) * 100:0}%";
        Apply(plan, progress);
        if (progress >= 1 || _currentEnded)
            Finish();
    }

    void Apply(MixPlan plan, double progress)
    {
        var moves = TransitionPlanner.At(plan.Kind, progress, plan.Stems);
        _setCrossfader(_current.CrossfaderEnd + (_other.CrossfaderEnd - _current.CrossfaderEnd) * moves.Crossfade);
        (_current.Low, _current.Mid, _current.High, _current.Filter) = (moves.OutLow, moves.OutMid, moves.OutHigh, moves.OutFilter);
        (_other.Low, _other.Filter) = (moves.InLow, moves.InFilter);
        if (!plan.Stems)
            return;
        SetStem(_current, Stem.Vocals, moves.OutVocals);
        SetStem(_current, Stem.Bass, moves.OutBass);
        SetStem(_other, Stem.Vocals, moves.InVocals);
        SetStem(_other, Stem.Bass, moves.InBass);
    }

    /// <summary>
    /// The new song has taken over: the old one stopped and set straight for its next turn, the new one eased back to
    /// its own tempo.
    /// </summary>
    void Finish()
    {
        var old = _current;
        if (!_incomingPlaying)
            _other.Play();
        _other.StopFollowing();
        _sinceStart = 0;
        old.Pause();
        old.SetEcho(false);
        old.Tempo = 0;
        FlatEq(old);
        FlatEq(_other);
        FullStems(old);
        FullStems(_other);
        _setCrossfader(_other.CrossfaderEnd);
        SwapDecks();
        if (_current.Analysis?.Grid is { } grid && Math.Abs(_current.Tempo) > 1e-4)
        {
            _glideLeft = GLIDE_BARS * BeatGrid.BEATS_PER_BAR * 60 / grid.MainBpm;
            _glidePerSecond = _current.Tempo / _glideLeft;
        }
    }

    /// <summary>
    /// Straight to the next song, without a transition, as the last ran out before one could be begun.
    /// </summary>
    void Cut()
    {
        _other.StopFollowing();
        _current.Pause();
        FlatEq(_current);
        FlatEq(_other);
        FullStems(_current);
        FullStems(_other);
        if (!_incomingPlaying)
            _other.Play();
        _setCrossfader(_other.CrossfaderEnd);
        _sinceStart = 0;
        SwapDecks();
    }

    void SwapDecks()
    {
        (_current, _other) = (_other, _current);
        CurrentIndex = _next;
        (_next, _nextToTry, _nextAsked, _plan, _incomingPlaying, _resynced, _currentEnded) = (-1, CurrentIndex + 1, false, null, false, false, false);
        _phase = Phase.Playing;
        Status = "";
        Log?.Invoke($"Auto-Mix: playing {Songs[CurrentIndex].Title} ({CurrentIndex + 1} of {Songs.Count})");
    }

    void Glide(double elapsed)
    {
        if (_glideLeft <= 0)
            return;
        var step = Math.Min(elapsed, _glideLeft);
        _glideLeft -= step;
        _current.Tempo = _glideLeft <= 0 ? 0 : _current.Tempo - _glidePerSecond * step;
    }

    /// <summary>
    /// A song that wouldn't load is passed over.
    /// </summary>
    void HandleFailures()
    {
        while (_failed.TryDequeue(out var path))
        {
            var which = _phase == Phase.LoadingFirst ? CurrentIndex : _next;
            if (which < 0 || !string.Equals(Songs[which].Path, path, StringComparison.OrdinalIgnoreCase))
                continue;
            Log?.Invoke($"Auto-Mix: passed over {Songs[which].Title}, which wouldn't load");
            if (_phase != Phase.LoadingFirst)
                (_next, _nextToTry, _nextAsked) = (-1, which + 1, false);
            else if (which + 1 < Songs.Count)
            {
                (CurrentIndex, _nextToTry) = (which + 1, which + 2);
                LoadOnto(_current, Songs[CurrentIndex]);
            }
            else
            {
                Stop("None of the songs would load");
                return;
            }
        }
    }

    /// <summary>
    /// Whether anything isn't as it was left at the end of the last frame, so someone else has moved it. Notes whether
    /// the main song has simply come to its end.
    /// </summary>
    bool TakenOver(double elapsed)
    {
        if (MathF.Abs(_getCrossfader() - _crossfaderLeft) > TOLERANCE)
            return true;
        foreach (var deck in _decks)
        {
            if (!_left.TryGetValue(deck, out var left))
                continue;
            if (
                MathF.Abs(deck.Volume - left.Volume) > TOLERANCE
                || MathF.Abs(deck.Low - left.Low) > TOLERANCE
                || MathF.Abs(deck.Mid - left.Mid) > TOLERANCE
                || MathF.Abs(deck.High - left.High) > TOLERANCE
                || MathF.Abs(deck.Filter - left.Filter) > TOLERANCE
                || Math.Abs(deck.Tempo - left.Tempo) > TOLERANCE
                || MathF.Abs(deck.StemLevel(Stem.Vocals) - left.Vocals) > TOLERANCE
                || MathF.Abs(deck.StemLevel(Stem.Drums) - left.Drums) > TOLERANCE
                || MathF.Abs(deck.StemLevel(Stem.Bass) - left.Bass) > TOLERANCE
                || MathF.Abs(deck.StemLevel(Stem.Instruments) - left.Instruments) > TOLERANCE
            )
                return true;

            var loadedOurs = _loading.TryGetValue(deck, out var ours) && string.Equals(deck.FilePath, ours, StringComparison.OrdinalIgnoreCase);
            if (!string.Equals(deck.FilePath, left.File, StringComparison.OrdinalIgnoreCase) && !loadedOurs)
                return true;
            if (deck.IsPlaying && !left.Playing)
                return true;
            if (!deck.IsPlaying && left.Playing)
            {
                if (left.Position < deck.Duration.TotalSeconds - NEAR_END_SECONDS)
                    return true;
                if (deck == _current)
                    _currentEnded = true;
            }

            // Moved to somewhere else in the song: not as far on as the time gone by says.
            if (deck.IsPlaying && left.Playing && _sinceStart >= SEEK_GRACE_SECONDS && elapsed < LONGEST_FRAME_SECONDS)
            {
                var moved = deck.Position.TotalSeconds - left.Position;
                if (Math.Abs(moved - elapsed * (1 + deck.Tempo)) > SEEK_TOLERANCE)
                    return true;
            }
        }
        return false;
    }

    void LeaveAsIs()
    {
        _crossfaderLeft = _getCrossfader();
        foreach (var deck in _decks)
            _left[deck] = new LeftAs(
                deck.Volume,
                deck.Low,
                deck.Mid,
                deck.High,
                deck.Filter,
                deck.Tempo,
                deck.FilePath,
                deck.IsPlaying,
                deck.Position.TotalSeconds,
                deck.StemLevel(Stem.Vocals),
                deck.StemLevel(Stem.Drums),
                deck.StemLevel(Stem.Bass),
                deck.StemLevel(Stem.Instruments)
            );
    }

    static void FlatEq(IMixDeck deck) => (deck.Low, deck.Mid, deck.High, deck.Filter) = (0, 0, 0, 0);

    static void FullStems(IMixDeck deck)
    {
        foreach (var stem in Enum.GetValues<Stem>())
            SetStem(deck, stem, 1);
    }

    /// <summary>
    /// Moves a stem to the step nearest <paramref name="level"/>, if the song has stems and it isn't there already.
    /// </summary>
    static void SetStem(IMixDeck deck, Stem stem, float level)
    {
        var stepped = MathF.Round(level * STEM_STEPS) / STEM_STEPS;
        if (deck.HasStems && MathF.Abs(deck.StemLevel(stem) - stepped) > TOLERANCE)
            deck.SetStemLevel(stem, stepped);
    }

    static string Clock(double seconds) => $"{(int)(seconds / 60)}:{(int)(seconds % 60):00}";
}
