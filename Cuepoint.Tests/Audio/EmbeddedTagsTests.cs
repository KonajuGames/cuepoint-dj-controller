using System.Buffers.Binary;
using System.Text;
using Cuepoint.Audio;

namespace Cuepoint.Tests.Audio;

/// <summary>
/// Songs' tags and lengths read straight from their files, as Linux reads them: MP3, M4A, FLAC, Ogg Vorbis and Opus.
/// </summary>
public sealed class EmbeddedTagsTests : IDisposable
{
    readonly TempFolder _folder = new();

    public void Dispose() => _folder.Dispose();

    string Save(string name, byte[] bytes)
    {
        var path = _folder[name];
        File.WriteAllBytes(path, bytes);
        return path;
    }

    static void AssertSeconds(double expected, TimeSpan? found) => Assert.Equal(expected, found!.Value.TotalSeconds, 3);

    // ---- MP3 ----

    // An MPEG-1 layer III frame's header: 128 kbit/s at 44.1 kHz, stereo, so 417 bytes a frame.
    static readonly byte[] FrameHeader = [0xFF, 0xFB, 0x90, 0x00];
    const int FRAME_BYTES = 417;

    static byte[] Frames(int count, byte[]? firstBody = null)
    {
        var bytes = new byte[count * FRAME_BYTES];
        for (var i = 0; i < count; i++)
            FrameHeader.CopyTo(bytes, i * FRAME_BYTES);
        firstBody?.CopyTo(bytes, 4);
        return bytes;
    }

    // A Xing header as LAME writes it in the first frame, after stereo MPEG-1's 32 bytes of side information.
    static byte[] Xing(uint frames)
    {
        var body = new byte[32 + 12];
        "Xing"u8.CopyTo(body.AsSpan(32));
        BinaryPrimitives.WriteUInt32BigEndian(body.AsSpan(36), 1);
        BinaryPrimitives.WriteUInt32BigEndian(body.AsSpan(40), frames);
        return body;
    }

    static byte[] Id3(params (string Id, string Text)[] frames)
    {
        var body = frames.SelectMany(frame =>
        {
            byte[] content = [3, .. Encoding.UTF8.GetBytes(frame.Text)];
            return (byte[])[.. Encoding.ASCII.GetBytes(frame.Id), .. Syncsafe(content.Length), 0, 0, .. content];
        }).ToArray();
        return [.. "ID3"u8, 4, 0, 0, .. Syncsafe(body.Length), .. body];
    }

    static byte[] Syncsafe(int size) => [(byte)(size >> 21 & 0x7F), (byte)(size >> 14 & 0x7F), (byte)(size >> 7 & 0x7F), (byte)(size & 0x7F)];

    [Fact]
    public void An_MP3_s_ID3_tag_and_its_Xing_frame_count_are_read()
    {
        var path = Save("song.mp3", [.. Id3(("TIT2", "Title"), ("TPE1", "Artist"), ("TALB", "Album"), ("TCON", "(35)")), .. Frames(4, Xing(1000))]);

        var tags = EmbeddedTags.Read(path);

        Assert.Equal(("Title", "Artist", "Album", "House"), (tags.Title, tags.Artist, tags.Album, tags.Genre));
        AssertSeconds(1000 * 1152 / 44100.0, tags.Duration);
    }

    [Fact]
    public void A_constant_bit_rate_MP3_without_a_Xing_header_is_timed_by_its_bit_rate()
    {
        var path = Save("song.mp3", [.. Id3(("TIT2", "Title")), .. Frames(100)]);

        AssertSeconds(100 * FRAME_BYTES * 8 / 128000.0, EmbeddedTags.Read(path).Duration);
    }

    [Fact]
    public void An_MP3_s_first_frame_is_found_past_padding_and_bytes_that_only_look_like_one()
    {
        // 0xFF 0xFB looks like a frame's start, but no frame follows where it says one would.
        var path = Save("song.mp3", [.. Id3(("TIT2", "Title")), 0, 0, 0xFF, 0xFB, 0x90, 0x00, 7, 7, .. Frames(4, Xing(500))]);

        AssertSeconds(500 * 1152 / 44100.0, EmbeddedTags.Read(path).Duration);
    }

