using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;

namespace Beetle.Core;

/// <summary>
/// A Philips WiZ light over the local network. UDP has no connection, so "connected" means the light
/// is answering: a poll every few seconds notices when it stops, and also picks up changes made in
/// the WiZ app. One instance talks to at most one light.
///
/// Colours are streamed without waiting for each acknowledgement, which would halve the update rate.
/// Only the newest one matters, so it alone is sent again if the light doesn't confirm it.
/// </summary>
public sealed class WizStrip : ILedStrip, IDisposable
{
    public const string RefusedMessage =
        "The strip refused Beetle's command. In the WiZ app, open Settings > Security > Allow Local and choose \"Allow all controls\". If that doesn't help, unplug the strip for 10 seconds and plug it back in.";

    private const int Attempts = 3;

    // Everything that belongs to one connection, so nothing from an old one can touch the next.
    private sealed class Session(UdpClient socket)
    {
        public readonly UdpClient Socket = socket;
        public readonly CancellationTokenSource Stop = new();
        public readonly ConcurrentDictionary<int, TaskCompletionSource<WizReply>> Waiting = new();
        public int NewestLook;      // id of the last command that decides what the light shows
        public int RefusalReported;
    }

    private Session? _session;
    private int _nextId;

    public int ReplyTimeoutMs { get; init; } = 400;
    public int PollIntervalMs { get; init; } = 4000;
    /// <summary>Polls in a row that go unanswered before the light counts as gone.</summary>
    public int MissedPolls { get; init; } = 2;

    public bool IsConnected => Volatile.Read(ref _session) is not null;
    public bool ColorTurnsOn => true;
    public IReadOnlyList<StripScene> Scenes => WizProtocol.Scenes;
    public WizDeviceInfo? Device { get; private set; }

    /// <summary>Raised when the connection comes or goes, on whichever thread noticed.</summary>
    public event Action<bool>? ConnectionChanged;
    /// <summary>What the light says about itself, on connecting and after each poll.</summary>
    public event Action<StripState>? StateReported;
    /// <summary>A streamed colour was refused; the message is meant for the user. Raised once per run of refusals.</summary>
    public event Action<string>? Refused;

    /// <summary>Opens a light and checks that it obeys. Throws with a readable reason if it doesn't answer or refuses.</summary>
    public async Task ConnectAsync(WizDeviceInfo device, CancellationToken cancellationToken = default)
    {
        Disconnect();
        var socket = new UdpClient(device.Endpoint.AddressFamily);
        socket.Connect(device.Endpoint); // only datagrams from this light are delivered from here on
        var session = new Session(socket);
        _ = ReceiveAsync(session);
        try
        {
            var pilot = await AskAsync(session, "getPilot", null, looks: false, cancellationToken);
            var state = WizProtocol.State(pilot.Result) ?? throw new InvalidOperationException("The strip answered, but not in a way Beetle understands.");
            // A light set to "Only verified controls" still answers questions, so find out now whether it
            // takes commands, by asking for the power state it is already in.
            await AskAsync(session, "setPilot", WizProtocol.Power(state.On), looks: false, cancellationToken);
            Device = device;
            Volatile.Write(ref _session, session);
            ConnectionChanged?.Invoke(true);
            StateReported?.Invoke(state);
            _ = PollAsync(session);
        }
        catch
        {
            Close(session);
            throw;
        }
    }

    public void Disconnect()
    {
        if (Volatile.Read(ref _session) is { } session) End(session);
    }

    public Task PowerAsync(bool on, CancellationToken cancellationToken = default) =>
        AskAsync(Current(), "setPilot", WizProtocol.Power(on), looks: true, cancellationToken);

    public Task PlaySceneAsync(StripScene scene, CancellationToken cancellationToken = default) =>
        AskAsync(Current(), "setPilot", WizProtocol.Scene(scene.Id), looks: true, cancellationToken);

    public Task SetBrightnessAsync(int percent, CancellationToken cancellationToken = default) =>
        AskAsync(Current(), "setPilot", WizProtocol.Brightness(percent), looks: false, cancellationToken);

    public Task SetColorAsync(RgbColor color, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var session = Current();
        var id = Interlocked.Increment(ref _nextId);
        Volatile.Write(ref session.NewestLook, id);
        _ = ConfirmAsync(session, id, WizProtocol.Request("setPilot", id, WizProtocol.Color(color)));
        return Task.CompletedTask;
    }

