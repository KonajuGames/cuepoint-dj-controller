using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using Cuepoint.Audio;

namespace Cuepoint.Tests.Audio;

/// <summary>
/// Songs' details written straight into their files' tags, as a Mac does: an MP3's ID3 tag, a FLAC's Vorbis comment
/// and an M4A's iTunes items, with everything else in the file kept as it was.
/// </summary>
public sealed class FileTagsTests : IDisposable
{
    readonly TempFolder _folder = new();

    public void Dispose() => _folder.Dispose();

    // Something that stands in for MPEG audio frames, to see come through untouched.
    static readonly byte[] Audio = [0xFF, 0xFB, 0x90, 0x64, .. Enumerable.Range(0, 2000).Select(i => (byte)(i * 7))];

    // ---- MP3 ----

    [Fact]
    public void An_MP3_without_a_tag_gets_one_in_front_of_its_audio()
    {
        var path = _folder["song.mp3"];
        File.WriteAllBytes(path, Audio);

        Assert.Null(FileTags.Write(path, "Title", "Artist", "Album", "House"));

        var bytes = File.ReadAllBytes(path);
        Assert.Equal(new SongTags("Title", "Artist", "Album", null, "House"), Id3Text.Read(bytes));
        Assert.Equal(Audio, AfterId3(bytes));
    }

    [Theory]
    [InlineData(3)]
    [InlineData(4)]
    public void Only_the_details_given_change_and_the_rest_of_an_MP3_s_tag_stays(int version)
    {
        var path = _folder["song.mp3"];
        byte[] cover = [0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, .. "IHDR"u8, 0, 0, 0, 1, 0, 0, 0, 1, 8, 2, 0, 0, 0, 0, 0, 0, 0];
        var tag = Id3(version, Frame(version, "TIT2", [0, .. "Old Title"u8]), Frame(version, "TALB", [0, .. "Old Album"u8]), Frame(version, "APIC", [0, .. "image/png"u8, 0, 3, 0, .. cover]), Frame(version, "TXXX", [0, .. "Mood"u8, 0, .. "Happy"u8]));
        File.WriteAllBytes(path, [.. tag, .. Audio]);

        Assert.Null(FileTags.Write(path, null, "Björk", "", null));

        var bytes = File.ReadAllBytes(path);
        Assert.Equal(new SongTags("Old Title", "Björk", "Old Album", null), Id3Text.Read(bytes));
        Assert.Equal(cover, EmbeddedCover.Read(path)?.Data);
        Assert.Contains("Happy", Encoding.Latin1.GetString(bytes));
        Assert.Equal(version, bytes[3]);
        Assert.Equal(Audio, AfterId3(bytes));
    }

    [Fact]
    public void An_MP3_with_a_version_2_2_tag_says_so_and_is_left_as_it_was()
    {
        var path = _folder["song.mp3"];
        byte[] original = [.. "ID3"u8, 2, 0, 0, 0, 0, 0, 10, .. "TT2"u8, 0, 0, 4, 0, .. "Old"u8, .. Audio];
        File.WriteAllBytes(path, original);

        Assert.Contains("2.2", FileTags.Write(path, "New", null, null));
        Assert.Equal(original, File.ReadAllBytes(path));
    }

    [Fact]
    public void Nothing_given_leaves_a_song_untouched_and_a_WAV_says_it_can_t()
    {
        var path = _folder["song.mp3"];
        File.WriteAllBytes(path, Audio);

        Assert.Null(FileTags.Write(path, " ", null, "", null));
        Assert.Equal(Audio, File.ReadAllBytes(path));
        Assert.NotNull(FileTags.Write(_folder["song.wav"], "Title", null, null));
        Assert.Empty(Directory.GetFiles(_folder.Path, ".*"));
    }

    // ---- FLAC ----

