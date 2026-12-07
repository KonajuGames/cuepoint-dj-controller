using System.Buffers.Binary;
using System.Text;
using System.Text.RegularExpressions;

namespace Cuepoint.Audio;

/// <summary>
/// A song's title, artist, album, genre and length, read straight from the file, for where there's no Windows property
/// system or Core Audio to ask (Linux): the counterpart of <see cref="EmbeddedCover"/>. An MP3's ID3v2 tag (an ID3v1
/// tag at its end for what that lacks) and its length from its Xing, Info or VBRI header, or its bit rate; an M4A's
/// iTunes items and its "mvhd" length; a FLAC's Vorbis comment and STREAMINFO; and an Ogg Vorbis or Opus file's
/// comments, its length from its last page. Safe on any thread, but it reads the file, so it's for a worker thread.
/// </summary>
static partial class EmbeddedTags
{
    /// <summary>
    /// The biggest tag or header read: room for one with a big cover in it, but not for something that isn't a tag.
    /// </summary>
    const int MAX_TAG_BYTES = 32 << 20;

    /// <summary>
    /// Whether this reads the tags of a file like <paramref name="path"/>.
    /// </summary>
    public static bool CanRead(string path) => Path.GetExtension(path).ToLowerInvariant() is ".mp3" or ".m4a" or ".mp4" or ".flac" or ".ogg" or ".oga" or ".opus";