    [Fact]
    public void An_ID3v1_tag_fills_in_what_the_ID3v2_tag_lacks()
    {
        var v1 = new byte[128];
        "TAG"u8.CopyTo(v1);
        Encoding.Latin1.GetBytes("Old Title").CopyTo(v1, 3);
        Encoding.Latin1.GetBytes("Old Artist").CopyTo(v1, 33);
        Encoding.Latin1.GetBytes("Old Album").CopyTo(v1, 63);
        v1[127] = 31;
        var path = Save("song.mp3", [.. Id3(("TIT2", "New Title")), .. Frames(100), .. v1]);

        var tags = EmbeddedTags.Read(path);

        Assert.Equal(("New Title", "Old Artist", "Old Album", "Trance"), (tags.Title, tags.Artist, tags.Album, tags.Genre));
        // The ID3v1 tag isn't audio, so it doesn't count towards the length.
        AssertSeconds(100 * FRAME_BYTES * 8 / 128000.0, tags.Duration);
    }

    [Fact]
    public void Details_written_into_an_MP3_are_read_back()
    {
        var path = Save("song.mp3", Frames(100));

        Assert.Null(FileTags.Write(path, "Title", "Artist", "Album", "Deep House"));
        var tags = EmbeddedTags.Read(path);

        Assert.Equal(("Title", "Artist", "Album", "Deep House"), (tags.Title, tags.Artist, tags.Album, tags.Genre));
        AssertSeconds(100 * FRAME_BYTES * 8 / 128000.0, tags.Duration);
    }

    [Fact]
    public void A_file_that_isn_t_an_MP3_has_no_length()
    {
        Assert.Null(EmbeddedTags.Read(Save("song.mp3", Encoding.ASCII.GetBytes(new string('x', 5000)))).Duration);
    }

    // ---- M4A ----

    static byte[] Box(string type, params byte[][] contents)
    {
        var body = contents.SelectMany(part => part).ToArray();
        var box = new byte[8 + body.Length];
        BinaryPrimitives.WriteUInt32BigEndian(box, (uint)box.Length);
        Encoding.Latin1.GetBytes(type).CopyTo(box, 4);
        body.CopyTo(box, 8);
        return box;
    }

    static byte[] TextItem(string name, string text) => Box(name, Box("data", [0, 0, 0, 1, 0, 0, 0, 0, .. Encoding.UTF8.GetBytes(text)]));

    static byte[] Mvhd(uint timescale, uint duration)
    {
        var body = new byte[100];
        BinaryPrimitives.WriteUInt32BigEndian(body.AsSpan(12), timescale);
        BinaryPrimitives.WriteUInt32BigEndian(body.AsSpan(16), duration);
        return Box("mvhd", body);
    }

    static byte[] M4a(params byte[][] items) =>
        [
            .. Box("ftyp", "M4A "u8.ToArray(), [0, 0, 0, 0]),
            .. Box("moov", Mvhd(1000, 215500), Box("udta", Box("meta", [0, 0, 0, 0], Box("hdlr", new byte[25]), Box("ilst", items)))),
            .. Box("mdat", new byte[64]),
        ];

    [Fact]
    public void An_M4A_s_items_and_length_are_read()
    {
        var path = Save("song.m4a", M4a(TextItem("©nam", "Title"), TextItem("©ART", "Artist"), TextItem("©alb", "Album"), TextItem("©gen", "Techno")));

        var tags = EmbeddedTags.Read(path);

        Assert.Equal(("Title", "Artist", "Album", "Techno"), (tags.Title, tags.Artist, tags.Album, tags.Genre));
        AssertSeconds(215.5, tags.Duration);
    }

    [Fact]
    public void An_M4A_s_numbered_genre_and_album_artist_stand_in_for_what_it_lacks()
    {
        // iTunes once numbered genres, counting from one: 36 is ID3's 35, House.
        var path = Save("song.m4a", M4a(TextItem("aART", "Album Artist"), Box("gnre", Box("data", [0, 0, 0, 0, 0, 0, 0, 0, 0, 36]))));

        var tags = EmbeddedTags.Read(path);

        Assert.Equal(("Album Artist", "House"), (tags.Artist, tags.Genre));
    }

    // ---- FLAC ----

    [Fact]
    public void A_FLAC_s_Vorbis_comment_and_length_are_read()
    {
        var path = _folder["song.flac"];
        FlacFile.Write(path, new PcmAudio(new float[44100 * 2 * 3], 2, 44100), new SongTags("Title", "Artist", "Album", null, "Breaks"));

        var tags = EmbeddedTags.Read(path);

        Assert.Equal(("Title", "Artist", "Album", "Breaks"), (tags.Title, tags.Artist, tags.Album, tags.Genre));
        AssertSeconds(3, tags.Duration);
    }

