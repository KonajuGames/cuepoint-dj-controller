using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace Cuepoint.Audio;

/// <summary>
/// Decodes audio with FFmpeg's libraries, for the formats SDL_mixer has no decoder for: AAC and ALAC in .m4a files or
/// plain .aac, and anything else FFmpeg can read. Linux's counterpart of <see cref="MediaFoundationDecoder"/> and
/// <see cref="CoreAudioDecoder"/>, using whichever of FFmpeg 5.1 to 8 the system has. The demuxer and decoder between
/// them leave out the silence an AAC encoder puts at the start, as an .m4a says, so a song's beats fall where they do
/// in other players.
/// </summary>
/// <remarks>
/// The libraries are loaded by name rather than linked, since each FFmpeg release changes their file names. Fields are
/// read only from the starts of FFmpeg's structs, which haven't moved in years; the rest comes through functions and
/// AVOptions.
/// </remarks>
static unsafe class FfmpegDecoder
{
    /// <summary>
    /// FFmpeg's major versions, newest first: libavformat's and libavcodec's (always the same), and libavutil's.
    /// </summary>
    static readonly (int Format, int Util)[] Versions = [(62, 60), (61, 59), (60, 58), (59, 57)];

    const int AVMEDIA_TYPE_AUDIO = 1;
    const int AV_LOG_QUIET = -8;
    const int SEEK_CUR = 1;
    const int EAGAIN = -11;
    static readonly int AVERROR_EOF = -('E' | 'O' << 8 | 'F' << 16 | ' ' << 24);

    // Offsets into FFmpeg's structs, on 64-bit systems.
    const int FORMAT_PB = 32;
    const int FORMAT_NB_STREAMS = 44;
    const int FORMAT_STREAMS = 48;
    const int PACKET_STREAM_INDEX = 36;
    const int FRAME_EXTENDED_DATA = 96;
    const int FRAME_NB_SAMPLES = 112;
    const int FRAME_FORMAT = 116;

    static readonly Lazy<Api> Loaded = new(Api.Load);

    /// <summary>
    /// Decodes all of <paramref name="path"/> to 32-bit float samples.
    /// </summary>
    [SupportedOSPlatform("linux")]
    public static PcmAudio Decode(string path)
    {
        var collector = new PcmCollector();
        Stream(path, collector);
        return collector.ToPcm();
    }

    /// <summary>
    /// Decodes all of <paramref name="path"/> into <paramref name="sink"/> as 32-bit float samples, at the file's own
    /// sample rate and number of channels. Throws if FFmpeg isn't installed or can't read the file.
    /// </summary>
    [SupportedOSPlatform("linux")]
    public static void Stream(string path, IPcmSink sink)
    {
        var api = Loaded.Value;
        nint format = 0;
        nint codec = 0;
        nint packet = 0;
        nint frame = 0;
        try
        {
            // "file:" so a colon in the path isn't taken for some other protocol.
            var name = Encoding.UTF8.GetBytes("file:" + Path.GetFullPath(path) + "\0");
            fixed (byte* bytes = name)
                api.Check(api.OpenInput(&format, bytes, 0, 0), "open the file");
            api.Check(api.FindStreamInfo(format, 0), "read the file's streams");

            nint decoder;
            var index = api.FindBestStream(format, AVMEDIA_TYPE_AUDIO, -1, -1, &decoder, 0);
            api.Check(index, "find a sound stream");
            var parameters = api.CodecParameters(Stream(format, index), index);

            codec = api.AllocContext(decoder);
            if (codec == 0)
                throw new OutOfMemoryException("FFmpeg couldn't make a decoder");
            api.Check(api.ParametersToContext(codec, parameters), "set up the decoder");
            api.Check(api.OpenCodec(codec, decoder, 0), "open the decoder");

            long sampleRate;
            api.Check(api.OptGetInt(codec, "ar"u8, 0, &sampleRate), "read the sample rate");
            ChannelLayout layout;
            api.Check(api.OptGetChannelLayout(codec, "ch_layout"u8, 0, &layout), "read the channels");
            var channels = layout.Channels;
            api.ChannelLayoutUninit(&layout);
            if (channels <= 0 || sampleRate <= 0)
                throw new NotSupportedException($"FFmpeg found {channels} channels at {sampleRate} Hz");

            sink.Start(channels, (int)sampleRate);

            packet = api.PacketAlloc();
            frame = api.FrameAlloc();
            if (packet == 0 || frame == 0)
                throw new OutOfMemoryException("FFmpeg couldn't make room to decode");

            var reading = new Reading(api, *(nint*)(format + FORMAT_PB), codec, frame, channels, sink);

            while (true)
            {
                var read = api.ReadFrame(format, packet);
                if (read == AVERROR_EOF)
                    break;
                api.Check(read, "read the file");
                try
                {
                    if (*(int*)(packet + PACKET_STREAM_INDEX) == index)
                    {
                        var sent = api.SendPacket(codec, packet);
                        // A packet the decoder can't make sense of is skipped, as players do, rather than ending the song.
                        if (sent < 0 && sent != EAGAIN)
                            continue;
                        reading.Drain();
                    }
                }
                finally
                {
                    api.PacketUnref(packet);
                }
            }

            api.SendPacket(codec, 0);
            reading.Drain();
        }
        finally
        {
            if (frame != 0)
                api.FrameFree(&frame);
            if (packet != 0)
                api.PacketFree(&packet);
            if (codec != 0)
                api.FreeContext(&codec);
            if (format != 0)
                api.CloseInput(&format);
        }
    }

