using Brutal.SdlApi;

namespace Cuepoint.Audio;

/// <summary>
/// Decodes any song a deck can play: <see cref="Aiff"/> for AIFF, SDL_mixer for MP3, WAV, FLAC and OGG, and the
/// system's own codecs for what it can't (AAC and ALAC in .m4a, chiefly): Media Foundation on Windows, Core Audio on a
/// Mac, FFmpeg's libraries on Linux.
/// </summary>
static class AudioDecoder
{
    /// <summary>
    /// Decodes all of <paramref name="path"/>, with any title and artist SDL_mixer finds in its tags.
    /// </summary>
    public static (PcmAudio Audio, string? Title, string? Artist) Decode(string path)
    {
        var collector = new PcmCollector();
        var (title, artist) = Stream(path, collector);
        return (collector.ToPcm(), title, artist);
    }

    /// <summary>
    /// Decodes <paramref name="path"/> into <paramref name="sink"/>. The system's decoder takes over only if SDL_mixer
    /// can't start on the file, so the sink never sees samples from both.
    /// </summary>
    public static (string? Title, string? Artist) Stream(string path, IPcmSink sink)
    {
        var started = new StartWatch(sink);
        if (Aiff.IsAiff(path))
        {
            try
            {
                return Aiff.Stream(path, started);
            }
            catch (NotSupportedException) when (!started.HasStarted)
            {
                // A compressed AIFF-C (μ-law and the like), which SDL_mixer may know.
            }
        }

        try
        {
            return SdlPcmDecoder.Stream(path, started);
        }
        catch (SdlException sdlError) when (!started.HasStarted && SystemDecoder is { } system && File.Exists(path))
        {
            try
            {
                if (OperatingSystem.IsWindows())
                    MediaFoundationDecoder.Stream(path, sink);
                else if (OperatingSystem.IsMacOS())
                    CoreAudioDecoder.Stream(path, sink);
                else if (OperatingSystem.IsLinux())
                    FfmpegDecoder.Stream(path, sink);
                return (null, null);
            }
            catch (Exception systemError) when (systemError is not OperationCanceledException)
            {
                throw new InvalidOperationException(
                    $"Couldn't decode {System.IO.Path.GetFileName(path)}. SDL_mixer: {sdlError.Message} {system}: {systemError.Message}",
                    systemError
                );
            }
        }
    }

    /// <summary>
    /// The system's own decoder, for what SDL_mixer can't decode, by name: Media Foundation on Windows, Core Audio on
    /// a Mac, FFmpeg on Linux; null elsewhere.
    /// </summary>
    static string? SystemDecoder =>
        OperatingSystem.IsWindows() ? "Media Foundation"
        : OperatingSystem.IsMacOS() ? "Core Audio"
        : OperatingSystem.IsLinux() ? "FFmpeg"
        : null;

    sealed class StartWatch(IPcmSink inner) : IPcmSink
    {
        public bool HasStarted { get; private set; }

        public void Start(int channels, int sampleRate)
        {
            HasStarted = true;
            inner.Start(channels, sampleRate);
        }

        public void Write(ReadOnlySpan<float> samples, float progress) => inner.Write(samples, progress);
    }
}
