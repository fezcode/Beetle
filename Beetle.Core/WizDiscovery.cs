using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace Beetle.Core;

/// <summary>Finds WiZ lights by broadcasting one read-only question on every network this PC is on.</summary>
public static class WizDiscovery
{
    /// <summary>Broadcasts for <paramref name="window"/>, or until the light with MAC <paramref name="wanted"/> answers.</summary>
    public static async Task<IReadOnlyList<WizDeviceInfo>> ScanAsync(TimeSpan window, string? wanted = null, CancellationToken cancellationToken = default)
    {
        var found = new Dictionary<string, WizDeviceInfo>();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        stop.CancelAfter(window);
        await Task.WhenAll(Networks().Select(network => AskAsync(network.Address, new IPEndPoint(network.Broadcast, WizProtocol.Port), device =>
        {
            lock (found) found[device.Mac] = device;
            if (device.Mac == wanted) stop.Cancel();
        }, stop.Token)));
        cancellationToken.ThrowIfCancellationRequested();
        return found.Values.OrderBy(d => d.Name, StringComparer.Ordinal).ToList();
    }

    private static async Task AskAsync(IPAddress local, IPEndPoint broadcast, Action<WizDeviceInfo> found, CancellationToken cancellationToken)
    {
        try
        {
            using var socket = new UdpClient(new IPEndPoint(local, 0)) { EnableBroadcast = true };
            var listening = ListenAsync(socket, found, cancellationToken);
            var question = WizProtocol.Request("getSystemConfig", 1);
            while (!cancellationToken.IsCancellationRequested) // Wi-Fi drops broadcasts freely, so ask more than once
            {
                await socket.SendAsync(question, broadcast, cancellationToken);
                await Task.Delay(400, cancellationToken);
            }
            await listening;
        }
        catch (Exception e) when (e is OperationCanceledException or SocketException) { /* time is up, or this network can't broadcast */ }
    }

    private static async Task ListenAsync(UdpClient socket, Action<WizDeviceInfo> found, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                var datagram = await socket.ReceiveAsync(cancellationToken);
                if (WizProtocol.Parse(datagram.Buffer) is { Method: "getSystemConfig" } reply && WizProtocol.Device(reply.Result, datagram.RemoteEndPoint) is { } device)
                    found(device);
            }
            catch (SocketException) { try { await Task.Delay(50, cancellationToken); } catch (OperationCanceledException) { return; } }
            catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException) { return; }
        }
    }

    private static List<(IPAddress Address, IPAddress Broadcast)> Networks() =>
        NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType is not (NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel))
            .SelectMany(n => n.GetIPProperties().UnicastAddresses)
            .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork && a.PrefixLength is > 0 and < 31)
            .Select(a => (a.Address, BroadcastFor(a.Address, a.PrefixLength)))
            .ToList();

    /// <summary>The address that reaches everyone on a network, e.g. 192.168.1.255 for 192.168.1.10/24.</summary>
    public static IPAddress BroadcastFor(IPAddress address, int prefixLength)
    {
        var bytes = address.GetAddressBytes();
        for (var bit = prefixLength; bit < 32; bit++) bytes[bit / 8] |= (byte)(0x80 >> (bit % 8));
        return new IPAddress(bytes);
    }
}
