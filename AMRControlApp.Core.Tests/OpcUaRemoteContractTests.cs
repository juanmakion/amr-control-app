using KionController.Core.Connections;
using KionController.Core.Connections.OpcUa;
using KionController.Core.Services;
using Opc.Ua;

namespace KionController.Core.Tests;

public class OpcUaRemoteContractTests
{
    private static ConnectionSettings Settings() => new("unused")
    {
        OpcUaAllowUnsecuredEndpoint = true,
        OpcUaEndpointUrl = "opc.tcp://localhost:4840"
    };

    [Fact]
    public async Task Missing_remote_interface_fails_even_if_remote_nodes_exist_in_simulation()
    {
        var session = new OpcUaConnectionTests.FakeSession();
        session.Root = session.Root.Where(reference => reference.BrowseName.Name != "AMRRemoteControl").ToArray();
        session.Children = [.. session.Children, .. session.RemoteChildren];
        await using var connection = new OpcUaControllerConnection(Settings(), (_, _) => Task.FromResult<IOpcUaSession>(session));
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => connection.ConnectAsync());
        Assert.Contains("AMRRemoteControl", error.Message);
        Assert.Null(session.SubscribedNodes);
        Assert.Equal(ControllerConnectionState.Faulted, connection.State);
        Assert.Equal(1, session.Disposed);
    }

    [Theory]
    [InlineData("ControlOwner")]
    [InlineData("ACAControlAccepted")]
    [InlineData("ACAControlActive")]
    [InlineData("ACACommunicationOk")]
    [InlineData("RemoteDriveEnabled")]
    [InlineData("SafetyOk")]
    [InlineData("OperatingMode")]
    [InlineData("RemoteFault")]
    [InlineData("ACAControlRequest")]
    public async Task Missing_remote_node_is_descriptive_and_never_falls_back_to_simulation(string missing)
    {
        var session = new OpcUaConnectionTests.FakeSession();
        session.Children = [.. session.Children, .. session.RemoteChildren];
        session.RemoteChildren = session.RemoteChildren.Where(reference => reference.BrowseName.Name != missing).ToArray();
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => OpcUaMapping.ResolveAsync(session, CancellationToken.None));
        Assert.Contains(missing, error.Message);
    }

    [Fact]
    public async Task Both_interfaces_are_resolved_with_distinct_namespace_and_dynamic_ids()
    {
        var session = new OpcUaConnectionTests.FakeSession();
        session.Children = [.. session.Children, .. session.RemoteChildren];
        var index = session.NamespaceUris.GetIndexOrAppend("urn:remote:download");
        for (var i = 0; i < session.RemoteChildren.Length; i++)
            session.RemoteChildren[i].NodeId = new ExpandedNodeId($"download-{i}", "urn:remote:download", 0);
        var nodes = await OpcUaMapping.ResolveAsync(session, CancellationToken.None);
        Assert.Equal(new NodeId("node-Connected", 2), nodes.Connected);
        Assert.Equal(new NodeId("node-ActualLinearVelocity", 2), nodes.ActualLinearVelocity);
        Assert.Equal(new NodeId("node-LifterActualHeight", 2), nodes.LifterActualHeight);
        Assert.Equal(Enumerable.Range(0, 8).Select(i => new NodeId($"download-{i}", index)),
            nodes.Fields.Skip(3).Select(field => field.Node));
        Assert.Equal(new[] { new NodeId("ServerInterfaces", 3), new NodeId("node-AMRSimulation", 2),
            new NodeId("node-AMRRemoteControl", 2) }, session.Browsed);
    }

    [Fact]
    public async Task Initial_remote_snapshot_and_remote_changes_preserve_simulation_values()
    {
        var session = new OpcUaConnectionTests.FakeSession();
        await using var connection = new OpcUaControllerConnection(Settings(), (_, _) => Task.FromResult<IOpcUaSession>(session));
        await connection.ConnectAsync();
        var initial = Assert.IsType<ControllerTelemetry>(await connection.ReceiveAsync());
        Assert.Equal(OpcUaRemoteTestData.State, initial.RemoteControl);
        session.Change(OpcUaField.ControlOwner, new DataValue(Variant.From((byte)2)));
        var owner = Assert.IsType<ControllerTelemetry>(await connection.ReceiveAsync());
        Assert.Equal(OpcUaRemoteTestData.State with { ControlOwner = 2 }, owner.RemoteControl);
        Assert.Equal((true, 3.5f, 4.5f), (owner.PlcConnected, owner.ActualLinearVelocity, owner.LifterActualHeightMm));
        session.Change(OpcUaField.RemoteFault, new DataValue(Variant.From(true)));
        var fault = Assert.IsType<ControllerTelemetry>(await connection.ReceiveAsync());
        Assert.Equal(owner.RemoteControl! with { RemoteFault = true }, fault.RemoteControl);
        session.Change(OpcUaField.Connected, new DataValue(Variant.From(false)));
        var simulation = Assert.IsType<ControllerTelemetry>(await connection.ReceiveAsync());
        Assert.Equal(fault.RemoteControl, simulation.RemoteControl);
        Assert.False(simulation.PlcConnected);
    }

    [Theory]
    [InlineData(3, "ControlOwner")]
    [InlineData(4, "ACAControlAccepted")]
    [InlineData(5, "ACAControlActive")]
    [InlineData(6, "ACACommunicationOk")]
    [InlineData(7, "RemoteDriveEnabled")]
    [InlineData(8, "SafetyOk")]
    [InlineData(9, "OperatingMode")]
    [InlineData(10, "RemoteFault")]
    public async Task Invalid_remote_type_prevents_connected_and_names_the_node(int index, string name)
    {
        var session = new OpcUaConnectionTests.FakeSession();
        session.InitialValues[index] = new DataValue(Variant.From("invalid"));
        await using var connection = new OpcUaControllerConnection(Settings(), (_, _) => Task.FromResult<IOpcUaSession>(session));
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => connection.ConnectAsync());
        Assert.Contains(name, error.Message);
        Assert.Equal(ControllerConnectionState.Faulted, connection.State);
        Assert.Equal(new[] { "subscription", "session" }, session.DisposalOrder);
    }

    [Fact]
    public void Invalid_remote_change_preserves_last_valid_snapshot()
    {
        var values = new DataValue[] { new(Variant.From(true)), new(Variant.From(1f)), new(Variant.From(2f)) }
            .Concat(OpcUaRemoteTestData.Values()).ToArray();
        var snapshot = OpcUaMapping.Convert(values);
        Assert.Throws<InvalidDataException>(() => OpcUaMapping.Apply(snapshot, OpcUaField.ControlOwner, new DataValue(Variant.From(256))));
        Assert.Throws<InvalidDataException>(() => OpcUaMapping.Apply(snapshot, OpcUaField.SafetyOk,
            new DataValue(Variant.From(true)).WithStatus(StatusCodes.Bad)));
        Assert.Equal(OpcUaRemoteTestData.State, snapshot.RemoteControl);
    }
}

internal static class OpcUaRemoteTestData
{
    internal static readonly string[] Names = ["ControlOwner", "ACAControlAccepted", "ACAControlActive",
        "ACACommunicationOk", "RemoteDriveEnabled", "SafetyOk", "OperatingMode", "RemoteFault"];
    internal static readonly ControllerRemoteControlState State = new(1, true, false, true, false, true, 3, false);

    internal static OpcUaRemoteNodeSet Nodes(Func<string, NodeId> id) => new(id(Names[0]), id(Names[1]), id(Names[2]),
        id(Names[3]), id(Names[4]), id(Names[5]), id(Names[6]), id(Names[7]), id("ACAHeartbeat"), id("ACAControlRequest"));

    internal static DataValue[] Values(ControllerRemoteControlState? state = null)
    {
        state ??= State;
        return
        [
            new(Variant.From(state.ControlOwner)), new(Variant.From(state.ACAControlAccepted)),
            new(Variant.From(state.ACAControlActive)), new(Variant.From(state.ACACommunicationOk)),
            new(Variant.From(state.RemoteDriveEnabled)), new(Variant.From(state.SafetyOk)),
            new(Variant.From(state.OperatingMode)), new(Variant.From(state.RemoteFault))
        ];
    }
}
