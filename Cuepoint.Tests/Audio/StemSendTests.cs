using Cuepoint.Audio;
using Cuepoint.Audio.Stems;
using Xunit.Abstractions;

namespace Cuepoint.Tests.Audio;

/// <summary>
/// The stem an effect's fed from (<see cref="StemSend"/>), echo and reverb fed from it (<see cref="DeckEffects"/>),
/// and the key lock correcting it in step with the song (<see cref="KeyLock"/>).
/// </summary>
public class StemSendTests
{
    const int RATE = 44100;

    // A song a few seconds long whose stems are told apart by what's in them: the vocals a sine, the drums clicks, the
    // bass a slow sine, and the instruments (what's left of the original) a constant.
    static (SongStems Stems, float[] Original) MakeStems(int seconds = 4, int channels = 2)
    {
        var frames = seconds * RATE;
        var vocals = new float[frames * channels];
        var drums = new float[frames * channels];
        var bass = new float[frames * channels];
        var original = new float[frames * channels];
        for (var f = 0; f < frames; f++)
        {
            for (var c = 0; c < channels; c++)
            {
                var i = f * channels + c;
                vocals[i] = 0.5f * MathF.Sin(2 * MathF.PI * 440 * f / RATE);
                drums[i] = f % (RATE / 2) == 0 ? 1 : 0;
                bass[i] = 0.3f * MathF.Sin(2 * MathF.PI * 55 * f / RATE);
                original[i] = vocals[i] + drums[i] + bass[i] + 0.1f;
            }
        }
        return (new SongStems(vocals, drums, bass, channels, RATE), original);
    }

    static float Vocal(double frame) => 0.5f * MathF.Sin((float)(2 * Math.PI * 440 * frame / RATE));

    [Fact]
    public void Steady_playing_reads_the_stem_where_the_track_is()
    {
        var (stems, original) = MakeStems();
        var send = new StemSend();
        const int block = 512;
        var end = 10_000.0;
        for (var i = 0; i < 20; i++)
        {
            end += block;
            send.Render(stems, original, Stem.Vocals, 1, end, 1, default, block, 2, RATE, 1);
        }

        Assert.Equal(1, send.Jumps);
        // The last block ended where the track did, frame for frame.
        for (var f = 0; f < block; f++)
            Assert.Equal(Vocal(end - block + f), send.Buffer[f * 2], 0.001f);
    }

    [Fact]
    public void Drift_in_the_track_s_place_is_taken_up_without_a_jump()
    {
        var (stems, original) = MakeStems();
        var send = new StemSend();
        const int block = 512;
        var end = 10_000.0;
        var random = new Random(3);
        var last = float.NaN;
        var biggestStep = 0f;
        for (var i = 0; i < 200; i++)
        {
            end += block * 1.02;
            // As SDL reports it: a few frames either side, block to block.
            var reported = end + random.Next(-30, 31);
            send.Render(stems, original, Stem.Bass, 1, reported, 1.02, default, block, 1, RATE, 1);
            for (var f = 0; f < block; f++)
            {
                var sample = send.Buffer[f];
                if (!float.IsNaN(last))
                    biggestStep = MathF.Max(biggestStep, MathF.Abs(sample - last));
                last = sample;
            }
        }

        Assert.Equal(1, send.Jumps);
        // A 55 Hz sine at 0.3 moves at most about 0.0024 a frame: nothing like a click.
        Assert.True(biggestStep < 0.004f, $"step {biggestStep}");
        Assert.True(Math.Abs(send.Head - end) < 60, $"{send.Head - end:F1} frames off");
    }

    [Fact]
    public void A_seek_or_a_loop_going_round_is_followed_at_once()
    {
        var (stems, original) = MakeStems();
        var send = new StemSend();
        const int block = 512;
        send.Render(stems, original, Stem.Vocals, 1, 20_000, 1, default, block, 2, RATE, 1);
        send.Render(stems, original, Stem.Vocals, 1, 20_000 + block, 1, default, block, 2, RATE, 1);

        // Back to the loop's start.
        send.Render(stems, original, Stem.Vocals, 1, 5_000 + block, 1, default, block, 2, RATE, 1);

        Assert.Equal(2, send.Jumps);
        Assert.Equal(Vocal(5_000), send.Buffer[0], 0.001f);
    }

