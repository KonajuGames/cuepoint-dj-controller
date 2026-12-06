using System.Diagnostics;
using Cuepoint.Audio;
using Cuepoint.Music;

namespace Cuepoint.Tests.Audio;

/// <summary>
/// AAC and ALAC on a Mac, decoded by <see cref="CoreAudioDecoder"/> once SDL_mixer gives up on them, from files the
/// Mac's own afconvert makes of a tone written here.
/// </summary>
public sealed class CoreAudioTests : IDisposable
{
    const int RATE = 44100;
    const int FRAMES = RATE * 2;

    readonly TempFolder _folder = new();

    public void Dispose() => _folder.Dispose();

    static float Expected(int frame) => (float)(Math.Sin(2 * Math.PI * 440 * frame / RATE) * 0.5);

    [MacFact]
    public void ALAC_decodes_to_exactly_the_samples_it_was_made_from()
    {
        var path = Convert("song.m4a", "m4af", "alac");

        var (pcm, _, _) = AudioDecoder.Decode(path);

        Assert.Equal((2, RATE, FRAMES), (pcm.Channels, pcm.SampleRate, (int)pcm.Frames));
        for (var i = 0; i < pcm.Samples.Length; i++)
            Assert.InRange(pcm.Samples[i], Expected(i / 2) - 0.0001f, Expected(i / 2) + 0.0001f);
    }

    [MacTheory]
    [InlineData("song.m4a", "m4af")]
    [InlineData("song.aac", "adts")]
    public void AAC_decodes_to_the_tone_without_the_encoder_s_silence_in_front(string name, string container)
    {
        var path = Convert(name, container, "aac");

        var (pcm, _, _) = AudioDecoder.Decode(path);

        Assert.Equal((2, RATE), (pcm.Channels, pcm.SampleRate));

        // An AAC encoder puts 2112 frames of silence in front; an .m4a says so and Core Audio leaves them out, so the
        // song's as long as it was and its beats where they were. Plain .aac can't say, so it may keep them.
        if (container == "m4af")
            Assert.InRange((int)pcm.Frames, FRAMES - 1024, FRAMES + 1024);
        else
            Assert.InRange((int)pcm.Frames, FRAMES - 1024, FRAMES + 4096);

        // Lossy, so not sample for sample, but the same loudness: a sine at 0.5 has an RMS of about 0.354.
        var middle = pcm.Samples.AsSpan(pcm.Samples.Length / 4, pcm.Samples.Length / 2);
        var rms = Math.Sqrt(middle.ToArray().Average(sample => (double)sample * sample));
        Assert.InRange(rms, 0.33, 0.38);

        if (container == "m4af")
        {
            // And in step with it: lined up with the tone, the difference is small next to the tone itself.
            var error = 0.0;
            for (var frame = RATE / 2; frame < RATE; frame++)
                error += Math.Pow(pcm.Samples[frame * 2] - Expected(frame), 2);
            Assert.True(Math.Sqrt(error / (RATE / 2)) < 0.05, $"RMS difference from the tone: {Math.Sqrt(error / (RATE / 2))}");
        }
    }

    [MacFact]
    public void A_Mac_lists_AAC_and_ALAC_files_but_not_WMA()
    {
        Assert.Contains(".m4a", MusicLibrary.Extensions);
        Assert.Contains(".aac", MusicLibrary.Extensions);
        Assert.DoesNotContain(".wma", MusicLibrary.Extensions);
    }

    [MacFact]
    public void A_file_Core_Audio_cant_read_says_what_both_decoders_said()
    {
        var path = _folder["broken.m4a"];
        File.WriteAllBytes(path, [1, 2, 3, 4, 5, 6, 7, 8]);

        var error = Assert.Throws<InvalidOperationException>(() => AudioDecoder.Decode(path));

        Assert.Contains("SDL_mixer:", error.Message);
        Assert.Contains("Core Audio:", error.Message);
    }

    [MacFact]
    public void An_m4a_s_length_comes_from_Core_Audio_with_no_names_where_it_has_no_tags()
    {
        var path = Convert("song.m4a", "m4af", "aac");

        var tags = WavFile.ReadAnyTags(path);

        Assert.Equal((null, null, null, null), (tags.Title, tags.Artist, tags.Album, tags.Genre));
        Assert.NotNull(tags.Duration);
        Assert.Equal(2, tags.Duration!.Value.TotalSeconds, 1);
    }

    [MacFact]
    public void A_file_Core_Audio_cant_open_has_no_tags()
    {
        var path = _folder["broken.mp3"];
        File.WriteAllBytes(path, [1, 2, 3, 4, 5, 6, 7, 8]);

        Assert.Equal(default, WavFile.ReadAnyTags(path));
    }

    [Theory]
    [InlineData(0x666D743F, "'fmt?'")]
    [InlineData(-50, "error -50")]
    public void Core_Audio_s_errors_read_as_Apple_writes_them(int status, string described) =>
        Assert.Equal(described, CoreAudioDecoder.Describe(status));

    /// <summary>
    /// A 16-bit stereo WAV of the tone, made into <paramref name="name"/> by afconvert.
    /// </summary>
    string Convert(string name, string container, string codec)
    {
        var wav = _folder["tone.wav"];
        WriteTone(wav);
        var path = _folder[name];
        var start = new ProcessStartInfo("afconvert") { RedirectStandardError = true, RedirectStandardOutput = true };
        foreach (var argument in new[] { "-f", container, "-d", codec, wav, path })
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var said = process.StandardError.ReadToEnd() + process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, $"afconvert failed: {said}");
        return path;
    }

    static void WriteTone(string path)
    {
        using var writer = new BinaryWriter(File.Create(path));
        writer.Write("RIFF"u8);
        writer.Write(36 + FRAMES * 4);
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)2);
        writer.Write(RATE);
        writer.Write(RATE * 4);
        writer.Write((short)4);
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write(FRAMES * 4);
        for (var frame = 0; frame < FRAMES; frame++)
        {
            var sample = (short)Math.Round(Expected(frame) * 32768);
            writer.Write(sample);
            writer.Write(sample);
        }
    }
}
