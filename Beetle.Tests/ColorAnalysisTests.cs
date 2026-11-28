using Beetle.Core;
using Xunit;

namespace Beetle.Tests;

public class ColorAnalysisTests
{
    // Builds a BGRA pixel buffer, the layout GDI returns, from RGB colours repeated as given.
    private static byte[] Pixels(params (RgbColor Color, int Count)[] runs)
    {
        var bytes = new List<byte>();
        foreach (var (color, count) in runs)
            for (var i = 0; i < count; i++) bytes.AddRange([color.B, color.G, color.R, 255]);
        return [.. bytes];
    }

    private static readonly RgbColor Red = new(220, 30, 40);
    private static readonly RgbColor White = new(255, 255, 255);
    private static readonly RgbColor Black = new(0, 0, 0);
    private static readonly RgbColor Grey = new(128, 128, 128);

    [Fact]
    public void Average_counts_every_pixel()
    {
        Assert.Equal(new RgbColor(127, 127, 127), ColorAnalysis.Average(Pixels((Black, 1), (White, 1))));
    }

    [Fact]
    public void Selective_ignores_black_white_and_grey_and_keeps_the_colour()
    {
        // A small red logo on a mostly white page with black text and grey chrome.
        var page = Pixels((White, 700), (Black, 100), (Grey, 150), (Red, 50));
        Assert.Equal(Red, ColorAnalysis.Selective(page));
        // The plain average of the same page is a washed-out pinkish grey, which is the problem.
        var average = ColorAnalysis.Average(page);
        Assert.True(average.ToHsv().Saturation < 0.15, $"average {average.ToHex()} should be nearly grey");
    }

    [Fact]
    public void Selective_averages_several_colours_that_remain()
    {
        var blue = new RgbColor(0, 0, 200);
        Assert.Equal(new RgbColor(110, 15, 120), ColorAnalysis.Selective(Pixels((White, 50), (Red, 1), (blue, 1))));
    }

    [Fact]
    public void Selective_reports_nothing_for_a_screen_without_colour()
    {
        Assert.Null(ColorAnalysis.Selective(Pixels((White, 10), (Black, 10), (Grey, 10), (new RgbColor(200, 205, 210), 10))));
        Assert.Null(ColorAnalysis.Selective([]));
    }

    [Theory]
    [InlineData(255, 255, 255, false)] // white
    [InlineData(0, 0, 0, false)]       // black
    [InlineData(90, 90, 90, false)]    // grey
    [InlineData(230, 225, 215, false)] // warm off-white: too little saturation
    [InlineData(30, 5, 5, false)]      // red so dark it reads as black
    [InlineData(120, 20, 20, true)]    // dark red that is still clearly red
    [InlineData(255, 140, 0, true)]    // orange
    [InlineData(60, 200, 255, true)]   // sky blue
    public void IsChromatic_separates_colour_from_tones(byte r, byte g, byte b, bool expected)
    {
        Assert.Equal(expected, ColorAnalysis.IsChromatic(r, g, b));
    }

    [Fact]
    public void Reduce_dispatches_by_mode()
    {
        var page = Pixels((White, 9), (Red, 1));
        Assert.Equal(ColorAnalysis.Average(page), ColorAnalysis.Reduce(page, AmbientColorMode.Average));
        Assert.Equal(Red, ColorAnalysis.Reduce(page, AmbientColorMode.Selective));
        Assert.Equal(Red, ColorAnalysis.Reduce(page, AmbientColorMode.Vivid));
    }

    private static readonly RgbColor Grass = new(60, 170, 50);
    private static readonly RgbColor Sky = new(70, 130, 210);

    [Fact]
    public void Vivid_keeps_the_dominant_green_instead_of_blending_toward_blue()
    {
        // A landscape: mostly green, some blue sky, a white cloud and dark shadows.
        var scene = Pixels((Grass, 60), (Sky, 30), (White, 20), (Black, 20));
        var vivid = ColorAnalysis.Vivid(scene)!.Value;
        Assert.Equal(Grass, vivid);
        // Selective averages green and blue together and drifts toward cyan.
        var selective = ColorAnalysis.Selective(scene)!.Value.ToHsv().Hue;
        Assert.True(selective > 130, $"selective hue {selective:F0} should lean toward cyan");
    }

    [Fact]
    public void Vivid_prefers_a_strong_colour_over_a_larger_dull_one()
    {
        var dullBlue = new RgbColor(90, 100, 130); // saturation ~0.31: coloured, but barely
        var neonGreen = new RgbColor(20, 240, 60);
        Assert.Equal(neonGreen, ColorAnalysis.Vivid(Pixels((dullBlue, 100), (neonGreen, 30))));
    }

    [Fact]
    public void Vivid_averages_only_neighbouring_hues()
    {
        var green1 = new RgbColor(40, 200, 40);
        var green2 = new RgbColor(80, 200, 40); // a slightly yellower green, one bucket away
        var vivid = ColorAnalysis.Vivid(Pixels((green1, 10), (green2, 10), (Sky, 8)))!.Value;
        Assert.Equal(new RgbColor(60, 200, 40), vivid);
    }

    [Fact]
    public void Vivid_sticks_with_the_previous_hue_when_two_colours_are_close()
    {
        var scene = Pixels((Grass, 50), (Sky, 55));
        double? hue = null;
        Assert.Equal(Sky, ColorAnalysis.Vivid(scene, ref hue));
        hue = Grass.ToHsv().Hue; // the strip was green a moment ago
        Assert.Equal(Grass, ColorAnalysis.Vivid(scene, ref hue));
        Assert.Equal(Grass.ToHsv().Hue, hue!.Value, 3);
    }

    [Fact]
    public void Vivid_reports_nothing_for_a_screen_without_colour()
    {
        Assert.Null(ColorAnalysis.Vivid(Pixels((White, 10), (Black, 10), (Grey, 10))));
        Assert.Null(ColorAnalysis.Vivid([]));
    }

    [Fact]
    public void Settings_round_trip_the_mode_and_default_to_average()
    {
        Assert.Equal(AmbientColorMode.Average, new AppSettings().ColorMode);
        Assert.Equal(AmbientColorMode.Selective, new AppSettings { ColorMode = AmbientColorMode.Selective }.ColorMode);
        Assert.Equal(AmbientColorMode.Vivid, new AppSettings { AmbientMode = "Vivid" }.ColorMode);
        Assert.Equal(AmbientColorMode.Average, new AppSettings { AmbientMode = "nonsense" }.ColorMode);
    }
}