    [Fact]
    public void The_instruments_are_what_s_left_once_the_others_are_taken_out()
    {
        var (stems, original) = MakeStems();
        var send = new StemSend();
        send.Render(stems, original, Stem.Instruments, 1, 30_000, 1, default, 256, 2, RATE, 1);

        Assert.All(send.Buffer.Take(512), sample => Assert.Equal(0.1f, sample, 4));
    }

    [Fact]
    public void A_scratched_record_s_stem_is_read_where_the_platter_reads()
    {
        var (stems, original) = MakeStems();
        var send = new StemSend();
        var heads = Enumerable.Range(0, 64).Select(f => 40_000 - f * 0.5).ToArray();

        send.Render(stems, original, Stem.Vocals, 1, 0, 1, heads, 64, 1, RATE, 1);

        for (var f = 0; f < 64; f++)
            Assert.Equal(Vocal(heads[f]), send.Buffer[f], 0.001f);
    }

    [Fact]
    public void The_stem_s_level_and_the_track_s_gain_carry_through_eased()
    {
        var (stems, original) = MakeStems();
        var send = new StemSend();
        // The instruments are a steady 0.1, so the level's all there is to see.
        send.Render(stems, original, Stem.Instruments, 1, 30_000, 1, default, 2048, 1, RATE, 0.5f);
        Assert.Equal(0.05f, send.Buffer[2047], 4);

        send.Render(stems, original, Stem.Instruments, 0, 32_048, 1, default, 2048, 1, RATE, 0.5f);
        Assert.True(send.Buffer[0] > 0.04f, "eased, not cut");
        Assert.Equal(0, send.Buffer[2047], 4);
    }

    [Fact]
    public void The_rest_of_the_song_and_the_stem_add_up_to_it_read_from_the_same_places()
    {
        var (stems, original) = MakeStems();
        var send = new StemSend();
        // Playing a little fast, so the reads fall between frames.
        send.Render(stems, original, Stem.Vocals, 1, 30_000, 1.03, default, 512, 2, RATE, 1, [1, 1, 1, 1]);

        var start = 30_000 - 512 * 1.03;
        for (var f = 0; f < 512; f++)
        {
            var head = start + f * 1.03;
            var whole = (int)Math.Floor(head);
            var into = (float)(head - whole);
            var song = original[whole * 2] + (original[(whole + 1) * 2] - original[whole * 2]) * into;
            Assert.Equal(song, send.Buffer[f * 2] + send.Rest[f * 2], 4);
        }
    }

    [Fact]
    public void The_rest_of_the_song_has_the_other_stems_at_their_levels()
    {
        var (stems, original) = MakeStems();
        var send = new StemSend();
        // Drums and bass off: the rest of the song without the vocals is the instruments' steady 0.1, at half.
        send.Render(stems, original, Stem.Vocals, 1, 30_000, 1, default, 512, 2, RATE, 1, [1, 0, 0, 0.5f]);

        Assert.All(send.Rest.Take(1024), sample => Assert.Equal(0.05f, sample, 4));
    }

    [Fact]
    public void A_gate_on_its_own_is_faded_once_off_and_quiet()
    {
        var effects = new DeckEffects { Kind = DeckEffect.Gate, On = true, Level = 1, BeatSeconds = 0.5, Beats = 0.25 };
        var song = Enumerable.Repeat(0.5f, 4800).ToArray();
        Through(effects, song, song);
        Assert.False(effects.Faded);

        effects.On = false;
        Through(effects, song, song);

        Assert.True(effects.Faded);
    }

    // Through the deck's effect in blocks, fed from send rather than what it's added to.
    static unsafe float[] Through(DeckEffects effects, float[] samples, float[] send, int block = 512)
    {
        var output = (float[])samples.Clone();
        fixed (float* at = output)
        fixed (float* from = send)
        {
            for (var start = 0; start < output.Length; start += block)
                effects.Process(at + start, from + start, Math.Min(block, output.Length - start), 1, 48000);
        }
        return output;
    }