    /// <summary>
    /// Takes decoded frames from the decoder into the sink, as interleaved floats.
    /// </summary>
    sealed class Reading(Api api, nint pb, nint codec, nint frame, int channels, IPcmSink sink)
    {
        readonly long _size = pb == 0 ? 0 : api.AvioSize(pb);
        float[] _samples = [];

        /// <summary>
        /// Hands on every frame the decoder has ready.
        /// </summary>
        public void Drain()
        {
            while (true)
            {
                var received = api.ReceiveFrame(codec, frame);
                if (received == EAGAIN || received == AVERROR_EOF)
                    return;
                api.Check(received, "decode the file");

                var frames = *(int*)(frame + FRAME_NB_SAMPLES);
                if (frames <= 0)
                    continue;
                if (_samples.Length < frames * channels)
                    _samples = new float[frames * channels];
                Interleave(*(byte***)(frame + FRAME_EXTENDED_DATA), *(int*)(frame + FRAME_FORMAT), channels, frames, _samples);
                sink.Write(_samples.AsSpan(0, frames * channels), Progress());
            }
        }

        /// <summary>
        /// How far through the file the reading is, clamped as compressed files needn't be even.
        /// </summary>
        float Progress() => _size <= 0 ? 0 : Math.Clamp((float)api.AvioSeek(pb, 0, SEEK_CUR) / _size, 0, 1);
    }

    static nint Stream(nint format, int index)
    {
        var count = *(uint*)(format + FORMAT_NB_STREAMS);
        if ((uint)index >= count)
            throw new InvalidOperationException($"FFmpeg chose stream {index} of {count}");
        return (*(nint**)(format + FORMAT_STREAMS))[index];
    }

    /// <summary>
    /// Writes <paramref name="frames"/> frames of FFmpeg's samples, packed or a plane to a channel, into
    /// <paramref name="output"/> as interleaved floats.
    /// </summary>
    internal static void Interleave(byte** planes, int format, int channels, int frames, Span<float> output)
    {
        var planar = format is >= 5 and <= 9 or 11;
        var packed = format switch
        {
            >= 5 and <= 9 => format - 5,
            11 => 10,
            _ => format,
        };
        for (var channel = 0; channel < channels; channel++)
        {
            var plane = planar ? planes[channel] : planes[0];
            var step = planar ? 1 : channels;
            var first = planar ? 0 : channel;
            for (var i = 0; i < frames; i++)
            {
                var at = first + i * step;
                output[i * channels + channel] = packed switch
                {
                    0 => (plane[at] - 128) / 128f,
                    1 => ((short*)plane)[at] / 32768f,
                    2 => (float)(((int*)plane)[at] / 2147483648.0),
                    3 => ((float*)plane)[at],
                    4 => (float)((double*)plane)[at],
                    10 => (float)(((long*)plane)[at] / 9223372036854775808.0),
                    _ => throw new NotSupportedException($"FFmpeg gave samples in format {format}"),
                };
            }
        }
    }

