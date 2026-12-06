using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using Cuepoint.Audio;

namespace Cuepoint.Tests.Audio;

/// <summary>
/// Cover pictures read straight from songs' tags, as a Mac needs them: from an MP3's ID3 tag, an M4A's "covr" item and
/// a FLAC's PICTURE block; and decoded by the Mac's ImageIO.
/// </summary>
public sealed class EmbeddedCoverTests : IDisposable
{
    readonly TempFolder _folder = new();

    public void Dispose() => _folder.Dispose();

    static readonly byte[] Red = Png(4, 2, (255, 0, 0));
    static readonly byte[] Blue = Png(2, 2, (0, 0, 255));

    [Theory]
    [InlineData(3)]
    [InlineData(4)]
    public void An_MP3_s_front_cover_comes_from_its_ID3_tag_before_another_picture(int version)
    {
        // The back first, then the front, with a description in UTF-16 to step over.
        var tag = Id3(version, Apic(Blue, type: 4, utf16: false), Apic(Red, type: 3, utf16: true));
        var path = _folder["song.mp3"];
        File.WriteAllBytes(path, [.. tag, 0xFF, 0xFB, 0x90, 0x00]);

        Assert.Equal(Red, EmbeddedCover.Read(path)?.Data);
    }

    [Fact]
    public void An_MP3_with_only_another_picture_gives_that()
    {
        var path = _folder["song.mp3"];
        File.WriteAllBytes(path, Id3(3, Apic(Blue, type: 0, utf16: false)));

        Assert.Equal(Blue, EmbeddedCover.Read(path)?.Data);
    }

    [Fact]
    public void An_M4A_s_cover_is_its_covr_item_wherever_its_moov_is()
    {
        var data = Box("data", [0, 0, 0, 14, 0, 0, 0, 0, .. Red]);
        var ilst = Box("ilst", Box("©nam", Box("data", [0, 0, 0, 1, 0, 0, 0, 0, .. "Song"u8])), Box("covr", data));
        var moov = Box("moov", Box("mvhd", new byte[100]), Box("udta", Box("meta", [0, 0, 0, 0, .. Box("hdlr", new byte[25]), .. ilst])));
        var path = _folder["song.m4a"];
        // The audio first, as some encoders leave it, then the moov.
        File.WriteAllBytes(path, [.. Box("ftyp", "M4A \0\0\0\0"u8.ToArray()), .. Box("mdat", new byte[1000]), .. moov]);

        Assert.Equal(Red, EmbeddedCover.Read(path)?.Data);
    }

    [Fact]
    public void A_FLAC_s_cover_is_its_PICTURE_block()
    {
        var path = _folder["song.flac"];
        FlacFile.Write(path, new PcmAudio(new float[44100 * 2], 2, 44100), new SongTags("Song", "Artist", null, null), cover: CoverImage.From(Red));

        Assert.Equal(Red, EmbeddedCover.Read(path)?.Data);
    }

    [Fact]
    public void A_song_without_a_cover_or_that_isnt_a_song_has_none()
    {
        var plain = _folder["plain.mp3"];
        File.WriteAllBytes(plain, Id3(3));
        var broken = _folder["broken.m4a"];
        File.WriteAllBytes(broken, [1, 2, 3]);

        Assert.Null(EmbeddedCover.Read(plain));
        Assert.Null(EmbeddedCover.Read(broken));
        Assert.Null(EmbeddedCover.Read(_folder["missing.flac"]));
    }

    [MacFact]
    public void A_Mac_decodes_a_cover_smaller_keeping_its_shape_and_colour()
    {
        var picture = MacCoverArt.Decode(Red, size: 2);

        Assert.NotNull(picture);
        Assert.Equal((2, 1), (picture.Width, picture.Height));
        for (var i = 0; i < picture.Rgba.Length; i += 4)
            Assert.Equal((255, 0, 0, 255), (picture.Rgba[i], picture.Rgba[i + 1], picture.Rgba[i + 2], picture.Rgba[i + 3]));
    }

