using System.Buffers.Binary;
using System.Text;

namespace Cuepoint.Audio;

/// <summary>
/// The cover picture kept in a song's own tags, read straight from the file, for where there's no Windows property
/// system to ask (a Mac): an MP3's or AIFF's ID3 tag (an APIC frame, or PIC in version 2.2), an M4A's "covr" item, or
/// a FLAC's PICTURE block. The front cover is taken where a tag says which picture is which, otherwise the first.
/// Safe on any thread, but it reads the file, so it's for a worker thread rather than the UI's.
/// </summary>
static class EmbeddedCover
{
    /// <summary>
    /// The biggest tag read: room for a big cover, but not for something that isn't really a tag.
    /// </summary>
    const int MAX_TAG_BYTES = 32 << 20;

    // The picture type ID3 and FLAC give the front cover.
    const int FRONT_COVER = 3;

    /// <summary>
    /// The cover in the song at <paramref name="path"/>, as it's kept; null if it hasn't one, it can't be read, or it
    /// isn't a JPEG or a PNG.
    /// </summary>
    public static CoverImage? Read(string path)
    {
        try
        {
            var data = Path.GetExtension(path).ToLowerInvariant() switch
            {
                ".mp3" => FromMp3(path),
                ".m4a" or ".mp4" or ".aac" => FromMp4(path),
                ".flac" => FromFlac(path),
                ".aif" or ".aiff" or ".aifc" => Aiff.ReadId3(path) is { } id3 ? FromId3(id3) : null,
                _ => null,
            };
            return data is null ? null : CoverImage.From(data);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or EndOfStreamException or ArgumentException)
        {
            return null;
        }
    }

    static byte[]? FromMp3(string path)
    {
        using var file = File.OpenRead(path);
        var header = new byte[10];
        if (file.Read(header) < 10)
            return null;
        var size = Id3Size(header);
        if (size <= 0)
            return null;
        var id3 = new byte[10 + Math.Min(size, MAX_TAG_BYTES)];
        header.CopyTo(id3, 0);
        file.ReadAtLeast(id3.AsSpan(10), id3.Length - 10, throwOnEndOfStream: false);
        return FromId3(id3);
    }

    /// <summary>
    /// The picture in an ID3v2 tag, header and all (versions 2.2 to 2.4).
    /// </summary>
    internal static byte[]? FromId3(ReadOnlySpan<byte> id3)
    {
        if (id3.Length < 10 || !id3[..3].SequenceEqual("ID3"u8) || id3[3] is not (2 or 3 or 4))
            return null;
        var version = id3[3];
        var flags = id3[5];
        ReadOnlySpan<byte> tag = id3.Slice(10, Math.Min(Syncsafe(id3[6..10]), id3.Length - 10));
        // Version 2.3 and before unsynchronise the whole tag, a zero after every 0xFF; 2.4 does it frame by frame.
        if ((flags & 0x80) != 0 && version < 4)
            tag = Resynchronise(tag);

        var at = 0;
        if ((flags & 0x40) != 0 && version >= 3 && tag.Length >= 4)
            at = version == 4 ? Syncsafe(tag[..4]) : BinaryPrimitives.ReadInt32BigEndian(tag) + 4;

        var headerLength = version == 2 ? 6 : 10;
        byte[]? first = null;
        while (at >= 0 && at + headerLength <= tag.Length && tag[at] != 0)
        {
            var length = version switch
            {
                2 => tag[at + 3] << 16 | tag[at + 4] << 8 | tag[at + 5],
                3 => BinaryPrimitives.ReadInt32BigEndian(tag.Slice(at + 4, 4)),
                _ => Syncsafe(tag.Slice(at + 4, 4)),
            };
            if (length <= 0 || at + headerLength + length > tag.Length)
                break;
            ReadOnlySpan<byte> frame = tag.Slice(at + headerLength, length);
            var isPicture = version == 2 ? tag.Slice(at, 3).SequenceEqual("PIC"u8) : tag.Slice(at, 4).SequenceEqual("APIC"u8);
            if (isPicture)
            {
                if (version == 4 && (tag[at + 9] & 0x02) != 0)
                    frame = Resynchronise(frame);
                // A 2.4 frame may say how long it was before any unsynchronising, in four bytes ahead of it.
                if (version == 4 && (tag[at + 9] & 0x01) != 0 && frame.Length >= 4)
                    frame = frame[4..];
                if (Picture(frame, version) is var (type, data))
                {
                    if (type == FRONT_COVER)
                        return data;
                    first ??= data;
                }
            }
            at += headerLength + length;
        }
        return first;
    }

    /// <summary>
    /// An APIC frame's picture type and picture file: a text encoding byte, the MIME type ending in a zero byte (in
    /// version 2.2, three letters of format instead), the picture type, a description ending in a zero (two zero
    /// bytes in UTF-16), then the picture.
    /// </summary>
    static (int Type, byte[] Data)? Picture(ReadOnlySpan<byte> frame, int version)
    {
        if (frame.Length < 5)
            return null;
        var encoding = frame[0];
        var at = 1;
        if (version == 2)
            at += 3;
        else
        {
            var end = frame[at..].IndexOf((byte)0);
            if (end < 0)
                return null;
            at += end + 1;
        }
        if (at >= frame.Length)
            return null;
        var type = frame[at++];
        // UTF-16 descriptions end in two zero bytes on a character's boundary.
        if (encoding is 1 or 2)
        {
            while (at + 1 < frame.Length && (frame[at] != 0 || frame[at + 1] != 0))
                at += 2;
            at += 2;
        }
        else
        {
            var end = frame[at..].IndexOf((byte)0);
            if (end < 0)
                return null;
            at += end + 1;
        }
        return at < frame.Length ? (type, frame[at..].ToArray()) : null;
    }

