using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace Cuepoint.Audio;

/// <summary>
/// The covers Apple Music keeps in its own library on a Mac, rather than in the songs' files, found through Apple's
/// iTunesLibrary framework. The library is read once and kept: as the app starts, by <see cref="ReadSoon"/>, so that
/// macOS asks whether Cuepoint may use the media library then rather than in the middle of a mix, or else the first
/// time a cover is asked for. A Mac without one, or that won't let Cuepoint read it, gives no covers. Safe to call from
/// any thread, but it's for a worker thread rather than the UI's.
/// </summary>
/// <remarks>
/// A song's file in the library is found by its size first, and only then by its path: off the main thread, the
/// framework takes about a seventh of a second to give each song's path, waiting on the main thread, which would be
/// minutes for a whole library, while its size comes at once and is nearly always a different one for each song.
/// </remarks>
[SupportedOSPlatform("macos")]
static unsafe partial class AppleMusicCovers
{
    const string OBJC = "/usr/lib/libobjc.A.dylib";
    const string CORE_FOUNDATION = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    const string ITUNES_LIBRARY = "/System/Library/Frameworks/iTunesLibrary.framework/iTunesLibrary";

    // kCFStringEncodingUTF8.
    const uint UTF8 = 0x08000100;

    static readonly Lock Gate = new();

    // The library's songs by the size of their files; the library's list of them is held for good, which keeps them.
    static Dictionary<long, List<nint>>? _bySize;

    // The Key of each song's path, once it's been asked for; empty for a song without a file.
    static readonly Dictionary<nint, string> Paths = [];

    /// <summary>
    /// Reads the library in the background, so macOS asks for it now, as the app starts, and the first cover from it
    /// doesn't wait for it.
    /// </summary>
    public static void ReadSoon() => Task.Run(() =>
    {
        lock (Gate)
            _bySize ??= Load();
    });

    /// <summary>
    /// The picture file (a JPEG or PNG, nearly always) Apple Music keeps for the song at <paramref name="path"/>;
    /// null if it isn't in the library, has no cover there, or the library can't be read.
    /// </summary>
    public static byte[]? Find(string path)
    {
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
            _bySize ??= Load();
            if (!_bySize.TryGetValue(size, out var sameSize))
                return null;
            var pool = objc_autoreleasePoolPush();
            try
            {
                var key = Key(path);
                var song = sameSize.FirstOrDefault(s => PathOf(s) == key);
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

    // The Key of the song's file's path, or empty if it hasn't a file.
    static string PathOf(nint song)
    {
        if (!Paths.TryGetValue(song, out var key))
        {
            var url = Send(song, Selector("location"));
            var file = url == 0 ? 0 : Send(url, Selector("path"));
            var text = file == 0 ? 0 : Send(file, Selector("UTF8String"));
            Paths[song] = key = Marshal.PtrToStringUTF8(text) is { Length: > 0 } where ? Key(where) : "";
        }
        return key;
    }

    /// <summary>
    /// How a path is looked up: in full, composed (macOS may give the same name decomposed) and without case, as a
    /// Mac's disk treats names.
    /// </summary>
    internal static string Key(string path) => Path.GetFullPath(path).Normalize(NormalizationForm.FormC).ToUpperInvariant();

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
                // Never released: its songs are looked up for as long as Cuepoint runs.
                var library = Send(Send(type, Selector("alloc")), Selector("initWithAPIVersion:error:"), version, (nint)(&error));
                CFRelease(version);
                if (library == 0)
                {
                    Console.Error.WriteLine("Couldn't read the Apple Music library for its covers");
                    return songs;
                }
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
            // A Mac without the framework: no covers from it.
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
    private static partial byte SendBool(nint receiver, nint selector);

    [LibraryImport(CORE_FOUNDATION, StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint CFStringCreateWithCString(nint allocator, string text, uint encoding);

    [LibraryImport(CORE_FOUNDATION)]
    private static partial void CFRelease(nint value);
}
