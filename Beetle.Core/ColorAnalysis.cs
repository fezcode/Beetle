namespace Beetle.Core;

/// <summary>How ambient mode turns a patch of screen into one colour.</summary>
public enum AmbientColorMode
{
    /// <summary>The average of every pixel in the sample area.</summary>
    Average,
    /// <summary>The average of only the coloured pixels: black, white and greys are set aside first.</summary>
    Selective,
    /// <summary>The dominant vivid hue: coloured pixels vote by hue, weighted by how vivid they are, and
    /// only the pixels near the winning hue are averaged, so green and blue never blend into cyan.</summary>
    Vivid,
}

/// <summary>
/// Reduces a block of 32-bit BGRA pixels (the layout GDI hands back) to one colour. Pure functions
/// over a span, so they are tested without a screen.
/// </summary>
public static class ColorAnalysis
{
    /// <summary>Saturation below this (0-1) counts as grey: white and every grey fall under it.</summary>
    public const double MinSaturation = 0.25;
    /// <summary>Brightness below this (0-1) counts as black, whatever the hue.</summary>
    public const double MinValue = 0.15;

    /// <summary>The plain average of every pixel; black if there are none.</summary>
    public static RgbColor Average(ReadOnlySpan<byte> bgra)
    {
        long r = 0, g = 0, b = 0;
        var count = bgra.Length / 4;
        if (count == 0) return RgbColor.Black;
        for (var i = 0; i + 3 < bgra.Length; i += 4)
        {
            b += bgra[i];
            g += bgra[i + 1];
            r += bgra[i + 2];
        }
        return new RgbColor((byte)(r / count), (byte)(g / count), (byte)(b / count));
    }

    /// <summary>
    /// The average of the coloured pixels only, or null when nothing coloured is left once black,
    /// white and greys are removed (a dark terminal, a white page). Callers decide what "nothing" means;
    /// ambient mode holds the last colour rather than dropping to grey.
    /// </summary>
    public static RgbColor? Selective(ReadOnlySpan<byte> bgra)
    {
        long r = 0, g = 0, b = 0, count = 0;
        for (var i = 0; i + 3 < bgra.Length; i += 4)
        {
            byte pb = bgra[i], pg = bgra[i + 1], pr = bgra[i + 2];
            if (!IsChromatic(pr, pg, pb)) continue;
            r += pr; g += pg; b += pb; count++;
        }
        if (count == 0) return null;
        return new RgbColor((byte)(r / count), (byte)(g / count), (byte)(b / count));
    }

    /// <summary>True for a pixel with real colour: bright enough not to be black, saturated enough not
    /// to be white or grey. Integer maths, because it runs for every sampled pixel many times a second.</summary>
    public static bool IsChromatic(byte r, byte g, byte b)
    {
        int max = Math.Max(r, Math.Max(g, b));
        int min = Math.Min(r, Math.Min(g, b));
        if (max < MinValue * 255) return false;                // black and near-black
        return (max - min) >= MinSaturation * max;              // saturation = (max - min) / max
    }

    /// <summary>Hue buckets for <see cref="Vivid"/>: 24 buckets of 15 degrees.</summary>
    public const int HueBins = 24;
    /// <summary>Score multiplier for the hue the strip already shows, so two near-equal colours on screen
    /// don't make the strip flip between them every frame.</summary>
    public const double StickyBonus = 1.25;