    /// <summary>
    /// An M4A's cover: its "moov" box read whole, wherever it is among the boxes at the top of the file, and the
    /// "data" of its "covr" item, in moov › udta › meta › ilst as iTunes keeps tags, or moov › meta › ilst.
    /// </summary>
    static byte[]? FromMp4(string path)
    {
        using var file = File.OpenRead(path);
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
                return null;
            if (header.Slice(4, 4).SequenceEqual("moov"u8))
            {
                if (size > MAX_TAG_BYTES)
                    return null;
                var moov = new byte[size - headerSize];
                file.ReadExactly(moov);
                return FromMoov(moov);
            }
            file.Position = start + size;
        }
        return null;
    }

    internal static byte[]? FromMoov(ReadOnlySpan<byte> moov)
    {
        var meta = Box(moov, "udta") is { } udta && Box(moov.Slice(udta.Start, udta.Length), "meta") is { } inUdta ? (udta.Start + inUdta.Start, inUdta.Length) : Box(moov, "meta");
        // "meta" has four bytes of version and flags before its boxes.
        if (meta is not { Length: >= 4 } found)
            return null;
        var metaBoxes = moov.Slice(found.Start + 4, found.Length - 4);
        if (Box(metaBoxes, "ilst") is not { } ilst)
            return null;
        var items = metaBoxes.Slice(ilst.Start, ilst.Length);
        if (Box(items, "covr") is not { } covr)
            return null;
        // "data" has four bytes of type (13 a JPEG, 14 a PNG) and four of locale before the picture. There may be
        // several; the first is the front.
        var cover = items.Slice(covr.Start, covr.Length);
        return Box(cover, "data") is { Length: > 8 } data ? cover.Slice(data.Start + 8, data.Length - 8).ToArray() : null;
    }

    // The first box of the type among the boxes, where its contents start and how long they are.
    static (int Start, int Length)? Box(ReadOnlySpan<byte> boxes, string type)
    {
        var at = 0;
        while (at + 8 <= boxes.Length)
        {
            var size = (long)BinaryPrimitives.ReadUInt32BigEndian(boxes[at..]);
            if (size < 8 || at + size > boxes.Length)
                return null;
            if (Encoding.ASCII.GetString(boxes.Slice(at + 4, 4)) == type)
                return (at + 8, (int)size - 8);
            at += (int)size;
        }
        return null;
    }

    /// <summary>
    /// A FLAC's cover: after "fLaC" (and an ID3 tag, if a tagger put one first), its metadata blocks, each a byte of
    /// type (the top bit set on the last) and three of length; a PICTURE, type 6, is its picture type, MIME type and
    /// description each after its length, its size, depth and colours, then the picture after its length, all
    /// big-endian.
    /// </summary>
    static byte[]? FromFlac(string path)
    {
        using var file = File.OpenRead(path);
        Span<byte> header = stackalloc byte[10];
        if (file.Read(header) < 10)
            return null;
        file.Position = Id3Size(header) is > 0 and var id3 ? 10 + id3 : 0;
        Span<byte> magic = stackalloc byte[4];
        file.ReadExactly(magic);
        if (!magic.SequenceEqual("fLaC"u8))
            return null;

        byte[]? first = null;
        Span<byte> block = stackalloc byte[4];
        while (true)
        {
            file.ReadExactly(block);
            var last = (block[0] & 0x80) != 0;
            var type = block[0] & 0x7f;
            var length = block[1] << 16 | block[2] << 8 | block[3];
            if (type == 6 && length <= MAX_TAG_BYTES)
            {
                var picture = new byte[length];
                file.ReadExactly(picture);
                if (FlacPicture(picture) is var (pictureType, data))
                {
                    if (pictureType == FRONT_COVER)
                        return data;
                    first ??= data;
                }
            }
            else
                file.Position += length;
            if (last)
                return first;
        }
    }

    internal static (int Type, byte[] Data)? FlacPicture(ReadOnlySpan<byte> block)
    {
        if (block.Length < 8)
            return null;
        var type = BinaryPrimitives.ReadInt32BigEndian(block);
        var at = 4;
        // The MIME type, then the description, each after its length.
        for (var skip = 0; skip < 2; skip++)
        {
            if (at + 4 > block.Length)
                return null;
            var length = BinaryPrimitives.ReadInt32BigEndian(block[at..]);
            if (length < 0 || at + 4 + length > block.Length)
                return null;
            at += 4 + length;
        }
        // Width, height, depth and colours, then the picture's length.
        at += 16;
        if (at + 4 > block.Length)
            return null;
        var size = BinaryPrimitives.ReadInt32BigEndian(block[at..]);
        at += 4;
        return size > 0 && at + size <= block.Length ? (type, block.Slice(at, size).ToArray()) : null;
    }

    // The size of the ID3 tag whose ten-byte header this is, after the header; 0 if it isn't one.
    static int Id3Size(ReadOnlySpan<byte> header) => header[..3].SequenceEqual("ID3"u8) ? Syncsafe(header[6..10]) : 0;

    // Seven bits a byte, so a tag's sizes never look like the start of an MPEG frame.
    static int Syncsafe(ReadOnlySpan<byte> bytes) => bytes[0] << 21 | bytes[1] << 14 | bytes[2] << 7 | bytes[3];

    // Undoes unsynchronisation: the zero byte put after every 0xFF is taken out again.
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
}