    [Theory]
    [InlineData((int)DeckEffect.Echo)]
    [InlineData((int)DeckEffect.Reverb)]
    public void Echo_and_reverb_fed_from_a_stem_leave_the_song_dry(int effect)
    {
        var kind = (DeckEffect)effect;
        var random = new Random(5);
        var song = Enumerable.Range(0, 48000).Select(_ => (float)(random.NextDouble() - 0.5)).ToArray();
        var effects = new DeckEffects { Kind = kind, On = true, Level = 1, BeatSeconds = 0.5, Beats = 0.5 };

        // Fed silence, nothing's added: the song comes out as it went in.
        var output = Through(effects, song, new float[song.Length]);

        Assert.Equal(song, output);
    }

    [Fact]
    public void An_echo_fed_from_a_stem_repeats_only_it()
    {
        var song = new float[48000];
        song[1000] = 1;
        var vocals = new float[48000];
        vocals[2000] = 1;
        var effects = new DeckEffects { Kind = DeckEffect.Echo, On = true, Level = 0.6f, BeatSeconds = 0.5, Beats = 0.5 };

        var output = Through(effects, song, vocals);

        // The song's own impulse passes, unrepeated; the vocal's is repeated a quarter of a second on.
        Assert.Equal(1, output[1000], 3);
        Assert.Equal(0, output[1000 + 12000], 3);
        Assert.Equal(0.6f, output[2000 + 12000], 2);
    }

    [Fact]
    public void A_gate_ignores_the_send()
    {
        var song = Enumerable.Repeat(0.5f, 48000).ToArray();
        var effects = new DeckEffects { Kind = DeckEffect.Gate, On = true, Level = 1, BeatSeconds = 0.5, Beats = 0.25 };

        var fed = Through(effects, song, new float[song.Length]);
        var plain = Through(new DeckEffects { Kind = DeckEffect.Gate, On = true, Level = 1, BeatSeconds = 0.5, Beats = 0.25 }, song, song);

        Assert.Equal(plain, fed);
    }

    [Theory]
    [InlineData(1.0, 1.0f)]
    [InlineData(1.08, 1.0f)]
    [InlineData(0.92, 1.0f)]
    [InlineData(1.0, 1.0594631f)]
    public unsafe void The_key_lock_corrects_a_side_stream_in_step_with_the_song(double speed, float shift)
    {
        var keyLock = new KeyLock { Enabled = true, Shift = shift };
        keyLock.Prepare(2, RATE);
        var random = new Random(7);
        const int block = 441;
        var main = new float[block * 2];
        var side = new float[block * 2];
        for (var i = 0; i < 400; i++)
        {
            // The side's the same sound at half the level: corrected in step, it stays exactly half, splices and all.
            for (var j = 0; j < main.Length; j++)
            {
                main[j] = (float)Math.Sin(i * block * 0.07 + j * 0.035) * 0.5f + (float)(random.NextDouble() - 0.5) * 0.2f;
                side[j] = main[j] * 0.5f;
            }
            fixed (float* m = main)
            fixed (float* s = side)
                keyLock.Process(m, main.Length, 2, RATE, speed, s);
            for (var j = 0; j < main.Length; j++)
                Assert.Equal(main[j] * 0.5f, side[j], 5);
        }
    }
}

/// <summary>
/// The send on a real deck as it plays, following the track's place as SDL_mixer reports it; with the other tests
/// that make an audio engine. Without a sound card nothing's played, so there's nothing to follow.
/// </summary>
[Collection(AudioEngineTests.NAME)]
public sealed class StemSendDeckTests(ITestOutputHelper output) : IDisposable
{
    readonly TempFolder _folder = new();
    readonly AudioEngine _engine = new();

    public void Dispose()
    {
        _engine.Dispose();
        _folder.Dispose();
    }

