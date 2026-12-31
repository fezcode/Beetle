using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Beetle.Core;
using Xunit;

namespace Beetle.Tests;

/// <summary>A WiZ light on a loopback socket. It answers like the real one unless told to misbehave.</summary>
file sealed class FakeLight : IDisposable
{
    private readonly UdpClient _socket = new(new IPEndPoint(IPAddress.Loopback, 0));
    private readonly List<JsonObject> _commands = [];

    public volatile bool Silent;
    public volatile bool RefuseCommands;
    /// <summary>How many colour commands to lose before answering again.</summary>
    public int LoseColors;
    public string Pilot = """{"mac":"aabbccddeeff","state":true,"sceneId":5,"dimming":80}""";

    public FakeLight() => _ = Task.Run(RunAsync);

    public WizDeviceInfo Device => new("aabbccddeeff", (IPEndPoint)_socket.Client.LocalEndPoint!, "ESP25_MHORGB_01", "1.33.0");

    /// <summary>Parameters of every setPilot that arrived, lost ones included.</summary>
    public List<JsonObject> Commands { get { lock (_commands) return [.. _commands]; } }
    public List<JsonObject> Colors => Commands.Where(c => c.ContainsKey("r")).ToList();
    public void Clear() { lock (_commands) _commands.Clear(); }

    private async Task RunAsync()
    {
        try
        {
            while (true)
            {
                var got = await _socket.ReceiveAsync();
                var request = JsonNode.Parse(got.Buffer)!.AsObject();
                var method = (string)request["method"]!;
                var parameters = request["params"]!.AsObject();
                if (method == "setPilot") lock (_commands) _commands.Add(parameters);
                if (Silent) continue;
                if (parameters.ContainsKey("r") && Interlocked.Decrement(ref LoseColors) >= 0) continue;
                await Reply(got.RemoteEndPoint, "not json at all"); // noise the driver must ignore
                var body = method == "getPilot" ? $"\"result\":{Pilot}"
                    : RefuseCommands ? "\"error\":{\"code\":-32602,\"message\":\"Invalid params\"}"
                    : "\"result\":{\"success\":true}";
                await Reply(got.RemoteEndPoint, $"{{\"method\":\"{method}\",\"id\":{request["id"]},\"env\":\"pro\",{body}}}");
            }
        }
        catch (Exception e) when (e is ObjectDisposedException or SocketException) { }
    }

    private async Task Reply(IPEndPoint to, string text) => await _socket.SendAsync(Encoding.UTF8.GetBytes(text), to);

    public void Dispose() => _socket.Dispose();
}

public class WizProtocolTests
{
    private static JsonObject Parameters(JsonObject parameters) =>
        JsonNode.Parse(WizProtocol.Request("setPilot", 9, parameters))!["params"]!.AsObject();

    [Fact]
    public void Requests_carry_the_method_id_and_parameters()
    {
        Assert.Equal("""{"method":"setPilot","id":9,"params":{"state":true,"r":1,"g":2,"b":3}}""",
            Encoding.UTF8.GetString(WizProtocol.Request("setPilot", 9, WizProtocol.Color(new RgbColor(1, 2, 3)))));
        Assert.Equal("""{"method":"getPilot","id":1,"params":{}}""", Encoding.UTF8.GetString(WizProtocol.Request("getPilot", 1)));
    }

    [Fact]
    public void Black_is_never_sent_because_the_light_refuses_it_or_jumps_to_a_scene()
    {
        var sent = Parameters(WizProtocol.Color(RgbColor.Black));
        Assert.Equal((1, 1, 1), ((int)sent["r"]!, (int)sent["g"]!, (int)sent["b"]!));
    }

    [Theory]
    [InlineData(-5, 10)]
    [InlineData(0, 10)]
    [InlineData(55, 55)]
    [InlineData(400, 100)]
    public void Brightness_stays_within_what_the_light_can_do(int asked, int sent) =>
        Assert.Equal(sent, (int)Parameters(WizProtocol.Brightness(asked))["dimming"]!);

