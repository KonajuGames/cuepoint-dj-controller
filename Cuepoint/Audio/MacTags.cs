using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace Cuepoint.Audio;

/// <summary>
/// A song's title, artist, album, genre and length, as the Mac's own Core Audio reads them: the counterpart of
/// <see cref="WindowsTags"/>, for the formats AudioToolbox's AudioFile opens (MP3, AAC and ALAC in .m4a, FLAC, and
/// the rest the Mac plays). Nothing to install.
/// </summary>
[SupportedOSPlatform("macos")]
static unsafe partial class MacTags
{
    const string AUDIO_TOOLBOX = "/System/Library/Frameworks/AudioToolbox.framework/AudioToolbox";
    const string CORE_FOUNDATION = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";

    const sbyte kAudioFileReadPermission = 1;
    static readonly uint InfoDictionary = FourCc("info");
    static readonly uint EstimatedDuration = FourCc("edur");

    // kCFStringEncodingUTF8.
    const uint UTF8 = 0x08000100;

    /// <summary>
    /// The tags of <paramref name="path"/>, those it has; all null if Core Audio can't open it.
    /// </summary>
    public static SongTags Read(string path)
    {
        var file = Open(path);
        if (file == 0)
            return default;
        try
        {
            string? title = null, artist = null, album = null, genre = null;
            nint info = 0;
            var size = (uint)sizeof(nint);
            if (AudioFileGetProperty(file, InfoDictionary, &size, &info) == 0 && info != 0)
            {
                try
                {
                    title = Text(info, "title");
                    artist = Text(info, "artist");
                    album = Text(info, "album");
                    genre = Text(info, "genre");
                }
                finally
                {
                    CFRelease(info);
                }
            }

            double seconds = 0;
            size = sizeof(double);
            TimeSpan? duration = AudioFileGetProperty(file, EstimatedDuration, &size, &seconds) == 0 && seconds > 0 && double.IsFinite(seconds) ? TimeSpan.FromSeconds(seconds) : null;
            return new SongTags(title, artist, album, duration, genre);
        }
        finally
        {
            AudioFileClose(file);
        }
    }

    // The file opened for reading; 0 if Core Audio can't open it.
    static nint Open(string path)
    {
        var bytes = Encoding.UTF8.GetBytes(Path.GetFullPath(path));
        nint url;
        fixed (byte* pathBytes = bytes)
            url = CFURLCreateFromFileSystemRepresentation(0, pathBytes, bytes.Length, 0);
        if (url == 0)
            return 0;
        try
        {
            nint file;
            return AudioFileOpenURL(url, kAudioFileReadPermission, 0, &file) == 0 ? file : 0;
        }
        finally
        {
            CFRelease(url);
        }
    }

    // The text under key in the dictionary, trimmed; null if there's none, or it's empty.
    static string? Text(nint dictionary, string key)
    {
        var keyString = CFStringCreateWithCString(0, key, UTF8);
        if (keyString == 0)
            return null;
        try
        {
            var value = CFDictionaryGetValue(dictionary, keyString);
            if (value == 0 || CFGetTypeID(value) != CFStringGetTypeID())
                return null;
            var length = CFStringGetLength(value);
            if (length <= 0)
                return null;
            var characters = new char[length];
            fixed (char* buffer = characters)
                CFStringGetCharacters(value, new CFRange(0, length), buffer);
            var text = new string(characters).Trim().TrimEnd('\0');
            return text.Length > 0 ? text : null;
        }
        finally
        {
            CFRelease(keyString);
        }
    }

    static uint FourCc(string code) => (uint)(code[0] << 24 | code[1] << 16 | code[2] << 8 | code[3]);

    [StructLayout(LayoutKind.Sequential)]
    readonly struct CFRange(nint location, nint length)
    {
        public readonly nint Location = location;
        public readonly nint Length = length;
    }

    [LibraryImport(AUDIO_TOOLBOX)]
    private static partial int AudioFileOpenURL(nint url, sbyte permissions, uint typeHint, nint* file);

    [LibraryImport(AUDIO_TOOLBOX)]
    private static partial int AudioFileGetProperty(nint file, uint property, uint* size, void* data);

    [LibraryImport(AUDIO_TOOLBOX)]
    private static partial int AudioFileClose(nint file);

    [LibraryImport(CORE_FOUNDATION)]
    private static partial nint CFURLCreateFromFileSystemRepresentation(nint allocator, byte* buffer, nint length, byte isDirectory);

    [LibraryImport(CORE_FOUNDATION, StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint CFStringCreateWithCString(nint allocator, string text, uint encoding);

    [LibraryImport(CORE_FOUNDATION)]
    private static partial nint CFDictionaryGetValue(nint dictionary, nint key);

    [LibraryImport(CORE_FOUNDATION)]
    private static partial nuint CFGetTypeID(nint value);

    [LibraryImport(CORE_FOUNDATION)]
    private static partial nuint CFStringGetTypeID();

    [LibraryImport(CORE_FOUNDATION)]
    private static partial nint CFStringGetLength(nint text);

    [LibraryImport(CORE_FOUNDATION)]
    private static partial void CFStringGetCharacters(nint text, CFRange range, char* buffer);

    [LibraryImport(CORE_FOUNDATION)]
    private static partial void CFRelease(nint value);
}
