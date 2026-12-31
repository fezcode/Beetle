namespace Beetle.Core;

/// <summary>
/// What Beetle asks of any strip, whatever it speaks. Each kind of strip has its own driver
/// (<see cref="ElkStrip"/> over Bluetooth, <see cref="WizStrip"/> over Wi-Fi) that turns these
/// into its own commands, so the effects never deal with a protocol.
/// </summary>
public interface ILedStrip
{
    bool IsConnected { get; }

    /// <summary>True when sending a colour also turns the strip on, so no separate power command is needed.</summary>
    bool ColorTurnsOn { get; }

    /// <summary>Scenes the strip can play by itself; empty when it has none.</summary>
    IReadOnlyList<StripScene> Scenes { get; }

    Task PowerAsync(bool on, CancellationToken cancellationToken = default);
    Task SetColorAsync(RgbColor color, CancellationToken cancellationToken = default);
    /// <summary>Sets hardware brightness as a percentage, 0-100.</summary>
    Task SetBrightnessAsync(int percent, CancellationToken cancellationToken = default);
    Task PlaySceneAsync(StripScene scene, CancellationToken cancellationToken = default);
}

/// <summary>A scene stored in the strip itself. <see cref="IsWhite"/> marks the plain lighting ones.</summary>
public sealed record StripScene(int Id, string Name, bool IsWhite = false);
