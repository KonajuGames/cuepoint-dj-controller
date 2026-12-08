namespace Cuepoint.Audio;

/// <summary>
/// The effects a deck has, one at a time.
/// </summary>
enum DeckEffect
{
    /// <summary>
    /// Repeats of the sound, a number of beats apart, each quieter.
    /// </summary>
    Echo,

    /// <summary>
    /// The sound in a large room.
    /// </summary>
    Reverb,

    /// <summary>
    /// A sweeping, jet-like comb, as a very short delay moving to and fro: once each number of beats.
    /// </summary>
    Flanger,

    /// <summary>
    /// The sound chopped on and off in time with the beat: on for the first half of each number of beats, off for the
    /// second.
    /// </summary>
    Gate,

    /// <summary>
    /// The sound made rough and lo-fi, with fewer bits and fewer samples.
    /// </summary>
    Crusher,
}

/// <summary>
/// A deck's effect unit, as on a DJ mixer, or the whole mix's: one effect at a time (<see cref="Kind"/>), switched
/// <see cref="On"/>, at a <see cref="Level"/>, and for echo, flanger and gate a length in beats (<see cref="Beats"/>)
/// timed by the tempo (<see cref="BeatSeconds"/>, set once a frame) and kept on the beat (<see cref="BeatPosition"/>).
/// Echo and reverb ring on when switched off, as their repeats and tail fade out naturally; the others fade out at
/// once. Set from the UI thread; the audio is processed on SDL_mixer's
/// audio thread by <see cref="Process"/>, which eases every change in, so nothing clicks.
/// </summary>
/// <remarks>
/// The echo is a delay line fed back on itself; changing its length glides there, bending the repeats' pitch as a
/// tape echo would. The reverb is Freeverb (Jezar at Dreampoint's public domain design): eight damped comb filters in
/// parallel, then four all-passes in series, for each channel, the right's a little longer than the left's for width.
/// The flanger reads a delay of a millisecond or so to a few, swept by a slow sine and fed back, mixed with the sound.
/// The gate opens and closes over a few milliseconds, so its edges don't click; the crusher holds each sample for a
/// few and rounds it to fewer levels, more of both the higher the level.
/// </remarks>
sealed unsafe class DeckEffects
{
    /// <summary>
    /// The lengths in beats there are to choose from, for echo and flanger.
    /// </summary>
    public static readonly IReadOnlyList<double> BeatLengths = [1.0 / 8, 1.0 / 4, 1.0 / 2, 3.0 / 4, 1, 2, 4, 8, 16];

    /// <summary>
    /// The longest echo, in seconds, whatever the beats and tempo ask for.
    /// </summary>
    public const double MAX_ECHO_SECONDS = 4;

    const float ECHO_FEEDBACK = 0.55f;
    const float FLANGER_FEEDBACK = 0.55f;
    const double FLANGER_MIN_MS = 0.6;
    const double FLANGER_MAX_MS = 4.5;

    // How long switching on or off, or a change of level, takes to ease in; and how long an echo takes to glide to
    // a new length.
    const double RAMP_SECONDS = 0.01;
    const double GLIDE_SECONDS = 0.08;

    // Freeverb's tunings, in samples at 44.1 kHz, and its settings: a large room, lightly damped.
    static readonly int[] CombTunings = [1116, 1188, 1277, 1356, 1422, 1491, 1557, 1617];
    static readonly int[] AllpassTunings = [556, 441, 341, 225];
    const int STEREO_SPREAD = 23;
    const float ROOM_FEEDBACK = 0.84f;
    const float DAMP = 0.2f;
    const float REVERB_INPUT = 0.015f;
    const float REVERB_WET = 3;

    /// <summary>
    /// How long a switched-off reverb's tail is let ring, in seconds, before it's let go.
    /// </summary>
    const double REVERB_TAIL_SECONDS = 6;

    /// <summary>
    /// How many times its buffers have been made, for tests.
    /// </summary>
    internal int PrepareCount { get; private set; }

