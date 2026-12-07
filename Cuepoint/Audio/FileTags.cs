using System.Buffers.Binary;
using System.Text;

namespace Cuepoint.Audio;

/// <summary>
/// Writes a song's title, artist, album and genre into its own tags, straight into the file, for where there's no
/// Windows property system to do it (a Mac, Linux): an MP3's ID3v2 tag, an M4A's iTunes items, and a FLAC's Vorbis comment.
/// Everything else in the file is kept as it was: its other tags, its cover, and its audio, byte for byte. The new
/// file is written beside the old and then put in its place, so a song is never left half written.
/// </summary>
static class FileTags
{
    /// <summary>
    /// Whether songs' details can be edited here: by Windows on Windows, and by this on a Mac and on Linux.
    /// </summary>
    public static bool CanEditDetails => OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() || OperatingSystem.IsLinux();

    /// <summary>
    /// Writes a song's details as <see cref="Write"/> does: by Windows on Windows, which can write more kinds of file,
    /// and by this elsewhere.
    /// </summary>
    public static string? WriteDetails(string path, string? title, string? artist, string? album, string? genre = null) =>
        OperatingSystem.IsWindows() ? WindowsTags.Write(path, title, artist, album, genre) : Write(path, title, artist, album, genre);

    /// <summary>
    /// Whether this can write the tags of a file like <paramref name="path"/>.
    /// </summary>
    public static bool CanWrite(string path) => Path.GetExtension(path).ToLowerInvariant() is ".mp3" or ".m4a" or ".mp4" or ".flac";