    /// <summary>
    /// FFmpeg's AVChannelLayout, which is the same in every version that has it.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    struct ChannelLayout
    {
        public int Order;
        public int Channels;
        public ulong Mask;
        public nint Opaque;
    }

    /// <summary>
    /// The FFmpeg functions used, from whichever version's libraries are installed.
    /// </summary>
    sealed class Api
    {
        public required int FormatVersion { get; init; }

        public required delegate* unmanaged<nint*, byte*, nint, nint, int> OpenInput { get; init; }
        public required delegate* unmanaged<nint, nint, int> FindStreamInfo { get; init; }
        public required delegate* unmanaged<nint, int, int, int, nint*, int, int> FindBestStream { get; init; }
        public required delegate* unmanaged<nint, nint, int> ReadFrame { get; init; }
        public required delegate* unmanaged<nint*, void> CloseInput { get; init; }
        public required delegate* unmanaged<nint, long, int, long> AvioSeek { get; init; }
        public required delegate* unmanaged<nint, long> AvioSize { get; init; }

        public required delegate* unmanaged<nint, nint> AllocContext { get; init; }
        public required delegate* unmanaged<nint, nint, int> ParametersToContext { get; init; }
        public required delegate* unmanaged<nint, nint, nint, int> OpenCodec { get; init; }
        public required delegate* unmanaged<nint, nint, int> SendPacket { get; init; }
        public required delegate* unmanaged<nint, nint, int> ReceiveFrame { get; init; }
        public required delegate* unmanaged<nint*, void> FreeContext { get; init; }
        public required delegate* unmanaged<nint> PacketAlloc { get; init; }
        public required delegate* unmanaged<nint, void> PacketUnref { get; init; }
        public required delegate* unmanaged<nint*, void> PacketFree { get; init; }

        public required delegate* unmanaged<nint> FrameAlloc { get; init; }
        public required delegate* unmanaged<nint*, void> FrameFree { get; init; }
        public required delegate* unmanaged<nint, byte*, int, long*, int> OptGetIntRaw { get; init; }
        public required delegate* unmanaged<nint, byte*, int, ChannelLayout*, int> OptGetChannelLayoutRaw { get; init; }
        public required delegate* unmanaged<ChannelLayout*, void> ChannelLayoutUninit { get; init; }
        public required delegate* unmanaged<int, byte*, nuint, int> StrError { get; init; }

        public int OptGetInt(nint target, ReadOnlySpan<byte> name, int flags, long* value)
        {
            Span<byte> terminated = stackalloc byte[name.Length + 1];
            name.CopyTo(terminated);
            fixed (byte* bytes = terminated)
                return OptGetIntRaw(target, bytes, flags, value);
        }

        public int OptGetChannelLayout(nint target, ReadOnlySpan<byte> name, int flags, ChannelLayout* value)
        {
            Span<byte> terminated = stackalloc byte[name.Length + 1];
            name.CopyTo(terminated);
            fixed (byte* bytes = terminated)
                return OptGetChannelLayoutRaw(target, bytes, flags, value);
        }

        /// <summary>
        /// A stream's codec parameters. AVStream gained a class pointer ahead of them in libavformat 60.
        /// </summary>
        public nint CodecParameters(nint stream, int index)
        {
            var indexAt = FormatVersion >= 60 ? 8 : 0;
            if (*(int*)(stream + indexAt) != index)
                throw new NotSupportedException($"This version of FFmpeg's libavformat ({FormatVersion}) isn't laid out as expected");
            return *(nint*)(stream + indexAt + 8);
        }

        public void Check(int status, string doing)
        {
            if (status >= 0)
                return;
            var message = stackalloc byte[256];
            var described = StrError(status, message, 256) == 0
                ? Marshal.PtrToStringUTF8((nint)message) ?? $"error {status}"
                : $"error {status}";
            throw new InvalidOperationException($"FFmpeg couldn't {doing} ({described})");
        }