    int _kind;
    int _on;
    float _level = 0.6f;
    float _period = 0.25f;
    int _reset;
    double _beatSeconds = 0.5;
    readonly double[] _beats = [1.0 / 2, 1, 8, 1.0 / 4, 1];
    float _periodBeats = 0.5f;
    double _beatPosition;
    int _beatPositionSet;

    /// <summary>
    /// Which effect it is. Changing it starts the new one afresh. Set from the UI thread.
    /// </summary>
    public DeckEffect Kind
    {
        get => (DeckEffect)Volatile.Read(ref _kind);
        set
        {
            Volatile.Write(ref _kind, (int)value);
            UpdatePeriod();
        }
    }

    /// <summary>
    /// Whether the effect's on. Set from the UI thread.
    /// </summary>
    public bool On
    {
        get => Volatile.Read(ref _on) != 0;
        set => Volatile.Write(ref _on, value ? 1 : 0);
    }

    /// <summary>
    /// How much of the effect there is, from 0 to 1: the echoes' and reverb's level, and how deep the flanger is.
    /// </summary>
    public float Level
    {
        get => Volatile.Read(ref _level);
        set => Volatile.Write(ref _level, Math.Clamp(value, 0, 1));
    }

    /// <summary>
    /// How many beats apart the echoes are, or how many beats the flanger takes to sweep and back, for the effect
    /// that's chosen: one of <see cref="BeatLengths"/>, each effect keeping its own. The reverb has none. An echo is
    /// at most <see cref="MAX_ECHO_SECONDS"/> long whatever this says.
    /// </summary>
    public double Beats
    {
        get => _beats[(int)Kind];
        set
        {
            _beats[(int)Kind] = BeatLengths.MinBy(length => Math.Abs(Math.Log(length / Math.Max(value, 1e-6))));
            UpdatePeriod();
        }
    }

    /// <summary>
    /// The length in beats <paramref name="kind"/> has, whichever is chosen.
    /// </summary>
    public double BeatsOf(DeckEffect kind) => _beats[(int)kind];

    /// <summary>
    /// Gives <paramref name="kind"/> this length in beats, the nearest there is, whichever is chosen.
    /// </summary>
    public void SetBeats(DeckEffect kind, double beats)
    {
        _beats[(int)kind] = BeatLengths.MinBy(length => Math.Abs(Math.Log(length / Math.Max(beats, 1e-6))));
        UpdatePeriod();
    }

    /// <summary>
    /// Whether the chosen effect is timed in beats.
    /// </summary>
    public bool HasBeats => HasBeatsOf(Kind);

    /// <summary>
    /// Whether <paramref name="kind"/> is timed in beats.
    /// </summary>
    public static bool HasBeatsOf(DeckEffect kind) => kind is DeckEffect.Echo or DeckEffect.Flanger or DeckEffect.Gate;

    /// <summary>
    /// Which beat is coming out now, counted through the song (2.5 is halfway through the third), to keep the gate and
    /// flanger on the beat. Set once a frame from the UI thread while there's a beat grid to say.
    /// </summary>
    public double BeatPosition
    {
        set
        {
            if (!double.IsFinite(value))
                return;
            Volatile.Write(ref _beatPosition, value);
            Interlocked.Increment(ref _beatPositionSet);
        }
    }

    /// <summary>
    /// Moves <see cref="Beats"/> along <see cref="BeatLengths"/> by <paramref name="steps"/>, stopping at the ends.
    /// </summary>
    public void StepBeats(int steps)
    {
        var at = BeatLengths.ToList().IndexOf(Beats);
        Beats = BeatLengths[Math.Clamp(at + steps, 0, BeatLengths.Count - 1)];
    }

    /// <summary>
    /// How long a beat is coming out of the deck, in seconds, for timing the effect. Set once a frame from the UI
    /// thread, from the deck's tempo.
    /// </summary>
    public double BeatSeconds
    {
        get => _beatSeconds;
        set
        {
            if (value > 0 && double.IsFinite(value))
            {
                _beatSeconds = value;
                UpdatePeriod();
            }
        }
    }

