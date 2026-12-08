using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace Cuepoint.Music;

/// <summary>
/// One of Apple Music's playlists, or a folder of them: its name, what's in a folder, and a playlist's songs' files in
/// order (only those with a file on this Mac).
/// </summary>
sealed record AppleMusicPlaylist(string Name, bool IsFolder, IReadOnlyList<AppleMusicPlaylist> Children, IReadOnlyList<string> Paths);

/// <summary>
/// Apple Music's own library on a Mac, through Apple's iTunesLibrary framework: the covers it keeps for songs, rather
/// than in their files, and the playlists made in it. The library is read once and kept: as the app starts, by
/// <see cref="ReadSoon"/>, so that macOS asks whether Cuepoint may use the media library then rather than in the
/// middle of a mix, or else the first time it's needed. A Mac without one, or that won't let Cuepoint read it, has no
/// covers or playlists from it. Safe to call from any thread, but it's for a worker thread rather than the UI's.
/// </summary>
/// <remarks>
/// A song's file in the library is found by its size first, and only then by its path: off the main thread, the
/// framework can take about a seventh of a second to give each song's path, waiting on the main thread, which would
/// be minutes for a whole library, while its size comes at once and is nearly always a different one for each song.
/// A playlist's songs need their paths, though, so each is asked for once and kept.
/// </remarks>
[SupportedOSPlatform("macos")]
static unsafe partial class AppleMusicLibrary
{
    const string OBJC = "/usr/lib/libobjc.A.dylib";
    const string CORE_FOUNDATION = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    const string ITUNES_LIBRARY = "/System/Library/Frameworks/iTunesLibrary.framework/iTunesLibrary";

    // kCFStringEncodingUTF8.
    const uint UTF8 = 0x08000100;

    // ITLibPlaylistKind: playlists made by hand, smart ones and folders come in; Genius ones don't.
    const long REGULAR = 0, SMART = 1, FOLDER = 3;

    static readonly Lock Gate = new();

    // The library, never released: it's looked in for as long as Cuepoint runs. Zero if it can't be read.
    static nint _library;

    // The library's songs by the size of their files; the library's list of them is held for good, which keeps them.
    static Dictionary<long, List<nint>>? _bySize;

    // Each song's file's path, by its persistent ID, once it's been asked for; null for a song without a file.
    static readonly Dictionary<ulong, string?> Paths = [];

    /// <summary>
    /// Whether the library's looked in at all: only once the app turns it on, as it starts for real. Reading it makes
    /// macOS ask whether Cuepoint may, so it's left alone by the tests and the screenshot tool and self-test (which
    /// use made-up songs), where no one may be there to answer and the asking would hold up every cover after it.
    /// </summary>
    public static bool InUse { get; set; }

    /// <summary>
    /// Reads the library in the background, so macOS asks for it now, as the app starts, and the first cover from it
    /// doesn't wait for it.
    /// </summary>
    public static void ReadSoon() => Task.Run(() =>
    {
        if (!InUse)
            return;
        lock (Gate)
            Read();
    });