        public static Api Load()
        {
            foreach (var (formatVersion, utilVersion) in Versions)
            {
                if (!NativeLibrary.TryLoad($"libavformat.so.{formatVersion}", out var format))
                    continue;
                if (!NativeLibrary.TryLoad($"libavcodec.so.{formatVersion}", out var codec)
                    || !NativeLibrary.TryLoad($"libavutil.so.{utilVersion}", out var util))
                    continue;

                var setLogLevel = (delegate* unmanaged<int, void>)NativeLibrary.GetExport(util, "av_log_set_level");
                setLogLevel(AV_LOG_QUIET);

                return new Api
                {
                    FormatVersion = formatVersion,
                    OpenInput = (delegate* unmanaged<nint*, byte*, nint, nint, int>)NativeLibrary.GetExport(format, "avformat_open_input"),
                    FindStreamInfo = (delegate* unmanaged<nint, nint, int>)NativeLibrary.GetExport(format, "avformat_find_stream_info"),
                    FindBestStream = (delegate* unmanaged<nint, int, int, int, nint*, int, int>)NativeLibrary.GetExport(format, "av_find_best_stream"),
                    ReadFrame = (delegate* unmanaged<nint, nint, int>)NativeLibrary.GetExport(format, "av_read_frame"),
                    CloseInput = (delegate* unmanaged<nint*, void>)NativeLibrary.GetExport(format, "avformat_close_input"),
                    AvioSeek = (delegate* unmanaged<nint, long, int, long>)NativeLibrary.GetExport(format, "avio_seek"),
                    AvioSize = (delegate* unmanaged<nint, long>)NativeLibrary.GetExport(format, "avio_size"),
                    AllocContext = (delegate* unmanaged<nint, nint>)NativeLibrary.GetExport(codec, "avcodec_alloc_context3"),
                    ParametersToContext = (delegate* unmanaged<nint, nint, int>)NativeLibrary.GetExport(codec, "avcodec_parameters_to_context"),
                    OpenCodec = (delegate* unmanaged<nint, nint, nint, int>)NativeLibrary.GetExport(codec, "avcodec_open2"),
                    SendPacket = (delegate* unmanaged<nint, nint, int>)NativeLibrary.GetExport(codec, "avcodec_send_packet"),
                    ReceiveFrame = (delegate* unmanaged<nint, nint, int>)NativeLibrary.GetExport(codec, "avcodec_receive_frame"),
                    FreeContext = (delegate* unmanaged<nint*, void>)NativeLibrary.GetExport(codec, "avcodec_free_context"),
                    PacketAlloc = (delegate* unmanaged<nint>)NativeLibrary.GetExport(codec, "av_packet_alloc"),
                    PacketUnref = (delegate* unmanaged<nint, void>)NativeLibrary.GetExport(codec, "av_packet_unref"),
                    PacketFree = (delegate* unmanaged<nint*, void>)NativeLibrary.GetExport(codec, "av_packet_free"),
                    FrameAlloc = (delegate* unmanaged<nint>)NativeLibrary.GetExport(util, "av_frame_alloc"),
                    FrameFree = (delegate* unmanaged<nint*, void>)NativeLibrary.GetExport(util, "av_frame_free"),
                    OptGetIntRaw = (delegate* unmanaged<nint, byte*, int, long*, int>)NativeLibrary.GetExport(util, "av_opt_get_int"),
                    OptGetChannelLayoutRaw = (delegate* unmanaged<nint, byte*, int, ChannelLayout*, int>)NativeLibrary.GetExport(util, "av_opt_get_chlayout"),
                    ChannelLayoutUninit = (delegate* unmanaged<ChannelLayout*, void>)NativeLibrary.GetExport(util, "av_channel_layout_uninit"),
                    StrError = (delegate* unmanaged<int, byte*, nuint, int>)NativeLibrary.GetExport(util, "av_strerror"),
                };
            }
            throw new DllNotFoundException(
                "FFmpeg isn't installed (libavformat, libavcodec and libavutil, from FFmpeg 5.1 to 8); install ffmpeg to play .m4a songs"
            );
        }
    }
}