    /// <summary>
    /// The dominant vivid colour, or null when nothing coloured is left (as <see cref="Selective"/>).
    /// Every coloured pixel votes for its hue bucket with weight saturation^2 x value, so a strong colour
    /// outvotes a large dull one. Each bucket is scored with half of each neighbour (hues straddling a
    /// bucket edge still count together), the best bucket wins, and only pixels within one bucket of it
    /// are averaged, by the same weights. Averaging a narrow band of hue keeps the result on that hue
    /// instead of mixing distant colours (green grass and blue sky averaging to cyan).
    /// <paramref name="previousHue"/> (0-360, the hue chosen last time) gets a small bonus so the choice is
    /// stable; it is updated to the hue chosen now.
    /// </summary>
    public static RgbColor? Vivid(ReadOnlySpan<byte> bgra, ref double? previousHue)
    {
        Span<double> votes = stackalloc double[HueBins];
        votes.Clear();
        var any = false;
        for (var i = 0; i + 3 < bgra.Length; i += 4)
        {
            byte pb = bgra[i], pg = bgra[i + 1], pr = bgra[i + 2];
            if (!IsChromatic(pr, pg, pb)) continue;
            var (bin, weight) = HueVote(pr, pg, pb);
            votes[bin] += weight;
            any = true;
        }
        if (!any) return null;

        var stickyBin = previousHue is { } h ? (int)(h / (360d / HueBins)) % HueBins : -1;
        int best = 0;
        double bestScore = -1;
        for (var bin = 0; bin < HueBins; bin++)
        {
            var score = votes[bin] + 0.5 * (votes[(bin + HueBins - 1) % HueBins] + votes[(bin + 1) % HueBins]);
            if (BinDistance(bin, stickyBin) <= 1) score *= StickyBonus;
            if (score > bestScore) { bestScore = score; best = bin; }
        }

        double r = 0, g = 0, b = 0, total = 0;
        for (var i = 0; i + 3 < bgra.Length; i += 4)
        {
            byte pb = bgra[i], pg = bgra[i + 1], pr = bgra[i + 2];
            if (!IsChromatic(pr, pg, pb)) continue;
            var (bin, weight) = HueVote(pr, pg, pb);
            if (BinDistance(bin, best) > 1) continue;
            r += pr * weight; g += pg * weight; b += pb * weight; total += weight;
        }
        var color = new RgbColor((byte)Math.Round(r / total), (byte)Math.Round(g / total), (byte)Math.Round(b / total));
        previousHue = color.ToHsv().Hue;
        return color;
    }

    /// <summary>Stateless <see cref="Vivid(ReadOnlySpan{byte}, ref double?)"/>, for one-off use and tests.</summary>
    public static RgbColor? Vivid(ReadOnlySpan<byte> bgra)
    {
        double? none = null;
        return Vivid(bgra, ref none);
    }

    // Hue bucket and vividness weight (saturation^2 x value) of a pixel already known to be chromatic.
    private static (int Bin, double Weight) HueVote(byte r, byte g, byte b)
    {
        int max = Math.Max(r, Math.Max(g, b));
        int min = Math.Min(r, Math.Min(g, b));
        double delta = max - min;
        double hue;
        if (max == r) hue = 60 * ((g - b) / delta);
        else if (max == g) hue = 60 * ((b - r) / delta + 2);
        else hue = 60 * ((r - g) / delta + 4);
        if (hue < 0) hue += 360;
        var bin = (int)(hue / (360d / HueBins)) % HueBins;
        double saturation = delta / max, value = max / 255d;
        return (bin, saturation * saturation * value);
    }

    // Circular distance between two hue buckets; a negative bucket means "none" and is never near.
    private static int BinDistance(int a, int b)
    {
        if (a < 0 || b < 0) return int.MaxValue;
        var d = Math.Abs(a - b) % HueBins;
        return Math.Min(d, HueBins - d);
    }

    /// <summary>Picks the reduction for a mode; null only from <see cref="Selective"/> and <see cref="Vivid(ReadOnlySpan{byte})"/>.</summary>
    public static RgbColor? Reduce(ReadOnlySpan<byte> bgra, AmbientColorMode mode) =>
        mode switch
        {
            AmbientColorMode.Selective => Selective(bgra),
            AmbientColorMode.Vivid => Vivid(bgra),
            _ => Average(bgra),
        };

    /// <summary>As <see cref="Reduce(ReadOnlySpan{byte}, AmbientColorMode)"/>, carrying vivid mode's last hue between calls.</summary>
    public static RgbColor? Reduce(ReadOnlySpan<byte> bgra, AmbientColorMode mode, ref double? previousHue) =>
        mode == AmbientColorMode.Vivid ? Vivid(bgra, ref previousHue) : Reduce(bgra, mode);
}