    void UpdatePeriod()
    {
        var seconds = Beats * _beatSeconds;
        if (Kind == DeckEffect.Echo)
            seconds = Math.Min(seconds, MAX_ECHO_SECONDS);
        Volatile.Write(ref _period, (float)seconds);
        Volatile.Write(ref _periodBeats, (float)Beats);
    }

    /// <summary>
    /// Stops whatever's ringing on, at once: when the deck stops, say. Asked from the UI thread; done on the audio
    /// thread at the next block.
    /// </summary>
    public void Silence()
    {
        Volatile.Write(ref _reset, 1);
        SilenceCount++;
    }

    /// <summary>
    /// How many times <see cref="Silence"/> has been asked for, for tests, as the audio thread takes each request.
    /// </summary>
    internal int SilenceCount { get; private set; }

    // Audio thread only, from here.
    int _channels;
    int _rate;
    int _lastKind = -1;
    float _feed;
    float _mix;
    long _idleFrames = long.MaxValue;

    float[] _echo = [];
    int _echoFrames;
    int _echoWrite;
    double _echoDelay;

    float[] _flange = [];
    int _flangeWrite;
    double _phase;
    int _beatPositionSeen;

    float _gate;
    float[] _held = [];
    int _holdCount;

    Comb[][] _combs = [];
    Allpass[][] _allpasses = [];

    struct Comb
    {
        public float[] Buffer;
        public int Index;
        public float Store;
    }

    struct Allpass
    {
        public float[] Buffer;
        public int Index;
    }

    // A power of two longer than the flanger's longest delay at 192 kHz, with room to read either side.
    const int FLANGE_FRAMES = 2048;
    const int FLANGE_MASK = FLANGE_FRAMES - 1;

    /// <summary>
    /// Puts the effect on <paramref name="count"/> interleaved samples in place. Called on the audio thread.
    /// </summary>
    internal void Process(float* samples, int count, int channels, int rate) => Process(samples, samples, count, channels, rate);

    /// <summary>
    /// Whether <paramref name="kind"/> adds to the sound rather than changing it, so it can be fed from something other
    /// than what it's added to: echo and reverb.
    /// </summary>
    public static bool IsSend(DeckEffect kind) => kind is DeckEffect.Echo or DeckEffect.Reverb;

    /// <summary>
    /// Whether the effect's off and faded out, so it changes nothing: for the flanger, gate and crusher, which stop at
    /// once. On the audio thread, as of the last block.
    /// </summary>
    internal bool Faded => Volatile.Read(ref _on) == 0 && _mix == 0;

