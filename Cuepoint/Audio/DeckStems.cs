using Cuepoint.Audio.Stems;

namespace Cuepoint.Audio;

/// <summary>
/// The deck's stems: once the loaded song's been separated into vocals, drums, bass and instruments, each can be
/// turned down or off on its own.
/// </summary>
sealed partial class Deck
{
    StemMixer? _stems;

    /// <summary>
    /// Whether the loaded song's stems are on the deck, so <see cref="SetStemLevel"/> does something.
    /// </summary>
    public bool HasStems => _stems is not null;

    /// <summary>
    /// The loaded song's stems, once they're on the deck; null until then.
    /// </summary>
    public SongStems? Stems => _stems?.Stems;

    /// <summary>
    /// The loaded song's samples as decoded, to separate into stems; null once it has them, since the samples are
    /// then the stems' mix.
    /// </summary>
    internal PcmAudio? SongAudio => _stems is null ? _pcm : null;

    /// <summary>
    /// A stem's level, from 0 to 1; 1 for all of them until the song has stems.
    /// </summary>
    public float StemLevel(Stem stem) => _stems?[stem] ?? 1;

    /// <summary>
    /// Puts the loaded song's stems on the deck, all at full. Ignored (returning false) if they aren't the loaded
    /// song's: another song was loaded while they were being separated.
    /// </summary>
    public bool AttachStems(string path, SongStems stems)
    {
        if (_pcm is not { } pcm || FilePath != path || pcm.Channels != stems.Channels || pcm.Frames != stems.Frames)
            return false;
        DetachStems();
        _stems = new StemMixer(pcm, stems);
        return true;
    }

    /// <summary>
    /// Sets a stem's level, from where the deck is on.
    /// </summary>
    public void SetStemLevel(Stem stem, float level)
    {
        if (_stems is not { } mixer)
            return;
        var levels = mixer.Levels.ToArray();
        levels[(int)stem] = level;
        SetStemLevels(levels);
    }

    /// <summary>
    /// Sets every stem's level at once, in <see cref="Stem"/> order, from where the deck is on.
    /// </summary>
    public void SetStemLevels(IReadOnlyList<float> levels) => _stems?.Set(levels, StemPlayhead());

    // The frame of the song being played now, wherever it's coming from.
    long StemPlayhead() => IsPlatterActive ? (long)Volatile.Read(ref _platterHead) : SongFrame;

    int _effectStem = -1;

    /// <summary>
    /// The stem the deck's echo or reverb is fed from, so only it echoes and the rest of the song stays dry; null for
    /// the whole song. It applies once the song on the deck has stems, and only to echo and reverb, which add to the
    /// sound rather than change it (see <see cref="EffectOnStem"/>); it's kept from song to song. Set from the UI
    /// thread.
    /// </summary>
    public Stem? EffectStem
    {
        get => Volatile.Read(ref _effectStem) is >= 0 and var stem ? (Stem)stem : null;
        set => Volatile.Write(ref _effectStem, value is { } stem ? (int)stem : -1);
    }

    /// <summary>
    /// Whether the deck's effect is on <see cref="EffectStem"/> now: one's chosen, the song has its stems, and the
    /// effect's echo or reverb.
    /// </summary>
    public bool EffectOnStem => EffectStem is not null && HasStems && DeckEffects.IsSend(Effects.Kind);

    // The stem the effect's fed from, rebuilt as the deck plays it, and its EQ, as the deck's. Audio thread only.
    readonly StemSend _send = new();
    readonly Equalizer _sendEqualizer = new();
    bool _sendLive;

    /// <summary>
    /// The send, for tests.
    /// </summary>
    internal StemSend Send => _send;

    /// <summary>
    /// Renders the stem the effect's fed from for this block, before the key lock and EQ, if it's fed from one:
    /// returns its samples, or null when it's fed from the whole song. On the audio thread.
    /// </summary>
    float[]? RenderSend(int count, int channels, int rate, bool fromPlatter)
    {
        var chosen = Volatile.Read(ref _effectStem);
        if (chosen < 0 || _stems is not { } mixer || !DeckEffects.IsSend(Effects.Kind) || channels <= 0 || rate <= 0)
        {
            _sendLive = false;
            return null;
        }
        if (!_sendLive)
        {
            // Starting again after a gap: nothing the key lock or send had from before is any use.
            _keyLock.ClearSide();
            _send.Restart();
            _sendLive = true;
        }
        var stem = (Stem)chosen;
        var frames = count / channels;
        var heads = fromPlatter ? _platterHeads.AsSpan(0, Math.Min(frames, _platterHeads.Length)) : default;
        _send.Render(mixer.Stems, mixer.Original, stem, mixer[stem], SongFrame, Volatile.Read(ref _speed), heads, frames, channels, rate, Volatile.Read(ref _inputGain));
        return _send.Buffer;
    }

    /// <summary>
    /// The send's EQ, set as the deck's is, so a band killed on the deck is killed in what echoes too. On the audio
    /// thread.
    /// </summary>
    unsafe void EqualizeSend(float* send, int count, int channels, int rate)
    {
        (_sendEqualizer.Low, _sendEqualizer.Mid, _sendEqualizer.High, _sendEqualizer.Filter) = (Equalizer.Low, Equalizer.Mid, Equalizer.High, Equalizer.Filter);
        _sendEqualizer.Process(send, count, channels, rate);
    }

    /// <summary>
    /// Takes the stems off the deck, for when another song replaces this one.
    /// </summary>
    void DetachStems()
    {
        _stems?.Cancel();
        _stems = null;
    }
}
