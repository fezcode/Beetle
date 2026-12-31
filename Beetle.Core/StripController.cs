namespace Beetle.Core;

/// <summary>
/// Turns intentions ("be this colour", "turn off") into calls on the strip's driver and remembers
/// what was last asked for. It serialises them with a one-slot lock, because a BLE controller handles
/// one write-without-response at a time and will drop or garble overlapping ones.
/// </summary>
public sealed class StripController(ILedStrip strip)
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>Controls an ELK-BLEDOM through a raw frame transport.</summary>
    public StripController(ILedTransport transport) : this(new ElkStrip(transport)) { }

    public bool IsOn { get; private set; }
    public RgbColor Color { get; private set; } = RgbColor.White;
    public int Brightness { get; private set; } = 100;
    /// <summary>The built-in scene the strip is playing, or null when it shows a colour Beetle sent.</summary>
    public StripScene? Scene { get; private set; }

    /// <summary>Takes over what the strip reports about itself, for changes made outside Beetle
    /// (its phone app, a voice assistant).</summary>
    public void Adopt(StripState state)
    {
        IsOn = state.On;
        if (state.Brightness is { } percent) Brightness = percent;
        Scene = state.Scene;
    }

    public Task PowerAsync(bool on, CancellationToken cancellationToken = default) => RunAsync(async () =>
    {
        await strip.PowerAsync(on, cancellationToken);
        IsOn = on;
    }, cancellationToken);

    /// <summary>Sends a colour, powering the strip on first if it is off so the colour is actually visible.</summary>
    public Task SetColorAsync(RgbColor color, bool powerOnIfNeeded = true, CancellationToken cancellationToken = default) => RunAsync(async () =>
    {
        if (powerOnIfNeeded && !IsOn && !strip.ColorTurnsOn)
        {
            await strip.PowerAsync(true, cancellationToken);
            IsOn = true;
        }
        await strip.SetColorAsync(color, cancellationToken);
        if (strip.ColorTurnsOn) IsOn = true;
        Color = color;
        Scene = null;
    }, cancellationToken);

    public Task SetBrightnessAsync(int percent, CancellationToken cancellationToken = default) => RunAsync(async () =>
    {
        percent = Math.Clamp(percent, 0, 100);
        await strip.SetBrightnessAsync(percent, cancellationToken);
        Brightness = percent;
    }, cancellationToken);

    public Task PlaySceneAsync(StripScene scene, CancellationToken cancellationToken = default) => RunAsync(async () =>
    {
        await strip.PlaySceneAsync(scene, cancellationToken);
        Scene = scene;
        IsOn = true;
    }, cancellationToken);

    private async Task RunAsync(Func<Task> action, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try { await action(); }
        finally { _gate.Release(); }
    }
}

/// <summary>What a strip says about itself. A null brightness means it was not reported.</summary>
public sealed record StripState(bool On, int? Brightness, StripScene? Scene);