    [Theory]
    [InlineData("")]
    [InlineData("nonsense")]
    [InlineData("[1,2]")]
    [InlineData("{}")]
    [InlineData("""{"method":5}""")]
    public void Anything_that_is_not_a_reply_is_ignored(string text) => Assert.Null(WizProtocol.Parse(Encoding.UTF8.GetBytes(text)));

    [Fact]
    public void Unexpected_types_inside_a_reply_do_not_throw()
    {
        var reply = WizProtocol.Parse("""{"method":"getPilot","id":"x","result":{"state":"yes","dimming":{}},"error":7}"""u8);
        Assert.NotNull(reply);
        Assert.Null(reply.Id);
        Assert.Null(WizProtocol.State(reply.Result));
    }

    [Fact]
    public void Only_lights_that_show_colours_are_offered()
    {
        var at = new IPEndPoint(IPAddress.Loopback, 1);
        static JsonObject Config(string module) => new() { ["mac"] = "A0B1C2D3E4F5", ["moduleName"] = module, ["fwVersion"] = "1.33.0" };
        var strip = WizProtocol.Device(Config("ESP25_MHORGB_01"), at);
        Assert.Equal("WiZ light E4F5", strip?.Name);
        Assert.Equal("a0b1c2d3e4f5", strip?.Mac);
        Assert.Null(WizProtocol.Device(Config("ESP25_SOCKET_01"), at));
        Assert.Null(WizProtocol.Device(Config("ESP01_SHTW1C_31"), at));
        Assert.Null(WizProtocol.Device([], at));
    }

    [Theory]
    [InlineData("192.168.1.10", 24, "192.168.1.255")]
    [InlineData("172.18.3.4", 20, "172.18.15.255")]
    [InlineData("10.1.2.3", 8, "10.255.255.255")]
    public void Broadcast_address_follows_the_network_size(string address, int prefix, string expected) =>
        Assert.Equal(IPAddress.Parse(expected), WizDiscovery.BroadcastFor(IPAddress.Parse(address), prefix));

    [Fact]
    public void A_wiz_strip_is_remembered_by_its_mac()
    {
        Assert.Equal("a0b1c2d3e4f5", StripDevice.WizMac(StripDevice.KeyFor("a0b1c2d3e4f5")));
        Assert.Null(StripDevice.WizMac("BluetoothLE#BluetoothLE00:11"));
        Assert.Null(StripDevice.WizMac(null));
    }
}

public class WizStripTests
{
    private static WizStrip Strip() => new() { ReplyTimeoutMs = 80, PollIntervalMs = 60 };

    private static async Task Until(Func<bool> condition, string what)
    {
        for (var i = 0; i < 300 && !condition(); i++) await Task.Delay(10);
        Assert.True(condition(), $"timed out waiting for: {what}");
    }

    [Fact]
    public async Task Connecting_reports_what_the_light_is_doing_without_changing_it()
    {
        using var light = new FakeLight();
        using var strip = Strip();
        StripState? state = null;
        strip.StateReported += s => state ??= s;

        await strip.ConnectAsync(light.Device);

        Assert.True(strip.IsConnected);
        Assert.Equal(new StripState(true, 80, WizProtocol.Scenes.Single(s => s.Name == "Fireplace")), state);
        var probe = Assert.Single(light.Commands);
        Assert.Equal("""{"state":true}""", probe.ToJsonString());
    }

