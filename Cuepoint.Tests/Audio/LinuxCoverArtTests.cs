using System.Runtime.Versioning;
using Cuepoint.Audio;

namespace Cuepoint.Tests.Audio;

/// <summary>
/// Covers on Linux: decoded by stb_image, and drawn smaller here.
/// </summary>
public class LinuxCoverArtTests
{
    // Width by height pixels, each column the colour given for it, as RGBA.
    static byte[] Columns(int height, params (byte R, byte G, byte B)[] colours)
    {
        var rgba = new byte[colours.Length * height * 4];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < colours.Length; x++)
            {
                var at = (y * colours.Length + x) * 4;
                (rgba[at], rgba[at + 1], rgba[at + 2], rgba[at + 3]) = (colours[x].R, colours[x].G, colours[x].B, 255);
            }
        }
        return rgba;
    }

    [Fact]
    public void A_cover_is_drawn_smaller_keeping_its_shape_each_pixel_the_average_of_those_it_covers()
    {
        var rgba = Columns(2, (255, 0, 0), (255, 0, 0), (0, 0, 255), (0, 0, 255));

        var shrunk = LinuxCoverArt.Shrink(rgba, 4, 2, 2);

        Assert.Equal((2, 1), (shrunk.Width, shrunk.Height));
        Assert.Equal([255, 0, 0, 255, 0, 0, 255, 255], shrunk.Rgba);
    }

    [Fact]
    public void A_pixel_partly_under_a_smaller_one_counts_for_the_part_it_covers()
    {
        // Three columns into two: the first takes all of the first and half the second.
        var rgba = Columns(1, (0, 0, 0), (255, 255, 255), (255, 255, 255));

        var shrunk = LinuxCoverArt.Shrink(rgba, 3, 1, 2);

        Assert.Equal(85, shrunk.Rgba[0]);
        Assert.Equal(255, shrunk.Rgba[4]);
    }

    [Fact]
    public void A_cover_already_small_enough_is_kept_as_it_is()
    {
        var rgba = Columns(1, (1, 2, 3));

        Assert.Equal(rgba, LinuxCoverArt.Shrink(rgba, 1, 1, 80).Rgba);
    }

    [LinuxFact]
    [SupportedOSPlatform("linux")]
    public void A_PNG_cover_is_decoded_and_scaled_to_fit()
    {
        var png = Png.Encode(new Png.Image(160, 80, Columns(80, [.. Enumerable.Repeat(((byte)0, (byte)200, (byte)0), 160)])));

        var picture = LinuxCoverArt.Decode(png, 80);

        Assert.NotNull(picture);
        Assert.Equal((80, 40), (picture.Width, picture.Height));
        Assert.Equal([0, 200, 0, 255], picture.Rgba[..4]);
    }

    [LinuxFact]
    [SupportedOSPlatform("linux")]
    public void What_isn_t_a_picture_doesn_t_decode()
    {
        Assert.Null(LinuxCoverArt.Decode([1, 2, 3, 4, 5], 80));
    }
}