    /// <summary>
    /// Puts the effect on <paramref name="count"/> interleaved samples in place, echo and reverb fed from
    /// <paramref name="send"/> rather than from the samples themselves, which pass through as they are: one of the
    /// song's stems, say, so only it echoes. The other effects change the samples, and ignore it; to put one of them on
    /// a stem, process the stem alone and add it to the rest of the song after. Called on the audio thread.
    /// </summary>
    internal void Process(float* samples, float* send, int count, int channels, int rate)
    {
        if (count <= 0 || channels <= 0 || rate <= 0)
            return;
        if (channels != _channels || rate != _rate)
            Prepare(channels, rate);

        var kind = Volatile.Read(ref _kind);
        if (kind != _lastKind || Interlocked.Exchange(ref _reset, 0) != 0)
        {
            Clear();
            _lastKind = kind;
        }

        var on = Volatile.Read(ref _on) != 0;
        var level = Volatile.Read(ref _level);
        var period = Math.Max(1e-3, Volatile.Read(ref _period));
        var frames = count / channels;

        // Off, and nothing left ringing: nothing to do.
        if (!on && _feed == 0 && _idleFrames > IdleLimit((DeckEffect)kind, period))
            return;

        var step = (float)(1 / (RAMP_SECONDS * rate));
        var targetFeed = on ? 1f : 0f;
        var ringsOn = (DeckEffect)kind is DeckEffect.Echo or DeckEffect.Reverb;
        var targetMix = ringsOn ? level : on ? level : 0;
        KeepOnTheBeat();
        switch ((DeckEffect)kind)
        {
            case DeckEffect.Echo:
                Echo(samples, send, frames, channels, period * rate, targetFeed, targetMix, step);
                break;
            case DeckEffect.Reverb:
                Reverb(samples, send, frames, channels, targetFeed, targetMix, step);
                break;
            case DeckEffect.Gate:
                Gate(samples, frames, channels, period, targetMix, step);
                break;
            case DeckEffect.Crusher:
                Crusher(samples, frames, channels, on ? 1 : 0, level, step);
                break;
            default:
                Flanger(samples, frames, channels, period, targetMix, step);
                break;
        }
        // How long it's been fed nothing, for the echoes or tail to die away; the others are gone once faded out.
        if (!ringsOn)
            _idleFrames = _mix == 0 ? long.MaxValue : 0;
        else
            _idleFrames = _feed == 0 ? (_idleFrames > long.MaxValue - frames ? long.MaxValue : _idleFrames + frames) : 0;
    }

    /// <summary>
    /// How long a switched-off effect has to have been fed nothing before what's left of it is too quiet to hear.
    /// </summary>
    long IdleLimit(DeckEffect kind, double period) =>
        kind switch
        {
            // Twenty repeats at the feedback's 0.55 each is below -100 dB.
            DeckEffect.Echo => (long)(Math.Min(period, MAX_ECHO_SECONDS) * _rate * 20),
            DeckEffect.Reverb => (long)(REVERB_TAIL_SECONDS * _rate),
            _ => 0,
        };

    /// <summary>
    /// Brings the sweep or the gate back into step with the beat, if it's been told where the beat is since: at once
    /// if it's well out, as when the deck jumps, or else a little at a time, so it doesn't jitter.
    /// </summary>
    void KeepOnTheBeat()
    {
        var set = Volatile.Read(ref _beatPositionSet);
        if (set == _beatPositionSeen)
            return;
        _beatPositionSeen = set;
        var periodBeats = Volatile.Read(ref _periodBeats);
        if (periodBeats <= 0)
            return;
        var cycles = Volatile.Read(ref _beatPosition) / periodBeats;
        var target = cycles - Math.Floor(cycles);
        var off = target - _phase;
        off -= Math.Round(off);
        _phase += Math.Abs(off) > 0.05 ? off : off * 0.1;
        _phase -= Math.Floor(_phase);
    }

    static float Toward(float value, float target, float step) =>
        value < target ? MathF.Min(target, value + step) : MathF.Max(target, value - step);

    void Echo(float* samples, float* send, int frames, int channels, double targetDelay, float targetFeed, float targetMix, float step)
    {
        targetDelay = Math.Clamp(targetDelay, 1, _echoFrames - 2);
        if (_echoDelay <= 0)
            _echoDelay = targetDelay;
        var glide = 1 / (GLIDE_SECONDS * _rate);
        for (var frame = 0; frame < frames; frame++)
        {
            _feed = Toward(_feed, targetFeed, step);
            _mix = Toward(_mix, targetMix, step);
            _echoDelay += (targetDelay - _echoDelay) * glide;
            var read = _echoWrite - _echoDelay;
            if (read < 0)
                read += _echoFrames;
            var whole = (int)read;
            var t = (float)(read - whole);
            var next = whole + 1 == _echoFrames ? 0 : whole + 1;
            var at = frame * channels;
            for (var c = 0; c < channels; c++)
            {
                var delayed = _echo[whole * channels + c] * (1 - t) + _echo[next * channels + c] * t;
                var x = samples[at + c];
                _echo[_echoWrite * channels + c] = send[at + c] * _feed + delayed * ECHO_FEEDBACK;
                samples[at + c] = x + delayed * _mix;
            }
            if (++_echoWrite == _echoFrames)
                _echoWrite = 0;
        }
    }

