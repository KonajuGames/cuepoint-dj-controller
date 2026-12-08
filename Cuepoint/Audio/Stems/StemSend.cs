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
    double _head = double.NaN;
    float _level;

    /// <summary>
    /// The send's samples for the last block rendered, interleaved: the buffer's start, as long as that block.
    /// </summary>
    public float[] Buffer => _buffer;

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
    /// </summary>
    public void Render(SongStems stems, float[] original, Stem stem, float level, double end, double speed, ReadOnlySpan<double> heads, int frames, int channels, int rate, float gain)
    {
        var count = frames * channels;
        if (_buffer.Length < count)
            _buffer = new float[count];
        if (frames <= 0)
            return;

        // Starting afresh, it's at the stem's level at once: the effect eases its feed in itself.
        if (double.IsNaN(_head))
            _level = level;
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
            _level = _level < level ? MathF.Min(level, _level + levelStep) : MathF.Max(level, _level - levelStep);
            var head = fromPlatter ? heads[f] : _head + f * step;
            var whole = (long)Math.Floor(head);
            var into = (float)(head - whole);
            for (var c = 0; c < channels; c++)
            {
                var channel = Math.Min(c, songChannels - 1);
                var a = Read(stems, original, stem, whole, channel, songChannels, lastFrame);
                var b = Read(stems, original, stem, whole + 1, channel, songChannels, lastFrame);
                _buffer[f * channels + c] = (a + (b - a) * into) * _level * gain;
            }
        }
        _head = fromPlatter ? heads[frames - 1] + step : _head + frames * step;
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