    /// <summary>
    /// The tags of the song at <paramref name="path"/>, those it has; all null if it can't be read, or it's a kind
    /// this doesn't read.
    /// </summary>
    public static SongTags Read(string path)
    {
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var tags = Path.GetExtension(path).ToLowerInvariant() switch
            {
                ".mp3" => Mp3(file),
                ".m4a" or ".mp4" => Mp4(file),
                ".flac" => Flac(file),
                ".ogg" or ".oga" or ".opus" => Ogg(file),
                _ => default,
            };
            return tags with { Genre = NamedGenre(tags.Genre) };
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or EndOfStreamException or ArgumentException or InvalidDataException)
        {
            return default;
        }
    }

    // ------------------------------------------------------------------------------------------------------- MP3

    /// <summary>
    /// An MP3's tags: its ID3v2 tag, with what an ID3v1 tag at the end has for what that lacks, and its length from
    /// its first frame.
    /// </summary>
    static SongTags Mp3(Stream file)
    {
        var header = new byte[10];
        long audio = 0;
        SongTags id3 = default;
        if (file.ReadAtLeast(header, 10, throwOnEndOfStream: false) == 10 && header.AsSpan(0, 3).SequenceEqual("ID3"u8))
        {
            var size = Syncsafe(header.AsSpan(6, 4));
            audio = 10 + size + ((header[5] & 0x10) != 0 ? 10 : 0);
            var tag = new byte[10 + Math.Min(size, MAX_TAG_BYTES)];
            header.CopyTo(tag, 0);
            file.ReadAtLeast(tag.AsSpan(10), tag.Length - 10, throwOnEndOfStream: false);
            id3 = Id3Text.Read(tag);
        }

        var end = file.Length;
        SongTags v1 = default;
        if (file.Length >= audio + 128)
        {
            var last = new byte[128];
            file.Position = file.Length - 128;
            file.ReadExactly(last);
            if (last.AsSpan(0, 3).SequenceEqual("TAG"u8))
            {
                v1 = Id3v1(last);
                end -= 128;
            }
        }

        return new SongTags(
            id3.Title ?? v1.Title,
            id3.Artist ?? v1.Artist,
            id3.Album ?? v1.Album,
            Mp3Length(file, audio, end),
            id3.Genre ?? v1.Genre
        );
    }

    /// <summary>
    /// An ID3v1 tag: "TAG", then thirty bytes each of title, artist and album, four of year, thirty of comment, and a
    /// byte of genre, by its number in ID3's list.
    /// </summary>
    internal static SongTags Id3v1(ReadOnlySpan<byte> tag)
    {
        static string? Text(ReadOnlySpan<byte> field)
        {
            var end = field.IndexOf((byte)0);
            var text = Encoding.Latin1.GetString(end >= 0 ? field[..end] : field).Trim();
            return text.Length > 0 ? text : null;
        }
        return new SongTags(Text(tag.Slice(3, 30)), Text(tag.Slice(33, 30)), Text(tag.Slice(63, 30)), null, tag[127] < Genres.Length ? Genres[tag[127]] : null);
    }

    /// <summary>
    /// How long the MPEG audio between <paramref name="start"/> and <paramref name="end"/> plays for: from the frame
    /// count in the first frame's Xing or Info header (LAME's, which every VBR encoder writes, and most CBR ones), or
    /// its VBRI header (Fraunhofer's); otherwise from the first frame's bit rate, as it's constant. Null if no frame's
    /// found near the start.
    /// </summary>
    internal static TimeSpan? Mp3Length(Stream file, long start, long end)
    {
        // Some taggers leave padding, or a second tag, before the first frame; it's looked for a little way in.
        const int LOOK = 64 << 10;
        file.Position = start;
        var bytes = new byte[(int)Math.Min(LOOK + 2048, Math.Max(0, end - start))];
        var read = file.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
        for (var at = 0; at + 4 <= Math.Min(read, LOOK); at++)
        {
            if (MpegFrame.Parse(bytes.AsSpan(at)) is not { } frame)
                continue;
            // Taken as the first frame only if the next one's where it says, of the same kind, so stray bytes that
            // happen to look like a frame's start aren't.
            var next = at + frame.Length;
            if (next + 4 <= read && (MpegFrame.Parse(bytes.AsSpan(next)) is not { } following || !frame.SameKind(following)))
                continue;

            if (frame.Count(bytes.AsSpan(at, Math.Min(frame.Length, read - at))) is { } frames)
                return TimeSpan.FromSeconds((double)frames * frame.SamplesPerFrame / frame.SampleRate);
            var audioBytes = end - start - at;
            return audioBytes > 0 ? TimeSpan.FromSeconds(audioBytes * 8.0 / frame.BitRate) : null;
        }
        return null;
    }

    /// <summary>
    /// An MPEG audio frame's header: sync, version (1, 2, or 25 for the unofficial 2.5), layer, bit rate, sample rate,
    /// padding and channels.
    /// </summary>
    internal readonly record struct MpegFrame(int Version, int Layer, int BitRate, int SampleRate, int Length, bool Mono)
    {
        // Kilobits a second, by bit rate index: for MPEG-1 layers I, II and III, then MPEG-2 (and 2.5) layer I, and
        // layers II and III.
        static readonly int[][] BitRates =
        [
            [0, 32, 64, 96, 128, 160, 192, 224, 256, 288, 320, 352, 384, 416, 448],
            [0, 32, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320, 384],
            [0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320],
            [0, 32, 48, 56, 64, 80, 96, 112, 128, 144, 160, 176, 192, 224, 256],
            [0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160],
        ];

        // MPEG-1's; MPEG-2's are half, and MPEG-2.5's a quarter.
        static readonly int[] SampleRates = [44100, 48000, 32000];

        public int SamplesPerFrame => Layer == 1 ? 384 : Layer == 2 || Version == 1 ? 1152 : 576;

        public bool SameKind(MpegFrame other) => other.Version == Version && other.Layer == Layer && other.SampleRate == SampleRate;

        /// <summary>
        /// The frame whose header starts <paramref name="bytes"/>, if it is one; free-format bit rates aren't.
        /// </summary>
        public static MpegFrame? Parse(ReadOnlySpan<byte> bytes)
        {
            if (bytes.Length < 4 || bytes[0] != 0xFF || (bytes[1] & 0xE0) != 0xE0)
                return null;
            var version = ((bytes[1] >> 3) & 3) switch
            {
                0 => 25,
                2 => 2,
                3 => 1,
                _ => 0,
            };
            var layer = ((bytes[1] >> 1) & 3) switch
            {
                1 => 3,
                2 => 2,
                3 => 1,
                _ => 0,
            };
            var bitRateIndex = bytes[2] >> 4;
            var sampleRateIndex = (bytes[2] >> 2) & 3;
            if (version == 0 || layer == 0 || bitRateIndex is 0 or 15 || sampleRateIndex == 3)
                return null;
            var table = version == 1 ? layer - 1 : layer == 1 ? 3 : 4;
            var bitRate = BitRates[table][bitRateIndex] * 1000;
            var sampleRate = SampleRates[sampleRateIndex] / (version == 1 ? 1 : version == 2 ? 2 : 4);
            var padding = (bytes[2] >> 1) & 1;
            var length = layer == 1 ? (12 * bitRate / sampleRate + padding) * 4
                : layer == 3 && version != 1 ? 72 * bitRate / sampleRate + padding
                : 144 * bitRate / sampleRate + padding;
            return new MpegFrame(version, layer, bitRate, sampleRate, length, (bytes[3] >> 6) == 3);
        }

        /// <summary>
        /// The number of frames the stream says it has, in this first frame's Xing or Info header (after the side
        /// information, which takes 9 to 32 bytes by version and channels), or its VBRI header (32 bytes in); null if
        /// it has neither, or no count.
        /// </summary>
        public long? Count(ReadOnlySpan<byte> frame)
        {
            var xing = 4 + (Version == 1 ? (Mono ? 17 : 32) : (Mono ? 9 : 17));
            if (frame.Length >= xing + 12 && (frame.Slice(xing, 4).SequenceEqual("Xing"u8) || frame.Slice(xing, 4).SequenceEqual("Info"u8)))
            {
                var flags = BinaryPrimitives.ReadUInt32BigEndian(frame[(xing + 4)..]);
                var frames = BinaryPrimitives.ReadUInt32BigEndian(frame[(xing + 8)..]);
                return (flags & 1) != 0 && frames > 0 ? frames : null;
            }
            if (frame.Length >= 36 + 18 && frame.Slice(36, 4).SequenceEqual("VBRI"u8))
            {
                var frames = BinaryPrimitives.ReadUInt32BigEndian(frame[(36 + 14)..]);
                return frames > 0 ? frames : null;
            }
            return null;
        }
    }

    // ------------------------------------------------------------------------------------------------------- M4A

    /// <summary>
    /// An M4A's tags: the iTunes items in its "moov" box (in udta › meta › ilst, or meta › ilst), and its length from
    /// the movie header.
    /// </summary>
    static SongTags Mp4(Stream file)
    {
        Span<byte> header = stackalloc byte[16];
        while (file.Position + 8 <= file.Length)
        {
            var start = file.Position;
            file.ReadExactly(header[..8]);
            long size = BinaryPrimitives.ReadUInt32BigEndian(header);
            var headerSize = 8;
            if (size == 1)
            {
                file.ReadExactly(header.Slice(8, 8));
                size = BinaryPrimitives.ReadInt64BigEndian(header[8..]);
                headerSize = 16;
            }
            else if (size == 0)
                size = file.Length - start;
            if (size < headerSize || start + size > file.Length)
                return default;
            if (header.Slice(4, 4).SequenceEqual("moov"u8))
            {
                if (size > MAX_TAG_BYTES)
                    return default;
                var moov = new byte[size - headerSize];
                file.ReadExactly(moov);
                return FromMoov(moov);
            }
            file.Position = start + size;
        }
        return default;
    }

    internal static SongTags FromMoov(ReadOnlySpan<byte> moov)
    {
        TimeSpan? length = null;
        if (Box(moov, "mvhd") is { Length: >= 20 } mvhd)
        {
            var box = moov.Slice(mvhd.Start, mvhd.Length);
            var (timescale, duration) = box[0] == 1 && box.Length >= 32
                ? (BinaryPrimitives.ReadUInt32BigEndian(box[20..]), BinaryPrimitives.ReadUInt64BigEndian(box[24..]))
                : (BinaryPrimitives.ReadUInt32BigEndian(box[12..]), BinaryPrimitives.ReadUInt32BigEndian(box[16..]));
            if (timescale > 0 && duration > 0 && duration != uint.MaxValue)
                length = TimeSpan.FromSeconds((double)duration / timescale);
        }

        var meta = Box(moov, "udta") is { } udta && Box(moov.Slice(udta.Start, udta.Length), "meta") is { } inUdta ? (udta.Start + inUdta.Start, inUdta.Length) : Box(moov, "meta");
        // "meta" has four bytes of version and flags before its boxes.
        if (meta is not { Length: >= 4 } found)
            return new SongTags(null, null, null, length);
        var metaBoxes = moov.Slice(found.Start + 4, found.Length - 4);
        if (Box(metaBoxes, "ilst") is not { } ilst)
            return new SongTags(null, null, null, length);
        var items = metaBoxes.Slice(ilst.Start, ilst.Length);

        var genre = Item(items, "©gen");
        // A numbered genre, as iTunes once wrote: ID3's list, counted from one.
        if (genre is null && Box(items, "gnre") is { } gnre && Box(items.Slice(gnre.Start, gnre.Length), "data") is { Length: >= 10 } data)
        {
            var number = BinaryPrimitives.ReadUInt16BigEndian(items.Slice(gnre.Start + data.Start + 8, 2));
            genre = number >= 1 && number <= Genres.Length ? Genres[number - 1] : null;
        }
        return new SongTags(Item(items, "©nam"), Item(items, "©ART") ?? Item(items, "aART"), Item(items, "©alb"), length, genre);
    }

    // An item's text: its "data" box, four bytes of type (1 UTF-8, 2 UTF-16) and four of locale, then the text.
    static string? Item(ReadOnlySpan<byte> items, string name)
    {
        if (Box(items, name) is not { } item || Box(items.Slice(item.Start, item.Length), "data") is not { Length: > 8 } data)
            return null;
        var box = items.Slice(item.Start + data.Start, data.Length);
        var text = (box[3] == 2 ? Encoding.BigEndianUnicode.GetString(box[8..]) : Encoding.UTF8.GetString(box[8..])).TrimEnd('\0').Trim();
        return text.Length > 0 ? text : null;
    }

    // The first box of the type among the boxes, where its contents start and how long they are. Types are read as
    // Latin-1, so iTunes's "©" (0xA9) matches.
    static (int Start, int Length)? Box(ReadOnlySpan<byte> boxes, string type)
    {
        var at = 0;
        while (at + 8 <= boxes.Length)
        {
            var size = (long)BinaryPrimitives.ReadUInt32BigEndian(boxes[at..]);
            if (size < 8 || at + size > boxes.Length)
                return null;
            if (Encoding.Latin1.GetString(boxes.Slice(at + 4, 4)) == type)
                return (at + 8, (int)size - 8);
            at += (int)size;
        }
        return null;
    }

    // ------------------------------------------------------------------------------------------------------ FLAC

    /// <summary>
    /// A FLAC's tags: after "fLaC" (and an ID3 tag, if a tagger put one first), its STREAMINFO block for its length,
    /// and its Vorbis comment.
    /// </summary>
    static SongTags Flac(Stream file)
    {
        Span<byte> start = stackalloc byte[10];
        if (file.ReadAtLeast(start, 10, throwOnEndOfStream: false) < 10)
            return default;
        file.Position = start[..3].SequenceEqual("ID3"u8) ? 10 + Syncsafe(start[6..10]) : 0;
        Span<byte> magic = stackalloc byte[4];
        file.ReadExactly(magic);
        if (!magic.SequenceEqual("fLaC"u8))
            return default;

        TimeSpan? length = null;
        SongTags comments = default;
        Span<byte> header = stackalloc byte[4];
        while (true)
        {
            file.ReadExactly(header);
            var last = (header[0] & 0x80) != 0;
            var type = header[0] & 0x7F;
            var size = header[1] << 16 | header[2] << 8 | header[3];
            if (type is 0 or 4 && size <= MAX_TAG_BYTES)
            {
                var block = new byte[size];
                file.ReadExactly(block);
                if (type == 0)
                    length = FlacLength(block);
                else
                    comments = VorbisComments(block);
            }
            else
                file.Position += size;
            if (last)
                return comments with { Duration = length };
        }
    }

    /// <summary>
    /// The length a STREAMINFO block gives: twenty bits of sample rate at the eleventh byte, then three of channels,
    /// five of bits per sample, and thirty-six of the total samples.
    /// </summary>
    internal static TimeSpan? FlacLength(ReadOnlySpan<byte> streamInfo)
    {
        if (streamInfo.Length < 18)
            return null;
        var rate = streamInfo[10] << 12 | streamInfo[11] << 4 | streamInfo[12] >> 4;
        var samples = (long)(streamInfo[13] & 0x0F) << 32 | BinaryPrimitives.ReadUInt32BigEndian(streamInfo[14..]);
        return rate > 0 && samples > 0 ? TimeSpan.FromSeconds((double)samples / rate) : null;
    }

    /// <summary>
    /// A Vorbis comment, as FLAC, Ogg Vorbis and Opus keep it: the vendor and the number of comments, then each
    /// "NAME=value", all after its length, little-endian. A name given more than once comes back joined with "; ", as
    /// Windows joins several artists.
    /// </summary>
    internal static SongTags VorbisComments(ReadOnlySpan<byte> block)
    {
        var values = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        if (block.Length < 8)
            return default;
        var at = 4 + (int)Math.Min(BinaryPrimitives.ReadUInt32LittleEndian(block), (uint)block.Length);
        if (at + 4 > block.Length)
            return default;
        var count = BinaryPrimitives.ReadUInt32LittleEndian(block[at..]);
        at += 4;
        for (var i = 0; i < count && at + 4 <= block.Length; i++)
        {
            var length = BinaryPrimitives.ReadUInt32LittleEndian(block[at..]);
            at += 4;
            if (length > block.Length - at)
                break;
            var comment = Encoding.UTF8.GetString(block.Slice(at, (int)length));
            at += (int)length;
            var equals = comment.IndexOf('=');
            var value = equals > 0 ? comment[(equals + 1)..].Trim() : "";
            if (value.Length == 0)
                continue;
            var name = comment[..equals];
            if (!values.TryGetValue(name, out var list))
                values[name] = list = [];
            list.Add(value);
        }
        string? Value(params string[] names) => names.Select(name => values.TryGetValue(name, out var list) ? string.Join("; ", list) : null).FirstOrDefault(value => value is not null);
        return new SongTags(Value("TITLE"), Value("ARTIST", "ALBUMARTIST", "ALBUM ARTIST"), Value("ALBUM"), null, Value("GENRE"));
    }

    // ------------------------------------------------------------------------------------------------------- Ogg

    /// <summary>
    /// An Ogg Vorbis or Opus file's tags: the first stream's first two packets, its identification header (for the
    /// sample rate) and its comment header, and its length from the granule position of its last page.
    /// </summary>
    static SongTags Ogg(Stream file)
    {
        var (serial, packets) = OggPackets(file, 2);
        if (packets.Count < 2)
            return default;
        var (identification, comment) = (packets[0], packets[1]);

        long rate, skip = 0;
        ReadOnlySpan<byte> comments;
        if (identification.Length >= 16 && identification.AsSpan(0, 7).SequenceEqual("\u0001vorbis"u8) && comment.AsSpan().StartsWith("\u0003vorbis"u8))
        {
            rate = BinaryPrimitives.ReadUInt32LittleEndian(identification.AsSpan(12));
            comments = comment.AsSpan(7);
        }
        else if (identification.Length >= 12 && identification.AsSpan(0, 8).SequenceEqual("OpusHead"u8) && comment.AsSpan().StartsWith("OpusTags"u8))
        {
            // Opus always counts at 48 kHz, and its first samples (the pre-skip) aren't played.
            rate = 48000;
            skip = BinaryPrimitives.ReadUInt16LittleEndian(identification.AsSpan(10));
            comments = comment.AsSpan(8);
        }
        else
            return default;

        var tags = VorbisComments(comments);
        var granule = LastGranule(file, serial);
        return rate > 0 && granule > skip ? tags with { Duration = TimeSpan.FromSeconds((double)(granule - skip) / rate) } : tags;
    }

    /// <summary>
    /// The first <paramref name="wanted"/> packets of the first stream in an Ogg file, put together from its pages: a
    /// page is "OggS", a version, a type, a granule position, a serial number, a sequence number, a checksum, and a
    /// table of segment lengths, then the segments; a segment shorter than 255 bytes ends a packet.
    /// </summary>
    internal static (uint Serial, List<byte[]> Packets) OggPackets(Stream file, int wanted)
    {
        var packets = new List<byte[]>();
        var packet = new MemoryStream();
        uint? serial = null;
        var header = new byte[27];
        var table = new byte[255];
        file.Position = 0;
        while (packets.Count < wanted && file.ReadAtLeast(header, 27, throwOnEndOfStream: false) == 27)
        {
            if (!header.AsSpan(0, 4).SequenceEqual("OggS"u8))
                break;
            var pageSerial = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(14));
            var segments = header[26];
            file.ReadExactly(table, 0, segments);
            var bodyLength = 0;
            for (var i = 0; i < segments; i++)
                bodyLength += table[i];
            serial ??= pageSerial;
            // Another stream's page, interleaved with the first's, is passed over.
            if (pageSerial != serial)
            {
                file.Position += bodyLength;
                continue;
            }
            var body = new byte[bodyLength];
            file.ReadExactly(body);
            var at = 0;
            for (var i = 0; i < segments && packets.Count < wanted; i++)
            {
                packet.Write(body, at, table[i]);
                at += table[i];
                if (table[i] < 255)
                {
                    packets.Add(packet.ToArray());
                    packet.SetLength(0);
                }
                if (packet.Length > MAX_TAG_BYTES)
                    return (serial.Value, packets);
            }
        }
        return (serial ?? 0, packets);
    }

    /// <summary>
    /// The granule position of the last page of stream <paramref name="serial"/>, found in the file's last stretch:
    /// for Vorbis and Opus, the number of samples to its end. Zero if there's none.
    /// </summary>
    internal static long LastGranule(Stream file, uint serial)
    {
        const int TAIL = 256 << 10;
        var length = (int)Math.Min(TAIL, file.Length);
        var tail = new byte[length];
        file.Position = file.Length - length;
        file.ReadExactly(tail);
        for (var at = length - 27; at >= 0; at--)
        {
            if (tail[at] == (byte)'O' && tail.AsSpan(at, 4).SequenceEqual("OggS"u8) && BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(at + 14)) == serial)
            {
                var granule = BinaryPrimitives.ReadInt64LittleEndian(tail.AsSpan(at + 6));
                if (granule > 0)
                    return granule;
            }
        }
        return 0;
    }

    // ---------------------------------------------------------------------------------------------------- genres

    /// <summary>
    /// A genre as people read it: one given by its number in ID3's list, as "17", "(17)" or "(17)Rock", by its name,
    /// as Windows and the Mac show them.
    /// </summary>
    internal static string? NamedGenre(string? genre)
    {
        if (genre is null || NumberedGenre().Match(genre.Trim()) is not { Success: true } match)
            return genre;
        // "(17)Rock" names it after the number; "(17)" and "17" only number it.
        if (match.Groups[2].Value.Trim() is { Length: > 0 } named)
            return named;
        var number = int.Parse(match.Groups[1].Success ? match.Groups[1].Value : match.Groups[3].Value);
        return number < Genres.Length ? Genres[number] : genre;
    }

    [GeneratedRegex(@"^(?:\((\d{1,3})\)(.*)|(\d{1,3}))$")]
    private static partial Regex NumberedGenre();

    /// <summary>
    /// ID3's genres by number: ID3v1's eighty, then Winamp's, which taggers took up.
    /// </summary>
    internal static readonly string[] Genres =
    [
        "Blues", "Classic Rock", "Country", "Dance", "Disco", "Funk", "Grunge", "Hip-Hop", "Jazz", "Metal",
        "New Age", "Oldies", "Other", "Pop", "R&B", "Rap", "Reggae", "Rock", "Techno", "Industrial",
        "Alternative", "Ska", "Death Metal", "Pranks", "Soundtrack", "Euro-Techno", "Ambient", "Trip-Hop", "Vocal", "Jazz+Funk",
        "Fusion", "Trance", "Classical", "Instrumental", "Acid", "House", "Game", "Sound Clip", "Gospel", "Noise",
        "Alternative Rock", "Bass", "Soul", "Punk", "Space", "Meditative", "Instrumental Pop", "Instrumental Rock", "Ethnic", "Gothic",
        "Darkwave", "Techno-Industrial", "Electronic", "Pop-Folk", "Eurodance", "Dream", "Southern Rock", "Comedy", "Cult", "Gangsta",
        "Top 40", "Christian Rap", "Pop/Funk", "Jungle", "Native American", "Cabaret", "New Wave", "Psychedelic", "Rave", "Showtunes",
        "Trailer", "Lo-Fi", "Tribal", "Acid Punk", "Acid Jazz", "Polka", "Retro", "Musical", "Rock & Roll", "Hard Rock",
        "Folk", "Folk-Rock", "National Folk", "Swing", "Fast Fusion", "Bebop", "Latin", "Revival", "Celtic", "Bluegrass",
        "Avantgarde", "Gothic Rock", "Progressive Rock", "Psychedelic Rock", "Symphonic Rock", "Slow Rock", "Big Band", "Chorus", "Easy Listening", "Acoustic",
        "Humour", "Speech", "Chanson", "Opera", "Chamber Music", "Sonata", "Symphony", "Booty Bass", "Primus", "Porn Groove",
        "Satire", "Slow Jam", "Club", "Tango", "Samba", "Folklore", "Ballad", "Power Ballad", "Rhythmic Soul", "Freestyle",
        "Duet", "Punk Rock", "Drum Solo", "A Cappella", "Euro-House", "Dance Hall",
    ];

    static int Syncsafe(ReadOnlySpan<byte> bytes) => bytes[0] << 21 | bytes[1] << 14 | bytes[2] << 7 | bytes[3];
}