    [Fact]
    public async Task A_light_that_refuses_commands_fails_to_connect_and_names_the_setting()
    {
        using var light = new FakeLight { RefuseCommands = true };
        using var strip = Strip();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => strip.ConnectAsync(light.Device));
        Assert.Contains("Allow all controls", error.Message);
        Assert.False(strip.IsConnected);
    }

    [Fact]
    public async Task A_light_that_is_off_the_network_fails_to_connect()
    {
        using var light = new FakeLight { Silent = true };
        using var strip = Strip();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => strip.ConnectAsync(light.Device));
        Assert.Contains("didn't answer", error.Message);
    }

    [Fact]
    public async Task A_lost_colour_is_sent_again_until_confirmed()
    {
        using var light = new FakeLight();
        using var strip = Strip();
        await strip.ConnectAsync(light.Device);
        light.LoseColors = 2;

        await strip.SetColorAsync(new RgbColor(9, 8, 7));

        await Until(() => light.Colors.Count == 3, "two resends");
        await Task.Delay(200);
        Assert.Equal(3, light.Colors.Count); // confirmed, so no more
    }

    [Fact]
    public async Task A_lost_colour_is_not_sent_again_after_the_strip_was_turned_off()
    {
        using var light = new FakeLight();
        using var strip = Strip();
        await strip.ConnectAsync(light.Device);
        light.LoseColors = 100;

        await strip.SetColorAsync(new RgbColor(9, 8, 7));
        await strip.PowerAsync(false);
        await Task.Delay(300);

        Assert.Equal("""{"state":false}""", light.Commands[^1].ToJsonString()); // sent again, a colour would turn it back on
        Assert.Single(light.Colors);
    }

    [Fact]
    public async Task Colours_are_not_held_up_by_a_slow_light()
    {
        using var light = new FakeLight();
        using var strip = Strip();
        await strip.ConnectAsync(light.Device);
        light.LoseColors = int.MaxValue;

        var clock = System.Diagnostics.Stopwatch.StartNew();
        for (var i = 1; i <= 20; i++) await strip.SetColorAsync(new RgbColor((byte)i, 0, 0));

        Assert.True(clock.ElapsedMilliseconds < 80, $"20 colours took {clock.ElapsedMilliseconds} ms, so sending waited for a reply");
    }

    [Fact]
    public async Task Refusals_while_running_are_reported_once_not_for_every_colour()
    {
        using var light = new FakeLight();
        using var strip = Strip();
        await strip.ConnectAsync(light.Device);
        var messages = 0;
        strip.Refused += _ => Interlocked.Increment(ref messages);
        light.RefuseCommands = true;

        for (var i = 1; i <= 10; i++) { await strip.SetColorAsync(new RgbColor((byte)i, 0, 0)); await Task.Delay(10); }

        await Until(() => Volatile.Read(ref messages) > 0, "a refusal");
        await Task.Delay(100);
        Assert.Equal(1, messages);
    }

    [Fact]
    public async Task A_light_that_goes_silent_is_shown_as_disconnected()
    {
        using var light = new FakeLight();
        using var strip = Strip();
        var changes = new List<bool>();
        strip.ConnectionChanged += c => { lock (changes) changes.Add(c); };
        await strip.ConnectAsync(light.Device);

        light.Silent = true;

        await Until(() => !strip.IsConnected, "the disconnect");
        await Until(() => { lock (changes) return changes.Count == 2; }, "the event");
        Assert.Equal([true, false], changes);
        await Assert.ThrowsAsync<InvalidOperationException>(() => strip.PowerAsync(true));
    }

    [Fact]
    public async Task Changes_made_in_the_phone_app_are_picked_up()
    {
        using var light = new FakeLight();
        using var strip = Strip();
        StripState? state = null;
        strip.StateReported += s => Volatile.Write(ref state, s);
        await strip.ConnectAsync(light.Device);

        light.Pilot = """{"state":false,"sceneId":0,"dimming":30}""";

        await Until(() => Volatile.Read(ref state) == new StripState(false, 30, null), "the new state");
    }

    [Fact]
    public async Task The_controller_needs_no_separate_power_command_and_tracks_the_scene()
    {
        using var light = new FakeLight();
        using var strip = Strip();
        await strip.ConnectAsync(light.Device);
        light.Clear();
        var controller = new StripController(strip);
        var party = strip.Scenes.Single(s => s.Name == "Party");

        await controller.PlaySceneAsync(party);
        Assert.Equal(party, controller.Scene);
        await controller.SetColorAsync(new RgbColor(1, 2, 3));

        Assert.Null(controller.Scene);
        Assert.True(controller.IsOn);
        await Until(() => light.Commands.Count == 2, "both commands");
        Assert.Equal("""{"state":true,"sceneId":4}""", light.Commands[0].ToJsonString());
        Assert.Equal("""{"state":true,"r":1,"g":2,"b":3}""", light.Commands[1].ToJsonString());
    }
}
