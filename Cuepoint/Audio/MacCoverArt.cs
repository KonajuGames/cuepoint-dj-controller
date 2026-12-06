using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Cuepoint.Music;

namespace Cuepoint.Audio;

/// <summary>
/// A song's cover picture on a Mac: the counterpart of <see cref="CoverArt"/>. The picture file comes out of the
/// song's tags by <see cref="EmbeddedCover"/>, or else Apple Music's library by <see cref="AppleMusicLibrary"/>, and is
/// decoded by the Mac's own ImageIO and drawn smaller by Core Graphics, into sRGB. Safe to call from any thread, but
/// it reads the file, so it's for a worker thread rather than the UI's.
/// </summary>
[SupportedOSPlatform("macos")]
static unsafe partial class MacCoverArt
{
    const string CORE_FOUNDATION = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    const string CORE_GRAPHICS = "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics";
    const string IMAGE_IO = "/System/Library/Frameworks/ImageIO.framework/ImageIO";

    // kCGImageAlphaPremultipliedLast: RGBA, as Core Graphics draws it, its colours multiplied by its alpha.
    const uint PREMULTIPLIED_LAST = 1;
    const int HIGH_INTERPOLATION = 3;

    /// <summary>
    /// The cover of the song at <paramref name="path"/>, scaled down (never up) to fit a square
    /// <paramref name="size"/> pixels a side, keeping its shape; null if it hasn't one, or it can't be read. A cover in
    /// the song's own file comes first, and failing that the one Apple Music keeps for it.
    /// </summary>
    public static CoverPicture? Read(string path, int size) =>
        (EmbeddedCover.Read(path)?.Data ?? AppleMusicLibrary.FindCover(path)) is { } data ? Decode(data, size) : null;

    /// <summary>
    /// The song's cover as its picture file, to tag another file with: from the song's own tags, or failing that from
    /// Apple Music's library, if it's a JPEG or PNG there.
    /// </summary>
    public static CoverImage? ReadImage(string path) =>
        EmbeddedCover.Read(path) ?? (AppleMusicLibrary.FindCover(path) is { } data ? CoverImage.From(data) : null);

    /// <summary>
    /// The picture file in <paramref name="data"/> (a JPEG or PNG), scaled down to fit <paramref name="size"/>, as
    /// RGBA; null if it won't decode.
    /// </summary>
    internal static CoverPicture? Decode(byte[] data, int size)
    {
        nint bytes, source = 0, image = 0, space = 0, context = 0;
        fixed (byte* start = data)
            bytes = CFDataCreate(0, start, data.Length);
        if (bytes == 0)
            return null;
        try
        {
            source = CGImageSourceCreateWithData(bytes, 0);
            if (source == 0 || (image = CGImageSourceCreateImageAtIndex(source, 0, 0)) == 0)
                return null;
            var (width, height) = ((int)CGImageGetWidth(image), (int)CGImageGetHeight(image));
            if (width <= 0 || height <= 0)
                return null;
            (width, height) = CoverPicture.Fit(width, height, size);

            space = CGColorSpaceCreateWithName(SrgbName.Value);
            if (space == 0)
                return null;
            var rgba = new byte[width * height * 4];
            fixed (byte* pixels = rgba)
            {
                context = CGBitmapContextCreate(pixels, width, height, 8, width * 4, space, PREMULTIPLIED_LAST);
                if (context == 0)
                    return null;
                CGContextSetInterpolationQuality(context, HIGH_INTERPOLATION);
                CGContextDrawImage(context, new CGRect(0, 0, width, height), image);
            }
            Unpremultiply(rgba);
            return new CoverPicture(width, height, rgba);
        }
        finally
        {
            foreach (var made in new[] { context, space, image, source, bytes })
            {
                if (made != 0)
                    CFRelease(made);
            }
        }
    }

    // The colours divided by alpha again, as CoverPicture keeps them; covers are nearly always opaque, so this
    // rarely changes anything.
    static void Unpremultiply(byte[] rgba)
    {
        for (var i = 0; i < rgba.Length; i += 4)
        {
            var alpha = rgba[i + 3];
            if (alpha is 0 or 255)
                continue;
            for (var c = 0; c < 3; c++)
                rgba[i + c] = (byte)Math.Min(255, (rgba[i + c] * 255 + alpha / 2) / alpha);
        }
    }

    // kCGColorSpaceSRGB, a CFString constant Core Graphics exports.
    static readonly Lazy<nint> SrgbName = new(() => Marshal.ReadIntPtr(NativeLibrary.GetExport(NativeLibrary.Load(CORE_GRAPHICS), "kCGColorSpaceSRGB")));

    [StructLayout(LayoutKind.Sequential)]
    readonly struct CGRect(double x, double y, double width, double height)
    {
        public readonly double X = x;
        public readonly double Y = y;
        public readonly double Width = width;
        public readonly double Height = height;
    }

    [LibraryImport(CORE_FOUNDATION)]
    private static partial nint CFDataCreate(nint allocator, byte* bytes, nint length);

    [LibraryImport(CORE_FOUNDATION)]
    private static partial void CFRelease(nint value);

    [LibraryImport(IMAGE_IO)]
    private static partial nint CGImageSourceCreateWithData(nint data, nint options);

    [LibraryImport(IMAGE_IO)]
    private static partial nint CGImageSourceCreateImageAtIndex(nint source, nuint index, nint options);

    [LibraryImport(CORE_GRAPHICS)]
    private static partial nuint CGImageGetWidth(nint image);

    [LibraryImport(CORE_GRAPHICS)]
    private static partial nuint CGImageGetHeight(nint image);

    [LibraryImport(CORE_GRAPHICS)]
    private static partial nint CGColorSpaceCreateWithName(nint name);

    [LibraryImport(CORE_GRAPHICS)]
    private static partial nint CGBitmapContextCreate(void* data, nint width, nint height, nint bitsPerComponent, nint bytesPerRow, nint space, uint bitmapInfo);

    [LibraryImport(CORE_GRAPHICS)]
    private static partial void CGContextSetInterpolationQuality(nint context, int quality);

    [LibraryImport(CORE_GRAPHICS)]
    private static partial void CGContextDrawImage(nint context, CGRect rect, nint image);
}
