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
    /// The stem the deck's effect is on, so only it echoes, say, or is gated, and the rest of the song is left as it is;
    /// null for the whole song. It applies once the song on the deck has stems (see <see cref="EffectOnStem"/>), and
    /// it's kept from song to song. Set from the UI thread.
    /// </summary>
    public Stem? EffectStem
    {
        get => Volatile.Read(ref _effectStem) is >= 0 and var stem ? (Stem)stem : null;
        set => Volatile.Write(ref _effectStem, value is { } stem ? (int)stem : -1);
    }

    /// <summary>
    /// Whether the deck's effect is on <see cref="EffectStem"/> now: one's chosen and the song has its stems.
    /// </summary>
    public bool EffectOnStem => EffectStem is not null && HasStems;

    // How long the deck takes to go over to the song rebuilt from its stems, or back to the track, in seconds.
    const double APART_SECONDS = 0.02;

    // The stem the effect's on, rebuilt as the deck plays it, and its EQ, as the deck's. For the flanger, gate and
    // crusher, which change the stem rather than add to it, the deck's sound is rebuilt too, as the rest of the song
    // and the stem apart: how far it's gone over to that from the track (0 to 1), the stem it's for, and whether this
    // block is. Audio thread only.
    readonly StemSend _send = new();
    readonly Equalizer _sendEqualizer = new();
    bool _sendLive;
    float _apart;
    int _apartStem;
    bool _sendApart;

    /// <summary>
    /// The send, for tests.
    /// </summary>
    internal StemSend Send => _send;

    /// <summary>
    /// Renders the stem the effect's on for this block, before the key lock and EQ, if it's on one: returns its
    /// samples, or null when it's on the whole song. For an echo or reverb, fed from the stem, that's all; for the
    /// others, <paramref name="samples"/> become the rest of the song, read from the same places as the stem, so the
    /// stem can be changed apart and added back after the effect (see <see cref="_sendApart"/>), the two lined up to
    /// the sample. Going over to that and back is eased, so it doesn't click. On the audio thread.
    /// </summary>
    unsafe float* RenderSend(float* samples, int count, int channels, int rate, bool fromPlatter)
    {
        var chosen = Volatile.Read(ref _effectStem);
        var kind = Effects.Kind;
        var wantApart = chosen >= 0 && !DeckEffects.IsSend(kind) && !Effects.Faded;
        if (wantApart)
            _apartStem = chosen;
        else if (_apart > 0)
            chosen = _apartStem;
        _sendApart = chosen >= 0 && (wantApart || _apart > 0);
        if (chosen < 0 || _stems is not { } mixer || !_sendApart && !DeckEffects.IsSend(kind) || channels <= 0 || rate <= 0)
        {
            (_sendLive, _sendApart, _apart) = (false, false, 0);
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
        _send.Render(
            mixer.Stems,
            mixer.Original,
            stem,
            mixer[stem],
            SongFrame,
            Volatile.Read(ref _speed),
            heads,
            frames,
            channels,
            rate,
            Volatile.Read(ref _inputGain),
            _sendApart ? mixer.Levels : null
        );
        // The send's buffers are pinned, so the pointer's good after this, for the rest of the block.
        fixed (float* send = _send.Buffer)
        {
            if (!_sendApart)
                return send;
            // The track eased over to the rest of the song, and the stem in with it, so the two always add up to the song.
            fixed (float* rest = _send.Rest)
            {
                var step = (float)(1 / (APART_SECONDS * rate));
                var target = wantApart ? 1f : 0f;
                for (var f = 0; f < frames; f++)
                {
                    _apart = _apart < target ? MathF.Min(target, _apart + step) : MathF.Max(target, _apart - step);
                    for (var c = 0; c < channels; c++)
                    {
                        var i = f * channels + c;
                        samples[i] += (rest[i] - samples[i]) * _apart;
                        send[i] *= _apart;
                    }
                }
            }
            return send;
        }
    }

    /// <summary>
    /// The deck's effect for this block, after the EQ: on the stem rendered apart, added back to the rest of the song,
    /// if it's a flanger, gate or crusher on one; otherwise on the samples, an echo or reverb fed from the stem if it's
    /// on one. On the audio thread.
    /// </summary>
    unsafe void ProcessEffect(float* samples, float* send, int count, int channels, int rate)
    {
        if (send == null || !_sendApart)
        {
            Effects.Process(samples, send != null ? send : samples, count, channels, rate);
            return;
        }
        Effects.Process(send, send, count, channels, rate);
        for (var i = 0; i < count; i++)
            samples[i] += send[i];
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
