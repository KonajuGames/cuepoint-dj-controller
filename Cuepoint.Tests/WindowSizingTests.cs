using Brutal.Numerics;

namespace Cuepoint.Tests;

public class WindowSizingTests
{
    [Fact]
    public void A_Retina_Mac_draws_at_its_own_size_on_two_pixels_a_point()
    {
        // A MacBook's screen, told in points: 1512 by 982, each drawn with two pixels.
        var sizing = WindowSizing.For(null, contentScale: 2, new int2(1512, 982), mac: true);

        Assert.Equal(1, sizing.Chosen);
        Assert.Equal(2, sizing.Pixels);
        Assert.Equal(new int2(1280, 720), sizing.MinimumWindow);
    }

    [Fact]
    public void A_size_chosen_on_a_Retina_Mac_is_a_share_of_its_points_and_kept_to_what_fits()
    {
        var bigger = WindowSizing.For(1.25f, contentScale: 2, new int2(1800, 1169), mac: true);
        var tooBig = WindowSizing.For(2, contentScale: 2, new int2(1512, 982), mac: true);

        Assert.Equal((1.25f, 2.5f), (bigger.Chosen, bigger.Pixels));
        Assert.Equal(new int2(1600, 900), bigger.MinimumWindow);
        // 1512 points has room for 118%, not 200%.
        Assert.Equal(1512f / 1280, tooBig.Chosen, 3);
        Assert.Equal(2 * 1512f / 1280, tooBig.Pixels, 3);
    }

    [Fact]
    public void A_Mac_screen_without_Retina_draws_a_pixel_a_point()
    {
        var sizing = WindowSizing.For(null, contentScale: 1, new int2(1920, 1080), mac: true);

        Assert.Equal((1f, 1f), (sizing.Chosen, sizing.Pixels));
        Assert.Equal(1, WindowSizing.SystemScale(1, mac: true));
    }

    [Fact]
    public void Windows_scale_setting_is_the_size_drawn_in_its_pixels()
    {
        var sizing = WindowSizing.For(null, contentScale: 1.5f, new int2(2560, 1440), mac: false);

        Assert.Equal((1.5f, 1.5f), (sizing.Chosen, sizing.Pixels));
        Assert.Equal(new int2(1920, 1080), sizing.MinimumWindow);
        Assert.Equal(1.5f, WindowSizing.SystemScale(1.5f, mac: false));
    }

    [Fact]
    public void The_smallest_window_is_never_bigger_than_the_screen()
    {
        var sizing = WindowSizing.For(1, contentScale: 1, new int2(1024, 768), mac: false);

        Assert.Equal(new int2(1024, 720), sizing.MinimumWindow);
    }
}