    [Fact]
    public void A_FLAC_s_comments_change_keeping_its_others_its_cover_and_its_audio()
    {
        var path = _folder["song.flac"];
        var samples = Enumerable.Range(0, 44100 * 2).Select(i => (float)Math.Sin(i * 0.05) * 0.5f).ToArray();
        byte[] cover = [0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, .. "IHDR"u8, 0, 0, 0, 1, 0, 0, 0, 1, 8, 2, 0, 0, 0, 0, 0, 0, 0];
        FlacFile.Write(path, new PcmAudio(samples, 2, 44100), new SongTags("Old Title", "Old Artist", "Album", null, "Pop"), cover: CoverImage.From(cover));
        var before = AudioDecoder.Decode(path).Audio.Samples;

        Assert.Null(FileTags.Write(path, "New Title", null, null, "House"));

        var comments = VorbisComments(File.ReadAllBytes(path));
        Assert.Contains("TITLE=New Title", comments);
        Assert.Contains("ARTIST=Old Artist", comments);
        Assert.Contains("ALBUM=Album", comments);
        Assert.Contains("GENRE=House", comments);
        Assert.DoesNotContain("TITLE=Old Title", comments);
        Assert.DoesNotContain("GENRE=Pop", comments);
        Assert.Equal(cover, EmbeddedCover.Read(path)?.Data);
        Assert.Equal(before, AudioDecoder.Decode(path).Audio.Samples);
    }

    // ---- M4A ----

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    public void An_M4A_s_items_change_and_its_audio_stays_where_its_offsets_say(bool moovFirst, bool freeAfterMoov, bool paddingInMeta)
    {
        var path = _folder["song.m4a"];
        var mdat = Box("mdat", Audio);
        var ftyp = Box("ftyp", [.. "M4A "u8, 0, 0, 0, 0]);
        var free = freeAfterMoov ? Box("free", new byte[200]) : [];
        // The offset of each chunk: the start of the audio, and partway in.
        Func<long, byte[]> moovFor = audioStart => Moov(
            [(uint)audioStart, (uint)(audioStart + 1000)],
            Box("ilst", Box("©nam", Box("data", [0, 0, 0, 1, 0, 0, 0, 0, .. "Old Title"u8])), Box("cprt", Box("data", [0, 0, 0, 1, 0, 0, 0, 0, .. "(C) Someone"u8])), Box("gnre", Box("data", [0, 0, 0, 0, 0, 0, 0, 0, 0, 13]))),
            paddingInMeta ? Box("free", new byte[300]) : []
        );
        byte[] file;
        if (moovFirst)
        {
            var size = moovFor(0).Length;
            file = [.. ftyp, .. moovFor(ftyp.Length + size + free.Length + 8), .. free, .. mdat];
        }
        else
            file = [.. ftyp, .. mdat, .. moovFor(ftyp.Length + 8)];
        File.WriteAllBytes(path, file);

        Assert.Null(FileTags.Write(path, "A Rather Longer New Title Than Before", "Artist", null, "Deep House"));

        var written = File.ReadAllBytes(path);
        var items = Items(written);
        Assert.Equal("A Rather Longer New Title Than Before", items["©nam"]);
        Assert.Equal("Artist", items["©ART"]);
        Assert.Equal("Deep House", items["©gen"]);
        Assert.Equal("(C) Someone", items["cprt"]);
        Assert.False(items.ContainsKey("gnre"));
        var offsets = ChunkOffsets(written);
        Assert.Equal(Audio.AsSpan(0, 16).ToArray(), written.AsSpan((int)offsets[0], 16).ToArray());
        Assert.Equal(Audio.AsSpan(1000, 16).ToArray(), written.AsSpan((int)offsets[1], 16).ToArray());
        // Padding takes up the difference, so the file stays the size it was.
        if (freeAfterMoov || paddingInMeta)
            Assert.Equal(file.Length, written.Length);
    }

