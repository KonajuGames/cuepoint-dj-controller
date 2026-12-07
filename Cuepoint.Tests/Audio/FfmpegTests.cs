using System.Diagnostics;
using Cuepoint.Audio;
using Cuepoint.Music;

namespace Cuepoint.Tests.Audio;

/// <summary>
/// AAC, ALAC and WMA on Linux, decoded by <see cref="FfmpegDecoder"/> once SDL_mixer gives up on them, from files the
/// ffmpeg command makes of a tone written here.
/// </summary>
public sealed class FfmpegTests : IDisposable
{
    const int RATE = 44100;
    const int FRAMES = RATE * 2;

    readonly TempFolder _folder = new();

    public void Dispose() => _folder.Dispose();

    static float Expected(int frame) => (float)(Math.Sin(2 * Math.PI * 440 * frame / RATE) * 0.5);

    [LinuxFact]
    public void ALAC_decodes_to_exactly_the_samples_it_was_made_from()
    {
        var path = Convert("song.m4a", "alac");

        var (pcm, _, _) = AudioDecoder.Decode(path);

        Assert.Equal((2, RATE, FRAMES), (pcm.Channels, pcm.SampleRate, (int)pcm.Frames));
        for (var i = 0; i < pcm.Samples.Length; i++)
            Assert.InRange(pcm.Samples[i], Expected(i / 2) - 0.0001f, Expected(i / 2) + 0.0001f);
    }

    [LinuxTheory]
    [InlineData("song.m4a")]
    [InlineData("song.aac")]
    public void AAC_decodes_to_the_tone_without_the_encoder_s_silence_in_front(string name)
    {
        var path = Convert(name, "aac");

        var (pcm, _, _) = AudioDecoder.Decode(path);

        Assert.Equal((2, RATE), (pcm.Channels, pcm.SampleRate));

        // An AAC encoder puts silence in front; an .m4a says how much and FFmpeg leaves it out, so the song's as long
        // as it was and its beats where they were. Plain .aac can't say, so it may keep it.
        var m4a = name.EndsWith(".m4a");
        if (m4a)
            Assert.InRange((int)pcm.Frames, FRAMES - 1024, FRAMES + 1024);
        else
            Assert.InRange((int)pcm.Frames, FRAMES - 1024, FRAMES + 4096);

        // Lossy, so not sample for sample, but the same loudness: a sine at 0.5 has an RMS of about 0.354.
        var middle = pcm.Samples.AsSpan(pcm.Samples.Length / 4, pcm.Samples.Length / 2);
        var rms = Math.Sqrt(middle.ToArray().Average(sample => (double)sample * sample));
        Assert.InRange(rms, 0.33, 0.38);

        if (m4a)
        {
            // And in step with it: lined up with the tone, the difference is small next to the tone itself.
            var error = 0.0;
            for (var frame = RATE / 2; frame < RATE; frame++)
                error += Math.Pow(pcm.Samples[frame * 2] - Expected(frame), 2);
            Assert.True(Math.Sqrt(error / (RATE / 2)) < 0.05, $"RMS difference from the tone: {Math.Sqrt(error / (RATE / 2))}");
        }
    }

    [LinuxFact]
    public void WMA_decodes_to_the_tone()
    {
        var path = Convert("song.wma", "wmav2");

        var (pcm, _, _) = AudioDecoder.Decode(path);

        Assert.Equal((2, RATE), (pcm.Channels, pcm.SampleRate));
        Assert.InRange((int)pcm.Frames, FRAMES - 4096, FRAMES + 4096);
    }

    [LinuxFact]
    public void Linux_lists_AAC_ALAC_and_WMA_files()
    {
        Assert.Contains(".m4a", MusicLibrary.Extensions);
        Assert.Contains(".aac", MusicLibrary.Extensions);
        Assert.Contains(".wma", MusicLibrary.Extensions);
    }

    [LinuxFact]
    public void A_file_FFmpeg_cant_read_says_what_both_decoders_said()
    {
        var path = _folder["broken.m4a"];
        File.WriteAllBytes(path, [1, 2, 3, 4, 5, 6, 7, 8]);

        var error = Assert.Throws<InvalidOperationException>(() => AudioDecoder.Decode(path));

        Assert.Contains("SDL_mixer:", error.Message);
        Assert.Contains("FFmpeg:", error.Message);
    }

    [LinuxFact]
    public void A_song_with_a_colon_in_its_name_still_opens()
    {
        var path = Convert("http: song.m4a", "alac");

        var (pcm, _, _) = AudioDecoder.Decode(path);

        Assert.Equal(FRAMES, (int)pcm.Frames);
    }

    [Theory]
    [InlineData(1)] // Signed 16-bit, interleaved
    [InlineData(3)] // Float, interleaved
    [InlineData(8)] // Float, a plane to a channel
    [InlineData(7)] // Signed 32-bit, a plane to a channel
    public unsafe void FFmpeg_s_samples_come_out_interleaved_as_floats(int format)
    {
        float[] left = [0.5f, -0.25f, 0];
        float[] right = [-1, 0.75f, 0.125f];
        byte[] Packed(Func<float, byte[]> bytes) => [.. left.Zip(right).SelectMany(pair => bytes(pair.First).Concat(bytes(pair.Second)))];
        byte[] Plane(float[] channel, Func<float, byte[]> bytes) => [.. channel.SelectMany(bytes)];
        static byte[] S16(float value) => BitConverter.GetBytes((short)(value * 32768));
        static byte[] S32(float value) => BitConverter.GetBytes((int)(value * 2147483648.0));

        byte[][] planes = format switch
        {
            1 => [Packed(S16)],
            3 => [Packed(BitConverter.GetBytes)],
            8 => [Plane(left, BitConverter.GetBytes), Plane(right, BitConverter.GetBytes)],
            _ => [Plane(left, S32), Plane(right, S32)],
        };

        var output = new float[6];
        fixed (byte* first = planes[0])
        fixed (byte* second = planes.Length > 1 ? planes[1] : planes[0])
        {
            var pointers = stackalloc byte*[] { first, second };
            FfmpegDecoder.Interleave(pointers, format, 2, 3, output);
        }

        Assert.Equal([0.5f, -1, -0.25f, 0.75f, 0, 0.125f], output);
    }

    /// <summary>
    /// A 16-bit stereo WAV of the tone, made into <paramref name="name"/> by ffmpeg with <paramref name="codec"/>.
    /// </summary>
    string Convert(string name, string codec)
    {
        var wav = _folder["tone.wav"];
        WriteTone(wav);
        var path = _folder[name];
        var start = new ProcessStartInfo("ffmpeg") { RedirectStandardError = true, RedirectStandardOutput = true };
        foreach (var argument in new[] { "-nostdin", "-loglevel", "error", "-y", "-i", wav, "-c:a", codec, "file:" + path })
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var said = process.StandardError.ReadToEnd() + process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, $"ffmpeg failed: {said}");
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
