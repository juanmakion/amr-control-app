using System.Text.Json;
using KionController.Core.Connections;
using KionController.Core.Connections.Tcp;
using KionController.Core.Connections.OpcUa;
using KionController.Core.Services;

namespace KionController.Core.Tests;

public class ConnectionSettingsTests
{
    [Fact]
    public async Task Factory_creates_tcp_and_opc_ua_connections()
    {
        var factory = new ControllerConnectionFactory();
        await using var tcp = factory.Create(new ConnectionSettings("host"));
        Assert.IsType<TcpControllerConnection>(tcp);
        await using var opcUa = factory.Create(new ConnectionSettings("host") { Type = ControllerConnectionType.OpcUa });
        Assert.IsType<OpcUaControllerConnection>(opcUa);
        Assert.False(opcUa.SupportsDriveCommands);
    }

    [Fact]
    public void Tcp_telemetry_has_no_opc_ua_values()
    {
        var telemetry = new ControllerTelemetry(72.5, ControllerErrors.LowBattery);
        Assert.Equal(72.5, telemetry.BatteryPercent);
        Assert.Equal(ControllerErrors.LowBattery, telemetry.Errors);
        Assert.Null(telemetry.LifterActualHeightMm);
        Assert.Null(telemetry.ActualLinearVelocity);
        Assert.Null(telemetry.PlcConnected);
    }

    [Fact]
    public void Opc_ua_password_is_not_serialized_saved_or_printed()
    {
        const string secret = "temporary-test-secret";
        var settings = new ConnectionSettings(string.Empty)
        {
            Type = ControllerConnectionType.OpcUa,
            OpcUaPassword = secret,
            OpcUaUsername = "operator"
        };
        var json = JsonSerializer.Serialize(settings);
        Assert.DoesNotContain(secret, json);
        Assert.DoesNotContain("OpcUaPassword", json);
        Assert.DoesNotContain(secret, settings.ToString());
        var roundTrip = JsonSerializer.Deserialize<ConnectionSettings>(json);
        Assert.NotNull(roundTrip);
        Assert.Null(roundTrip.OpcUaPassword);
        Assert.Equal("operator", roundTrip.OpcUaUsername);
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "[]");
            var store = new KnownAgvStore(path);
            store.Add(settings);
            Assert.DoesNotContain(secret, File.ReadAllText(path));
            Assert.Null(Assert.Single(store.Load()).OpcUaPassword);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Legacy_json_defaults_to_tcp_and_pin_is_not_serialized()
    {
        const string oldJson = "{\"Host\":\"192.168.1.2\",\"Port\":5840,\"UseTls\":false,\"PinnedThumbprint\":null}";
        var settings = JsonSerializer.Deserialize<ConnectionSettings>(oldJson);
        Assert.NotNull(settings);
        Assert.Equal(ControllerConnectionType.Tcp, settings.Type);
        Assert.False(settings.UseTls);
        var json = JsonSerializer.Serialize(settings with { Pin = "4711" });
        Assert.DoesNotContain("Pin\"", json);
        Assert.DoesNotContain("4711", json);
    }

    [Fact]
    public void Subscription_defaults_and_saved_configuration_are_preserved()
    {
        var defaults = new ConnectionSettings("host");
        Assert.Equal(TimeSpan.FromMilliseconds(100), defaults.OpcUaPublishingInterval);
        Assert.Equal(TimeSpan.FromMilliseconds(50), defaults.OpcUaSamplingInterval);
        Assert.Equal(1u, defaults.OpcUaQueueSize);
        Assert.True(defaults.OpcUaDiscardOldest);
        Assert.Equal(TimeSpan.FromSeconds(1), defaults.OpcUaReconnectDelay);
        Assert.Equal(TimeSpan.FromSeconds(8), defaults.OpcUaMaxReconnectDelay);
        var legacy = JsonSerializer.Deserialize<ConnectionSettings>("{\"Host\":\"host\",\"Type\":1,\"OpcUaPublishingInterval\":\"00:00:00.5000000\"}");
        Assert.NotNull(legacy);
        Assert.Equal(TimeSpan.FromMilliseconds(500), legacy.OpcUaPublishingInterval);
        Assert.Equal(TimeSpan.FromMilliseconds(50), legacy.OpcUaSamplingInterval);
        Assert.Equal(TimeSpan.FromSeconds(8), legacy.OpcUaMaxReconnectDelay);
        var saved = defaults with
        {
            OpcUaPublishingInterval = TimeSpan.FromMilliseconds(200),
            OpcUaSamplingInterval = TimeSpan.FromMilliseconds(75),
            OpcUaQueueSize = 3,
            OpcUaDiscardOldest = false,
            OpcUaReconnectDelay = TimeSpan.FromMilliseconds(250),
            OpcUaMaxReconnectDelay = TimeSpan.FromSeconds(4)
        };
        Assert.Equal(saved, JsonSerializer.Deserialize<ConnectionSettings>(JsonSerializer.Serialize(saved)));
    }

    [Fact]
    public void Known_connections_are_deduplicated_by_transport_and_opc_endpoint()
    {
        var path = Path.GetTempFileName();
        try
        {
            var store = new KnownAgvStore(path);
            var tcp = new ConnectionSettings("host", 5840, false) { Pin = "4711" };
            var opc = tcp with { Type = ControllerConnectionType.OpcUa, OpcUaEndpointUrl = "opc.tcp://host:4840/a" };
            store.Add(tcp);
            store.Add(opc);
            store.Add(opc with { OpcUaEndpointUrl = "opc.tcp://host:4840/b" });
            store.Add(opc with { OpcUaUsername = "operator" });
            var saved = store.Load();
            Assert.Equal(3, saved.Count);
            Assert.Single(saved, item => item.Type == ControllerConnectionType.Tcp);
            Assert.Equal(2, saved.Count(item => item.Type == ControllerConnectionType.OpcUa));
            Assert.Equal("operator", saved[0].OpcUaUsername);
            Assert.All(saved, item => Assert.Null(item.Pin));
        }
        finally { File.Delete(path); }
    }
}