    [Fact]
    public void An_M4A_without_any_items_gets_them()
    {
        var path = _folder["song.m4a"];
        var mdat = Box("mdat", Audio);
        var ftyp = Box("ftyp", [.. "M4A "u8, 0, 0, 0, 0]);
        File.WriteAllBytes(path, [.. ftyp, .. mdat, .. Box("moov", Box("mvhd", new byte[100]), Trak([(uint)ftyp.Length + 8]))]);

        Assert.Null(FileTags.Write(path, "Title", "Artist", "Album"));

        var items = Items(File.ReadAllBytes(path));
        Assert.Equal(("Title", "Artist", "Album"), (items["©nam"], items["©ART"], items["©alb"]));
    }

    [MacFact]
    public void A_real_M4A_reads_back_its_new_details_and_plays_the_same()
    {
        var path = Afconvert("song.m4a");
        var before = AudioDecoder.Decode(path).Audio.Samples;

        Assert.Null(FileTags.Write(path, "Title", "Artist", "Album", "House"));

        var tags = WavFile.ReadAnyTags(path);
        Assert.Equal(("Title", "Artist", "Album", "House"), (tags.Title, tags.Artist, tags.Album, tags.Genre));
        Assert.Equal(before, AudioDecoder.Decode(path).Audio.Samples);
    }

    [WindowsOrMacFact]
    public void A_FLAC_s_new_details_read_back_as_the_computer_reads_them()
    {
        var path = _folder["song.flac"];
        FlacFile.Write(path, new PcmAudio(new float[44100 * 2], 2, 44100), new SongTags("Old", "Old", "Old", null));

        Assert.Null(FileTags.Write(path, "Title", "Artist", "Album", "House"));

        var tags = WavFile.ReadAnyTags(path);
        Assert.Equal(("Title", "Artist", "Album", "House"), (tags.Title, tags.Artist, tags.Album, tags.Genre));
    }

    // ---- Helpers ----

    static byte[] Id3(int version, params byte[][] frames)
    {
        var body = frames.SelectMany(frame => frame).ToArray();
        var size = body.Length;
        return [.. "ID3"u8, (byte)version, 0, 0, (byte)(size >> 21 & 0x7F), (byte)(size >> 14 & 0x7F), (byte)(size >> 7 & 0x7F), (byte)(size & 0x7F), .. body];
    }

    static byte[] Frame(int version, string id, byte[] content)
    {
        var size = content.Length;
        byte[] sizeBytes = version == 4
            ? [(byte)(size >> 21 & 0x7F), (byte)(size >> 14 & 0x7F), (byte)(size >> 7 & 0x7F), (byte)(size & 0x7F)]
            : [(byte)(size >> 24), (byte)(size >> 16), (byte)(size >> 8), (byte)size];
        return [.. Encoding.ASCII.GetBytes(id), .. sizeBytes, 0, 0, .. content];
    }

    static byte[] AfterId3(byte[] bytes)
    {
        var size = bytes[6] << 21 | bytes[7] << 14 | bytes[8] << 7 | bytes[9];
        return bytes[(10 + size)..];
    }

    static List<string> VorbisComments(byte[] flac)
    {
        var at = 4;
        while (true)
        {
            var type = flac[at] & 0x7F;
            var last = (flac[at] & 0x80) != 0;
            var length = flac[at + 1] << 16 | flac[at + 2] << 8 | flac[at + 3];
            if (type == 4)
            {
                var body = flac.AsSpan(at + 4, length);
                var position = 4 + (int)BinaryPrimitives.ReadUInt32LittleEndian(body);
                var count = BinaryPrimitives.ReadUInt32LittleEndian(body[position..]);
                position += 4;
                var comments = new List<string>();
                for (var i = 0; i < count; i++)
                {
                    var size = (int)BinaryPrimitives.ReadUInt32LittleEndian(body[position..]);
                    comments.Add(Encoding.UTF8.GetString(body.Slice(position + 4, size)));
                    position += 4 + size;
                }
                return comments;
            }
            Assert.False(last, "No Vorbis comment");
            at += 4 + length;
        }
    }

