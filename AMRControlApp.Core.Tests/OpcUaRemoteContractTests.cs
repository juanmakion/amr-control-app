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
    public async Task Missing_remote_interface_fails_even_if_remote_nodes_exist_in_telemetry()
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
    [InlineData("Ok")]
    [InlineData("RemoteDriveEnabled")]
    [InlineData("SafetyOk")]
    [InlineData("OperatingMode")]
    [InlineData("RemoteFault")]
    [InlineData("RemoteLinearSpeed")]
    [InlineData("RemoteAngularSpeed")]
    [InlineData("MaxLinearSpeed")]
    [InlineData("MaxAngularSpeed")]
    [InlineData("MaxLinearAcceleration")]
    [InlineData("MaxLinearDeceleration")]
    [InlineData("MaxAngularAcceleration")]
    [InlineData("MaxAngularDeceleration")]
    [InlineData("JoystickCommunication/Ok")]
    [InlineData("ACAControlRequest")]
    public async Task Missing_remote_node_is_descriptive_and_never_falls_back_to_telemetry(string missing)
    {
        var session = new OpcUaConnectionTests.FakeSession();
        session.Children = [.. session.Children, .. session.RemoteChildren];
        session.RemoteChildren = session.RemoteChildren.Where(reference => OpcUaRemoteTestData.Key(reference) != missing).ToArray();
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => OpcUaMapping.ResolveAsync(session, CancellationToken.None));
        Assert.Contains(OpcUaRemoteTestData.DisplayName(missing), error.Message);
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
        Assert.Equal(new NodeId("node-SimOk", 2), nodes.SimulationCommunicationOk);
        Assert.Equal(new NodeId("node-ActualLinearVelocity", 2), nodes.ActualLinearVelocity);
        Assert.Equal(new NodeId("node-LifterActualHeight", 2), nodes.LifterActualHeight);
        Assert.Equal(Enumerable.Range(0, 17).Select(i => new NodeId($"download-{i}", index)),
            nodes.Fields.Skip(3).Take(17).Select(field => field.Node));
        Assert.Equal(new[] { new NodeId("ServerInterfaces", 3), new NodeId("node-AMRSimulation", 2),
            new NodeId("node-SimCommunication", 2), new NodeId("node-AMRSystemSimulated", 2), new NodeId("node-Kinematics", 2), new NodeId("node-Carrier0", 2), new NodeId("node-AMRRemoteControl", 2), new NodeId("node-AMRSystemRemote", 2), new NodeId("node-RemoteStatus", 2), new NodeId("node-RemoteConfig", 2),             new NodeId("node-RemoteLimits", 2), new NodeId("node-Communication", 2), new NodeId("node-JoystickCommunication", 2),
            new NodeId("node-RemoteKinematics", 2), new NodeId("node-RemoteIdentification", 2), new NodeId("node-RemoteBattery", 2) }, session.Browsed);
    }

    [Fact]
    public async Task Initial_remote_snapshot_and_remote_changes_preserve_telemetry_values()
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
        session.Change(OpcUaField.SimulationCommunicationOk, new DataValue(Variant.From(false)));
        var telemetry = Assert.IsType<ControllerTelemetry>(await connection.ReceiveAsync());
        Assert.Equal(fault.RemoteControl, telemetry.RemoteControl);
        Assert.False(telemetry.PlcConnected);
    }

    [Fact]
    public async Task Metadata_changes_are_applied_without_control_and_invalid_values_are_cleared()
    {
        var session = new OpcUaConnectionTests.FakeSession();
        session.InitialOptionalValues[OpcUaField.BrandCode] = new DataValue(Variant.From((short)1));
        session.InitialOptionalValues[OpcUaField.Model] = new DataValue(Variant.From("old"));
        session.InitialOptionalValues[OpcUaField.SerialNumber] = new DataValue(Variant.From("old-serial"));
        session.InitialOptionalValues[OpcUaField.BatterySoc] = new DataValue(Variant.From((short)80));
        await using var connection = new OpcUaControllerConnection(Settings(), (_, _) => Task.FromResult<IOpcUaSession>(session));
        await connection.ConnectAsync();
        var initial = Assert.IsType<ControllerTelemetry>(await connection.ReceiveAsync());
        Assert.False(initial.RemoteControl!.ACAControlActive);

        session.Change(OpcUaField.BrandCode, new DataValue(Variant.From((short)2)));
        session.Change(OpcUaField.Model, new DataValue(Variant.From("new")));
        session.Change(OpcUaField.SerialNumber, new DataValue(Variant.From("new-serial")));
        session.Change(OpcUaField.BatterySoc, new DataValue(Variant.From((short)45)));
        var changed = Assert.IsType<ControllerTelemetry>(await connection.ReceiveAsync());
        Assert.Equal(((short)2, "new", "new-serial", 45d),
            (changed.BrandCode, changed.Model, changed.SerialNumber, changed.BatteryPercent));

        session.Change(OpcUaField.BrandCode, new DataValue(Variant.From((short)2)).WithStatus(StatusCodes.Bad));
        session.Change(OpcUaField.Model, new DataValue(Variant.From(42)));
        session.Change(OpcUaField.SerialNumber, new DataValue(Variant.From("invalid")).WithStatus(StatusCodes.Bad));
        session.Change(OpcUaField.BatterySoc, new DataValue(Variant.From((short)101)));
        var invalid = Assert.IsType<ControllerTelemetry>(await connection.ReceiveAsync());
        Assert.Null(invalid.BrandCode);
        Assert.Null(invalid.Model);
        Assert.Null(invalid.SerialNumber);
        Assert.Null(invalid.BatteryPercent);

        session.Change(OpcUaField.Model, new DataValue(Variant.From("restored")));
        Assert.Equal("restored", Assert.IsType<ControllerTelemetry>(await connection.ReceiveAsync()).Model);
    }

    [Fact]
    public async Task Command_freshness_snapshot_and_notifications_are_plc_feedback()
    {
        var session = new OpcUaConnectionTests.FakeSession();
        await using var connection = new OpcUaControllerConnection(Settings(), (_, _) => Task.FromResult<IOpcUaSession>(session));
        await connection.ConnectAsync();
        var initial = Assert.IsType<ControllerTelemetry>(await connection.ReceiveAsync());
        Assert.False(initial.JoystickOk);
        session.Change(OpcUaField.JoystickOk, new DataValue(Variant.From(true)));
        var fresh = Assert.IsType<ControllerTelemetry>(await connection.ReceiveAsync());
        Assert.True(fresh.JoystickOk);
        session.Change(OpcUaField.JoystickOk, new DataValue(Variant.From(false)).WithStatus(StatusCodes.Bad));
        session.Change(OpcUaField.RemoteLinearSpeed, new DataValue(Variant.From((short)111)));
        var retained = Assert.IsType<ControllerTelemetry>(await connection.ReceiveAsync());
        Assert.True(retained.JoystickOk);
    }

    [Fact]
    public async Task Remote_speed_snapshot_and_notifications_are_read_only_and_preserve_last_valid_values()
    {
        var session = new OpcUaConnectionTests.FakeSession();
        await using var connection = new OpcUaControllerConnection(Settings(), (_, _) => Task.FromResult<IOpcUaSession>(session));
        await connection.ConnectAsync();
        var initial = Assert.IsType<ControllerTelemetry>(await connection.ReceiveAsync());
        Assert.Equal(((short)250, (short)-500), (initial.RemoteLinearSpeed, initial.RemoteAngularSpeed));
        session.Change(OpcUaField.RemoteLinearSpeed, new DataValue(Variant.From(short.MinValue)));
        var linear = Assert.IsType<ControllerTelemetry>(await connection.ReceiveAsync());
        Assert.Equal((short.MinValue, (short)-500), (linear.RemoteLinearSpeed, linear.RemoteAngularSpeed));
        session.Change(OpcUaField.RemoteAngularSpeed, new DataValue(Variant.From(750)));
        session.Change(OpcUaField.RemoteAngularSpeed, new DataValue(Variant.From((short)2)).WithStatus(StatusCodes.Bad));
        session.Change(OpcUaField.RemoteLinearSpeed, new DataValue(Variant.From((short)-2000)));
        var retained = Assert.IsType<ControllerTelemetry>(await connection.ReceiveAsync());
        Assert.Equal(((short)-2000, (short)-500), (retained.RemoteLinearSpeed, retained.RemoteAngularSpeed));
        session.Change(OpcUaField.RemoteAngularSpeed, new DataValue(Variant.From(short.MaxValue)));
        var angular = Assert.IsType<ControllerTelemetry>(await connection.ReceiveAsync());
        Assert.Equal(((short)-2000, short.MaxValue), (angular.RemoteLinearSpeed, angular.RemoteAngularSpeed));
        Assert.Equal(initial.RemoteControl, angular.RemoteControl);
        Assert.False(connection.SupportsDriveCommands);
        await Assert.ThrowsAsync<NotSupportedException>(() => connection.SendCommandAsync(default));
    }

    [Fact]
    public async Task Bad_effective_setpoint_validity_sample_fails_closed_instead_of_retaining_stale_ready_state()
    {
        var session = new OpcUaConnectionTests.FakeSession();
        session.InitialOptionalValues[OpcUaField.RemoteHasLinearSpeedSetpoint] = new DataValue(Variant.From(true));
        session.InitialOptionalValues[OpcUaField.RemoteHasAngularSpeedSetpoint] = new DataValue(Variant.From(true));
        await using var connection = new OpcUaControllerConnection(Settings(), (_, _) => Task.FromResult<IOpcUaSession>(session));
        await connection.ConnectAsync();
        var initial = Assert.IsType<ControllerTelemetry>(await connection.ReceiveAsync());
        Assert.True(initial.RemoteHasLinearSpeedSetpoint);

        session.Change(OpcUaField.RemoteHasLinearSpeedSetpoint,
            new DataValue(Variant.From(true)).WithStatus(StatusCodes.Bad));
        var invalid = Assert.IsType<ControllerTelemetry>(await connection.ReceiveAsync());
        Assert.False(invalid.RemoteHasLinearSpeedSetpoint);
        Assert.True(invalid.RemoteHasAngularSpeedSetpoint);
    }

    [Theory]
    [InlineData(3, "ControlOwner")]
    [InlineData(4, "ACAControlAccepted")]
    [InlineData(5, "ACAControlActive")]
    [InlineData(6, "Ok")]
    [InlineData(7, "RemoteDriveEnabled")]
    [InlineData(8, "SafetyOk")]
    [InlineData(9, "OperatingMode")]
    [InlineData(10, "RemoteFault")]
    [InlineData(11, "RemoteLinearSpeed")]
    [InlineData(12, "RemoteAngularSpeed")]
    [InlineData(19, "JoystickCommunication/Ok")]
    public async Task Invalid_remote_type_prevents_connected_and_names_the_node(int index, string name)
    {
        var session = new OpcUaConnectionTests.FakeSession();
        session.InitialValues[index] = new DataValue(Variant.From("invalid"));
        await using var connection = new OpcUaControllerConnection(Settings(), (_, _) => Task.FromResult<IOpcUaSession>(session));
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => connection.ConnectAsync());
        Assert.Contains(OpcUaRemoteTestData.DisplayName(name), error.Message);
        Assert.Equal(ControllerConnectionState.Faulted, connection.State);
        Assert.Equal(new[] { "subscription", "session" }, session.DisposalOrder);
    }

    [Theory]
    [InlineData(11, "RemoteLinearSpeed")]
    [InlineData(12, "RemoteAngularSpeed")]
    public void Remote_speed_snapshot_rejects_int32_and_float_values(int index, string name)
    {
        var values = new DataValue[] { new(Variant.From(true)), new(Variant.From(1f)), new(Variant.From(2f)) }
            .Concat(OpcUaRemoteTestData.Values()).ToArray();
        values[index] = new DataValue(Variant.From(1000));
        Assert.Contains(name, Assert.Throws<InvalidDataException>(() => OpcUaMapping.Convert(values)).Message);
        values[index] = new DataValue(Variant.From(1f));
        Assert.Contains(name, Assert.Throws<InvalidDataException>(() => OpcUaMapping.Convert(values)).Message);
    }

    [Fact]
    public async Task Missing_limits_container_lists_every_place_searched()
    {
        var session = new OpcUaConnectionTests.FakeSession();
        session.Children = [.. session.Children, .. session.RemoteChildren];
        session.RemoteSystemChildren = session.RemoteSystemChildren.Where(x => x.BrowseName.Name != "Config").ToArray();
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => OpcUaMapping.ResolveAsync(session, CancellationToken.None));
        Assert.Contains("AMRSystemRemote/Config/KinematicsLimits/MaxLinearSpeed", error.Message);
        Assert.Contains("AMRRemoteControl/KinematicsLimits", error.Message);
    }

    [Fact]
    public void Limits_accept_dint_in_int16_range_and_reject_out_of_range_or_float()
    {
        var values = new DataValue[] { new(Variant.From(true)), new(Variant.From(1f)), new(Variant.From(2f)) }
            .Concat(OpcUaRemoteTestData.Values()).ToArray();
        values[13] = new DataValue(Variant.From(2000));
        Assert.Equal((short)2000, OpcUaMapping.Convert(values).KinematicLimits!.MaxLinearSpeed);
        values[13] = new DataValue(Variant.From(100000));
        Assert.Contains("AMRSystemRemote/Config/KinematicsLimits/MaxLinearSpeed", Assert.Throws<InvalidDataException>(() => OpcUaMapping.Convert(values)).Message);
        values[13] = new DataValue(Variant.From(1f));
        Assert.Contains("MaxLinearSpeed", Assert.Throws<InvalidDataException>(() => OpcUaMapping.Convert(values)).Message);
    }

    [Theory]
    [InlineData("MaxLinearSpeed")]
    [InlineData("MaxAngularSpeed")]
    [InlineData("MaxLinearAcceleration")]
    [InlineData("MaxLinearDeceleration")]
    [InlineData("MaxAngularAcceleration")]
    [InlineData("MaxAngularDeceleration")]
    public async Task Limit_notifications_update_only_the_matching_value(string name)
    {
        var field = Enum.Parse<OpcUaField>(name);
        var session = new OpcUaConnectionTests.FakeSession();
        await using var connection = new OpcUaControllerConnection(Settings(), (_, _) => Task.FromResult<IOpcUaSession>(session));
        await connection.ConnectAsync();
        var initial = Assert.IsType<ControllerTelemetry>(await connection.ReceiveAsync());
        Assert.Equal(OpcUaRemoteTestData.Limits, initial.KinematicLimits);
        session.Change(field, new DataValue(Variant.From((short)1234)));
        var updated = Assert.IsType<ControllerTelemetry>(await connection.ReceiveAsync());
        var expected = field switch
        {
            OpcUaField.MaxLinearSpeed => OpcUaRemoteTestData.Limits with { MaxLinearSpeed = 1234 },
            OpcUaField.MaxAngularSpeed => OpcUaRemoteTestData.Limits with { MaxAngularSpeed = 1234 },
            OpcUaField.MaxLinearAcceleration => OpcUaRemoteTestData.Limits with { MaxLinearAcceleration = 1234 },
            OpcUaField.MaxLinearDeceleration => OpcUaRemoteTestData.Limits with { MaxLinearDeceleration = 1234 },
            OpcUaField.MaxAngularAcceleration => OpcUaRemoteTestData.Limits with { MaxAngularAcceleration = 1234 },
            OpcUaField.MaxAngularDeceleration => OpcUaRemoteTestData.Limits with { MaxAngularDeceleration = 1234 },
            _ => throw new ArgumentOutOfRangeException(nameof(field))
        };
        Assert.Equal(expected, updated.KinematicLimits);
        session.Change(field, new DataValue(Variant.From((short)10)).WithStatus(StatusCodes.Bad));
        session.Change(OpcUaField.RemoteLinearSpeed, new DataValue(Variant.From((short)111)));
        var retained = Assert.IsType<ControllerTelemetry>(await connection.ReceiveAsync());
        Assert.Equal(expected, retained.KinematicLimits);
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
    internal static bool IsLimit(string name) => name.StartsWith("Max");
    internal static bool IsCommunication(string name) => name is "Ok" or "Heartbeat";
    internal static bool IsJoystick(string name) => name == "JoystickHeartbeat" || name.StartsWith("JoystickCommunication/");
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<ReferenceDescription, string> Keys = new();
    internal static ReferenceDescription Tag(ReferenceDescription reference, string key) { if (IsJoystick(key)) Keys.Add(reference, key); return reference; }
    internal static bool IsJoystickReference(ReferenceDescription reference) => Keys.TryGetValue(reference, out _);
    internal static string Key(ReferenceDescription reference) => Keys.TryGetValue(reference, out var key) ? key : reference.BrowseName.Name;
    internal static string DisplayName(string key) => OpcUaRemoteTestData.IsLimit(key) ? $"AMRSystemRemote/Config/KinematicsLimits/{key}" : key == "JoystickHeartbeat" ? "JoystickCommunication/Heartbeat" : key == "OperatingMode" ? "AMRSystemRemote/Status/OperationMode" : key switch
    {
        "SetpointLinearSpeed" => "SetpointsRemote/Kinematics/LinearSpeed",
        "SetpointAngularSpeed" => "SetpointsRemote/Kinematics/AngularSpeed",
        "HasLinearSpeed" or "HasAngularSpeed" => $"SetpointsRemote/Kinematics/{key}",
        _ => key
    };
    internal static string BrowseName(string name) => name == "JoystickHeartbeat" ? "Heartbeat" : name.StartsWith("JoystickCommunication/") ? name["JoystickCommunication/".Length..] : name;
    internal static readonly string[] Names = ["ControlOwner", "ACAControlAccepted", "ACAControlActive",
        "Ok", "RemoteDriveEnabled", "SafetyOk", "OperatingMode", "RemoteFault",
        "RemoteLinearSpeed", "RemoteAngularSpeed", "MaxLinearSpeed", "MaxAngularSpeed",
        "MaxLinearAcceleration", "MaxLinearDeceleration", "MaxAngularAcceleration", "MaxAngularDeceleration", "JoystickCommunication/Ok"];
    internal static readonly ControllerRemoteControlState State = new(1, true, false, true, false, true, 3, false);
    internal static readonly ControllerKinematicLimits Limits = new(2000, 1000, 1000, 1000, 500, 500);

    internal static OpcUaRemoteNodeSet Nodes(Func<string, NodeId> id) => new(id(Names[0]), id(Names[1]), id(Names[2]),
        id(Names[3]), id(Names[4]), id(Names[5]), id(Names[6]), id(Names[7]), id(Names[8]), id(Names[9]),
        id(Names[10]), id(Names[11]), id(Names[12]), id(Names[13]), id(Names[14]), id(Names[15]), id(Names[16]), id("Heartbeat"), id("ACAControlRequest"));

    internal static DataValue[] Values(ControllerRemoteControlState? state = null)
    {
        state ??= State;
        return
        [
            new(Variant.From(state.ControlOwner)), new(Variant.From(state.ACAControlAccepted)),
            new(Variant.From(state.ACAControlActive)), new(Variant.From(state.CommunicationOk)),
            new(Variant.From(state.RemoteDriveEnabled)), new(Variant.From(state.SafetyOk)),
            new(Variant.From(state.OperatingMode)), new(Variant.From(state.RemoteFault)),
            new(Variant.From((short)250)), new(Variant.From((short)-500)),
            new(Variant.From((short)2000)), new(Variant.From((short)1000)),
            new(Variant.From((short)1000)), new(Variant.From((short)1000)),
            new(Variant.From((short)500)), new(Variant.From((short)500)), new(Variant.From(false))
        ];
    }
}
