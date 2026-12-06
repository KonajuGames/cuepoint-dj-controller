using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace Cuepoint.Audio;

/// <summary>
/// Decodes audio with the Mac's own Core Audio codecs, for the formats SDL_mixer has no decoder for: AAC and ALAC, in
/// .m4a files or plain .aac, and anything else the Mac can play. The Mac's counterpart of
/// <see cref="MediaFoundationDecoder"/>, with nothing to install: AudioToolbox's ExtAudioFile reads the file and hands
/// back float samples, leaving out the silence an AAC encoder puts at the start, so a song's beats fall where they do
/// in other players.
/// </summary>
static unsafe partial class CoreAudioDecoder
{
    const string AUDIO_TOOLBOX = "/System/Library/Frameworks/AudioToolbox.framework/AudioToolbox";
    const string CORE_FOUNDATION = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";

    static readonly uint FileDataFormat = FourCc("ffmt");
    static readonly uint ClientDataFormat = FourCc("cfmt");
    static readonly uint FileLengthFrames = FourCc("#frm");
    static readonly uint LinearPcm = FourCc("lpcm");

    const uint kAudioFormatFlagIsFloat = 1;
    const uint kAudioFormatFlagIsPacked = 8;

    /// <summary>
    /// How many frames are asked for at a time.
    /// </summary>
    const int CHUNK_FRAMES = 16384;

    /// <summary>
    /// Decodes all of <paramref name="path"/> to 32-bit float samples.
    /// </summary>
    [SupportedOSPlatform("macos")]
    public static PcmAudio Decode(string path)
    {
        var collector = new PcmCollector();
        Stream(path, collector);
        return collector.ToPcm();
    }

    /// <summary>
    /// Decodes all of <paramref name="path"/> into <paramref name="sink"/> as 32-bit float samples, at the file's own
    /// sample rate and number of channels.
    /// </summary>
    [SupportedOSPlatform("macos")]
    public static void Stream(string path, IPcmSink sink)
    {
        var file = Open(path);
        try
        {
            AudioStreamBasicDescription source;
            var size = (uint)sizeof(AudioStreamBasicDescription);
            Check(ExtAudioFileGetProperty(file, FileDataFormat, &size, &source), "read the file's format");
            var channels = (int)source.ChannelsPerFrame;
            var sampleRate = (int)Math.Round(source.SampleRate);
            if (channels <= 0 || sampleRate <= 0)
                throw new NotSupportedException($"Core Audio found {channels} channels at {source.SampleRate} Hz");

            // Interleaved floats at the file's own rate, so Core Audio decodes but doesn't resample.
            var client = new AudioStreamBasicDescription
            {
                SampleRate = source.SampleRate,
                FormatId = LinearPcm,
                FormatFlags = kAudioFormatFlagIsFloat | kAudioFormatFlagIsPacked,
                BytesPerPacket = (uint)(sizeof(float) * channels),
                FramesPerPacket = 1,
                BytesPerFrame = (uint)(sizeof(float) * channels),
                ChannelsPerFrame = (uint)channels,
                BitsPerChannel = 32,
            };
            Check(
                ExtAudioFileSetProperty(file, ClientDataFormat, (uint)sizeof(AudioStreamBasicDescription), &client),
                "ask for float samples"
            );

            // The length is in the file's frames, which are the same as the samples' here as nothing's resampled. It's
            // only for progress, which is clamped rather than trusted.
            long length = 0;
            size = sizeof(long);
            if (ExtAudioFileGetProperty(file, FileLengthFrames, &size, &length) != 0)
                length = 0;
            length = Math.Max(1, length);

            sink.Start(channels, sampleRate);

            var samples = new float[CHUNK_FRAMES * channels];
            long done = 0;
            fixed (float* buffer = samples)
            {
                while (true)
                {
                    var list = new AudioBufferList
                    {
                        NumberBuffers = 1,
                        Buffer = new AudioBuffer
                        {
                            NumberChannels = (uint)channels,
                            DataByteSize = (uint)(samples.Length * sizeof(float)),
                            Data = buffer,
                        },
                    };
                    var frames = (uint)CHUNK_FRAMES;
                    Check(ExtAudioFileRead(file, &frames, &list), "decode the file");
                    if (frames == 0)
                        break;

                    done += frames;
                    sink.Write(samples.AsSpan(0, (int)frames * channels), Math.Clamp((float)done / length, 0, 1));
                }
            }
        }
        finally
        {
            ExtAudioFileDispose(file);
        }
    }

    static nint Open(string path)
    {
        var bytes = Encoding.UTF8.GetBytes(Path.GetFullPath(path));
        nint url;
        fixed (byte* pathBytes = bytes)
            url = CFURLCreateFromFileSystemRepresentation(0, pathBytes, bytes.Length, 0);
        if (url == 0)
            throw new InvalidOperationException("Core Audio couldn't make a URL of the file's path");

        try
        {
            nint file;
            Check(ExtAudioFileOpenURL(url, &file), "open the file");
            return file;
        }
        finally
        {
            CFRelease(url);
        }
    }

    static void Check(int status, string doing)
    {
        if (status != 0)
            throw new InvalidOperationException($"Core Audio couldn't {doing} ({Describe(status)})");
    }

    /// <summary>
    /// An OSStatus as Apple writes them: most are four letters ('typ?', 'fmt?'), the rest a number.
    /// </summary>
    internal static string Describe(int status)
    {
        Span<byte> letters = stackalloc byte[4];
        for (var i = 0; i < 4; i++)
            letters[i] = (byte)(status >> (24 - 8 * i));
        foreach (var letter in letters)
            if (letter < 0x20 || letter > 0x7E)
                return $"error {status}";
        return $"'{Encoding.ASCII.GetString(letters)}'";
    }

    static uint FourCc(string code) => (uint)(code[0] << 24 | code[1] << 16 | code[2] << 8 | code[3]);

    [StructLayout(LayoutKind.Sequential)]
    struct AudioStreamBasicDescription
    {
        public double SampleRate;
        public uint FormatId;
        public uint FormatFlags;
        public uint BytesPerPacket;
        public uint FramesPerPacket;
        public uint BytesPerFrame;
        public uint ChannelsPerFrame;
        public uint BitsPerChannel;
        public uint Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct AudioBuffer
    {
        public uint NumberChannels;
        public uint DataByteSize;
        public void* Data;
    }

    /// <summary>
    /// An AudioBufferList with room for the one buffer interleaved samples need.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    struct AudioBufferList
    {
        public uint NumberBuffers;
        public AudioBuffer Buffer;
    }

    [LibraryImport(AUDIO_TOOLBOX)]
    private static partial int ExtAudioFileOpenURL(nint url, nint* file);

    [LibraryImport(AUDIO_TOOLBOX)]
    private static partial int ExtAudioFileGetProperty(nint file, uint property, uint* size, void* data);

    [LibraryImport(AUDIO_TOOLBOX)]
    private static partial int ExtAudioFileSetProperty(nint file, uint property, uint size, void* data);

    [LibraryImport(AUDIO_TOOLBOX)]
    private static partial int ExtAudioFileRead(nint file, uint* frames, AudioBufferList* data);

    [LibraryImport(AUDIO_TOOLBOX)]
    private static partial int ExtAudioFileDispose(nint file);

    [LibraryImport(CORE_FOUNDATION)]
    private static partial nint CFURLCreateFromFileSystemRepresentation(nint allocator, byte* buffer, nint length, byte isDirectory);

    [LibraryImport(CORE_FOUNDATION)]
    private static partial void CFRelease(nint value);
}
