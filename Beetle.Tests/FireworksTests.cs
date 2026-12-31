using Beetle.Core;
using Xunit;

namespace Beetle.Tests;

public class FireworksTests
{
    private const double Tick = 0.04;

    private static List<(double Time, RgbColor Color, int Bursts)> Play(int seed, double seconds)
    {
        var show = new FireworksShow(new Random(seed));
        var frames = new List<(double, RgbColor, int)>();
        for (var t = 0.0; t < seconds; t += Tick) { var c = show.Step(Tick); frames.Add((t, c, show.Bursts)); }
        return frames;
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void Bursts_keep_coming_but_never_fast_enough_to_strobe(int seed)
    {
        var frames = Play(seed, 60);
        var bursts = frames.Zip(frames.Skip(1)).Where(p => p.Second.Bursts > p.First.Bursts).Select(p => p.Second.Time).ToList();
        Assert.InRange(bursts.Count, 15, 50);
        Assert.All(bursts.Zip(bursts.Skip(1)), p => Assert.True(p.Second - p.First >= FireworksShow.MinSecondsBetweenBursts - Tick, $"bursts {p.Second - p.First:0.00} s apart"));
    }

    [Fact]
    public void Each_shell_flashes_bright_then_fades_in_its_own_colour()
    {
        var frames = Play(4, 60);
        Assert.Contains(frames, f => f.Color.ToHsv() is { Value: > 0.99, Saturation: < 0.3 });   // the flash
        Assert.Contains(frames, f => f.Color.ToHsv().Value < 0.1);                               // the dark between shells
        var trails = frames.Where(f => f.Color.ToHsv() is { Value: > 0.4, Saturation: > 0.95 }).GroupBy(f => f.Bursts).Select(g => g.First().Color.ToHsv().Hue).ToList();
        Assert.True(trails.Count > 10);
        Assert.All(trails.Zip(trails.Skip(1)), p =>
        {
            var apart = Math.Abs(p.Second - p.First);
            Assert.True(Math.Min(apart, 360 - apart) > 60, $"hues {p.First:0} and {p.Second:0} look alike");
        });
    }

    [Fact]
    public void The_strip_is_never_fully_dark() => Assert.All(Play(5, 60), f => Assert.NotEqual(RgbColor.Black, f.Color));
}