    /// <summary>
    /// The picture file (a JPEG or PNG, nearly always) Apple Music keeps for the song at <paramref name="path"/>;
    /// null if it isn't in the library, has no cover there, or the library can't be read.
    /// </summary>
    public static byte[]? FindCover(string path)
    {
        if (!InUse)
            return null;
        long size;
        try
        {
            size = new FileInfo(path).Length;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
        lock (Gate)
        {
            if (!Read().TryGetValue(size, out var sameSize))
                return null;
            var pool = objc_autoreleasePoolPush();
            try
            {
                var key = Key(path);
                var song = sameSize.FirstOrDefault(s => PathOf(s) is { } where && Key(where) == key);
                if (song == 0 || SendBool(song, Selector("hasArtworkAvailable")) == 0)
                    return null;
                var artwork = Send(song, Selector("artwork"));
                var data = artwork == 0 ? 0 : Send(artwork, Selector("imageData"));
                if (data == 0)
                    return null;
                var (bytes, length) = (Send(data, Selector("bytes")), (int)SendUInt(data, Selector("length")));
                return bytes == 0 || length <= 0 ? null : new ReadOnlySpan<byte>((void*)bytes, length).ToArray();
            }
            finally
            {
                objc_autoreleasePoolPop(pool);
            }
        }
    }

    /// <summary>
    /// The playlists made in Apple Music, in their folders, as its sidebar has them; none if the library can't be
    /// read. Apple Music's own (Library, Music, Purchased and the like) and its Genius playlists are left out.
    /// </summary>
    public static IReadOnlyList<AppleMusicPlaylist> Playlists()
    {
        if (!InUse)
            return [];
        lock (Gate)
        {
            Read();
            if (_library == 0)
                return [];
            var pool = objc_autoreleasePoolPush();
            try
            {
                // Each playlist's ID, the folder it's in (zero for none), and what it is.
                var found = new List<(ulong Id, ulong Parent, string Name, bool IsFolder, List<string> Paths)>();
                var all = Send(_library, Selector("allPlaylists"));
                var count = all == 0 ? 0 : SendUInt(all, Selector("count"));
                for (nuint i = 0; i < count; i++)
                {
                    var playlist = SendAt(all, Selector("objectAtIndex:"), i);
                    var kind = SendLong(playlist, Selector("kind"));
                    if (kind is not (REGULAR or SMART or FOLDER)
                        || SendLong(playlist, Selector("distinguishedKind")) != 0
                        || SendBool(playlist, Primary.Value) != 0
                        || SendBool(playlist, Selector("isVisible")) == 0
                        || Text(Send(playlist, Selector("name"))) is not { Length: > 0 } name)
                        continue;
                    var parent = Send(playlist, Selector("parentID"));
                    var paths = new List<string>();
                    if (kind != FOLDER)
                    {
                        var items = Send(playlist, Selector("items"));
                        var songs = items == 0 ? 0 : SendUInt(items, Selector("count"));
                        for (nuint j = 0; j < songs; j++)
                        {
                            if (PathOf(SendAt(items, Selector("objectAtIndex:"), j)) is { } path)
                                paths.Add(path);
                        }
                    }
                    found.Add((Number(Send(playlist, Selector("persistentID"))), parent == 0 ? 0 : Number(parent), name, kind == FOLDER, paths));
                }
                return Inside(0);

                // What's in the folder with this ID (zero for the top), folders first, then by name, as Music lists
                // them.
                IReadOnlyList<AppleMusicPlaylist> Inside(ulong folder) =>
                    found
                        .Where(playlist => playlist.Parent == folder)
                        .OrderBy(playlist => !playlist.IsFolder)
                        .ThenBy(playlist => playlist.Name, StringComparer.CurrentCultureIgnoreCase)
                        .Select(playlist => new AppleMusicPlaylist(playlist.Name, playlist.IsFolder, playlist.IsFolder ? Inside(playlist.Id) : [], playlist.Paths))
                        .ToList();
            }
            finally
            {
                objc_autoreleasePoolPop(pool);
            }
        }
    }

    /// <summary>
    /// How a path is looked up: in full, composed (macOS may give the same name decomposed) and without case, as a
    /// Mac's disk treats names.
    /// </summary>
    internal static string Key(string path) => Path.GetFullPath(path).Normalize(NormalizationForm.FormC).ToUpperInvariant();

    // The song's file's path, or null if it hasn't a file; asked for once, by its persistent ID, as a playlist's
    // songs are other objects than the library's for the same songs.
    static string? PathOf(nint song)
    {
        var id = Number(Send(song, Selector("persistentID")));
        if (!Paths.TryGetValue(id, out var path))
        {
            var url = Send(song, Selector("location"));
            var file = url == 0 ? 0 : Send(url, Selector("path"));
            Paths[id] = path = Text(file) is { Length: > 0 } where ? where : null;
        }
        return path;
    }

    // Whether a playlist is the whole library: "isPrimary", or "isMaster" before macOS named it that.
    static readonly Lazy<nint> Primary = new(() =>
        SendBool(objc_getClass("ITLibPlaylist"), Selector("instancesRespondToSelector:"), Selector("isPrimary")) != 0 ? Selector("isPrimary") : Selector("isMaster"));

    static string? Text(nint text) => text == 0 ? null : Marshal.PtrToStringUTF8(Send(text, Selector("UTF8String")));

    static ulong Number(nint number) => number == 0 ? 0 : SendULong(number, Selector("unsignedLongLongValue"));

    // The library's songs by size, reading it the first time. Under Gate.
    static Dictionary<long, List<nint>> Read() => _bySize ??= Load();

    static Dictionary<long, List<nint>> Load()
    {
        var songs = new Dictionary<long, List<nint>>();
        try
        {
            // The framework's classes are there to look up once it's loaded.
            NativeLibrary.Load(ITUNES_LIBRARY);
            var type = objc_getClass("ITLibrary");
            if (type == 0)
                return songs;
            var pool = objc_autoreleasePoolPush();
            try
            {
                var version = CFStringCreateWithCString(0, "1.0", UTF8);
                nint error;
                var library = Send(Send(type, Selector("alloc")), Selector("initWithAPIVersion:error:"), version, (nint)(&error));
                CFRelease(version);
                if (library == 0)
                {
                    Console.Error.WriteLine("Couldn't read the Apple Music library");
                    return songs;
                }
                _library = library;
                var items = Send(Send(library, Selector("allMediaItems")), Selector("retain"));
                var count = SendUInt(items, Selector("count"));
                for (nuint i = 0; i < count; i++)
                {
                    var song = SendAt(items, Selector("objectAtIndex:"), i);
                    // Zero for a song without a file, as one in the cloud.
                    var size = (long)SendUInt(song, Selector("fileSize"));
                    if (size <= 0)
                        continue;
                    if (!songs.TryGetValue(size, out var sameSize))
                        songs[size] = sameSize = [];
                    sameSize.Add(song);
                }
            }
            finally
            {
                objc_autoreleasePoolPop(pool);
            }
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            // A Mac without the framework: nothing from it.
        }
        return songs;
    }

    static nint Selector(string name) => sel_registerName(name);

    [LibraryImport(OBJC, StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint objc_getClass(string name);

    [LibraryImport(OBJC, StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint sel_registerName(string name);

    [LibraryImport(OBJC)]
    private static partial nint objc_autoreleasePoolPush();

    [LibraryImport(OBJC)]
    private static partial void objc_autoreleasePoolPop(nint pool);

    [LibraryImport(OBJC, EntryPoint = "objc_msgSend")]
    private static partial nint Send(nint receiver, nint selector);

    [LibraryImport(OBJC, EntryPoint = "objc_msgSend")]
    private static partial nint Send(nint receiver, nint selector, nint first, nint second);

    [LibraryImport(OBJC, EntryPoint = "objc_msgSend")]
    private static partial nint SendAt(nint receiver, nint selector, nuint index);

    [LibraryImport(OBJC, EntryPoint = "objc_msgSend")]
    private static partial nuint SendUInt(nint receiver, nint selector);

    [LibraryImport(OBJC, EntryPoint = "objc_msgSend")]
    private static partial ulong SendULong(nint receiver, nint selector);

    [LibraryImport(OBJC, EntryPoint = "objc_msgSend")]
    private static partial long SendLong(nint receiver, nint selector);

    [LibraryImport(OBJC, EntryPoint = "objc_msgSend")]
    private static partial byte SendBool(nint receiver, nint selector);

    [LibraryImport(OBJC, EntryPoint = "objc_msgSend")]
    private static partial byte SendBool(nint receiver, nint selector, nint argument);

    [LibraryImport(CORE_FOUNDATION, StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint CFStringCreateWithCString(nint allocator, string text, uint encoding);

    [LibraryImport(CORE_FOUNDATION)]
    private static partial void CFRelease(nint value);
}