    // Sends a colour, and again while the light stays silent, unless something newer has replaced it.
    private async Task ConfirmAsync(Session session, int id, byte[] request)
    {
        try
        {
            var reply = await ExchangeAsync(session, id, request, () => Volatile.Read(ref session.NewestLook) == id, CancellationToken.None);
            if (reply is null) return; // replaced, or lost; if the light is really gone, the poll finds out
            if (reply.ErrorCode is null) Volatile.Write(ref session.RefusalReported, 0);
            else if (Interlocked.Exchange(ref session.RefusalReported, 1) == 0) Refused?.Invoke(Explain(reply));
        }
        catch (OperationCanceledException) { /* disconnected */ }
    }

    /// <summary>Sends a request until it is answered. <paramref name="looks"/> marks commands that replace
    /// what the light shows, so an unconfirmed older colour is not sent again after them.</summary>
    private async Task<WizReply> AskAsync(Session session, string method, JsonObject? parameters, bool looks, CancellationToken cancellationToken)
    {
        var id = Interlocked.Increment(ref _nextId);
        if (looks) Volatile.Write(ref session.NewestLook, id);
        WizReply? reply;
        try { reply = await ExchangeAsync(session, id, WizProtocol.Request(method, id, parameters), () => true, cancellationToken); }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { throw new InvalidOperationException("Not connected to a strip."); }
        if (reply is null) throw new InvalidOperationException("The strip didn't answer. Make sure it is plugged in and on the same network as this PC.");
        if (reply.ErrorCode is not null) throw new InvalidOperationException(Explain(reply));
        return reply;
    }

    private async Task<WizReply?> ExchangeAsync(Session session, int id, byte[] request, Func<bool> wanted, CancellationToken cancellationToken)
    {
        using var either = CancellationTokenSource.CreateLinkedTokenSource(session.Stop.Token, cancellationToken);
        var answer = new TaskCompletionSource<WizReply>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.Waiting[id] = answer;
        try
        {
            for (var attempt = 0; attempt < Attempts && wanted(); attempt++)
            {
                try { session.Socket.Send(request); } // a UDP send only queues the datagram, so it doesn't block
                catch (SocketException) { /* the network is briefly away; the next attempt or the poll deals with it */ }
                catch (ObjectDisposedException) { throw new OperationCanceledException(); }
                try { return await answer.Task.WaitAsync(TimeSpan.FromMilliseconds(ReplyTimeoutMs), either.Token); }
                catch (TimeoutException) { }
            }
            return null;
        }
        finally { session.Waiting.TryRemove(id, out _); }
    }

    private static async Task ReceiveAsync(Session session)
    {
        while (!session.Stop.IsCancellationRequested)
        {
            try
            {
                var datagram = await session.Socket.ReceiveAsync(session.Stop.Token);
                if (WizProtocol.Parse(datagram.Buffer) is { Id: { } id } reply && session.Waiting.TryGetValue(id, out var waiting))
                    waiting.TrySetResult(reply);
            }
            catch (SocketException)
            {
                // Windows reports "port unreachable" here when the light is off; keep listening, without spinning.
                try { await Task.Delay(50, session.Stop.Token); } catch (OperationCanceledException) { return; }
            }
            catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException) { return; }
        }
    }

    private async Task PollAsync(Session session)
    {
        var missed = 0;
        try
        {
            while (true)
            {
                await Task.Delay(PollIntervalMs, session.Stop.Token);
                var look = Volatile.Read(ref session.NewestLook);
                var id = Interlocked.Increment(ref _nextId);
                var reply = await ExchangeAsync(session, id, WizProtocol.Request("getPilot", id), () => true, CancellationToken.None);
                if (reply is null)
                {
                    if (++missed < MissedPolls) continue;
                    End(session);
                    return;
                }
                missed = 0;
                // A command sent meanwhile makes this answer out of date.
                if (look == Volatile.Read(ref session.NewestLook) && WizProtocol.State(reply.Result) is { } state) StateReported?.Invoke(state);
            }
        }
        catch (OperationCanceledException) { /* disconnected */ }
    }

    private static string Explain(WizReply reply) =>
        reply.ErrorCode == WizProtocol.InvalidParams ? RefusedMessage : $"The strip rejected a command ({reply.ErrorMessage ?? "no reason given"}, {reply.ErrorCode}).";

    private Session Current() => Volatile.Read(ref _session) ?? throw new InvalidOperationException("Not connected to a strip.");

    private void End(Session session)
    {
        if (Interlocked.CompareExchange(ref _session, null, session) != session) return;
        Close(session);
        ConnectionChanged?.Invoke(false);
    }

    private static void Close(Session session)
    {
        session.Stop.Cancel();
        session.Socket.Dispose();
    }

    public void Dispose() => Disconnect();
}
