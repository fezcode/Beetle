using System.Diagnostics;

namespace Beetle.Core;

/// <summary>
/// The look of a fireworks display on a strip that shows one colour at a time: a rocket climbs as a dim
/// glow, bursts near-white, settles into the shell's colour and fades with a crackle, then a pause and a
/// clearly different colour. Pure and seeded, so tests can run a whole show without waiting for it.
/// Bursts are always at least <see cref="MinSecondsBetweenBursts"/> apart, well under the three flashes
/// a second that can trigger photosensitive seizures.
/// </summary>
public sealed class FireworksShow(Random random, double startHue = 0)
{
    public const double MinSecondsBetweenBursts = 1.2;

    private const double FlashSeconds = 0.09;
    private const double TrailSeconds = 0.5;   // time constant of the fade
    private const double Ember = 0.02;         // never fully dark

    private double _hue = startHue;
    private double _age;                        // seconds since this shell was launched
    private double _climb = 0.4, _fade = 1.6;   // this shell's timings
    private double _crackle = 1;

    /// <summary>Shells burst so far.</summary>
    public int Bursts { get; private set; }

    /// <summary>Moves the show on by <paramref name="seconds"/> and returns the colour to show.</summary>
    public RgbColor Step(double seconds)
    {
        var before = _age;
        _age += Math.Max(0, seconds);
        if (before < _climb && _age >= _climb) Bursts++;
        if (_age >= _climb + _fade) Launch();

        if (_age < _climb) // the rocket: a warm glow that grows as it climbs
            return RgbColor.FromHsv(35, 0.8, Ember + 0.1 * (_age / _climb));

        var since = _age - _climb;
        if (since < FlashSeconds) return RgbColor.FromHsv(_hue, 0.25, 1);
        // Crackle wanders rather than jumping, so the trail shimmers instead of strobing.
        _crackle = Math.Clamp(_crackle + (random.NextDouble() - 0.5) * 0.3, 0.7, 1);
        return RgbColor.FromHsv(_hue, 1, Math.Max(Ember, Math.Exp(-(since - FlashSeconds) / TrailSeconds) * _crackle));
    }

    private void Launch()
    {
        _age = 0;
        _hue = (_hue + 70 + random.NextDouble() * 220) % 360; // at least 70 degrees from the last shell
        _climb = 0.3 + random.NextDouble() * 0.5;
        _fade = MinSecondsBetweenBursts - 0.3 + random.NextDouble() * 1.4;
        _crackle = 1;
    }
}

/// <summary>Plays a <see cref="FireworksShow"/> on the strip until stopped.
/// Events fire from the background loop; a UI subscriber must marshal them to its own thread.</summary>
public sealed class FireworksController(StripController strip)
{
    private CancellationTokenSource? _cts;

    /// <summary>Loop period; 40 ms is 25 steps a second, the rate the other effects use.</summary>
    public int IntervalMs { get; init; } = 40;

    public bool IsRunning => _cts is not null;

    /// <summary>The colour just sent, for a live preview.</summary>
    public event Action<RgbColor>? Sampled;
    /// <summary>The loop stopped because a command could not be sent (usually a dropped connection).</summary>
    public event Action<Exception>? Faulted;

    public void Start()
    {
        if (IsRunning) return;
        var cts = new CancellationTokenSource();
        _cts = cts;
        _ = RunAsync(cts.Token);
    }

    public void Stop()
    {
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = null;
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        var show = new FireworksShow(new Random(), strip.Color.ToHsv().Hue);
        var clock = Stopwatch.StartNew();
        var last = clock.Elapsed;
        RgbColor? lastSent = null;
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var now = clock.Elapsed;
                var color = show.Step((now - last).TotalSeconds);
                last = now;
                if (color != lastSent)
                {
                    await strip.SetColorAsync(color, powerOnIfNeeded: true, cancellationToken);
                    lastSent = color;
                    Sampled?.Invoke(color);
                }
                await Task.Delay(IntervalMs, cancellationToken);
            }
        }
        catch (OperationCanceledException) { /* Stop() was called */ }
        catch (Exception error)
        {
            _cts = null;
            Faulted?.Invoke(error);
        }
    }
}
