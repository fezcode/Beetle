namespace Beetle.Core;

/// <summary>A strip found by a scan, of either kind. <see cref="Key"/> identifies it between runs; it is
/// null for an ELK-BLEDOM that isn't paired, which is remembered by name.</summary>
public sealed record StripDevice(string Name, string? Key, BleDeviceInfo? Ble = null, WizDeviceInfo? Wiz = null)
{
    public static StripDevice From(BleDeviceInfo ble) => new(ble.Name, ble.Id, Ble: ble);
    public static StripDevice From(WizDeviceInfo wiz) => new(wiz.Name, KeyFor(wiz.Mac), Wiz: wiz);

    private const string WizPrefix = "wiz:";
    public static string KeyFor(string mac) => WizPrefix + mac;
    /// <summary>The MAC inside a remembered WiZ key, or null for any other key.</summary>
    public static string? WizMac(string? key) => key?.StartsWith(WizPrefix, StringComparison.Ordinal) == true ? key[WizPrefix.Length..] : null;

    /// <summary>What it is and how Beetle reaches it, for the window's header.</summary>
    public string Description => Wiz is null ? "ELK-BLEDOM over Bluetooth LE"
        : Wiz.Firmware is null ? "Philips WiZ over your network" : $"Philips WiZ over your network · firmware {Wiz.Firmware}";
}

/// <summary>Everything the app needs from "the strip": finds strips of both kinds, connects to one at a
/// time and passes each request to its driver.</summary>
public sealed class StripHub : ILedStrip, IDisposable
{
    private readonly BleStrip _ble = new();
    private readonly WizStrip _wiz = new();
    private readonly ElkStrip _elk;

    public StripHub()
    {
        _elk = new ElkStrip(_ble);
        _ble.ConnectionChanged += OnConnectionChanged;
        _wiz.ConnectionChanged += OnConnectionChanged;
        _wiz.StateReported += state => StateReported?.Invoke(state);
        _wiz.Refused += message => Refused?.Invoke(message);
    }

    /// <summary>The connected strip, or null.</summary>
    public StripDevice? Connected { get; private set; }

    /// <summary>These are raised on background threads; a UI subscriber must marshal them.</summary>
    public event Action<bool>? ConnectionChanged;
    public event Action<StripState>? StateReported;
    public event Action<string>? Refused;

    private ILedStrip Active => _wiz.IsConnected ? _wiz : _elk;
    public bool IsConnected => _wiz.IsConnected || _ble.IsConnected;
    public bool ColorTurnsOn => Active.ColorTurnsOn;
    public IReadOnlyList<StripScene> Scenes => Active.Scenes;

    /// <summary>
    /// Looks on the network and over Bluetooth at the same time. When <paramref name="rememberedKey"/> is a
    /// WiZ light that answers, it is returned alone at once, without waiting for the slower Bluetooth scan.
    /// A PC without Bluetooth still finds WiZ lights; the Bluetooth error is only thrown if nothing was found.
    /// </summary>
    public static async Task<IReadOnlyList<StripDevice>> ScanAsync(string? rememberedKey = null, CancellationToken cancellationToken = default)
    {
        var mac = StripDevice.WizMac(rememberedKey);
        if (mac is not null)
        {
            var known = (await WizDiscovery.ScanAsync(TimeSpan.FromSeconds(2), mac, cancellationToken)).FirstOrDefault(d => d.Mac == mac);
            if (known is not null) return [StripDevice.From(known)];
        }

        var bluetooth = BleStrip.ScanAsync(TimeSpan.FromSeconds(4), cancellationToken);
        var found = (await WizDiscovery.ScanAsync(TimeSpan.FromSeconds(2), cancellationToken: cancellationToken)).Select(StripDevice.From).ToList();
        try { found.AddRange((await bluetooth).Select(StripDevice.From)); }
        catch (Exception) when (found.Count > 0) { /* no Bluetooth, but there are WiZ lights to offer */ }
        return found;
    }

    public async Task ConnectAsync(StripDevice device, CancellationToken cancellationToken = default)
    {
        await DisconnectAsync();
        Connected = device; // set first: ConnectionChanged is raised from inside the connect
        try
        {
            if (device.Wiz is { } wiz) await _wiz.ConnectAsync(wiz, cancellationToken);
            else if (device.Ble is { } ble) await _ble.ConnectAsync(ble, cancellationToken);
        }
        catch
        {
            Connected = null;
            throw;
        }
    }

    public async Task DisconnectAsync()
    {
        _wiz.Disconnect();
        await _ble.DisconnectAsync();
        Connected = null;
    }

    public Task PowerAsync(bool on, CancellationToken cancellationToken = default) => Active.PowerAsync(on, cancellationToken);
    public Task SetColorAsync(RgbColor color, CancellationToken cancellationToken = default) => Active.SetColorAsync(color, cancellationToken);
    public Task SetBrightnessAsync(int percent, CancellationToken cancellationToken = default) => Active.SetBrightnessAsync(percent, cancellationToken);
    public Task PlaySceneAsync(StripScene scene, CancellationToken cancellationToken = default) => Active.PlaySceneAsync(scene, cancellationToken);

    private void OnConnectionChanged(bool connected) => ConnectionChanged?.Invoke(connected);

    public void Dispose()
    {
        _wiz.Dispose();
        _ble.Dispose();
    }
}
