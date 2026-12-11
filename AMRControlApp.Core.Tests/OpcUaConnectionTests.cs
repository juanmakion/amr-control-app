using KionController.Core.Connections;
using KionController.Core.Connections.OpcUa;
using KionController.Core.Services;
using Opc.Ua;
using Opc.Ua.Client;
using System.Reflection;

namespace KionController.Core.Tests;

public class OpcUaConnectionTests
{
    private static ConnectionSettings Settings() => new("unused")
    {
        OpcUaEndpointUrl = "opc.tcp://localhost:4840",
        OpcUaAllowUnsecuredEndpoint = true,
        OpcUaPublishingInterval = TimeSpan.FromMilliseconds(1),
        OpcUaConnectionTimeout = TimeSpan.FromSeconds(2)
    };
    private static DataValue Value(object value) => new(value switch
    {
        bool v => Variant.From(v), short v => Variant.From(v), int v => Variant.From(v), float v => Variant.From(v),
        double v => Variant.From(v), byte v => Variant.From(v), string v => Variant.From(v), _ => throw new ArgumentException()
    });
    private static DataValue[] Values(object connected, object velocity, object height) =>
        [Value(connected), Value(velocity), Value(height), .. OpcUaRemoteTestData.Values()];

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Boolean_mapping_is_strict_and_partial(bool connected)
    {
        var result = OpcUaMapping.Convert(Values(connected, 1f, 2f));
        Assert.Equal(connected, result.PlcConnected);
        Assert.Null(result.BatteryPercent);
        Assert.Null(result.Errors);
        Assert.Null(result.Status);
    }

    [Theory]
    [InlineData(0)]
    [InlineData("true")]
    public void Boolean_rejects_non_boolean_values(object input) =>
        Assert.Contains("Communication/Ok", Assert.Throws<InvalidDataException>(() => OpcUaMapping.Convert(Values(input, 1f, 2f))).Message);

    [Theory]
    [InlineData(1.25, 1.25f)]
    [InlineData(-17, -17f)]
    [InlineData(0f, 0f)]
    public void Float_mapping_preserves_numeric_values(object input, float expected)
    {
        var result = OpcUaMapping.Convert(Values(true, input, input));
        Assert.Equal(expected, result.ActualLinearVelocity);
        Assert.Equal(expected, result.LifterActualHeightMm);
    }