    [Theory]
    [InlineData(0.0, false)]
    [InlineData(0.06, false)]
    [InlineData(0.06, true)]
    public void The_send_keeps_up_with_the_deck_without_jumping(double tempo, bool keyLock)
    {
        var path = _folder["song.wav"];
        WriteWav(path, seconds: 20);
        using var deck = _engine.CreateDeck("A");
        deck.Load(path);
        var audio = deck.SongAudio!;
        var vocals = audio.Samples.ToArray();
        var silent = new float[vocals.Length];
        Assert.True(deck.AttachStems(path, new SongStems(vocals, silent, silent.ToArray(), audio.Channels, audio.SampleRate)));
        deck.EffectStem = Stem.Vocals;
        deck.Effects.Kind = DeckEffect.Echo;
        deck.Effects.On = true;
        deck.Tempo = tempo;
        deck.KeyLocked = keyLock;

        deck.Play();
        Thread.Sleep(1500);
        deck.Pause();

        var send = deck.Send;
        output.WriteLine($"jumps {send.Jumps}, largest drift {send.LargestDrift:F0} frames, head {send.Head:F0}");
        if (double.IsNaN(send.Head))
            return;
        // Started once, and never so far off since that it had to jump.
        Assert.Equal(1, send.Jumps);
        Assert.True(send.LargestDrift < StemSend.JUMP_SECONDS * audio.SampleRate / 2, $"drift {send.LargestDrift:F0} frames");
    }

    [Theory]
    [InlineData((int)Stem.Vocals, true)]
    [InlineData((int)Stem.Drums, false)]
    public void A_gate_on_one_stem_chops_only_it(int which, bool chops)
    {
        var path = _folder["song.wav"];
        WriteWav(path, seconds: 20);
        using var deck = _engine.CreateDeck("A");
        deck.Load(path);
        var audio = deck.SongAudio!;
        // The song's all vocals: gating them chops it, gating the silent drums leaves it whole.
        var vocals = audio.Samples.ToArray();
        var silent = new float[vocals.Length];
        Assert.True(deck.AttachStems(path, new SongStems(vocals, silent, silent.ToArray(), audio.Channels, audio.SampleRate)));
        deck.EffectStem = (Stem)which;
        deck.Effects.Kind = DeckEffect.Gate;
        deck.Effects.BeatSeconds = 0.5;
        deck.Effects.Beats = 1;
        // Not quite all the way, so a shut gate leaves a tenth of the sound: told apart from no sound, as when the
        // meter's read between two of SDL's blocks.
        deck.Effects.Level = 0.9f;
        deck.Effects.On = true;

        deck.Play();
        Thread.Sleep(300);
        deck.Meter.TakePeaks();
        var peaks = new List<float>();
        for (var i = 0; i < 100; i++)
        {
            Thread.Sleep(10);
            peaks.Add(deck.Meter.TakePeaks().Left);
        }
        deck.Pause();

        // Read between blocks, a peak's nothing at all; how many are depends on how big SDL's blocks are, and how
        // evenly they come, which is anyone's guess on a build server.
        var heard = peaks.Where(peak => peak > 0.001f).ToList();
        output.WriteLine($"{heard.Count} of {peaks.Count} peaks heard, {(heard.Count > 0 ? heard.Min() : 0):F3} to {(heard.Count > 0 ? heard.Max() : 0):F3}, head {deck.Send.Head:F0}");
        if (double.IsNaN(deck.Send.Head) || heard.Count == 0)
            return;
        // The tone's at 8000 of 32768. The gate's shut half of each beat, a quarter of a second, longer than any
        // block, so some block's all shut, at a tenth; whole, every block's the tone.
        Assert.True(heard.Max() > 0.2f);
        if (chops)
            Assert.Contains(heard, peak => peak < 0.1f);
        else
            Assert.All(heard, peak => Assert.True(peak > 0.2f, $"peak {peak}"));
    }

    // A WAV of a 220 Hz tone, stereo at 44.1 kHz.
    static void WriteWav(string path, double seconds)
    {
        const int rate = 44100;
        var frames = (int)(rate * seconds);
        using var writer = new BinaryWriter(File.Create(path));
        writer.Write("RIFF"u8);
        writer.Write(36 + frames * 4);
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)2);
        writer.Write(rate);
        writer.Write(rate * 4);
        writer.Write((short)4);
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write(frames * 4);
        for (var i = 0; i < frames; i++)
        {
            var value = (short)(8000 * Math.Sin(2 * Math.PI * 220 * i / rate));
            writer.Write(value);
            writer.Write(value);
        }
    }
}