    static byte[] Box(string type, params byte[][] contents)
    {
        var body = contents.SelectMany(part => part).ToArray();
        var box = new byte[8 + body.Length];
        BinaryPrimitives.WriteInt32BigEndian(box, box.Length);
        Encoding.Latin1.GetBytes(type).CopyTo(box, 4);
        body.CopyTo(box, 8);
        return box;
    }

    static byte[] Trak(uint[] offsets)
    {
        var stco = new byte[8 + 4 * offsets.Length];
        BinaryPrimitives.WriteInt32BigEndian(stco.AsSpan(4), offsets.Length);
        for (var i = 0; i < offsets.Length; i++)
            BinaryPrimitives.WriteUInt32BigEndian(stco.AsSpan(8 + 4 * i), offsets[i]);
        return Box("trak", Box("tkhd", new byte[84]), Box("mdia", Box("mdhd", new byte[24]), Box("minf", Box("stbl", Box("stsd", new byte[8]), Box("stco", stco)))));
    }

    static byte[] Moov(uint[] offsets, byte[] ilst, byte[] padding) =>
        Box("moov", Box("mvhd", new byte[100]), Trak(offsets), Box("udta", Box("meta", [0, 0, 0, 0, .. Box("hdlr", new byte[25]), .. ilst, .. padding])));

    // The boxes at the top level, or in another's contents.
    static IEnumerable<(string Type, int Start, int Length)> Boxes(byte[] bytes, int start, int end)
    {
        var at = start;
        while (at + 8 <= end)
        {
            var size = BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(at));
            yield return (Encoding.Latin1.GetString(bytes, at + 4, 4), at + 8, size - 8);
            at += size;
        }
    }

    static (int Start, int Length) Find(byte[] bytes, params string[] path)
    {
        var (start, length) = (0, bytes.Length);
        foreach (var type in path)
        {
            var found = Boxes(bytes, start, start + length).First(box => box.Type == type);
            (start, length) = type == "meta" ? (found.Start + 4, found.Length - 4) : (found.Start, found.Length);
        }
        return (start, length);
    }

    static Dictionary<string, string> Items(byte[] file)
    {
        var (start, length) = Find(file, "moov", "udta", "meta", "ilst");
        var items = new Dictionary<string, string>();
        foreach (var item in Boxes(file, start, start + length))
        {
            var data = Boxes(file, item.Start, item.Start + item.Length).First(box => box.Type == "data");
            items[item.Type] = Encoding.UTF8.GetString(file, data.Start + 8, data.Length - 8);
        }
        return items;
    }

    static List<long> ChunkOffsets(byte[] file)
    {
        var (start, _) = Find(file, "moov", "trak", "mdia", "minf", "stbl", "stco");
        var count = BinaryPrimitives.ReadInt32BigEndian(file.AsSpan(start + 4));
        return Enumerable.Range(0, count).Select(i => (long)BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan(start + 8 + 4 * i))).ToList();
    }

    // A two-second tone, made into an AAC .m4a by the Mac's afconvert.
    string Afconvert(string name)
    {
        var wav = _folder["tone.wav"];
        var samples = Enumerable.Range(0, 44100 * 2 * 2).Select(i => (float)Math.Sin(i / 2 * 2 * Math.PI * 440 / 44100) * 0.5f).ToArray();
        WavFile.Write(wav, new PcmAudio(samples, 2, 44100), default);
        var path = _folder[name];
        var start = new ProcessStartInfo("afconvert") { RedirectStandardError = true, RedirectStandardOutput = true };
        foreach (var argument in new[] { "-f", "m4af", "-d", "aac", wav, path })
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var said = process.StandardError.ReadToEnd() + process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, $"afconvert failed: {said}");
        return path;
    }
}
