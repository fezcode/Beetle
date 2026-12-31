namespace Beetle.Core;

/// <summary>Drives an ELK-BLEDOM: encodes each request as a <see cref="LedCommands"/> frame and hands it to the transport.</summary>
public sealed class ElkStrip(ILedTransport transport) : ILedStrip
{
    public bool IsConnected => transport.IsConnected;
    public bool ColorTurnsOn => false;
    public IReadOnlyList<StripScene> Scenes => [];

    public Task PowerAsync(bool on, CancellationToken cancellationToken = default) =>
        transport.WriteAsync(LedCommands.Power(on), cancellationToken);

    public Task SetColorAsync(RgbColor color, CancellationToken cancellationToken = default) =>
        transport.WriteAsync(LedCommands.Color(color), cancellationToken);

    public Task SetBrightnessAsync(int percent, CancellationToken cancellationToken = default) =>
        transport.WriteAsync(LedCommands.Brightness(percent), cancellationToken);

    public Task PlaySceneAsync(StripScene scene, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("This strip has no built-in scenes.");
}