    /// <summary>
    /// Writes <paramref name="title"/>, <paramref name="artist"/>, <paramref name="album"/> and
    /// <paramref name="genre"/> into the file's tags; any that's blank is left as it was. Returns why it couldn't, if
    /// it couldn't: a kind of file it can't write, one it can't make sense of, or one that's read-only.
    /// </summary>
    public static string? Write(string path, string? title, string? artist, string? album, string? genre = null)
    {
        var fields = new Fields(Clean(title), Clean(artist), Clean(album), Clean(genre));
        if (!CanWrite(path))
            return $"Can't change the details of {Path.GetExtension(path)} files";
        if (fields.IsEmpty)
            return null;
        var temporary = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, $".{Path.GetFileName(path)}.cuepoint-{Guid.NewGuid():N}");
        try
        {
            string? error;
            using (var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var target = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write))
            {
                error = Path.GetExtension(path).ToLowerInvariant() switch
                {
                    ".mp3" => Mp3(source, target, fields),
                    ".flac" => Flac(source, target, fields),
                    _ => Mp4(source, target, fields),
                };
            }
            if (error is not null)
                return error;
            File.Move(temporary, path, overwrite: true);
            return null;
        }
        catch (InvalidDataException e)
        {
            return $"Couldn't make sense of the file: {e.Message}";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return $"Couldn't save the file's details; it may be read-only or in use ({e.Message})";
        }
        finally
        {
            if (File.Exists(temporary))
                File.Delete(temporary);
        }
    }

    sealed record Fields(string? Title, string? Artist, string? Album, string? Genre)
    {
        public bool IsEmpty => Title is null && Artist is null && Album is null && Genre is null;
    }

    static string? Clean(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    // Copies the rest of the source, from where it is, to the target.
    static void CopyRest(Stream source, Stream target, long from)
    {
        source.Position = from;
        source.CopyTo(target);
    }

    // ---- MP3: ID3v2 ----

    /// <summary>
    /// An MP3 with its ID3v2 tag written afresh: its frames kept but for the ones changing, which are put first, in
    /// the tag's own version (2.3 or 2.4; 2.3 for an MP3 without a tag). Unsynchronising and an extended header are
    /// left out, as they're of no use now. A version 2.2 tag is too old to write.
    /// </summary>
    static string? Mp3(Stream source, Stream target, Fields fields)
    {
        var header = new byte[10];
        var read = source.ReadAtLeast(header, 10, throwOnEndOfStream: false);
        byte version = 3;
        var frames = new List<(string Id, byte[] Bytes)>();
        long audio = 0;
        if (read == 10 && header.AsSpan(0, 3).SequenceEqual("ID3"u8))
        {
            version = header[3];
            if (version is not (3 or 4))
                return version == 2 ? "Its ID3 tag is version 2.2, too old to change" : $"Can't read its ID3 tag (version 2.{version})";
            var flags = header[5];
            var size = Syncsafe(header.AsSpan(6, 4));
            audio = 10 + size + (version == 4 && (flags & 0x10) != 0 ? 10 : 0);
            var tag = new byte[size];
            source.ReadExactly(tag);
            ReadOnlySpan<byte> body = (flags & 0x80) != 0 && version == 3 ? Resynchronise(tag) : tag;
            var at = 0;
            if ((flags & 0x40) != 0 && body.Length >= 4)
                at = version == 4 ? Syncsafe(body[..4]) : BinaryPrimitives.ReadInt32BigEndian(body) + 4;
            while (at >= 0 && at + 10 <= body.Length && body[at] != 0)
            {
                var length = version == 4 ? Syncsafe(body.Slice(at + 4, 4)) : BinaryPrimitives.ReadInt32BigEndian(body.Slice(at + 4, 4));
                if (length < 0 || at + 10 + length > body.Length)
                    break;
                frames.Add((Encoding.ASCII.GetString(body.Slice(at, 4)), body.Slice(at, 10 + length).ToArray()));
                at += 10 + length;
            }
        }

        var changed = new List<(string Id, string Text)>();
        if (fields.Title is { } title)
            changed.Add(("TIT2", title));
        if (fields.Artist is { } artist)
            changed.Add(("TPE1", artist));
        if (fields.Album is { } album)
            changed.Add(("TALB", album));
        if (fields.Genre is { } genre)
            changed.Add(("TCON", genre));

        var newBody = new MemoryStream();
        foreach (var (id, text) in changed)
            newBody.Write(TextFrame(id, text, version));
        foreach (var (id, bytes) in frames)
        {
            if (!changed.Any(change => change.Id == id))
                newBody.Write(bytes);
        }
        // Room for the next change without moving the audio, as taggers leave.
        newBody.Write(new byte[1024]);

        target.Write([(byte)'I', (byte)'D', (byte)'3', version, 0, 0]);
        target.Write(SyncsafeBytes((int)newBody.Length));
        newBody.WriteTo(target);
        CopyRest(source, target, audio);
        return null;
    }

    // A text frame: in 2.3, UTF-16 with its byte order mark; in 2.4, UTF-8.
    static byte[] TextFrame(string id, string text, byte version)
    {
        byte[] content = version == 4 ? [3, .. Encoding.UTF8.GetBytes(text)] : [1, 0xFF, 0xFE, .. Encoding.Unicode.GetBytes(text)];
        var frame = new byte[10 + content.Length];
        Encoding.ASCII.GetBytes(id).CopyTo(frame, 0);
        if (version == 4)
            SyncsafeBytes(content.Length).CopyTo(frame, 4);
        else
            BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(4), content.Length);
        content.CopyTo(frame, 10);
        return frame;
    }

    static int Syncsafe(ReadOnlySpan<byte> bytes) => bytes[0] << 21 | bytes[1] << 14 | bytes[2] << 7 | bytes[3];

    static byte[] SyncsafeBytes(int size) => [(byte)(size >> 21 & 0x7F), (byte)(size >> 14 & 0x7F), (byte)(size >> 7 & 0x7F), (byte)(size & 0x7F)];

    static byte[] Resynchronise(ReadOnlySpan<byte> bytes)
    {
        var result = new List<byte>(bytes.Length);
        for (var i = 0; i < bytes.Length; i++)
        {
            result.Add(bytes[i]);
            if (bytes[i] == 0xFF && i + 1 < bytes.Length && bytes[i + 1] == 0)
                i++;
        }
        return [.. result];
    }

    // ---- FLAC: Vorbis comment ----

    /// <summary>
    /// A FLAC with its metadata blocks written afresh: its Vorbis comment (made after STREAMINFO if it has none) with
    /// the changing comments put in place of the old, its padding gathered into one block at the end, and every
    /// other block kept. An ID3 tag a tagger put first is kept too.
    /// </summary>
    static string? Flac(Stream source, Stream target, Fields fields)
    {
        var start = new byte[10];
        if (source.ReadAtLeast(start, 10, throwOnEndOfStream: false) < 10)
            return "It isn't a FLAC file";
        var id3 = start.AsSpan(0, 3).SequenceEqual("ID3"u8) ? 10 + Syncsafe(start.AsSpan(6, 4)) : 0;
        source.Position = id3;
        var magic = new byte[4];
        source.ReadExactly(magic);
        if (!magic.AsSpan().SequenceEqual("fLaC"u8))
            return "It isn't a FLAC file";

        var blocks = new List<(int Type, byte[] Body)>();
        var header = new byte[4];
        while (true)
        {
            source.ReadExactly(header);
            var length = header[1] << 16 | header[2] << 8 | header[3];
            var body = new byte[length];
            source.ReadExactly(body);
            blocks.Add((header[0] & 0x7F, body));
            if ((header[0] & 0x80) != 0)
                break;
        }
        if (blocks is not [(0, _), ..])
            return "Its STREAMINFO isn't first, so it can't be a FLAC file";
        var audio = source.Position;

        var vendor = "Cuepoint";
        var comments = new List<string>();
        var at = blocks.FindIndex(block => block.Type == 4);
        if (at >= 0)
        {
            var body = blocks[at].Body;
            var vendorLength = (int)BinaryPrimitives.ReadUInt32LittleEndian(body);
            vendor = Encoding.UTF8.GetString(body, 4, vendorLength);
            var position = 4 + vendorLength;
            var count = BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(position));
            position += 4;
            for (var i = 0; i < count && position + 4 <= body.Length; i++)
            {
                var length = (int)BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(position));
                comments.Add(Encoding.UTF8.GetString(body, position + 4, length));
                position += 4 + length;
            }
        }

        var changed = new List<(string Name, string Value)>();
        if (fields.Title is { } title)
            changed.Add(("TITLE", title));
        if (fields.Artist is { } artist)
            changed.Add(("ARTIST", artist));
        if (fields.Album is { } album)
            changed.Add(("ALBUM", album));
        if (fields.Genre is { } genre)
            changed.Add(("GENRE", genre));
        comments.RemoveAll(comment => changed.Any(change => comment.StartsWith(change.Name + "=", StringComparison.OrdinalIgnoreCase)));
        comments.InsertRange(0, changed.Select(change => $"{change.Name}={change.Value}"));

        var vorbis = new MemoryStream();
        var vendorBytes = Encoding.UTF8.GetBytes(vendor);
        vorbis.Write(LittleEndian(vendorBytes.Length));
        vorbis.Write(vendorBytes);
        vorbis.Write(LittleEndian(comments.Count));
        foreach (var comment in comments)
        {
            var bytes = Encoding.UTF8.GetBytes(comment);
            vorbis.Write(LittleEndian(bytes.Length));
            vorbis.Write(bytes);
        }

        var written = blocks.Where(block => block.Type is not (1 or 4)).ToList();
        written.Insert(at >= 0 ? Math.Min(at, written.Count) : 1, (4, vorbis.ToArray()));
        written.Add((1, new byte[1024]));
        if (written.Any(block => block.Body.Length >= 1 << 24))
            return "A block of its metadata is too big for a FLAC file";

        source.Position = 0;
        CopyBytes(source, target, id3);
        target.Write("fLaC"u8);
        for (var i = 0; i < written.Count; i++)
        {
            var (type, body) = written[i];
            target.Write([(byte)(type | (i == written.Count - 1 ? 0x80 : 0)), (byte)(body.Length >> 16), (byte)(body.Length >> 8), (byte)body.Length]);
            target.Write(body);
        }
        CopyRest(source, target, audio);
        return null;
    }

    static byte[] LittleEndian(int value)
    {
        var bytes = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(bytes, value);
        return bytes;
    }

    static void CopyBytes(Stream source, Stream target, long count)
    {
        var buffer = new byte[81920];
        while (count > 0)
        {
            var read = source.Read(buffer, 0, (int)Math.Min(buffer.Length, count));
            if (read <= 0)
                throw new EndOfStreamException();
            target.Write(buffer, 0, read);
            count -= read;
        }
    }

    // ---- M4A: iTunes items in moov › udta › meta › ilst ----

    /// <summary>
    /// An M4A with its "moov" box written afresh: the changing items (©nam, ©ART, ©alb and ©gen, a numbered "gnre"
    /// giving way to the last) put in its "ilst", made with the boxes it's in if it has none. Its audio stays where
    /// it is: the difference in size is taken from the "free" box iTunes leaves after the items, or from one after
    /// "moov", and failing those the audio's chunk offsets are moved on by it.
    /// </summary>
    static string? Mp4(Stream source, Stream target, Fields fields)
    {
        var top = new List<(string Type, long Start, long Size, int Header)>();
        var header = new byte[16];
        source.Position = 0;
        while (source.Position + 8 <= source.Length)
        {
            var start = source.Position;
            source.ReadExactly(header, 0, 8);
            long size = BinaryPrimitives.ReadUInt32BigEndian(header);
            var headerSize = 8;
            if (size == 1)
            {
                source.ReadExactly(header, 8, 8);
                size = BinaryPrimitives.ReadInt64BigEndian(header.AsSpan(8));
                headerSize = 16;
            }
            else if (size == 0)
                size = source.Length - start;
            if (size < headerSize || start + size > source.Length)
                return "Its boxes run past its end, so it can't be read";
            top.Add((Encoding.Latin1.GetString(header, 4, 4), start, size, headerSize));
            source.Position = start + size;
        }
        var moovAt = top.FindIndex(box => box.Type == "moov");
        if (moovAt < 0)
            return "It has no \"moov\" box, so it can't be an M4A file";
        if (top.Any(box => box.Type == "moof"))
            return "It's a fragmented MP4, whose details can't be changed";
        var moovBox = top[moovAt];
        if (moovBox.Size > 64 << 20)
            return "Its \"moov\" box is too big to change";
        source.Position = moovBox.Start + moovBox.Header;
        var moov = Parse(Read(source, moovBox.Size - moovBox.Header));

        // Where the items are: in udta › meta, or straight in moov › meta; made in udta if neither's there.
        var meta = Child(moov, "meta");
        if (meta is null || Child(meta, "ilst") is null)
        {
            var udta = Child(moov, "udta");
            if (udta is null)
                moov.Add(udta = new Box("udta", new List<Box>()));
            meta = Child(udta, "meta");
            if (meta is null)
            {
                // A handler of "mdir", "appl", as iTunes writes it.
                byte[] handler = [0, 0, 0, 0, 0, 0, 0, 0, .. "mdirappl"u8, 0, 0, 0, 0, 0, 0, 0, 0, 0];
                udta.Add(meta = new Box("meta", new List<Box> { new Box("hdlr", handler), new Box("ilst", new List<Box>()) }) { FullBox = [0, 0, 0, 0] });
            }
            if (Child(meta, "ilst") is null)
                meta.Add(new Box("ilst", new List<Box>()));
        }
        var ilst = Child(meta, "ilst")!;

        Set(ilst, "©nam", fields.Title);
        Set(ilst, "©ART", fields.Artist);
        Set(ilst, "©alb", fields.Album);
        if (fields.Genre is not null)
        {
            ilst.Children!.RemoveAll(item => item.Type == "gnre");
            Set(ilst, "©gen", fields.Genre);
        }

        var oldSize = moovBox.Size - moovBox.Header;
        var delta = Size(moov) - oldSize;
        // iTunes's padding after the items takes up the difference, if it can.
        if (delta != 0 && Child(meta, "free") is { Data: { } padding } free && padding.Length - delta >= 0)
        {
            free.Data = new byte[padding.Length - delta];
            delta = 0;
        }

        var after = moovAt + 1 < top.Count ? top[moovAt + 1] : default;
        var audioMoves = top.Skip(moovAt + 1).Any(box => box.Type == "mdat");
        long nextFrom = moovBox.Start + moovBox.Size;
        byte[]? newFree = null;
        if (delta != 0 && audioMoves && after.Type is "free" or "skip" && after.Header == 8)
        {
            // A free box after moov shrinks or grows, so what's after it stays where it was.
            var size = after.Size - delta;
            if (size == 0 || size >= 8)
            {
                newFree = size == 0 ? [] : [.. BigEndian((uint)size), .. "free"u8, .. new byte[size - 8]];
                nextFrom = after.Start + after.Size;
                delta = 0;
            }
        }
        if (delta != 0 && audioMoves && ShiftChunkOffsets(moov, delta, moovBox.Start) is { } error)
            return error;

        var moovBytes = Serialize("moov", moov);
        source.Position = 0;
        CopyBytes(source, target, moovBox.Start);
        target.Write(moovBytes);
        if (newFree is not null)
            target.Write(newFree);
        CopyRest(source, target, nextFrom);
        return null;
    }

    sealed class Box(string type, byte[] data)
    {
        public Box(string type, List<Box> children)
            : this(type, (byte[])null!) => Children = children;

        public string Type { get; } = type;

        // A box's own contents, if it isn't one opened up here.
        public byte[]? Data { get; set; } = data;

        public List<Box>? Children { get; }

        // The version and flags a "meta" box has ahead of its boxes.
        public byte[]? FullBox { get; init; }

        public void Add(Box child) => Children!.Add(child);
    }

    // The boxes opened up on the way to the items; any other's contents are kept as they are.
    static readonly HashSet<string> Opened = ["udta", "meta", "ilst", "trak", "mdia", "minf", "stbl"];

    static List<Box> Parse(ReadOnlySpan<byte> bytes)
    {
        var boxes = new List<Box>();
        var at = 0;
        while (at + 8 <= bytes.Length)
        {
            long size = BinaryPrimitives.ReadUInt32BigEndian(bytes[at..]);
            var headerSize = 8;
            if (size == 1 && at + 16 <= bytes.Length)
            {
                size = BinaryPrimitives.ReadInt64BigEndian(bytes[(at + 8)..]);
                headerSize = 16;
            }
            else if (size == 0)
                size = bytes.Length - at;
            if (size < headerSize || at + size > bytes.Length)
                throw new InvalidDataException("A box runs past the end of the one it's in");
            var type = Encoding.Latin1.GetString(bytes.Slice(at + 4, 4));
            var contents = bytes.Slice(at + headerSize, (int)size - headerSize);
            if (type == "meta" && contents.Length >= 4)
                boxes.Add(new Box(type, Parse(contents[4..])) { FullBox = contents[..4].ToArray() });
            else if (Opened.Contains(type))
                boxes.Add(new Box(type, Parse(contents)));
            else
                boxes.Add(new Box(type, contents.ToArray()));
            at += (int)size;
        }
        return boxes;
    }

    static Box? Child(List<Box> boxes, string type) => boxes.FirstOrDefault(box => box.Type == type);

    static Box? Child(Box box, string type) => box.Children is { } children ? Child(children, type) : null;

    // An item set to text (UTF-8, type 1), replacing any of that name; left alone if there's no text.
    static void Set(Box ilst, string name, string? text)
    {
        if (text is null)
            return;
        var item = new Box(name, new List<Box> { new Box("data", [0, 0, 0, 1, 0, 0, 0, 0, .. Encoding.UTF8.GetBytes(text)]) });
        var at = ilst.Children!.FindIndex(child => child.Type == name);
        if (at >= 0)
            ilst.Children[at] = item;
        else
            ilst.Add(item);
    }

    static long Size(List<Box> boxes) => boxes.Sum(BoxSize);

    static long BoxSize(Box box) => 8 + (box.FullBox?.Length ?? 0) + (box.Children is { } children ? Size(children) : box.Data!.Length);

    static byte[] Serialize(string type, List<Box> children)
    {
        var stream = new MemoryStream();
        WriteBox(stream, new Box(type, children));
        return stream.ToArray();
    }

    static void WriteBox(Stream stream, Box box)
    {
        var size = BoxSize(box);
        if (size > uint.MaxValue)
            throw new InvalidDataException("A box is too big");
        stream.Write(BigEndian((uint)size));
        stream.Write(Encoding.Latin1.GetBytes(box.Type));
        if (box.FullBox is { } full)
            stream.Write(full);
        if (box.Children is { } children)
        {
            foreach (var child in children)
                WriteBox(stream, child);
        }
        else
            stream.Write(box.Data!);
    }

    static byte[] BigEndian(uint value)
    {
        var bytes = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, value);
        return bytes;
    }

    /// <summary>
    /// Moves every track's chunk offsets (in "stco", or "co64" for big files) on by <paramref name="delta"/>, for the
    /// audio after "moov" moving as it changes size. Returns why it couldn't, if an offset won't fit.
    /// </summary>
    static string? ShiftChunkOffsets(List<Box> moov, long delta, long moovStart)
    {
        foreach (var trak in moov.Where(box => box.Type == "trak"))
        {
            if (Child(trak, "mdia") is not { } mdia || Child(mdia, "minf") is not { } minf || Child(minf, "stbl") is not { } stbl)
                continue;
            foreach (var table in stbl.Children!.Where(box => box.Type is "stco" or "co64"))
            {
                var data = table.Data!;
                var count = (int)BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(4));
                var wide = table.Type == "co64";
                for (var i = 0; i < count; i++)
                {
                    var at = 8 + i * (wide ? 8 : 4);
                    if (at + (wide ? 8 : 4) > data.Length)
                        return "Its chunk offsets run past their table";
                    var offset = wide ? BinaryPrimitives.ReadInt64BigEndian(data.AsSpan(at)) : BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(at));
                    if (offset < moovStart)
                        continue;
                    var moved = offset + delta;
                    if (wide)
                        BinaryPrimitives.WriteInt64BigEndian(data.AsSpan(at), moved);
                    else if (moved is < 0 or > uint.MaxValue)
                        return "Its audio would move past where a 32-bit offset reaches";
                    else
                        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(at), (uint)moved);
                }
            }
        }
        return null;
    }

    static byte[] Read(Stream source, long count)
    {
        var bytes = new byte[count];
        source.ReadExactly(bytes);
        return bytes;
    }
}
