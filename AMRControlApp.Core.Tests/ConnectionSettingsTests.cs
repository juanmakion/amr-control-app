using System.Text.Json;
using KionController.Core.Connections;
using KionController.Core.Connections.Tcp;
using KionController.Core.Services;

namespace KionController.Core.Tests;

public class ConnectionSettingsTests
{
    [Fact]
    public async Task Factory_creates_tcp_and_reports_opc_ua_is_not_available()
    {
        var factory = new ControllerConnectionFactory();
        await using var tcp = factory.Create(new ConnectionSettings("host"));
        Assert.IsType<TcpControllerConnection>(tcp);
        var exception = Assert.Throws<NotSupportedException>(() => factory.Create(new ConnectionSettings("host") { Type = ControllerConnectionType.OpcUa }));
        Assert.Equal("OPC UA connection is not implemented yet.", exception.Message);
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
