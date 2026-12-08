namespace Cuepoint.Audio.Stems;

/// <summary>
/// One of a deck's stems as the deck is playing it, for its echo or reverb to be fed from, so an echo of the vocals
/// leaves the beat dry. The deck's track plays the stems already mixed (see <see cref="StemMixer"/>), so the stem's
/// rebuilt here on the audio thread, block by block, from the separated stem at the place in the song the track's at,
/// read at the deck's speed: as SDL_mixer reads the song, but from the stem. A scratched or spinning record's read at
/// the platter's own place frame by frame instead.
/// </summary>
/// <remarks>
/// The track's place is read once a block, so the send keeps its own place between and is drawn back to the track's a
/// little each block, rather than jumping, so it never clicks. A move further than <see cref="JUMP_SECONDS"/> (a seek,
/// a hot cue, a loop going round) is a jump, taken at once, as the track took it. What's left over is a few
/// milliseconds either way, which an echo or reverb fed from it can't be heard to have.
/// </remarks>
sealed class StemSend
{
    /// <summary>
    /// How far the track can be from where the send expects it, in seconds of the song, before it's a jump rather than
    /// drift.
    /// </summary>
    public const double JUMP_SECONDS = 0.025;

    /// <summary>
    /// How much of the drift from the track's place is taken up each block.
    /// </summary>
    const double CATCH_UP = 0.2;

    /// <summary>
    /// How long a change of the stem's level takes to ease in, in seconds.
    /// </summary>
    const double LEVEL_SECONDS = 0.01;

    float[] _buffer = [];
    float[] _rest = [];
    double _head = double.NaN;
    float _level;
    readonly float[] _restLevels = new float[SongStems.COUNT];

    /// <summary>
    /// The send's samples for the last block rendered, interleaved: the buffer's start, as long as that block. It's
    /// pinned, so never moves.
    /// </summary>
    public float[] Buffer => _buffer;

    /// <summary>
    /// The rest of the song for the last block rendered, if it was asked for: every other stem at its level, as the
    /// track has them, read from the same places as <see cref="Buffer"/>, so the two add up to the song, lined up to the
    /// sample.
    /// </summary>
    public float[] Rest => _rest;

    /// <summary>
    /// Where the send's read, in frames of the song, for the next block: NaN before the first.
    /// </summary>
    internal double Head => _head;

    /// <summary>
    /// How many times the send's jumped to the track's place, rather than drawn towards it, for tests.
    /// </summary>
    internal int Jumps { get; private set; }

    /// <summary>
    /// The furthest the track's been from where the send expected it, short of a jump, in frames of the song: how
    /// unevenly SDL_mixer reports its place, for tests.
    /// </summary>
    internal double LargestDrift { get; private set; }

    /// <summary>
    /// Starts afresh at the track's place next block, as after a gap in which nothing was rendered.
    /// </summary>
    public void Restart() => _head = double.NaN;

    /// <summary>
    /// Renders <paramref name="frames"/> frames of <paramref name="stem"/> into <see cref="Buffer"/>, with
    /// <paramref name="channels"/> channels at <paramref name="rate"/>. Either the block ends with the track at
    /// <paramref name="end"/> (a frame of the song) playing at <paramref name="speed"/> times the song's speed, or, from
    /// the platter, <paramref name="heads"/> gives the place in the song of each frame. <paramref name="level"/> is the
    /// stem's level, eased to from the last block's, and <paramref name="gain"/> what the track plays at.
    /// <paramref name="levels"/>, if given, are every stem's levels, in <see cref="Stem"/> order, for the rest of the
    /// song to be rendered into <see cref="Rest"/> too.
    /// </summary>
    public void Render(
        SongStems stems,
        float[] original,
        Stem stem,
        float level,
        double end,
        double speed,
        ReadOnlySpan<double> heads,
        int frames,
        int channels,
        int rate,
        float gain,
        IReadOnlyList<float>? levels = null
    )
    {
        var count = frames * channels;
        // Pinned, so the deck can hold on to where they are through the rest of the block.
        if (_buffer.Length < count)
            _buffer = GC.AllocateArray<float>(count, pinned: true);
        if (levels is not null && _rest.Length < count)
            _rest = GC.AllocateArray<float>(count, pinned: true);
        if (frames <= 0)
            return;

        // Starting afresh, it's at the stems' levels at once: the effect eases its feed in itself.
        if (double.IsNaN(_head))
        {
            _level = level;
            for (var i = 0; i < _restLevels.Length; i++)
                _restLevels[i] = levels?[i] ?? 1;
        }
        var step = speed * stems.SampleRate / rate;
        var fromPlatter = heads.Length >= frames;
        if (!fromPlatter)
        {
            var start = end - frames * step;
            if (double.IsNaN(_head) || Math.Abs(_head - start) > JUMP_SECONDS * stems.SampleRate)
            {
                _head = start;
                Jumps++;
            }
            else
            {
                // Ending where the track does, a share of the way: the rest next block.
                var expectedEnd = _head + frames * step;
                LargestDrift = Math.Max(LargestDrift, Math.Abs(end - expectedEnd));
                step += (end - expectedEnd) * CATCH_UP / frames;
            }
        }

        var levelStep = (float)(1 / (LEVEL_SECONDS * rate));
        var lastFrame = stems.Frames - 1;
        var songChannels = stems.Channels;
        for (var f = 0; f < frames; f++)
        {
            _level = Ease(_level, level, levelStep);
            if (levels is not null)
            {
                for (var i = 0; i < _restLevels.Length; i++)
                    _restLevels[i] = Ease(_restLevels[i], levels[i], levelStep);
            }
            var head = fromPlatter ? heads[f] : _head + f * step;
            var whole = (long)Math.Floor(head);
            var into = (float)(head - whole);
            for (var c = 0; c < channels; c++)
            {
                var channel = Math.Min(c, songChannels - 1);
                _buffer[f * channels + c] = Between(stems, original, stem, whole, into, channel, songChannels, lastFrame) * _level * gain;
                if (levels is null)
                    continue;
                var rest = 0f;
                for (var other = 0; other < SongStems.COUNT; other++)
                {
                    if (other != (int)stem && _restLevels[other] > 0)
                        rest += Between(stems, original, (Stem)other, whole, into, channel, songChannels, lastFrame) * _restLevels[other];
                }
                _rest[f * channels + c] = rest * gain;
            }
        }
        _head = fromPlatter ? heads[frames - 1] + step : _head + frames * step;
    }

    static float Ease(float from, float to, float step) => from < to ? MathF.Min(to, from + step) : MathF.Max(to, from - step);

    // The stem between two of the song's frames, into of the way from one to the next.
    static float Between(SongStems stems, float[] original, Stem stem, long whole, float into, int channel, int channels, long lastFrame)
    {
        var a = Read(stems, original, stem, whole, channel, channels, lastFrame);
        var b = Read(stems, original, stem, whole + 1, channel, channels, lastFrame);
        return a + (b - a) * into;
    }

    // The stem at one of the song's frames; silence before the start or past the end. The instruments are what's left
    // of the song once the other three are taken out, as the mixer has them.
    static float Read(SongStems stems, float[] original, Stem stem, long frame, int channel, int channels, long lastFrame)
    {
        if (frame < 0 || frame > lastFrame)
            return 0;
        var i = frame * channels + channel;
        return stem switch
        {
            Stem.Vocals => stems.Vocals[i],
            Stem.Drums => stems.Drums[i],
            Stem.Bass => stems.Bass[i],
            _ => original[i] - stems.Vocals[i] - stems.Drums[i] - stems.Bass[i],
        };
    }
}
