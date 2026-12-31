using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Beetle.Core;

/// <summary>
/// The JSON a Philips WiZ light exchanges over UDP port <see cref="Port"/> on the local network. WiZ
/// publishes no specification; this comes from community projects (pywizlight above all) and from
/// measurements on an ESP25_MHORGB_01 strip with firmware 1.33.0.
/// </summary>
public static class WizProtocol
{
    public const int Port = 38899;
    /// <summary>"Invalid params". Also what a light answers when its app setting refuses unsigned commands.</summary>
    public const int InvalidParams = -32602;
    /// <summary>The dimmest a light goes; it treats anything lower as this.</summary>
    public const int MinDimming = 10;

    /// <summary>The built-in scenes an RGB light accepts, leaving out the timed ones (wake-up, bedtime, alarm).</summary>
    public static readonly IReadOnlyList<StripScene> Scenes =
    [
        new(5, "Fireplace"), new(4, "Party"), new(26, "Club"), new(1, "Ocean"), new(3, "Sunset"), new(7, "Forest"),
        new(2, "Romance"), new(8, "Pastel colors"), new(23, "Deep dive"), new(24, "Jungle"), new(25, "Mojito"),
        new(20, "Spring"), new(21, "Summer"), new(22, "Fall"), new(36, "Snowy sky"), new(27, "Christmas"),
        new(28, "Halloween"), new(33, "Diwali"), new(31, "Pulse"), new(32, "Steampunk"), new(29, "Candlelight"),
        new(6, "Cozy", true), new(30, "Golden white", true), new(11, "Warm white", true), new(34, "White", true),
        new(12, "Daylight", true), new(13, "Cool white", true), new(14, "Night light", true), new(15, "Focus", true),
        new(16, "Relax", true), new(17, "True colors", true), new(18, "TV time", true), new(19, "Plant growth", true),
    ];

    public static byte[] Request(string method, int id, JsonObject? parameters = null) =>
        JsonSerializer.SerializeToUtf8Bytes(new JsonObject { ["method"] = method, ["id"] = id, ["params"] = parameters ?? [] }, WizJson.Default.JsonObject);

    public static JsonObject Power(bool on) => new() { ["state"] = on };

    /// <summary>One colour for the whole light. Black is sent as the faintest grey instead: the light
    /// refuses 0,0,0, or jumps to one of its scenes when a brightness comes with it.</summary>
    public static JsonObject Color(RgbColor color)
    {
        if (color == RgbColor.Black) color = new RgbColor(1, 1, 1);
        return new JsonObject { ["state"] = true, ["r"] = (int)color.R, ["g"] = (int)color.G, ["b"] = (int)color.B };
    }

    public static JsonObject Brightness(int percent) => new() { ["dimming"] = Math.Clamp(percent, MinDimming, 100) };

    public static JsonObject Scene(int id) => new() { ["state"] = true, ["sceneId"] = id };

    /// <summary>Reads a reply, or returns null for anything that isn't one.</summary>
    public static WizReply? Parse(ReadOnlySpan<byte> datagram)
    {
        try
        {
            if (JsonNode.Parse(datagram) is not JsonObject root || Text(root, "method") is not { } method) return null;
            var error = root["error"] as JsonObject;
            return new WizReply(method, Number(root, "id"), root["result"] as JsonObject,
                error is null ? null : Number(error, "code") ?? 0, error is null ? null : Text(error, "message"));
        }
        catch (Exception e) when (e is JsonException or ArgumentException) { return null; } // ArgumentException: a repeated key
    }

    /// <summary>Reads a <c>getPilot</c> result.</summary>
    public static StripState? State(JsonObject? pilot)
    {
        if (pilot?["state"] is not JsonValue value || !value.TryGetValue<bool>(out var on)) return null;
        var scene = Number(pilot, "sceneId");
        return new StripState(on, Number(pilot, "dimming"), Scenes.FirstOrDefault(s => s.Id == scene));
    }

    /// <summary>Reads a <c>getSystemConfig</c> result. Null for WiZ devices that can't show colours, such as plugs and white bulbs.</summary>
    public static WizDeviceInfo? Device(JsonObject? config, IPEndPoint endpoint)
    {
        if (config is null || Text(config, "mac") is not { Length: > 0 } mac || Text(config, "moduleName") is not { } module) return null;
        return module.Contains("RGB", StringComparison.OrdinalIgnoreCase)
            ? new WizDeviceInfo(mac.ToLowerInvariant(), endpoint, module, Text(config, "fwVersion"))
            : null;
    }

    private static string? Text(JsonObject from, string name) =>
        from[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static int? Number(JsonObject from, string name) =>
        from[name] is JsonValue value && value.TryGetValue<int>(out var number) ? number : null;
}

/// <summary>A light's answer. <see cref="ErrorCode"/> is null when it accepted the request.</summary>
public sealed record WizReply(string Method, int? Id, JsonObject? Result, int? ErrorCode, string? ErrorMessage);

/// <summary>A WiZ light on the local network. <see cref="Mac"/> identifies it; its address can change.</summary>
public sealed record WizDeviceInfo(string Mac, IPEndPoint Endpoint, string Module, string? Firmware)
{
    public string Name => $"WiZ light {(Mac.Length > 4 ? Mac[^4..] : Mac).ToUpperInvariant()}";
}

[System.Text.Json.Serialization.JsonSerializable(typeof(JsonObject))]
internal sealed partial class WizJson : System.Text.Json.Serialization.JsonSerializerContext;
