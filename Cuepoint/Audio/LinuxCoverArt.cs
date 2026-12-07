using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Cuepoint.Audio;

/// <summary>
/// A song's cover picture on Linux: the counterpart of <see cref="CoverArt"/> and <see cref="MacCoverArt"/>. The
/// picture file comes out of the song's tags by <see cref="EmbeddedCover"/>, is decoded by stb_image (which comes with
/// the app's Linux build), and is drawn smaller here, each pixel the average of those it covers. Safe to call from any
/// thread, but it reads the file, so it's for a worker thread rather than the UI's.
/// </summary>
static unsafe partial class LinuxCoverArt
{
    const string STB = "stb";

    /// <summary>
    /// The cover of the song at <paramref name="path"/>, scaled down (never up) to fit a square
    /// <paramref name="size"/> pixels a side, keeping its shape; null if it hasn't one, or it can't be read.
    /// </summary>
    [SupportedOSPlatform("linux")]
    public static CoverPicture? Read(string path, int size) => EmbeddedCover.Read(path) is { } cover ? Decode(cover.Data, size) : null;

    /// <summary>
    /// The song's cover as its picture file, to tag another file with.
    /// </summary>
    [SupportedOSPlatform("linux")]
    public static CoverImage? ReadImage(string path) => EmbeddedCover.Read(path);

    /// <summary>
    /// The picture file in <paramref name="data"/> (a JPEG or PNG), scaled down to fit <paramref name="size"/>, as
    /// RGBA; null if it won't decode.
    /// </summary>
    [SupportedOSPlatform("linux")]
    internal static CoverPicture? Decode(byte[] data, int size)
    {
        int width, height, channels;
        byte* pixels;
        fixed (byte* start = data)
            pixels = stbi_load_from_memory(start, data.Length, &width, &height, &channels, 4);
        if (pixels == null)
            return null;
        try
        {
            return width > 0 && height > 0 ? Shrink(new ReadOnlySpan<byte>(pixels, width * height * 4), width, height, size) : null;
        }
        finally
        {
            stbi_image_free(pixels);
        }
    }

    /// <summary>
    /// <paramref name="rgba"/>, <paramref name="width"/> by <paramref name="height"/>, scaled down to fit
    /// <paramref name="size"/>: each pixel the average of the source's under it, part pixels counting for the part of
    /// them it covers, so it's smooth however much smaller it gets.
    /// </summary>
    internal static CoverPicture Shrink(ReadOnlySpan<byte> rgba, int width, int height, int size)
    {
        var (toWidth, toHeight) = CoverPicture.Fit(width, height, size);
        if (toWidth == width && toHeight == height)
            return new CoverPicture(width, height, rgba.ToArray());

        var columns = Spans(width, toWidth);
        var rows = Spans(height, toHeight);
        var result = new byte[toWidth * toHeight * 4];
        Span<double> sum = stackalloc double[4];
        for (var y = 0; y < toHeight; y++)
        {
            for (var x = 0; x < toWidth; x++)
            {
                sum.Clear();
                double total = 0;
                foreach (var (row, rowWeight) in rows[y])
                {
                    foreach (var (column, columnWeight) in columns[x])
                    {
                        var weight = rowWeight * columnWeight;
                        var at = (row * width + column) * 4;
                        for (var c = 0; c < 4; c++)
                            sum[c] += rgba[at + c] * weight;
                        total += weight;
                    }
                }
                var to = (y * toWidth + x) * 4;
                for (var c = 0; c < 4; c++)
                    result[to + c] = (byte)Math.Clamp(Math.Round(sum[c] / total), 0, 255);
            }
        }
        return new CoverPicture(toWidth, toHeight, result);
    }

    // For each pixel along a side made smaller, the source's pixels under it and how much of each.
    static List<(int Index, double Weight)>[] Spans(int from, int to)
    {
        var scale = (double)from / to;
        var spans = new List<(int, double)>[to];
        for (var i = 0; i < to; i++)
        {
            var (start, end) = (i * scale, (i + 1) * scale);
            var span = new List<(int, double)>();
            for (var j = (int)Math.Floor(start); j < Math.Min(from, (int)Math.Ceiling(end)); j++)
            {
                var weight = Math.Min(end, j + 1) - Math.Max(start, j);
                if (weight > 0)
                    span.Add((j, weight));
            }
            spans[i] = span;
        }
        return spans;
    }

    [LibraryImport(STB)]
    private static partial byte* stbi_load_from_memory(byte* buffer, int length, int* width, int* height, int* channels, int desiredChannels);

    [LibraryImport(STB)]
    private static partial void stbi_image_free(void* pixels);
}
