using KionController.Core.Connections;
using KionController.Core.Connections.OpcUa;
using KionController.Core.Services;
using Opc.Ua;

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
        bool v => Variant.From(v), int v => Variant.From(v), float v => Variant.From(v),
        double v => Variant.From(v), string v => Variant.From(v), _ => throw new ArgumentException()
    });
    private static DataValue[] Values(object connected, object velocity, object height) =>
        [Value(connected), Value(velocity), Value(height)];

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
        Assert.Contains("Connected", Assert.Throws<InvalidDataException>(() => OpcUaMapping.Convert(Values(input, 1f, 2f))).Message);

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
        Assert.Contains("ActualLinearVelocity", Assert.Throws<InvalidDataException>(() => OpcUaMapping.Convert(Values(true, input, 0f))).Message);

    [Fact]
    public void Uncertain_or_bad_status_is_rejected()
    {
        var values = Values(true, 1f, 2f);
        values[2] = values[2].WithStatus(StatusCodes.Uncertain);
        Assert.Contains("LifterActualHeight", Assert.Throws<InvalidDataException>(() => OpcUaMapping.Convert(values)).Message);
    }

    [Fact]
    public async Task Missing_simulation_is_descriptive_and_cleans_up()
    {
        var fake = new FakeSession { Root = [] };
        await using var connection = new OpcUaControllerConnection(Settings(), (_, _) => Task.FromResult<IOpcUaSession>(fake));
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => connection.ConnectAsync());
        Assert.Contains("AMRSimulation", error.Message);
        Assert.Equal(1, fake.Disposed);
        Assert.Equal(ControllerConnectionState.Faulted, connection.State);
    }

    [Theory]
    [InlineData("Connected")]
    [InlineData("ActualLinearVelocity")]
    [InlineData("LifterActualHeight")]
    public async Task Missing_required_node_names_the_node(string missing)
    {
        var fake = new FakeSession();
        fake.Children = fake.Children.Where(x => x.BrowseName.Name != missing).ToArray();
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => OpcUaMapping.ResolveAsync(fake, CancellationToken.None));
        Assert.Contains(missing, error.Message);
    }

    [Fact]
    public async Task Duplicate_name_is_ambiguous()
    {
        var fake = new FakeSession();
        fake.Children = [.. fake.Children, fake.Children[0]];
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => OpcUaMapping.ResolveAsync(fake, CancellationToken.None));
        Assert.Contains("ambiguous", error.Message);
        Assert.Contains("Connected", error.Message);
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
        fake.Children[0].NodeId = new ExpandedNodeId("dynamic-id", "urn:test:dynamic", 0);
        var nodes = await OpcUaMapping.ResolveAsync(fake, CancellationToken.None);
        Assert.Equal(new NodeId("dynamic-id", index), nodes.Connected);
    }

    [Fact]
    public async Task Resolves_names_from_session_and_reads_cached_then_polled_values()
    {
        var fake = new FakeSession();
        await using var connection = new OpcUaControllerConnection(Settings(), (_, _) => Task.FromResult<IOpcUaSession>(fake));
        await connection.ConnectAsync();
        Assert.Equal(1, fake.Reads);
        var first = Assert.IsType<ControllerTelemetry>(await connection.ReceiveAsync());
        Assert.True(first.PlcConnected);
        Assert.Equal(3.5f, first.ActualLinearVelocity);
        Assert.Equal(4.5f, first.LifterActualHeightMm);
        Assert.Equal(1, fake.Reads);
        await connection.ReceiveAsync();
        Assert.Equal(2, fake.Reads);
        Assert.Equal(new NodeId("node-Connected", 2), fake.LastNodes!.Connected);
    }

    [Fact]
    public async Task Unsupported_send_and_idempotent_disconnect()
    {
        var fake = new FakeSession();
        await using var connection = new OpcUaControllerConnection(Settings(), (_, _) => Task.FromResult<IOpcUaSession>(fake));
        Assert.False(connection.SupportsDriveCommands);
        var error = await Assert.ThrowsAsync<NotSupportedException>(() => connection.SendCommandAsync(default));
        Assert.Equal("OPC UA drive commands are not implemented yet.", error.Message);
        await connection.ConnectAsync();
        await connection.DisconnectAsync();
        await connection.DisconnectAsync();
        Assert.Equal(1, fake.Disposed);
        Assert.Equal(ControllerConnectionState.Disconnected, connection.State);
    }

    [Fact]
    public async Task Disconnect_cancels_active_receive_and_prevents_late_failure_state()
    {
        var fake = new FakeSession();
        await using var connection = new OpcUaControllerConnection(Settings(), (_, _) => Task.FromResult<IOpcUaSession>(fake));
        var states = new List<ControllerConnectionState>();
        connection.StateChanged += states.Add;
        await connection.ConnectAsync();
        await connection.ReceiveAsync();
        fake.BlockReads = true;
        var read = connection.ReceiveAsync();
        await fake.ReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await connection.DisconnectAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read);
        Assert.Equal(ControllerConnectionState.Disconnected, connection.State);
        Assert.Equal(1, fake.Disposed);
        Assert.DoesNotContain(ControllerConnectionState.Lost, states);
    }

    [Fact]
    public async Task Read_timeout_marks_lost_and_rejects_a_second_receiver()
    {
        var fake = new FakeSession();
        await using var connection = new OpcUaControllerConnection(Settings() with { OpcUaConnectionTimeout = TimeSpan.FromMilliseconds(100) }, (_, _) => Task.FromResult<IOpcUaSession>(fake));
        await connection.ConnectAsync();
        await connection.ReceiveAsync();
        fake.BlockReads = true;
        var read = connection.ReceiveAsync();
        await fake.ReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await Assert.ThrowsAsync<InvalidOperationException>(() => connection.ReceiveAsync());
        await Assert.ThrowsAsync<TimeoutException>(() => read);
        Assert.Equal(ControllerConnectionState.Lost, connection.State);
    }

    [Fact]
    public async Task Read_failure_marks_lost_and_disconnect_disposes()
    {
        var fake = new FakeSession();
        await using var connection = new OpcUaControllerConnection(Settings(), (_, _) => Task.FromResult<IOpcUaSession>(fake));
        await connection.ConnectAsync();
        await connection.ReceiveAsync();
        fake.FailReads = true;
        await Assert.ThrowsAsync<IOException>(() => connection.ReceiveAsync());
        Assert.Equal(ControllerConnectionState.Lost, connection.State);
        await connection.DisconnectAsync();
        Assert.Equal(1, fake.Disposed);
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

    private sealed class FakeSession : IOpcUaSession
    {
        public NamespaceTable NamespaceUris { get; } = new();
        public ReferenceDescription[] Root { get; set; } = [Reference("AMRSimulation")];
        public ReferenceDescription[] Children { get; set; } = [Reference("Connected"), Reference("ActualLinearVelocity"), Reference("LifterActualHeight")];
        public int Reads { get; private set; }
        public int Disposed { get; private set; }
        public bool BlockReads { get; set; }
        public bool FailReads { get; set; }
        public OpcUaNodeSet? LastNodes { get; private set; }
        public TaskCompletionSource ReadStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private static ReferenceDescription Reference(string name) => new() { BrowseName = new QualifiedName(name, 2), NodeId = new NodeId("node-" + name, 2) };
        public Task<IReadOnlyList<ReferenceDescription>> BrowseAsync(NodeId node, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            return Task.FromResult<IReadOnlyList<ReferenceDescription>>(node == new NodeId("ServerInterfaces", 3) ? Root : Children);
        }
        public async Task<IReadOnlyList<DataValue>> ReadAsync(OpcUaNodeSet nodes, CancellationToken token)
        {
            Reads++; LastNodes = nodes;
            if (FailReads) throw new IOException("read failure");
            if (BlockReads) { ReadStarted.TrySetResult(); await Task.Delay(Timeout.InfiniteTimeSpan, token); }
            token.ThrowIfCancellationRequested();
            return Values(true, 3.5f, 4.5f);
        }
        public ValueTask DisposeAsync() { Disposed++; return ValueTask.CompletedTask; }
    }
}
