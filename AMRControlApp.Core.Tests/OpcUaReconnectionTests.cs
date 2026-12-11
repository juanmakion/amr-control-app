using System.Collections.Concurrent;
using System.Threading.Channels;
using KionController.Core.Connections;
using KionController.Core.Connections.OpcUa;
using KionController.Core.Services;
using Opc.Ua;
using Opc.Ua.Client;

namespace KionController.Core.Tests;

public class OpcUaReconnectionTests
{
    private static ConnectionSettings Settings() => new("unused")
    {
        Type = ControllerConnectionType.OpcUa,
        OpcUaAllowUnsecuredEndpoint = true,
        OpcUaEndpointUrl = "opc.tcp://localhost:4840",
        OpcUaConnectionTimeout = TimeSpan.FromSeconds(5)
    };

    [Fact]
    public async Task Concurrent_health_failures_start_only_one_recovery_and_respect_base_delay()
    {
        var first = new SessionDouble("first");
        var second = new SessionDouble("second");
        var opener = new Opener(first, second);
        var delay = new ControlledDelay();
        await using var connection = new OpcUaControllerConnection(Settings(), opener.OpenAsync, delay.WaitAsync);
        await connection.ConnectAsync();
        await connection.ReceiveAsync();
        await Task.WhenAll(Enumerable.Range(0, 20).Select(i => Task.Run(i % 2 == 0 ? first.Lose : first.FailSubscription)));
        Assert.Equal(ControllerConnectionState.Reconnecting, connection.State);
        Assert.False(connection.IsConnected);
        var retry = await delay.NextAsync();
        Assert.Equal(TimeSpan.FromSeconds(1), retry.Duration);
        Assert.Equal(1, opener.Attempts);
        Assert.Equal(1, delay.Requests);
        Assert.Equal(new[] { "subscription", "session" }, first.DisposalOrder);
        retry.Release();
        var snapshot = Assert.IsType<ControllerTelemetry>(await connection.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(2, opener.Attempts);
        Assert.Equal(1, opener.MaxConcurrent);
        Assert.Equal(ControllerConnectionState.Connected, connection.State);
        Assert.Equal(12f, snapshot.ActualLinearVelocity);
        Assert.Equal(1, second.Subscriptions);
    }

    [Fact]
    public async Task Backoff_is_1_2_4_8_8_and_resets_after_success()
    {
        var first = new SessionDouble("first");
        var recovered = new SessionDouble("recovered");
        var opener = new Opener(first);
        for (var i = 0; i < 4; i++) opener.AddFailure();
        opener.Add(recovered);
        var delay = new ControlledDelay();
        await using var connection = new OpcUaControllerConnection(Settings(), opener.OpenAsync, delay.WaitAsync);
        await connection.ConnectAsync();
        await connection.ReceiveAsync();
        first.Lose();
        foreach (var seconds in new[] { 1, 2, 4, 8, 8 })
        {
            var retry = await delay.NextAsync();
            Assert.Equal(TimeSpan.FromSeconds(seconds), retry.Duration);
            Assert.Equal(ControllerConnectionState.Reconnecting, connection.State);
            retry.Release();
        }
        await connection.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(6, opener.Attempts);
        recovered.Lose();
        Assert.Equal(TimeSpan.FromSeconds(1), (await delay.NextAsync()).Duration);
        Assert.Equal(6, opener.Attempts);
        Assert.Equal(1, opener.MaxConcurrent);
    }

    [Fact]
    public async Task Configured_base_and_cap_are_used()
    {
        var first = new SessionDouble("first");
        var opener = new Opener(first);
        for (var i = 0; i < 3; i++) opener.AddFailure();
        var delay = new ControlledDelay();
        await using var connection = new OpcUaControllerConnection(Settings() with
        {
            OpcUaReconnectDelay = TimeSpan.FromMilliseconds(250),
            OpcUaMaxReconnectDelay = TimeSpan.FromMilliseconds(750)
        }, opener.OpenAsync, delay.WaitAsync);
        await connection.ConnectAsync();
        first.Lose();
        foreach (var milliseconds in new[] { 250, 500, 750 })
        {
            var retry = await delay.NextAsync();
            Assert.Equal(TimeSpan.FromMilliseconds(milliseconds), retry.Duration);
            retry.Release();
        }
        Assert.Equal(TimeSpan.FromMilliseconds(750), (await delay.NextAsync()).Duration);
    }

    [Fact]
    public async Task Recovery_rebrowses_all_nodes_creates_new_subscription_and_reads_new_snapshot()
    {
        var first = new SessionDouble("first") { Velocity = 7, Height = 8, Connected = true };
        var second = new SessionDouble("new-download")
        {
            Velocity = 31, Height = 42, Connected = false,
            RemoteState = OpcUaRemoteTestData.State with { ControlOwner = 2, RemoteFault = true }
        };
        var opener = new Opener(first, second);
        var delay = new ControlledDelay();
        await using var connection = new OpcUaControllerConnection(Settings(), opener.OpenAsync, delay.WaitAsync);
        await connection.ConnectAsync();
        await connection.ReceiveAsync();
        first.Lose();
        (await delay.NextAsync()).Release();
        var snapshot = Assert.IsType<ControllerTelemetry>(await connection.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal((false, 31f, 42f), (snapshot.PlcConnected, snapshot.ActualLinearVelocity, snapshot.LifterActualHeightMm));
        Assert.Equal(new[] { new NodeId("ServerInterfaces", 3), second.TelemetryId, second.Id("Communication"),
            second.Id("AMRSystemSimulated"), second.Id("Kinematics"), second.Id("Carrier0"), second.RemoteId,
            second.RemoteNodeId("AMRSystemRemote"), second.RemoteNodeId("Status"), second.RemoteNodeId("Config"),
            second.RemoteNodeId("KinematicsLimits"), second.RemoteNodeId("Communication"), second.RemoteNodeId("JoystickCommunication"),
            new NodeId("ServerInterfaces", 3), second.RemoteId, second.RemoteNodeId("JoystickCommunication"),
            second.RemoteNodeId("SetpointsRemote"), second.RemoteNodeId("SetpointKinematics") }, second.Browsed);
        Assert.Equal(new OpcUaNodeSet(second.Id("Ok"), second.Id("ActualLinearVelocity"), second.Id("LifterActualHeight"),
            OpcUaRemoteTestData.Nodes(second.RemoteNodeId)), second.Nodes);
        Assert.Equal(second.RemoteState, snapshot.RemoteControl);
        Assert.Equal(((short)250, (short)-500), (snapshot.RemoteLinearSpeed, snapshot.RemoteAngularSpeed));
        Assert.Equal(OpcUaRemoteTestData.Limits, snapshot.KinematicLimits);
        Assert.False(snapshot.JoystickOk);
        Assert.NotEqual(first.RemoteState, snapshot.RemoteControl);
        Assert.NotEqual(first.Nodes!.Remote, second.Nodes!.Remote);
        Assert.NotEqual(first.Nodes, second.Nodes);
        Assert.NotSame(first.Subscription, second.Subscription);
        Assert.Equal(1, first.Reads);
        Assert.Equal(1, second.Reads);
        Assert.Equal(1, second.Subscriptions);
        Assert.Equal(new[] { "subscription", "session" }, first.DisposalOrder);
    }

    [Theory]
    [InlineData("open")]
    [InlineData("browse")]
    [InlineData("remote-browse")]
    [InlineData("subscription")]
    [InlineData("read")]
    public async Task Connected_is_not_reported_until_every_initialization_stage_completes(string stage)
    {
        var first = new SessionDouble("first");
        var second = new SessionDouble("second") { BlockStage = stage };
        var opener = new Opener(first);
        if (stage == "open") opener.AddBlocked(second);
        else opener.Add(second);
        var delay = new ControlledDelay();
        await using var connection = new OpcUaControllerConnection(Settings(), opener.OpenAsync, delay.WaitAsync);
        await connection.ConnectAsync();
        await connection.ReceiveAsync();
        first.Lose();
        (await delay.NextAsync()).Release();
        await second.StageStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(ControllerConnectionState.Reconnecting, connection.State);
        var receive = connection.ReceiveAsync();
        Assert.False(receive.IsCompleted);
        second.ReleaseStage.TrySetResult();
        var snapshot = Assert.IsType<ControllerTelemetry>(await receive.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(12f, snapshot.ActualLinearVelocity);
        Assert.Equal(ControllerConnectionState.Connected, connection.State);
    }

    [Fact]
    public async Task Disconnect_during_backoff_cancels_delay_and_no_new_attempt_is_started()
    {
        var first = new SessionDouble("first");
        var opener = new Opener(first);
        var delay = new ControlledDelay();
        await using var connection = new OpcUaControllerConnection(Settings(), opener.OpenAsync, delay.WaitAsync);
        await connection.ConnectAsync();
        await connection.ReceiveAsync();
        first.Lose();
        var retry = await delay.NextAsync();
        var receive = connection.ReceiveAsync();
        await connection.DisconnectAsync();
        Assert.True(retry.Token.IsCancellationRequested);
        retry.Release();
        first.Lose();
        first.FailSubscription();
        await connection.DisconnectAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => receive);
        Assert.Equal(1, opener.Attempts);
        Assert.Equal(ControllerConnectionState.Disconnected, connection.State);
        Assert.Equal(0, delay.Active);
    }

    [Theory]
    [InlineData("open")]
    [InlineData("read")]
    public async Task Disconnect_during_reconnect_attempt_cancels_and_joins_worker(string stage)
    {
        var first = new SessionDouble("first");
        var second = new SessionDouble("second") { BlockStage = stage };
        var opener = new Opener(first);
        if (stage == "open") opener.AddBlocked(second);
        else opener.Add(second);
        var delay = new ControlledDelay();
        await using var connection = new OpcUaControllerConnection(Settings(), opener.OpenAsync, delay.WaitAsync);
        await connection.ConnectAsync();
        first.Lose();
        (await delay.NextAsync()).Release();
        await second.StageStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await connection.DisconnectAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(second.StageToken.IsCancellationRequested);
        second.ReleaseStage.TrySetResult();
        second.Lose();
        Assert.Equal(2, opener.Attempts);
        Assert.Equal(0, opener.Concurrent);
        Assert.Equal(ControllerConnectionState.Disconnected, connection.State);
        Assert.Equal(stage == "read" ? 1 : 0, second.Disposed);
        Assert.Equal(1, delay.Requests);
    }

    [Fact]
    public async Task Late_old_callbacks_cannot_change_new_state_or_snapshot()
    {
        var first = new SessionDouble("first");
        var second = new SessionDouble("second") { Velocity = 77, Height = 88 };
        var opener = new Opener(first, second);
        var delay = new ControlledDelay();
        await using var connection = new OpcUaControllerConnection(Settings(), opener.OpenAsync, delay.WaitAsync);
        await connection.ConnectAsync();
        await connection.ReceiveAsync();
        first.Lose();
        (await delay.NextAsync()).Release();
        await connection.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(5));
        first.Lose();
        first.FailSubscription();
        first.Change(OpcUaField.ActualLinearVelocity, 0f);
        second.Change(OpcUaField.LifterActualHeight, 99f);
        var telemetry = Assert.IsType<ControllerTelemetry>(await connection.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal((true, 77f, 99f), (telemetry.PlcConnected, telemetry.ActualLinearVelocity, telemetry.LifterActualHeightMm));
        Assert.Equal(ControllerConnectionState.Connected, connection.State);
        Assert.Equal(1, delay.Requests);
    }

    [Fact]
    public async Task Service_preserves_stale_values_and_forwards_reconnecting_until_new_snapshot()
    {
        var first = new SessionDouble("first") { Velocity = 15, Height = 16, Connected = true };
        var second = new SessionDouble("second") { Velocity = 21, Height = 22, Connected = false };
        var opener = new Opener(first, second);
        var delay = new ControlledDelay();
        var connection = new OpcUaControllerConnection(Settings(), opener.OpenAsync, delay.WaitAsync);
        await using var service = new ControllerService(new Factory(connection));
        var telemetry = Channel.CreateUnbounded<ControllerTelemetry>();
        service.ControllerTelemetryReceived += value => telemetry.Writer.TryWrite(value);
        await service.ConnectAsync(Settings());
        var initial = await telemetry.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        first.Lose();
        var retry = await delay.NextAsync();
        Assert.Equal(LinkState.Reconnecting, service.State);
        Assert.Equal(initial, service.LastControllerTelemetry);
        Assert.Equal((true, 15f, 16f), (initial.PlcConnected, initial.ActualLinearVelocity, initial.LifterActualHeightMm));
        Assert.False(telemetry.Reader.TryRead(out _));
        Assert.False(service.SupportsDriveCommands);
        retry.Release();
        var fresh = await telemetry.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal((false, 21f, 22f), (fresh.PlcConnected, fresh.ActualLinearVelocity, fresh.LifterActualHeightMm));
        Assert.Equal(fresh, service.LastControllerTelemetry);
        Assert.Equal(LinkState.Connected, service.State);
        await service.DisconnectAsync();
        first.Lose();
        second.Lose();
        Assert.Equal(LinkState.Disconnected, service.State);
        Assert.Equal(2, opener.Attempts);
    }

    [Fact]
    public async Task Reconnect_drops_old_metadata_when_new_session_does_not_publish_nodes()
    {
        var first = new OpcUaConnectionTests.FakeSession();
        first.InitialOptionalValues[OpcUaField.BrandCode] = new DataValue(Variant.From((short)1));
        first.InitialOptionalValues[OpcUaField.Model] = new DataValue(Variant.From("old"));
        first.InitialOptionalValues[OpcUaField.SerialNumber] = new DataValue(Variant.From("old-serial"));
        first.InitialOptionalValues[OpcUaField.BatterySoc] = new DataValue(Variant.From((short)80));
        var second = new OpcUaConnectionTests.FakeSession { RemoteIdentificationChildren = [], RemoteBatteryChildren = [] };
        var sessions = new Queue<IOpcUaSession>([first, second]);
        var delay = new ControlledDelay();
        var connection = new OpcUaControllerConnection(Settings(), (_, _) => Task.FromResult(sessions.Dequeue()), delay.WaitAsync);
        await using var service = new ControllerService(new Factory(connection));
        var telemetry = Channel.CreateUnbounded<ControllerTelemetry>();
        service.ControllerTelemetryReceived += value => telemetry.Writer.TryWrite(value);
        await service.ConnectAsync(Settings());
        var initial = await telemetry.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(((short)1, "old", "old-serial", 80d),
            (initial.BrandCode, initial.Model, initial.SerialNumber, initial.BatteryPercent));
        first.Lose();
        var retry = await delay.NextAsync();
        Assert.Null(service.LastControllerTelemetry!.Model);
        retry.Release();
        var fresh = await telemetry.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Null(fresh.BrandCode);
        Assert.Null(fresh.Model);
        Assert.Null(fresh.SerialNumber);
        Assert.Null(fresh.BatteryPercent);
        Assert.Null(service.LastControllerTelemetry!.Model);
        Assert.Null(service.LastControllerTelemetry.BatteryPercent);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Failed_reinitialization_is_disposed_and_next_attempt_uses_fresh_nodes(bool missingRemote)
    {
        var first = new SessionDouble("first");
        var invalid = new SessionDouble("invalid") { MissingHeight = !missingRemote, MissingRemote = missingRemote };
        var recovered = new SessionDouble("recovered");
        var opener = new Opener(first, invalid, recovered);
        var delay = new ControlledDelay();
        await using var connection = new OpcUaControllerConnection(Settings(), opener.OpenAsync, delay.WaitAsync);
        await connection.ConnectAsync();
        first.Lose();
        (await delay.NextAsync()).Release();
        var retry = await delay.NextAsync();
        Assert.Equal(1, invalid.Disposed);
        Assert.Equal(0, invalid.Subscriptions);
        Assert.Equal(TimeSpan.FromSeconds(2), retry.Duration);
        retry.Release();
        await connection.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(recovered.Id("LifterActualHeight"), recovered.Nodes!.LifterActualHeight);
        Assert.Equal(ControllerConnectionState.Connected, connection.State);
    }

    [Theory]
    [InlineData(PublishStateChangedMask.Timeout, true)]
    [InlineData(PublishStateChangedMask.SessionNotConnected, true)]
    [InlineData(PublishStateChangedMask.KeepAlive, false)]
    [InlineData(PublishStateChangedMask.Recovered, false)]
    public void Native_publish_health_is_independent_of_variable_changes(PublishStateChangedMask status, bool failed) =>
        Assert.Equal(failed, SdkOpcUaSubscription.IsPublishFailure(status));

    [Fact]
    public async Task Unreachable_old_subscription_does_not_prevent_fresh_session_recovery()
    {
        var first = new SessionDouble("first") { FailSubscriptionDisposal = true };
        var recovered = new SessionDouble("recovered");
        var opener = new Opener(first, recovered);
        var delay = new ControlledDelay();
        await using var connection = new OpcUaControllerConnection(Settings(), opener.OpenAsync, delay.WaitAsync);
        await connection.ConnectAsync();
        first.Lose();
        var retry = await delay.NextAsync();
        Assert.Equal(new[] { "subscription", "session" }, first.DisposalOrder);
        retry.Release();
        await connection.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(ControllerConnectionState.Connected, connection.State);
        Assert.Equal(1, recovered.Subscriptions);
        Assert.Equal(1, first.Disposed);
    }

    [Fact]
    public async Task Service_reports_faulted_on_initial_opc_ua_failure()
    {
        var opener = new Opener();
        opener.AddFailure();
        var connection = new OpcUaControllerConnection(Settings(), opener.OpenAsync);
        await using var service = new ControllerService(new Factory(connection));
        await Assert.ThrowsAsync<IOException>(() => service.ConnectAsync(Settings()));
        Assert.Equal(LinkState.Faulted, service.State);
        Assert.Equal(1, opener.Attempts);
        Assert.Null(service.LastControllerTelemetry);
        await service.DisconnectAsync();
        Assert.Equal(LinkState.Disconnected, service.State);
    }

    [Fact]
    public async Task Invalid_retry_configuration_fails_before_opening_a_session()
    {
        var opener = new Opener();
        await using var connection = new OpcUaControllerConnection(Settings() with
        {
            OpcUaReconnectDelay = TimeSpan.FromSeconds(9)
        }, opener.OpenAsync);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => connection.ConnectAsync());
        Assert.Equal(ControllerConnectionState.Faulted, connection.State);
        Assert.Equal(0, opener.Attempts);
    }

    private sealed class Factory(IControllerConnection connection) : IControllerConnectionFactory
    {
        public IControllerConnection Create(ConnectionSettings settings) => connection;
    }

    private sealed class ControlledDelay
    {
        private readonly Channel<Request> _requests = Channel.CreateUnbounded<Request>();
        private int _count, _active;
        public int Requests => Volatile.Read(ref _count);
        public int Active => Volatile.Read(ref _active);
        public async Task WaitAsync(TimeSpan duration, CancellationToken token)
        {
            Interlocked.Increment(ref _count);
            Interlocked.Increment(ref _active);
            var request = new Request(duration, token);
            _requests.Writer.TryWrite(request);
            try { await request.Completion.Task.WaitAsync(token); }
            finally { Interlocked.Decrement(ref _active); }
        }
        public async Task<Request> NextAsync() => await _requests.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        public sealed class Request(TimeSpan duration, CancellationToken token)
        {
            public TimeSpan Duration { get; } = duration;
            public CancellationToken Token { get; } = token;
            public TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public void Release() => Completion.TrySetResult();
        }
    }

    private sealed class Opener(params SessionDouble[] sessions)
    {
        private readonly ConcurrentQueue<Func<CancellationToken, Task<IOpcUaSession>>> _opens = new(sessions.Select<SessionDouble, Func<CancellationToken, Task<IOpcUaSession>>>(session => _ => Task.FromResult<IOpcUaSession>(session)));
        private readonly object _metrics = new();
        private int _attempts, _concurrent, _max;
        public int Attempts { get { lock (_metrics) return _attempts; } }
        public int Concurrent { get { lock (_metrics) return _concurrent; } }
        public int MaxConcurrent { get { lock (_metrics) return _max; } }
        public void Add(SessionDouble session) => _opens.Enqueue(_ => Task.FromResult<IOpcUaSession>(session));
        public void AddFailure() => _opens.Enqueue(_ => throw new IOException("Server unavailable."));
        public void AddBlocked(SessionDouble session) => _opens.Enqueue(async token => { await session.WaitStageAsync("open", token); return session; });
        public async Task<IOpcUaSession> OpenAsync(ConnectionSettings settings, CancellationToken token)
        {
            lock (_metrics) { _attempts++; _concurrent++; _max = Math.Max(_concurrent, _max); }
            try
            {
                token.ThrowIfCancellationRequested();
                if (!_opens.TryDequeue(out var open)) throw new InvalidOperationException("Unexpected extra session attempt.");
                return await open(token);
            }
            finally { lock (_metrics) _concurrent--; }
        }
    }

    private sealed class SessionDouble(string name) : IOpcUaSession
    {
        public NamespaceTable NamespaceUris { get; } = new();
        public NodeId TelemetryId => Id("AMRSimulation");
        public NodeId RemoteId => Id("AMRRemoteControl");
        public NodeId Id(string field) => new($"{name}-{field}", 4);
        public NodeId RemoteNodeId(string field) => new($"{name}-remote-{field}", 5);
        public bool Connected { get; init; } = true;
        public float Velocity { get; init; } = 12;
        public float Height { get; init; } = 23;
        public ControllerRemoteControlState RemoteState { get; init; } = OpcUaRemoteTestData.State;
        public bool MissingHeight { get; init; }
        public bool MissingRemote { get; init; }
        public bool FailSubscriptionDisposal { get; init; }
        public string? BlockStage { get; init; }
        public TaskCompletionSource StageStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseStage { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CancellationToken StageToken { get; private set; }
        public List<NodeId> Browsed { get; } = [];
        public int Subscriptions { get; private set; }
        public int Reads { get; private set; }
        public int Disposed { get; private set; }
        public OpcUaNodeSet? Nodes { get; private set; }
        public IOpcUaSubscription? Subscription { get; private set; }
        public List<string> DisposalOrder { get; } = [];
        private Action? _lost, _oldLost, _subscriptionLost;
        private Action<OpcUaField, DataValue>? _changed;
        public event Action? Lost { add { _lost += value; _oldLost = _lost; } remove { _lost -= value; } }
        public void Lose() => (_lost ?? _oldLost)?.Invoke();
        public void FailSubscription() => _subscriptionLost?.Invoke();
        public void Change(OpcUaField field, float value) => _changed?.Invoke(field, new DataValue(Variant.From(value)));
        public async Task WaitStageAsync(string stage, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (BlockStage != stage) return;
            StageToken = token;
            StageStarted.TrySetResult();
            await ReleaseStage.Task.WaitAsync(token);
        }
        public async Task<IReadOnlyList<ReferenceDescription>> BrowseAsync(NodeId node, CancellationToken token)
        {
            Browsed.Add(node);
            await WaitStageAsync("browse", token);
            if (node == new NodeId("ServerInterfaces", 3)) return MissingRemote ? [Reference("AMRSimulation")] :
                [Reference("AMRSimulation"), Reference("AMRRemoteControl")];
            if (node == RemoteNodeId("Communication"))
                return OpcUaRemoteTestData.Names.Append("Heartbeat").Where(OpcUaRemoteTestData.IsCommunication).Select(field => new ReferenceDescription
                { BrowseName = new QualifiedName(field, 5), NodeId = RemoteNodeId(field) }).ToArray();
            if (node == RemoteNodeId("AMRSystemRemote")) return [new ReferenceDescription { BrowseName = new QualifiedName("Status", 5), NodeId = RemoteNodeId("Status") }, new ReferenceDescription { BrowseName = new QualifiedName("Config", 5), NodeId = RemoteNodeId("Config") }];
            if (node == RemoteNodeId("Config")) return [new ReferenceDescription { BrowseName = new QualifiedName("KinematicsLimits", 5), NodeId = RemoteNodeId("KinematicsLimits") }];
            if (node == RemoteNodeId("KinematicsLimits")) return OpcUaRemoteTestData.Names.Where(OpcUaRemoteTestData.IsLimit).Select(field => new ReferenceDescription { BrowseName = new QualifiedName(field, 5), NodeId = RemoteNodeId(field) }).ToArray();
            if (node == RemoteNodeId("Status")) return [new ReferenceDescription { BrowseName = new QualifiedName("OperationMode", 5), NodeId = RemoteNodeId("OperatingMode") }];
            if (node == RemoteNodeId("JoystickCommunication"))
                return OpcUaRemoteTestData.Names.Append("JoystickHeartbeat").Where(OpcUaRemoteTestData.IsJoystick).Select(field => new ReferenceDescription
                { BrowseName = new QualifiedName(OpcUaRemoteTestData.BrowseName(field), 5), NodeId = RemoteNodeId(field) }).ToArray();
            if (node == RemoteNodeId("SetpointsRemote"))
                return [new ReferenceDescription { BrowseName = new QualifiedName("Kinematics", 5), NodeId = RemoteNodeId("SetpointKinematics") }];
            if (node == RemoteNodeId("SetpointKinematics"))
                return new[] { "LinearSpeed", "AngularSpeed", "HasLinearSpeed", "HasAngularSpeed" }.Select(field => new ReferenceDescription
                { BrowseName = new QualifiedName(field, 5), NodeId = RemoteNodeId("Setpoint" + field) }).ToArray();
            if (node == RemoteId)
            {
                await WaitStageAsync("remote-browse", token);
                return OpcUaRemoteTestData.Names.Append("Heartbeat").Append("ACAControlRequest").Where(x => !OpcUaRemoteTestData.IsCommunication(x) && !OpcUaRemoteTestData.IsJoystick(x) && x != "OperatingMode" && !OpcUaRemoteTestData.IsLimit(x)).Append("AMRSystemRemote").Append("Communication").Append("JoystickCommunication").Append("SetpointsRemote").Append("ACADeadman").Select(field => new ReferenceDescription
                { BrowseName = new QualifiedName(field, 5), NodeId = RemoteNodeId(field) }).ToArray();
            }
            if (node == Id("Communication")) return [Reference("Ok")];
            if (node == Id("AMRSystemSimulated")) return [Reference("Kinematics"), Reference("Carrier0")];
            if (node == Id("Kinematics")) return [Reference("LinearSpeed", "ActualLinearVelocity")];
            if (node == Id("Carrier0")) return MissingHeight ? [] : [Reference("Position", "LifterActualHeight")];
            Assert.Equal(TelemetryId, node);
            return [Reference("Communication"), Reference("AMRSystemSimulated")];
        }
        private ReferenceDescription Reference(string field, string? idName = null) => new() { BrowseName = new QualifiedName(field, 4), NodeId = Id(idName ?? field) };
        public async Task<IOpcUaSubscription> SubscribeAsync(OpcUaNodeSet nodes, ConnectionSettings settings,
            Action<OpcUaField, DataValue> changed, Action lost, CancellationToken token)
        {
            await WaitStageAsync("subscription", token);
            Nodes = nodes;
            Subscriptions++;
            _changed = changed;
            _subscriptionLost = lost;
            return Subscription = new SubscriptionDouble(this);
        }
        public Task WriteHeartbeatAsync(NodeId node, int value, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        }
        public Task WriteControlRequestAsync(NodeId node, bool value, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        }
        public Task<DataValue> ReadCommandValueAsync(NodeId node, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var value = node == RemoteNodeId("ACADeadman") || node == RemoteNodeId("SetpointHasLinearSpeed") || node == RemoteNodeId("SetpointHasAngularSpeed")
                ? new DataValue(Variant.From(false)) : new DataValue(Variant.From(0));
            return Task.FromResult(value);
        }
        public Task WriteCommandValueAsync(NodeId node, Variant value, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        }
        public async Task<IReadOnlyList<DataValue>> ReadAsync(OpcUaNodeSet nodes, CancellationToken token)
        {
            Reads++;
            await WaitStageAsync("read", token);
            Assert.Equal(Nodes, nodes);
            return [new DataValue(Variant.From(Connected)), new DataValue(Variant.From(Velocity)), new DataValue(Variant.From(Height)),
                .. OpcUaRemoteTestData.Values(RemoteState)];
        }
        public ValueTask DisposeAsync() { Disposed++; DisposalOrder.Add("session"); return ValueTask.CompletedTask; }
        private sealed class SubscriptionDouble(SessionDouble session) : IOpcUaSubscription
        {
            public ValueTask DisposeAsync()
            {
                session.DisposalOrder.Add("subscription");
                if (session.FailSubscriptionDisposal) throw new IOException("Server unavailable during delete.");
                return ValueTask.CompletedTask;
            }
        }
    }
}