    void Reverb(float* samples, float* send, int frames, int channels, float targetFeed, float targetMix, float step)
    {
        for (var frame = 0; frame < frames; frame++)
        {
            _feed = Toward(_feed, targetFeed, step);
            _mix = Toward(_mix, targetMix, step);
            var at = frame * channels;
            for (var c = 0; c < channels; c++)
            {
                var x = samples[at + c];
                var input = send[at + c] * _feed * REVERB_INPUT;
                var combs = _combs[c];
                var output = 0f;
                for (var i = 0; i < combs.Length; i++)
                {
                    ref var comb = ref combs[i];
                    var y = comb.Buffer[comb.Index];
                    comb.Store = y * (1 - DAMP) + comb.Store * DAMP;
                    comb.Buffer[comb.Index] = input + comb.Store * ROOM_FEEDBACK;
                    if (++comb.Index == comb.Buffer.Length)
                        comb.Index = 0;
                    output += y;
                }
                var allpasses = _allpasses[c];
                for (var i = 0; i < allpasses.Length; i++)
                {
                    ref var allpass = ref allpasses[i];
                    var buffered = allpass.Buffer[allpass.Index];
                    allpass.Buffer[allpass.Index] = output + buffered * 0.5f;
                    output = buffered - output;
                    if (++allpass.Index == allpass.Buffer.Length)
                        allpass.Index = 0;
                }
                samples[at + c] = x + output * REVERB_WET * _mix;
            }
        }
    }

    void Flanger(float* samples, int frames, int channels, double period, float targetMix, float step)
    {
        var phaseStep = 1 / (period * _rate);
        var min = FLANGER_MIN_MS / 1000 * _rate;
        var depth = (FLANGER_MAX_MS - FLANGER_MIN_MS) / 1000 * _rate;
        for (var frame = 0; frame < frames; frame++)
        {
            _mix = Toward(_mix, targetMix, step);
            _phase += phaseStep;
            if (_phase >= 1)
                _phase -= 1;
            var delay = min + depth * (0.5 - 0.5 * Math.Cos(2 * Math.PI * _phase));
            var read = _flangeWrite - delay;
            var whole = (int)Math.Floor(read);
            var t = (float)(read - whole);
            var at = frame * channels;
            for (var c = 0; c < channels; c++)
            {
                var a = _flange[(whole & FLANGE_MASK) * channels + c];
                var b = _flange[((whole + 1) & FLANGE_MASK) * channels + c];
                var delayed = a + (b - a) * t;
                var x = samples[at + c];
                _flange[(_flangeWrite & FLANGE_MASK) * channels + c] = x + delayed * FLANGER_FEEDBACK;
                // Half and half at full depth: the classic comb.
                samples[at + c] = x + (delayed * (1 - FLANGER_FEEDBACK) - x) * 0.5f * _mix;
            }
            _flangeWrite = (_flangeWrite + 1) & FLANGE_MASK;
        }
    }

    /// <summary>
    /// How long the gate takes to open or close, in seconds: quick enough to chop, slow enough not to click.
    /// </summary>
    const double GATE_EDGE_SECONDS = 0.003;

    void Gate(float* samples, int frames, int channels, double period, float targetMix, float step)
    {
        var phaseStep = 1 / (period * _rate);
        var edge = (float)(1 / (GATE_EDGE_SECONDS * _rate));
        for (var frame = 0; frame < frames; frame++)
        {
            _mix = Toward(_mix, targetMix, step);
            _phase += phaseStep;
            if (_phase >= 1)
                _phase -= 1;
            _gate = Toward(_gate, _phase < 0.5 ? 1 : 0, edge);
            // At full level it's silent while closed; less, and some of the sound comes through.
            var gain = 1 - _mix * (1 - _gate);
            var at = frame * channels;
            for (var c = 0; c < channels; c++)
                samples[at + c] *= gain;
        }
    }