    [Theory]
    [InlineData("1")]
    [InlineData(true)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.MaxValue)]
    public void Float_mapping_rejects_invalid_values(object input) =>
        Assert.Contains("LinearSpeed", Assert.Throws<InvalidDataException>(() => OpcUaMapping.Convert(Values(true, input, 0f))).Message);

    [Fact]
    public void Uncertain_or_bad_status_is_rejected()
    {
        var values = Values(true, 1f, 2f);
        values[2] = values[2].WithStatus(StatusCodes.Uncertain);
        Assert.Contains("Carrier0/Position", Assert.Throws<InvalidDataException>(() => OpcUaMapping.Convert(values)).Message);
    }

    [Fact]
    public async Task Missing_telemetry_interface_is_descriptive_and_cleans_up()
    {
        var fake = new FakeSession { Root = [] };
        await using var connection = new OpcUaControllerConnection(Settings(), (_, _) => Task.FromResult<IOpcUaSession>(fake));
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => connection.ConnectAsync());
        Assert.Contains("AMRSimulation", error.Message);
        Assert.Equal(1, fake.Disposed);
        Assert.Equal(ControllerConnectionState.Faulted, connection.State);
    }

    [Theory]
    [InlineData("Communication")]
    [InlineData("AMRSystemSimulated")]
    [InlineData("LinearSpeed")]
    [InlineData("Position")]
    public async Task Missing_required_node_names_the_node(string missing)
    {
        var fake = new FakeSession();
        fake.Children = fake.Children.Where(x => x.BrowseName.Name != missing).ToArray();
        fake.KinematicsChildren = fake.KinematicsChildren.Where(x => x.BrowseName.Name != missing).ToArray();
        fake.CarrierChildren = fake.CarrierChildren.Where(x => x.BrowseName.Name != missing).ToArray();
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => OpcUaMapping.ResolveAsync(fake, CancellationToken.None));
        Assert.Contains(missing, error.Message);
    }

    [Fact]
    public async Task Operation_mode_is_required_under_AMRSystemRemote_Status_and_remote_speeds_are_optional()
    {
        var fake = new FakeSession();
        var present = await OpcUaMapping.ResolveAsync(fake, CancellationToken.None);
        Assert.Equal(new NodeId("node-OperatingMode", 2), present.Remote.OperatingMode);
        Assert.Equal(new NodeId("node-RemoteLinearActual", 2), present.Optional!.RemoteActualLinearSpeed);
        Assert.Equal(new NodeId("node-RemoteAngularActual", 2), present.Optional.RemoteActualAngularSpeed);
        Assert.Equal(new NodeId("node-RemoteXActual", 2), present.Optional.RemoteActualXSpeed);
        Assert.Equal(new NodeId("node-RemoteYActual", 2), present.Optional.RemoteActualYSpeed);
        Assert.Equal(new NodeId("node-RemoteLinearSetpoint", 2), present.Optional.RemoteLinearSpeedSetpoint);
        Assert.Equal(new NodeId("node-RemoteHasLinearSetpoint", 2), present.Optional.RemoteHasLinearSpeedSetpoint);
        Assert.Equal(new NodeId("node-RemoteBrand", 2), present.Optional.BrandCode);
        Assert.Equal(new NodeId("node-RemoteModel", 2), present.Optional.Model);
        Assert.Equal(new NodeId("node-RemoteSerialNumber", 2), present.Optional.SerialNumber);
        Assert.Equal(new NodeId("node-RemoteBatterySoc", 2), present.Optional.BatterySoc);
        fake.RemoteKinematicsChildren = [];
        var absent = await OpcUaMapping.ResolveAsync(fake, CancellationToken.None);
        Assert.Null(absent.Optional!.RemoteActualLinearSpeed);
        fake.RemoteSystemChildren = fake.RemoteSystemChildren.Where(x => x.BrowseName.Name != "Status").ToArray();
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => OpcUaMapping.ResolveAsync(fake, CancellationToken.None));
        Assert.Contains("AMRSystemRemote/Status", error.Message);
    }

    [Fact]
    public void Optional_values_are_converted_and_bad_ones_ignored()
    {
        var nodes = new OpcUaNodeSet(new NodeId("a", 2), new NodeId("b", 2), new NodeId("c", 2), null!,
            new OpcUaOptionalNodes(new NodeId("d", 2), new NodeId("e", 2), new NodeId("f", 2)));
        var values = Values(true, 1000, 250).Concat([Value(75), Value(500), Value("bad").WithStatus(StatusCodes.Good)]).ToArray();
        var result = OpcUaMapping.Convert(values, nodes);
        Assert.Equal(1000f, result.ActualLinearVelocity);
        Assert.Equal(7.5f, result.ActualAngularVelocity);
        Assert.Equal(500f, result.RemoteActualLinearSpeed);
        Assert.Null(result.RemoteActualAngularSpeed);
    }

    [Fact]
    public async Task Remote_actual_speed_updates_without_control_ownership()
    {
        var fake = new FakeSession();
        fake.InitialOptionalValues[OpcUaField.BrandCode] = Value((short)7);
        fake.InitialOptionalValues[OpcUaField.Model] = Value("Model-15");
        fake.InitialOptionalValues[OpcUaField.SerialNumber] = Value("Serial-123");
        fake.InitialOptionalValues[OpcUaField.BatterySoc] = Value((short)68);
        fake.InitialOptionalValues[OpcUaField.RemoteActualLinearSpeed] = Value(450);
        fake.InitialOptionalValues[OpcUaField.RemoteActualAngularSpeed] = Value(25);
        fake.InitialOptionalValues[OpcUaField.RemoteActualXSpeed] = Value(-30);
        fake.InitialOptionalValues[OpcUaField.RemoteActualYSpeed] = Value(120);
        fake.InitialOptionalValues[OpcUaField.RemoteLinearSpeedSetpoint] = Value(320);
        fake.InitialOptionalValues[OpcUaField.RemoteHasLinearSpeedSetpoint] = Value(true);
        fake.InitialOptionalValues[OpcUaField.RemoteAngularSpeedSetpoint] = Value(-10);
        fake.InitialOptionalValues[OpcUaField.RemoteHasAngularSpeedSetpoint] = Value(false);
        fake.InitialOptionalValues[OpcUaField.RemoteXSpeedSetpoint] = Value(-25);
        fake.InitialOptionalValues[OpcUaField.RemoteHasXSpeedSetpoint] = Value(true);
        await using var connection = new OpcUaControllerConnection(Settings(), (_, _) => Task.FromResult<IOpcUaSession>(fake));
        await connection.ConnectAsync();
        var initial = Assert.IsType<ControllerTelemetry>(await connection.ReceiveAsync());
        Assert.False(initial.RemoteControl!.RemoteDriveEnabled);
        Assert.Equal(68, initial.BatteryPercent);
        Assert.Equal((short)7, initial.BrandCode);
        Assert.Equal("Model-15", initial.Model);
        Assert.Equal("Serial-123", initial.SerialNumber);
        Assert.Equal(450f, initial.RemoteActualLinearSpeed);
        Assert.Equal(2.5f, initial.RemoteActualAngularSpeed);
        Assert.Equal(-30f, initial.RemoteActualXSpeed);
        Assert.Equal(120f, initial.RemoteActualYSpeed);
        Assert.Equal(320, initial.RemoteLinearSpeedSetpoint);
        Assert.True(initial.RemoteHasLinearSpeedSetpoint);
        Assert.False(initial.RemoteHasAngularSpeedSetpoint);
        Assert.Equal(-25, initial.RemoteXSpeedSetpoint);
        Assert.True(initial.RemoteHasXSpeedSetpoint);
        Assert.Null(initial.RemoteYSpeedSetpoint);

        fake.Change(OpcUaField.RemoteActualLinearSpeed, Value(450f));
        var linearUpdate = Assert.IsType<ControllerTelemetry>(await connection.ReceiveAsync());
        Assert.False(linearUpdate.RemoteControl!.RemoteDriveEnabled);
        Assert.Equal(450f, linearUpdate.RemoteActualLinearSpeed);
        fake.Change(OpcUaField.RemoteActualAngularSpeed, Value(-12f));
        var angularUpdate = Assert.IsType<ControllerTelemetry>(await connection.ReceiveAsync());

        Assert.False(angularUpdate.RemoteControl!.RemoteDriveEnabled);
        Assert.Equal(-1.2f, angularUpdate.RemoteActualAngularSpeed);
    }

    [Fact]
    public async Task Duplicate_name_is_ambiguous()
    {
        var fake = new FakeSession();
        fake.Children = [.. fake.Children, fake.Children[0]];
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => OpcUaMapping.ResolveAsync(fake, CancellationToken.None));
        Assert.Contains("ambiguous", error.Message);
        Assert.Contains("Communication", error.Message);
    }

    [Fact]
    public async Task Sdk_configuration_validates_without_accepting_untrusted_certificates()
    {
        var config = SdkOpcUaSession.CreateConfiguration(DefaultTelemetry.Create(_ => { }), 5000);
        await config.ValidateAsync(ApplicationType.Client, CancellationToken.None);
        Assert.False(config.SecurityConfiguration.AutoAcceptUntrustedCertificates);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Development_trust_bypass_requires_explicit_opt_in(bool allowUntrusted)
    {
        var config = SdkOpcUaSession.CreateConfiguration(DefaultTelemetry.Create(_ => { }), 5000, allowUntrusted);
        await config.ValidateAsync(ApplicationType.Client, CancellationToken.None);
        Assert.Equal(allowUntrusted, config.SecurityConfiguration.AutoAcceptUntrustedCertificates);
    }

    [Fact]
    public async Task Resolved_expanded_node_id_uses_session_namespace_table()
    {
        var fake = new FakeSession();
        var index = fake.NamespaceUris.GetIndexOrAppend("urn:test:dynamic");
        fake.SimCommunicationChildren[0].NodeId = new ExpandedNodeId("dynamic-id", "urn:test:dynamic", 0);
        var nodes = await OpcUaMapping.ResolveAsync(fake, CancellationToken.None);
        Assert.Equal(new NodeId("dynamic-id", index), nodes.SimulationCommunicationOk);
    }

    [Fact]
    public async Task Subscription_reads_initial_once_and_merges_each_field()
    {
        var fake = new FakeSession();
        var settings = Settings() with { OpcUaSamplingInterval = TimeSpan.FromMilliseconds(37), OpcUaQueueSize = 4, OpcUaDiscardOldest = false };
        await using var connection = new OpcUaControllerConnection(settings, (_, _) => Task.FromResult<IOpcUaSession>(fake));
        await connection.ConnectAsync();
        Assert.Equal(settings, fake.SubscriptionSettings);
        Assert.Equal(new NodeId("node-SimOk", 2), fake.SubscribedNodes!.SimulationCommunicationOk);
        Assert.Equal(new NodeId("node-ActualLinearVelocity", 2), fake.SubscribedNodes.ActualLinearVelocity);
        Assert.Equal(new NodeId("node-LifterActualHeight", 2), fake.SubscribedNodes.LifterActualHeight);
        var first = Assert.IsType<ControllerTelemetry>(await connection.ReceiveAsync());
        Assert.Equal((true, 3.5f, 4.5f), (first.PlcConnected, first.ActualLinearVelocity, first.LifterActualHeightMm));
        fake.Change(OpcUaField.SimulationCommunicationOk, Value(false));
        var second = Assert.IsType<ControllerTelemetry>(await connection.ReceiveAsync());
        Assert.Equal((false, 3.5f, 4.5f), (second.PlcConnected, second.ActualLinearVelocity, second.LifterActualHeightMm));
        fake.Change(OpcUaField.ActualLinearVelocity, Value(7f));
        var third = Assert.IsType<ControllerTelemetry>(await connection.ReceiveAsync());
        Assert.Equal((false, 7f, 4.5f), (third.PlcConnected, third.ActualLinearVelocity, third.LifterActualHeightMm));
        fake.Change(OpcUaField.LifterActualHeight, Value(9f));
        var fourth = Assert.IsType<ControllerTelemetry>(await connection.ReceiveAsync());
        Assert.Equal((false, 7f, 9f), (fourth.PlcConnected, fourth.ActualLinearVelocity, fourth.LifterActualHeightMm));
        Assert.Equal(1, fake.Reads);
    }

    [Fact]
    public void Sdk_items_use_resolved_nodes_and_configured_monitoring_parameters()
    {
        var settings = Settings() with { OpcUaSamplingInterval = TimeSpan.FromMilliseconds(37), OpcUaQueueSize = 4, OpcUaDiscardOldest = false };
        using var template = new Subscription(DefaultTelemetry.Create(_ => { }), new SubscriptionOptions());
        using var subscription = SdkOpcUaSubscription.CreateSubscription(template, settings);
        Assert.Equal(1, subscription.PublishingInterval);
        var nodes = new OpcUaNodeSet(new NodeId("a", 2), new NodeId("b", 2), new NodeId("c", 2),
            OpcUaRemoteTestData.Nodes(name => new NodeId("remote-" + name, 4)));
        var items = SdkOpcUaSubscription.CreateItems(subscription, nodes, settings);
        Assert.Equal(20, items.Count);
        Assert.Equal(nodes.Fields.Select(field => field.Node), items.Select(x => x.StartNodeId));
        Assert.Equal(Enum.GetValues<OpcUaField>().Take(20), items.Select(x => (OpcUaField)x.Handle!));
        Assert.Equal(OpcUaRemoteTestData.Names.Select(n => n == "Ok" ? "CommunicationOk" : n == "JoystickCommunication/Ok" ? "JoystickOk" : n), items.Skip(3).Select(item => item.Handle!.ToString()));
        Assert.All(items, item => { Assert.Equal(Attributes.Value, item.AttributeId); Assert.Equal(37, item.SamplingInterval); Assert.Equal(4u, item.QueueSize); Assert.False(item.DiscardOldest); });
    }

    [Fact]
    public async Task Invalid_changes_are_ignored_and_latest_snapshot_is_bounded()
    {
        var fake = new FakeSession();
        await using var connection = new OpcUaControllerConnection(Settings(), (_, _) => Task.FromResult<IOpcUaSession>(fake));
        await connection.ConnectAsync();
        await connection.ReceiveAsync();
        fake.Change(OpcUaField.SimulationCommunicationOk, Value("bad"));
        fake.Change(OpcUaField.ActualLinearVelocity, Value(88f).WithStatus(StatusCodes.Bad));
        fake.Change(OpcUaField.LifterActualHeight, Value(6f));
        fake.Change(OpcUaField.LifterActualHeight, Value(7f));
        var latest = Assert.IsType<ControllerTelemetry>(await connection.ReceiveAsync());
        Assert.Equal((true, 3.5f, 7f), (latest.PlcConnected, latest.ActualLinearVelocity, latest.LifterActualHeightMm));
    }

    [Fact]
    public async Task Initial_read_precedes_buffered_changes_even_during_initialization()
    {
        var fake = new FakeSession { BlockReads = true, ReleaseRead = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        fake.OnSubscribe = () => fake.Change(OpcUaField.SimulationCommunicationOk, Value(false));
        await using var connection = new OpcUaControllerConnection(Settings(), (_, _) => Task.FromResult<IOpcUaSession>(fake));
        var connect = connection.ConnectAsync();
        await fake.ReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        fake.Change(OpcUaField.ActualLinearVelocity, Value(8f));
        fake.Change(OpcUaField.SimulationCommunicationOk, Value(true));
        fake.Change(OpcUaField.SimulationCommunicationOk, Value("invalid"));
        fake.ReleaseRead.SetResult();
        await connect;
        var first = Assert.IsType<ControllerTelemetry>(await connection.ReceiveAsync());
        var next = Assert.IsType<ControllerTelemetry>(await connection.ReceiveAsync());
        Assert.Equal((true, 3.5f, 4.5f), (first.PlcConnected, first.ActualLinearVelocity, first.LifterActualHeightMm));
        Assert.Equal((true, 8f, 4.5f), (next.PlcConnected, next.ActualLinearVelocity, next.LifterActualHeightMm));
    }

    [Fact]
    public async Task Unsupported_send_and_idempotent_disconnect_with_late_callbacks()
    {
        var fake = new FakeSession();
        await using var connection = new OpcUaControllerConnection(Settings(), (_, _) => Task.FromResult<IOpcUaSession>(fake));
        var states = new List<ControllerConnectionState>();
        connection.StateChanged += states.Add;
        Assert.False(connection.SupportsDriveCommands);
        await Assert.ThrowsAsync<NotSupportedException>(() => connection.SendCommandAsync(default));
        await connection.ConnectAsync();
        await connection.ReceiveAsync();
        var receive = connection.ReceiveAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => connection.ReceiveAsync());
        await connection.DisconnectAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => receive);
        fake.Change(OpcUaField.SimulationCommunicationOk, Value(false));
        fake.Lose();
        await connection.DisconnectAsync();
        Assert.Equal(new[] { "subscription", "session" }, fake.DisposalOrder);
        Assert.Equal(ControllerConnectionState.Disconnected, connection.State);
        Assert.DoesNotContain(ControllerConnectionState.Lost, states);
    }

    [Fact]
    public async Task Healthy_subscription_has_no_data_change_timeout()
    {
        var fake = new FakeSession();
        await using var connection = new OpcUaControllerConnection(Settings() with { OpcUaConnectionTimeout = TimeSpan.FromMilliseconds(30) }, (_, _) => Task.FromResult<IOpcUaSession>(fake));
        await connection.ConnectAsync();
        await connection.ReceiveAsync();
        using var cancel = new CancellationTokenSource();
        var receive = connection.ReceiveAsync(cancel.Token);
        await Task.Delay(100);
        Assert.False(receive.IsCompleted);
        Assert.Equal(ControllerConnectionState.Connected, connection.State);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => receive);
        Assert.Equal(ControllerConnectionState.Connected, connection.State);
        Assert.Equal(1, fake.Reads);
    }

    [Fact]
    public async Task Bad_keepalive_marks_reconnecting_and_keeps_receiver_alive()
    {
        var fake = new FakeSession();
        await using var connection = new OpcUaControllerConnection(Settings(), (_, _) => Task.FromResult<IOpcUaSession>(fake),
            (_, token) => Task.Delay(Timeout.InfiniteTimeSpan, token));
        await connection.ConnectAsync();
        await connection.ReceiveAsync();
        var receive = connection.ReceiveAsync();
        fake.Lose();
        Assert.False(receive.IsCompleted);
        Assert.Equal(ControllerConnectionState.Reconnecting, connection.State);
        await connection.DisconnectAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => receive);
    }

    [Fact]
    public async Task Keepalive_loss_during_initial_read_aborts_connection()
    {
        var fake = new FakeSession { BlockReads = true };
        await using var connection = new OpcUaControllerConnection(Settings(), (_, _) => Task.FromResult<IOpcUaSession>(fake));
        var connect = connection.ConnectAsync();
        await fake.ReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        fake.Lose();
        await Assert.ThrowsAsync<IOException>(() => connect);
        Assert.Equal(ControllerConnectionState.Faulted, connection.State);
        Assert.Equal(new[] { "subscription", "session" }, fake.DisposalOrder);
        fake.Lose();
        Assert.Equal(ControllerConnectionState.Faulted, connection.State);
    }

    [Fact]
    public async Task Old_session_callbacks_cannot_affect_new_connection()
    {
        var old = new FakeSession();
        var current = new FakeSession();
        var sessions = new Queue<FakeSession>([old, current]);
        await using var connection = new OpcUaControllerConnection(Settings(), (_, _) => Task.FromResult<IOpcUaSession>(sessions.Dequeue()));
        await connection.ConnectAsync();
        await connection.DisconnectAsync();
        await connection.ConnectAsync();
        await connection.ReceiveAsync();
        old.Change(OpcUaField.SimulationCommunicationOk, Value(false));
        old.Lose();
        current.Change(OpcUaField.LifterActualHeight, Value(7f));
        var update = Assert.IsType<ControllerTelemetry>(await connection.ReceiveAsync());
        Assert.Equal((true, 3.5f, 7f), (update.PlcConnected, update.ActualLinearVelocity, update.LifterActualHeightMm));
        Assert.Equal(ControllerConnectionState.Connected, connection.State);
    }

    [Fact]
    public async Task Loss_during_subscription_creation_aborts_initialization()
    {
        var fake = new FakeSession();
        fake.OnSubscribe = fake.Lose;
        await using var connection = new OpcUaControllerConnection(Settings(), (_, _) => Task.FromResult<IOpcUaSession>(fake));
        await Assert.ThrowsAsync<IOException>(() => connection.ConnectAsync());
        Assert.Equal(ControllerConnectionState.Faulted, connection.State);
        Assert.Equal(new[] { "subscription", "session" }, fake.DisposalOrder);
    }

    [Fact]
    public async Task Invalid_initial_value_aborts_and_disposes_subscription()
    {
        var fake = new FakeSession { InitialValues = Values("bad", 3.5f, 4.5f) };
        await using var connection = new OpcUaControllerConnection(Settings(), (_, _) => Task.FromResult<IOpcUaSession>(fake));
        await Assert.ThrowsAsync<InvalidDataException>(() => connection.ConnectAsync());
        Assert.Equal(ControllerConnectionState.Faulted, connection.State);
        Assert.Equal(new[] { "subscription", "session" }, fake.DisposalOrder);
    }

    [Fact]
    public async Task Loss_during_browse_aborts_before_subscribing()
    {
        var fake = new FakeSession();
        fake.OnBrowse = fake.Lose;
        await using var connection = new OpcUaControllerConnection(Settings(), (_, _) => Task.FromResult<IOpcUaSession>(fake));
        await Assert.ThrowsAsync<IOException>(() => connection.ConnectAsync());
        Assert.Null(fake.SubscribedNodes);
        Assert.Equal(ControllerConnectionState.Faulted, connection.State);
        Assert.Equal(1, fake.Disposed);
    }

    [Fact]
    public async Task Sdk_keepalive_forwards_bad_status_latches_loss_and_unsubscribes()
    {
        var session = DispatchProxy.Create<ISession, SdkSessionProxy>();
        var proxy = (SdkSessionProxy)(object)session;
        var wrapped = new SdkOpcUaSession(session, null);
        var losses = 0;
        wrapped.Lost += () => losses++;
        proxy.Raise(session, StatusCodes.Good);
        Assert.Equal(0, losses);
        proxy.Raise(session, StatusCodes.BadCommunicationError);
        proxy.Raise(session, StatusCodes.BadCommunicationError);
        Assert.Equal(1, losses);
        var lateLosses = 0;
        wrapped.Lost += () => lateLosses++;
        Assert.Equal(1, lateLosses);
        await wrapped.DisposeAsync();
        Assert.Null(proxy.KeepAlive);
        Assert.True(proxy.Closed);
    }

    public class SdkSessionProxy : DispatchProxy
    {
        public KeepAliveEventHandler? KeepAlive;
        public bool Closed;
        public void Raise(ISession session, StatusCode status) => KeepAlive?.Invoke(session, new KeepAliveEventArgs(new ServiceResult(status), ServerState.Running, DateTime.UtcNow));
        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            switch (method!.Name)
            {
                case "add_KeepAlive": KeepAlive += (KeepAliveEventHandler)args![0]!; return null;
                case "remove_KeepAlive": KeepAlive -= (KeepAliveEventHandler)args![0]!; return null;
                case "CloseAsync": Closed = true; return Task.FromResult(StatusCodes.Good);
                case "Dispose": return null;
                default: throw new NotSupportedException(method.Name);
            }
        }
    }

    [Fact]
    public async Task Disconnect_cancels_connect_and_disposes_partial_session()
    {
        var fake = new FakeSession { BlockReads = true };
        await using var connection = new OpcUaControllerConnection(Settings(), (_, _) => Task.FromResult<IOpcUaSession>(fake));
        var connect = connection.ConnectAsync();
        await fake.ReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await connection.DisconnectAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connect);
        Assert.Equal(1, fake.Disposed);
        Assert.Equal(ControllerConnectionState.Disconnected, connection.State);
    }

    [Fact]
    public async Task Connection_timeout_cleans_up()
    {
        var fake = new FakeSession { BlockReads = true };
        await using var connection = new OpcUaControllerConnection(Settings() with { OpcUaConnectionTimeout = TimeSpan.FromMilliseconds(30) }, (_, _) => Task.FromResult<IOpcUaSession>(fake));
        await Assert.ThrowsAsync<TimeoutException>(() => connection.ConnectAsync());
        Assert.Equal(1, fake.Disposed);
        Assert.Equal(ControllerConnectionState.Faulted, connection.State);
    }

    [Theory]
    [InlineData("http://localhost:4840")]
    [InlineData("opc.tcp://user:password@localhost:4840")]
    [InlineData("not a url")]
    public async Task Invalid_endpoint_is_rejected_before_open(string endpoint)
    {
        var opened = false;
        await using var connection = new OpcUaControllerConnection(Settings() with { OpcUaEndpointUrl = endpoint }, (_, _) => { opened = true; throw new Exception(); });
        await Assert.ThrowsAsync<ArgumentException>(() => connection.ConnectAsync());
        Assert.False(opened);
    }

    [Fact]
    public async Task Insecure_endpoint_requires_opt_in()
    {
        await using var connection = new OpcUaControllerConnection(Settings() with { OpcUaAllowUnsecuredEndpoint = false }, (_, _) => throw new Exception());
        await Assert.ThrowsAsync<InvalidOperationException>(() => connection.ConnectAsync());
    }

    internal sealed class FakeSession : IOpcUaSession
    {
        public FakeSession() => AddCommandNodes();
        public NamespaceTable NamespaceUris { get; } = new();
        public ReferenceDescription[] Root { get; set; } = [Reference("AMRSimulation"), Reference("AMRRemoteControl")];
        public ReferenceDescription[] Children { get; set; } = [Reference("Communication", "node-SimCommunication"), Reference("AMRSystemSimulated")];
        public ReferenceDescription[] SystemChildren { get; set; } = [Reference("Kinematics"), Reference("Carrier0")];
        public ReferenceDescription[] KinematicsChildren { get; set; } = [Child("LinearSpeed", "node-ActualLinearVelocity"), Child("AngularSpeed", "node-ActualAngularVelocity")];
        public ReferenceDescription[] CarrierChildren { get; set; } = [Child("Position", "node-LifterActualHeight")];
        public ReferenceDescription[] RemoteSystemChildren { get; set; } = [Reference("Kinematics", "node-RemoteKinematics"), Reference("Status", "node-RemoteStatus"), Reference("Config", "node-RemoteConfig")];
        public ReferenceDescription[] RemoteKinematicsChildren { get; set; } = [
            Child("LinearSpeed", "node-RemoteLinearActual"), Child("AngularSpeed", "node-RemoteAngularActual"),
            Child("XSpeed", "node-RemoteXActual"), Child("YSpeed", "node-RemoteYActual"),
            Child("LinearSpeedSetpoint", "node-RemoteLinearSetpoint"), Child("AngularSpeedSetpoint", "node-RemoteAngularSetpoint"),
            Child("XSpeedSetpoint", "node-RemoteXSetpoint"), Child("YSpeedSetpoint", "node-RemoteYSetpoint"),
            Child("HasLinearSpeedSetpoint", "node-RemoteHasLinearSetpoint"), Child("HasAngularSpeedSetpoint", "node-RemoteHasAngularSetpoint"),
            Child("HasXSpeedSetpoint", "node-RemoteHasXSetpoint"), Child("HasYSpeedSetpoint", "node-RemoteHasYSetpoint")];
        public ReferenceDescription[] RemoteIdentificationChildren { get; set; } = [
            Child("Brand", "node-RemoteBrand"), Child("Model", "node-RemoteModel"), Child("SerialNumber", "node-RemoteSerialNumber")];
        public ReferenceDescription[] RemoteBatteryChildren { get; set; } = [Child("SOC", "node-RemoteBatterySoc")];
        public Dictionary<OpcUaField, DataValue> InitialOptionalValues { get; } = [];
        private static ReferenceDescription Child(string browseName, string id) => new() { BrowseName = new QualifiedName(browseName, 2), NodeId = new NodeId(id, 2) };
            public ReferenceDescription[] RemoteChildren { get; set; } = OpcUaRemoteTestData.Names.Append("Heartbeat").Append("ACAControlRequest").Select(x => Reference(x)).ToArray();
        public List<NodeId> Browsed { get; } = [];
        public Dictionary<string, DataValue> CommandValues { get; } = new()
        {
            ["SetpointLinearSpeed"] = new(Variant.From(0)),
            ["SetpointAngularSpeed"] = new(Variant.From(0)),
            ["HasLinearSpeed"] = new(Variant.From(false)),
            ["HasAngularSpeed"] = new(Variant.From(false)),
            ["ACADeadman"] = new(Variant.From(false)),
            ["JoystickHeartbeat"] = new(Variant.From((int)0))
        };
        public System.Collections.Concurrent.ConcurrentQueue<(string Name, object? Value)> CommandWrites { get; } = new();
        public Task<DataValue> ReadCommandValueAsync(NodeId node, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            return Task.FromResult(CommandValues[node.IdentifierAsString[5..]]);
        }
        public Func<string, Variant, CancellationToken, Task>? OnCommandWrite { get; set; }
        public Task WriteCommandValueAsync(NodeId node, Variant value, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var name = node.IdentifierAsString[5..];
            CommandWrites.Enqueue((name, value.AsBoxedObject()));
            return OnCommandWrite?.Invoke(name, value, token) ?? Task.CompletedTask;
        }
        public void AddCommandNodes() => RemoteChildren = [.. RemoteChildren, .. CommandValues.Keys.Select(x => Reference(x))];
        public int Reads { get; private set; }
        public int Disposed { get; private set; }
        public bool BlockReads { get; set; }
        public bool FailReads { get; set; }
        public DataValue[] InitialValues { get; set; } = Values(true, 3.5f, 4.5f);
        public TaskCompletionSource? ReleaseRead { get; set; }
        public Action? OnSubscribe { get; set; }
        public Action? OnBrowse { get; set; }
        public Func<NodeId, int, CancellationToken, Task>? OnHeartbeat { get; set; }
        public Func<NodeId, bool, CancellationToken, Task>? OnControlRequest { get; set; }
        public Action<OpcUaField, DataValue>? Changed { get; private set; }
        public event Action? Lost;
        public Action? OldLost { get; private set; }
        public OpcUaNodeSet? SubscribedNodes { get; private set; }
        public ConnectionSettings? SubscriptionSettings { get; private set; }
        public List<string> DisposalOrder { get; } = [];
        public void Change(OpcUaField field, DataValue value) => Changed?.Invoke(field, value);
        public void Lose() => (Lost ?? OldLost)?.Invoke();
        public Task<IOpcUaSubscription> SubscribeAsync(OpcUaNodeSet nodes, ConnectionSettings settings, Action<OpcUaField, DataValue> changed, Action lost, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            SubscribedNodes = nodes; SubscriptionSettings = settings; Changed = changed; OldLost = Lost;
            OnSubscribe?.Invoke();
            return Task.FromResult<IOpcUaSubscription>(new FakeSubscription(this));
        }
        private sealed class FakeSubscription(FakeSession owner) : IOpcUaSubscription
        {
            public ValueTask DisposeAsync() { owner.DisposalOrder.Add("subscription"); return ValueTask.CompletedTask; }
        }
        public OpcUaNodeSet? LastNodes { get; private set; }
        public TaskCompletionSource ReadStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private static ReferenceDescription Reference(string name, string? id = null) => OpcUaRemoteTestData.Tag(new() { BrowseName = new QualifiedName(OpcUaRemoteTestData.BrowseName(name), 2), NodeId = new NodeId(id ?? "node-" + name, 2) }, name);
        public ReferenceDescription[] SimCommunicationChildren { get; set; } = [Reference("Ok", "node-SimOk")];
        public Task<IReadOnlyList<ReferenceDescription>> BrowseAsync(NodeId node, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            OnBrowse?.Invoke();
            token.ThrowIfCancellationRequested();
            Browsed.Add(node);
            return Task.FromResult<IReadOnlyList<ReferenceDescription>>(node == new NodeId("ServerInterfaces", 3) ? Root :
                node == new NodeId("node-AMRRemoteControl", 2) ? RemoteChildren.Where(x => !OpcUaRemoteTestData.IsCommunication(x.BrowseName.Name) && !OpcUaRemoteTestData.IsJoystickReference(x) && x.BrowseName.Name != "OperatingMode" && !OpcUaRemoteTestData.IsLimit(x.BrowseName.Name) && !IsSetpoint(x)).Append(Reference("AMRSystemRemote")).Append(Reference("Communication")).Append(Reference("JoystickCommunication")).Append(Reference("SetpointsRemote")).ToArray() :
                node == new NodeId("node-SetpointsRemote", 2) ? [Child("Kinematics", "node-SetpointKinematics")] :
                node == new NodeId("node-SetpointKinematics", 2) ? RemoteChildren.Where(IsSetpoint).Select(x => Child(x.BrowseName.Name switch { "SetpointLinearSpeed" => "LinearSpeed", "SetpointAngularSpeed" => "AngularSpeed", var name => name! }, "node-" + x.BrowseName.Name)).ToArray() :
                node == new NodeId("node-JoystickCommunication", 2) ? RemoteChildren.Where(OpcUaRemoteTestData.IsJoystickReference).ToArray() :
                node == new NodeId("node-SimCommunication", 2) ? SimCommunicationChildren :
                node == new NodeId("node-AMRSystemSimulated", 2) ? SystemChildren :
                node == new NodeId("node-Kinematics", 2) ? KinematicsChildren :
                node == new NodeId("node-Carrier0", 2) ? CarrierChildren :
                node == new NodeId("node-AMRSystemRemote", 2) ? [.. RemoteSystemChildren, Reference("Identification", "node-RemoteIdentification"), Reference("Battery", "node-RemoteBattery")] :
                node == new NodeId("node-RemoteIdentification", 2) ? RemoteIdentificationChildren :
                node == new NodeId("node-RemoteBattery", 2) ? RemoteBatteryChildren :
                node == new NodeId("node-RemoteConfig", 2) ? [Reference("KinematicsLimits", "node-RemoteLimits")] :
                node == new NodeId("node-RemoteLimits", 2) ? RemoteChildren.Where(x => OpcUaRemoteTestData.IsLimit(x.BrowseName.Name)).ToArray() :
                node == new NodeId("node-RemoteKinematics", 2) ? RemoteKinematicsChildren :
                node == new NodeId("node-RemoteStatus", 2) ? RemoteChildren.Where(x => x.BrowseName.Name == "OperatingMode").Select(x => new ReferenceDescription { BrowseName = new QualifiedName("OperationMode", 2), NodeId = x.NodeId }).ToArray() :
                node == new NodeId("node-Communication", 2) ? RemoteChildren.Where(x => OpcUaRemoteTestData.IsCommunication(x.BrowseName.Name) && !OpcUaRemoteTestData.IsJoystickReference(x)).ToArray() : Children);
        }
        private static bool IsSetpoint(ReferenceDescription reference) => reference.BrowseName.Name is "SetpointLinearSpeed" or "SetpointAngularSpeed" or "HasLinearSpeed" or "HasAngularSpeed";
        public Task WriteHeartbeatAsync(NodeId node, int value, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            return OnHeartbeat?.Invoke(node, value, token) ?? Task.CompletedTask;
        }
        public Task WriteControlRequestAsync(NodeId node, bool value, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            return OnControlRequest?.Invoke(node, value, token) ?? Task.CompletedTask;
        }
        public async Task<IReadOnlyList<DataValue>> ReadAsync(OpcUaNodeSet nodes, CancellationToken token)
        {
            Reads++; LastNodes = nodes;
            if (FailReads) throw new IOException("read failure");
            if (BlockReads) { ReadStarted.TrySetResult(); await (ReleaseRead?.Task ?? Task.Delay(Timeout.InfiniteTimeSpan, token)).WaitAsync(token); }
            token.ThrowIfCancellationRequested();
            var optionalCount = nodes.Optional?.Fields.Count() ?? 0;
            return InitialValues.Length == 20 && optionalCount > 0
                ? [.. InitialValues, .. nodes.Optional!.Fields.Select(field => InitialOptionalValues.TryGetValue(field.Field, out var value)
                    ? value : new DataValue(StatusCodes.BadWaitingForInitialData))]
                : InitialValues;
        }
        public ValueTask DisposeAsync() { Disposed++; DisposalOrder.Add("session"); return ValueTask.CompletedTask; }
    }
}