    [Fact]
    public void Several_artists_in_a_Vorbis_comment_are_joined_as_Windows_joins_them()
    {
        var tags = EmbeddedTags.VorbisComments(Comments("ARTIST=One", "artist=Two", "TITLE= Title ", "EMPTY="));

        Assert.Equal(("One; Two", "Title"), (tags.Artist, tags.Title));
    }

    static byte[] Comments(params string[] comments)
    {
        var stream = new MemoryStream();
        void Write(byte[] bytes)
        {
            stream.Write(BitConverter.GetBytes(bytes.Length));
            stream.Write(bytes);
        }
        Write("vendor"u8.ToArray());
        stream.Write(BitConverter.GetBytes(comments.Length));
        foreach (var comment in comments)
            Write(Encoding.UTF8.GetBytes(comment));
        return stream.ToArray();
    }

    // ---- Ogg ----

    // A page: its header, its table of segment lengths, then the segments.
    static byte[] Page(uint serial, long granule, uint sequence, byte[] lacing, byte[] body)
    {
        var header = new byte[27];
        "OggS"u8.CopyTo(header);
        BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(6), granule);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(14), serial);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(18), sequence);
        header[26] = (byte)lacing.Length;
        return [.. header, .. lacing, .. body];
    }

    // A packet's segment lengths: as many 255s as it takes, then what's left, which may be nothing.
    static byte[] Lacing(int length) => [.. Enumerable.Repeat((byte)255, length / 255), (byte)(length % 255)];

    static byte[] Ogg(byte[] identification, byte[] comment, long lastGranule, uint serial = 7)
    {
        // The comment's split over two pages, as a long one is: its first 255 bytes, then the rest.
        var lacing = Lacing(comment.Length);
        return
        [
            .. Page(serial, 0, 0, Lacing(identification.Length), identification),
            .. Page(serial, 0, 1, [255], comment[..255]),
            .. Page(serial, 0, 2, lacing[1..], comment[255..]),
            .. Page(serial, lastGranule / 2, 3, [10], new byte[10]),
            // Another stream's page at the end, which doesn't count.
            .. Page(serial + 1, 99999999, 0, [10], new byte[10]),
            .. Page(serial, lastGranule, 4, [10], new byte[10]),
        ];
    }

    static byte[] LongComments(string prefix, params string[] comments) => [.. Encoding.ASCII.GetBytes(prefix), .. Comments([.. comments, "COMMENT=" + new string('x', 400)])];

    [Fact]
    public void An_Ogg_Vorbis_file_s_comments_and_length_are_read()
    {
        var identification = new byte[30];
        "\u0001vorbis"u8.CopyTo(identification);
        identification[11] = 2;
        BinaryPrimitives.WriteUInt32LittleEndian(identification.AsSpan(12), 44100);
        var path = Save("song.ogg", Ogg(identification, [.. LongComments("\u0003vorbis", "TITLE=Title", "ARTIST=Artist", "GENRE=17"), 1], 44100 * 90));

        var tags = EmbeddedTags.Read(path);

        Assert.Equal(("Title", "Artist", "Rock"), (tags.Title, tags.Artist, tags.Genre));
        AssertSeconds(90, tags.Duration);
    }

    [Fact]
    public void An_Opus_file_counts_at_48_kHz_less_its_pre_skip()
    {
        var identification = new byte[19];
        "OpusHead"u8.CopyTo(identification);
        identification[8] = 1;
        identification[9] = 2;
        BinaryPrimitives.WriteUInt16LittleEndian(identification.AsSpan(10), 312);
        var path = Save("song.opus", Ogg(identification, LongComments("OpusTags", "TITLE=Title"), 48000 * 60 + 312));

        var tags = EmbeddedTags.Read(path);

        Assert.Equal("Title", tags.Title);
        AssertSeconds(60, tags.Duration);
    }

    // ---- genres ----

    [Theory]
    [InlineData("House", "House")]
    [InlineData("35", "House")]
    [InlineData("(35)", "House")]
    [InlineData("(35)Deep House", "Deep House")]
    [InlineData("(999)", "(999)")]
    [InlineData("2 Step", "2 Step")]
    public void A_genre_given_by_its_number_is_named(string given, string named)
    {
        Assert.Equal(named, EmbeddedTags.NamedGenre(given));
    }

    [Fact]
    public void Kinds_of_file_it_doesn_t_read_have_no_tags()
    {
        Assert.False(EmbeddedTags.CanRead("song.wma"));
        Assert.Equal(default, EmbeddedTags.Read(Save("song.wma", new byte[100])));
    }
}