    void Crusher(float* samples, int frames, int channels, float targetMix, float level, float step)
    {
        // From 12 bits held for a sample or two, to 4 bits held for sixteen.
        var steps = MathF.Pow(2, 12 - 8 * level);
        var hold = 1 + (int)(level * 15);
        for (var frame = 0; frame < frames; frame++)
        {
            _mix = Toward(_mix, targetMix, step);
            var at = frame * channels;
            if (++_holdCount >= hold)
            {
                _holdCount = 0;
                for (var c = 0; c < channels; c++)
                    _held[c] = MathF.Round(samples[at + c] * steps) / steps;
            }
            for (var c = 0; c < channels; c++)
            {
                var x = samples[at + c];
                samples[at + c] = x + (_held[c] - x) * _mix;
            }
        }
    }

    /// <summary>
    /// Makes its buffers for sound of this shape. Called before the audio thread starts on it, so that thread needn't;
    /// it does only if the shape changes, as with another sound card.
    /// </summary>
    internal void Prepare(int channels, int rate)
    {
        PrepareCount++;
        (_channels, _rate) = (channels, rate);
        _echoFrames = (int)(MAX_ECHO_SECONDS * rate) + 4;
        _echo = new float[_echoFrames * channels];
        _flange = new float[FLANGE_FRAMES * channels];
        _held = new float[channels];
        var scale = rate / 44100.0;
        _combs = new Comb[channels][];
        _allpasses = new Allpass[channels][];
        for (var c = 0; c < channels; c++)
        {
            var spread = c % 2 == 1 ? STEREO_SPREAD : 0;
            _combs[c] = CombTunings.Select(tuning => new Comb { Buffer = new float[Math.Max(1, (int)((tuning + spread) * scale))] }).ToArray();
            _allpasses[c] = AllpassTunings.Select(tuning => new Allpass { Buffer = new float[Math.Max(1, (int)((tuning + spread) * scale))] }).ToArray();
        }
        Clear();
    }

    void Clear()
    {
        Array.Clear(_echo);
        Array.Clear(_flange);
        foreach (var combs in _combs)
        {
            for (var i = 0; i < combs.Length; i++)
            {
                Array.Clear(combs[i].Buffer);
                combs[i].Store = 0;
            }
        }
        foreach (var allpasses in _allpasses)
        {
            foreach (var allpass in allpasses)
                Array.Clear(allpass.Buffer);
        }
        Array.Clear(_held);
        (_echoWrite, _echoDelay, _flangeWrite, _phase, _gate, _holdCount) = (0, 0, 0, 0, 1, 0);
        (_feed, _mix) = (0, 0);
        _idleFrames = long.MaxValue;
    }
}

/// <summary>
/// Times the effect on the whole mix by the deck leading it: the one playing that isn't following the other with
/// sync lock, or else either playing, or else one loaded; 120 BPM with none.
/// </summary>
static class MasterEffectsTiming
{
    public static Deck? Leader(IReadOnlyList<Deck> decks) =>
        decks.Where(deck => deck.IsPlaying).OrderBy(deck => deck.SyncLocked).FirstOrDefault() ?? decks.FirstOrDefault(deck => deck.IsLoaded);

    /// <summary>
    /// Sets <paramref name="effects"/>' tempo and beat from the leading deck. Call once a frame, after the decks
    /// update.
    /// </summary>
    public static void Follow(DeckEffects effects, IReadOnlyList<Deck> decks)
    {
        var leader = Leader(decks);
        effects.BeatSeconds = 60 / (leader?.Bpm is > 0 and var bpm ? bpm : 120);
        if (leader is { IsLoaded: true, Analysis.Grid: { } grid })
            effects.BeatPosition = grid.BeatNumberAt(leader.Position.TotalSeconds);
    }
}