    [MacFact]
    public void A_Mac_reads_a_song_s_cover_never_bigger_than_it_is()
    {
        var path = _folder["song.mp3"];
        File.WriteAllBytes(path, Id3(4, Apic(Blue, type: 3, utf16: false)));

        var picture = MacCoverArt.Read(path, size: 64);

        Assert.NotNull(picture);
        Assert.Equal((2, 2), (picture.Width, picture.Height));
        Assert.Equal((0, 0, 255, 255), (picture.Rgba[0], picture.Rgba[1], picture.Rgba[2], picture.Rgba[3]));
    }

    [MacFact]
    public void A_Mac_gives_no_picture_for_one_that_won_t_decode() => Assert.Null(MacCoverArt.Decode([0xFF, 0xD8, 1, 2, 3], 64));

    // An ID3 tag of the version given, with these frames.
    static byte[] Id3(int version, params byte[][] frames)
    {
        var body = frames.SelectMany(frame => frame).ToArray();
        // A little padding, as taggers leave.
        body = [.. body, .. new byte[16]];
        return [(byte)'I', (byte)'D', (byte)'3', (byte)version, 0, 0, .. Syncsafe(body.Length), .. body];
    }

    // An APIC frame as version 2.3 writes it; version 2.4's size is syncsafe, but these are small enough to be the same.
    static byte[] Apic(byte[] picture, byte type, bool utf16)
    {
        byte[] description = utf16 ? [0xFF, 0xFE, (byte)'F', 0, (byte)'r', 0, 0, 0] : [.. "Back"u8, 0];
        byte[] content = [(byte)(utf16 ? 1 : 0), .. "image/png"u8, 0, type, .. description, .. picture];
        Assert.True(content.Length < 128, "The frame's too big for its size to read the same in 2.3 and 2.4");
        return [.. "APIC"u8, 0, 0, 0, (byte)content.Length, 0, 0, .. content];
    }

    static byte[] Syncsafe(int size) => [(byte)(size >> 21 & 0x7F), (byte)(size >> 14 & 0x7F), (byte)(size >> 7 & 0x7F), (byte)(size & 0x7F)];

    static byte[] Box(string type, params byte[][] contents)
    {
        var body = contents.SelectMany(part => part).ToArray();
        var box = new byte[8 + body.Length];
        BinaryPrimitives.WriteInt32BigEndian(box, box.Length);
        Encoding.Latin1.GetBytes(type).CopyTo(box, 4);
        body.CopyTo(box, 8);
        return box;
    }

    /// <summary>
    /// A PNG of one colour: its signature, an IHDR for 8-bit RGB, the rows compressed in an IDAT, and IEND.
    /// </summary>
    static byte[] Png(int width, int height, (byte R, byte G, byte B) colour)
    {
        var raw = new MemoryStream();
        for (var y = 0; y < height; y++)
        {
            raw.WriteByte(0);
            for (var x = 0; x < width; x++)
                raw.Write([colour.R, colour.G, colour.B]);
        }
        var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, CompressionLevel.Optimal, leaveOpen: true))
            raw.WriteTo(zlib);

        var header = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, width);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), height);
        header[8] = 8;
        header[9] = 2;
        return [0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A, .. Chunk("IHDR", header), .. Chunk("IDAT", compressed.ToArray()), .. Chunk("IEND", [])];
    }

    static byte[] Chunk(string type, byte[] data)
    {
        byte[] typed = [.. Encoding.ASCII.GetBytes(type), .. data];
        var chunk = new byte[12 + data.Length];
        BinaryPrimitives.WriteInt32BigEndian(chunk, data.Length);
        typed.CopyTo(chunk, 4);
        BinaryPrimitives.WriteUInt32BigEndian(chunk.AsSpan(8 + data.Length), Crc32(typed));
        return chunk;
    }

    static uint Crc32(ReadOnlySpan<byte> bytes)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in bytes)
        {
            crc ^= b;
            for (var k = 0; k < 8; k++)
                crc = (crc & 1) != 0 ? 0xEDB88320 ^ (crc >> 1) : crc >> 1;
        }
        return ~crc;
    }
}
