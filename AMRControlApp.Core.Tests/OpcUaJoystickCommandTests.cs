using KionController.Core.Connections;
using KionController.Core.Connections.OpcUa;
using KionController.Core.Services;
using Opc.Ua;
using System.Text.Json;
using System.Threading.Channels;

namespace KionController.Core.Tests;

public class OpcUaJoystickCommandTests
{
    private static ConnectionSettings Settings(string endpoint = "opc.tcp://192.168.100.2:4840", bool enabled = true) => new("unused")
    {
        Type = ControllerConnectionType.OpcUa, OpcUaEndpointUrl = endpoint,
        OpcUaAllowUnsecuredEndpoint = true, EnablePlcSimMotionCommands = enabled
    };

    private sealed class Timer : IJoystickPublisherTimer
    {
        private readonly Channel<bool> _ticks = Channel.CreateUnbounded<bool>();
        public void Tick() => _ticks.Writer.TryWrite(true);
        public ValueTask<bool> WaitAsync(CancellationToken token) => _ticks.Reader.ReadAsync(token);
        public void Dispose() { }
    }

    private sealed class HeartbeatTimer : IHeartbeatTimer
    {
        private readonly Channel<bool> _ticks = Channel.CreateUnbounded<bool>();
        private int _waits;
        public TaskCompletionSource CompletedTick { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Tick() => _ticks.Writer.TryWrite(true);
        public ValueTask<bool> WaitForNextTickAsync(CancellationToken token)
        {
            if (Interlocked.Increment(ref _waits) == 2) CompletedTick.TrySetResult();
            return _ticks.Reader.ReadAsync(token);
        }
        public void Dispose() { }
    }

    private sealed class Factory(IControllerConnection connection) : IControllerConnectionFactory
    {
        public IControllerConnection Create(ConnectionSettings settings) => connection;
    }

    private static OpcUaConnectionTests.FakeSession Session()
    {
        var session = new OpcUaConnectionTests.FakeSession();
        session.AddCommandNodes();
        session.InitialValues = [.. session.InitialValues.Take(3), .. OpcUaRemoteTestData.Values(
            OpcUaRemoteTestData.State with { ACAControlActive = true, RemoteDriveEnabled = true })];
        return session;
    }

    [Fact]
    public void Opt_in_is_not_serialized_or_loaded()
    {
        var json = JsonSerializer.Serialize(Settings());
        Assert.DoesNotContain("EnablePlcSimMotionCommands", json);
        Assert.False(JsonSerializer.Deserialize<ConnectionSettings>("{\"Host\":\"x\",\"EnablePlcSimMotionCommands\":true}")!.EnablePlcSimMotionCommands);
    }

    [Theory]
    [InlineData("opc.tcp://192.168.100.3:4840")]
    [InlineData("opc.tcp://192.168.100.2:4841")]
    [InlineData("opc.tcp://192.168.100.2:4840/path")]
    public async Task Opt_in_with_wrong_endpoint_rejects_connect_before_open(string endpoint)
    {
        var opened = false;
        await using var connection = new OpcUaControllerConnection(Settings(endpoint), (_, _) => { opened = true; throw new Exception(); });
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => connection.ConnectAsync());
        Assert.Contains("Joystick", error.Message);
        Assert.Contains("192.168.100.2:4840", error.Message);
        Assert.False(opened);
    }

    [Theory]
    [InlineData("opc.tcp://192.168.100.2:4840")]
    [InlineData("opc.tcp://192.168.100.3:4840")]
    public async Task No_opt_in_connects_without_motion_writes(string endpoint)
    {
        var session = Session();
        await using var connection = new OpcUaControllerConnection(Settings(endpoint, false), (_, _) => Task.FromResult<IOpcUaSession>(session));
        await connection.ConnectAsync();
        Assert.False(connection.JoystickCommandMode);
        var joystick = (IJoystickCommandConnection)connection;
        Assert.False(joystick.JoystickCommandMode);
        Assert.Throws<InvalidOperationException>(() => joystick.SetJoystickCommand(100, 0, true));
        await Assert.ThrowsAsync<InvalidOperationException>(() => joystick.SetJoystickPageActiveAsync(true));
        Assert.Empty(session.CommandWrites);
    }

    [Fact]
    public async Task Service_reports_gate_error_without_opening_connection()
    {
        var opened = false;
        var connection = new OpcUaControllerConnection(Settings("opc.tcp://192.168.100.3:4840"),
            (_, _) => { opened = true; throw new Exception(); });
        await using var service = new ControllerService(new Factory(connection));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => service.ConnectAsync(Settings("opc.tcp://192.168.100.3:4840")));
        Assert.Contains("192.168.100.2:4840", error.Message);
        Assert.Equal(LinkState.Faulted, service.State);
        Assert.False(opened);
    }

    [Fact]
    public async Task Service_rejects_joystick_opt_in_for_tcp()
    {
        await using var service = new ControllerService();
        var settings = Settings() with { Type = ControllerConnectionType.Tcp };
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => service.ConnectAsync(settings));
        Assert.Contains("OPC UA", error.Message);
        Assert.Equal(LinkState.Disconnected, service.State);
    }

#if !PLCSIM_COMMANDS
    [Fact]
    public async Task Default_build_rejects_opt_in_before_open()
    {
        var opened = false;
        await using var connection = new OpcUaControllerConnection(Settings(), (_, _) => { opened = true; throw new Exception(); });
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => connection.ConnectAsync());
        Assert.Contains("PlcSimCommands build", error.Message);
        Assert.False(opened);
    }
#else
    [Fact]
    public async Task Connect_commits_safe_stop_before_page_without_starting_publisher_loop()
    {
        var session = Session();
        session.CommandValues["ACACommandSequence"] = new DataValue(Variant.From((ushort)42));
        var timersCreated = 0;
        await using var connection = new OpcUaControllerConnection(Settings(), (_, _) => Task.FromResult<IOpcUaSession>(session),
            joystickPublisherFactory: transport => new JoystickCommandPublisher(transport, () => { timersCreated++; return new Timer(); }));
        await connection.ConnectAsync();
        Assert.Equal(ControllerConnectionState.Connected, connection.State);
        var writes = session.CommandWrites.ToArray();
        Assert.Equal(new[] { "ACACommandLinearSpeed", "ACACommandAngularSpeed", "ACADeadman", "ACACommandSequence" }, writes.Select(x => x.Name));
        Assert.Equal(new object[] { (short)0, (short)0, false, (ushort)43 }, writes.Select(x => x.Value));
        Assert.Equal((ushort)43, connection.JoystickCommittedSequence);
        Assert.False(connection.JoystickCommittedDeadman);
        Assert.Equal(0, timersCreated);
        Assert.Throws<InvalidOperationException>(() => connection.SetJoystickCommand(1, 0, true));
        await connection.SetJoystickPageActiveAsync(true);
        Assert.Equal(1, timersCreated);
        Assert.Equal(4, session.CommandWrites.Count);
    }

    [Theory]
    [InlineData("ACACommandLinearSpeed")]
    [InlineData("ACACommandAngularSpeed")]
    [InlineData("ACADeadman")]
    [InlineData("ACACommandSequence")]
    public async Task Connect_fails_closed_when_joystick_node_is_missing(string missing)
    {
        var session = Session();
        session.RemoteChildren = session.RemoteChildren.Where(x => x.BrowseName.Name != missing).ToArray();
        await using var connection = new OpcUaControllerConnection(Settings(), (_, _) => Task.FromResult<IOpcUaSession>(session));
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => connection.ConnectAsync());
        Assert.Contains(missing, error.Message);
        Assert.Equal(ControllerConnectionState.Faulted, connection.State);
        Assert.Empty(session.CommandWrites);
        Assert.Equal(1, session.Disposed);
    }

    [Fact]
    public async Task Reconnect_initializes_stop_without_page_or_publisher_timer()
    {
        var first = Session(); var second = Session();
        second.CommandValues["ACACommandSequence"] = new DataValue(Variant.From(ushort.MaxValue));
        var retry = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sessions = new Queue<IOpcUaSession>([first, second]);
        var timersCreated = 0;
        await using var connection = new OpcUaControllerConnection(Settings(), (_, _) => Task.FromResult(sessions.Dequeue()),
            (_, token) => retry.Task.WaitAsync(token), joystickPublisherFactory:
                transport => new JoystickCommandPublisher(transport, () => { timersCreated++; return new Timer(); }));
        await connection.ConnectAsync();
        first.Lose();
        Assert.Equal(ControllerConnectionState.Reconnecting, connection.State);
        retry.SetResult();
        await WaitUntilAsync(() => connection.State == ControllerConnectionState.Connected);
        var writes = second.CommandWrites.ToArray();
        Assert.Equal(new object[] { (short)0, (short)0, false, (ushort)0 }, writes.Select(x => x.Value));
        Assert.Equal((ushort)0, connection.JoystickCommittedSequence);
        Assert.Equal(0, timersCreated);
        Assert.Throws<InvalidOperationException>(() => connection.SetJoystickCommand(1, 0, true));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Page_activated_during_reconnect_is_restored_unless_deactivated(bool deactivate)
    {
        var first = Session(); var second = Session();
        var sessions = new Queue<IOpcUaSession>([first, second]);
        var retry = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstHeartbeat = new HeartbeatTimer(); var secondHeartbeat = new HeartbeatTimer();
        var heartbeatTimers = new Queue<HeartbeatTimer>([firstHeartbeat, secondHeartbeat]);
        var commandTimer = new Timer();
        var timerCreated = 0;
        await using var connection = new OpcUaControllerConnection(Settings(), (_, _) => Task.FromResult(sessions.Dequeue()),
            (_, token) => retry.Task.WaitAsync(token), () => heartbeatTimers.Dequeue(),
            transport => new JoystickCommandPublisher(transport, () => { timerCreated++; return commandTimer; }));
        await connection.ConnectAsync();
        first.Lose();
        Assert.Equal(ControllerConnectionState.Reconnecting, connection.State);
        var writesBefore = first.CommandWrites.Count;
        await connection.SetJoystickPageActiveAsync(true);
        Assert.Equal(writesBefore, first.CommandWrites.Count);
        Assert.Empty(second.CommandWrites);
        Assert.Equal(0, timerCreated);
        if (deactivate) await connection.SetJoystickPageActiveAsync(false);
        retry.SetResult();
        await WaitUntilAsync(() => connection.State == ControllerConnectionState.Connected);
        Assert.Equal(new object[] { (short)0, (short)0, false, (ushort)1 }, second.CommandWrites.Select(x => x.Value));
        Assert.Equal(deactivate ? 0 : 1, timerCreated);
        Assert.Throws<InvalidOperationException>(() => connection.SetJoystickCommand(1, 0, true));
        secondHeartbeat.Tick();
        await secondHeartbeat.CompletedTick.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await connection.RequestControlAsync();
        Assert.Throws<InvalidOperationException>(() => connection.SetJoystickCommand(1, 0, false));
        if (deactivate) Assert.Throws<InvalidOperationException>(() => connection.SetJoystickCommand(1, 0, true));
        else
        {
            connection.SetJoystickCommand(1, 0, true);
            commandTimer.Tick();
            await WaitUntilAsync(() => connection.JoystickCommittedDeadman);
            Assert.Equal((short)1, second.CommandWrites.ToArray()[4].Value);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Page_registration_racing_reconnect_commit_remains_consistent(bool deactivate)
    {
        var first = Session(); var second = Session();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var unblock = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        second.OnCommandWrite = async (name, _, token) =>
        {
            if (name == "ACACommandSequence") { started.TrySetResult(); await unblock.Task.WaitAsync(token); }
        };
        var sessions = new Queue<IOpcUaSession>([first, second]);
        var timerCreated = 0;
        await using var connection = new OpcUaControllerConnection(Settings(), (_, _) => Task.FromResult(sessions.Dequeue()),
            (_, _) => Task.CompletedTask, joystickPublisherFactory:
                transport => new JoystickCommandPublisher(transport, () => { timerCreated++; return new Timer(); }));
        await connection.ConnectAsync(); first.Lose();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var activate = connection.SetJoystickPageActiveAsync(true);
        Assert.False(activate.IsCompleted);
        Assert.Equal(0, timerCreated);
        unblock.SetResult();
        await activate.WaitAsync(TimeSpan.FromSeconds(5));
        if (deactivate) await connection.SetJoystickPageActiveAsync(false);
        Assert.Equal(ControllerConnectionState.Connected, connection.State);
        Assert.Equal(1, timerCreated);
        Assert.Throws<InvalidOperationException>(() => connection.SetJoystickCommand(1, 0, true));
    }

    [Fact]
    public async Task Page_activation_is_rejected_after_disconnect()
    {
        var session = Session();
        await using var connection = new OpcUaControllerConnection(Settings(), (_, _) => Task.FromResult<IOpcUaSession>(session));
        await connection.ConnectAsync(); await connection.DisconnectAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => connection.SetJoystickPageActiveAsync(true));
    }

    [Fact]
    public async Task Initial_connection_remains_connecting_until_stop_is_committed()
    {
        var session = Session();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var unblock = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.OnCommandWrite = async (name, _, token) =>
        {
            if (name == "ACACommandSequence") { started.TrySetResult(); await unblock.Task.WaitAsync(token); }
        };
        await using var connection = new OpcUaControllerConnection(Settings(), (_, _) => Task.FromResult<IOpcUaSession>(session));
        var connect = connection.ConnectAsync();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(ControllerConnectionState.Connecting, connection.State);
        Assert.False(connect.IsCompleted);
        Assert.Null(connection.JoystickCommittedSequence);
        unblock.SetResult();
        await connect.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(ControllerConnectionState.Connected, connection.State);
        Assert.Equal((ushort)1, connection.JoystickCommittedSequence);
    }

    [Fact]
    public async Task Reconnect_stays_reconnecting_until_initial_stop_is_committed()
    {
        var first = Session(); var second = Session();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var unblock = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        second.OnCommandWrite = async (name, _, token) =>
        {
            if (name == "ACACommandSequence") { started.TrySetResult(); await unblock.Task.WaitAsync(token); }
        };
        var sessions = new Queue<IOpcUaSession>([first, second]);
        await using var connection = new OpcUaControllerConnection(Settings(), (_, _) => Task.FromResult(sessions.Dequeue()),
            (_, _) => Task.CompletedTask);
        await connection.ConnectAsync(); first.Lose();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(ControllerConnectionState.Reconnecting, connection.State);
        Assert.Throws<InvalidOperationException>(() => connection.SetJoystickCommand(1, 0, true));
        unblock.SetResult();
        await WaitUntilAsync(() => connection.State == ControllerConnectionState.Connected);
        Assert.Equal((ushort)1, connection.JoystickCommittedSequence);
    }

    [Fact]
    public async Task Disconnect_cancels_initialization_even_if_write_ignores_cancellation()
    {
        var session = Session();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var late = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.OnCommandWrite = (name, _, _) =>
        {
            if (name == "ACACommandAngularSpeed") { started.TrySetResult(); return late.Task; }
            return Task.CompletedTask;
        };
        await using var connection = new OpcUaControllerConnection(Settings(), (_, _) => Task.FromResult<IOpcUaSession>(session));
        var connect = connection.ConnectAsync();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await connection.DisconnectAsync().WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connect);
        Assert.Equal(ControllerConnectionState.Disconnected, connection.State);
        Assert.Equal(new[] { "ACACommandLinearSpeed", "ACACommandAngularSpeed" }, session.CommandWrites.Select(x => x.Name));
        late.SetResult();
        Assert.Equal(2, session.CommandWrites.Count);
    }

    [Fact]
    public async Task Initial_write_timeout_fails_connection_and_never_issues_overlapping_stop()
    {
        var session = Session();
        var late = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.OnCommandWrite = (name, _, _) => name == "ACACommandAngularSpeed" ? late.Task : Task.CompletedTask;
        await using var connection = new OpcUaControllerConnection(Settings() with { OpcUaConnectionTimeout = TimeSpan.FromMilliseconds(300) },
            (_, _) => Task.FromResult<IOpcUaSession>(session));
        await Assert.ThrowsAnyAsync<Exception>(() => connection.ConnectAsync());
        Assert.Equal(ControllerConnectionState.Faulted, connection.State);
        Assert.Equal(new[] { "ACACommandLinearSpeed", "ACACommandAngularSpeed" }, session.CommandWrites.Select(x => x.Name));
        late.SetResult();
        Assert.Equal(2, session.CommandWrites.Count);
    }

    [Theory]
    [InlineData("ACACommandLinearSpeed")]
    [InlineData("ACACommandAngularSpeed")]
    [InlineData("ACADeadman")]
    [InlineData("ACACommandSequence")]
    public async Task Invalid_command_type_or_quality_fails_before_any_write(string name)
    {
        foreach (var bad in new[] { new DataValue(Variant.From("wrong")), new DataValue(Variant.From(0)), new DataValue(Variant.From(0)).WithStatus(StatusCodes.Bad) })
        {
            var session = Session(); session.CommandValues[name] = bad;
            await using var connection = new OpcUaControllerConnection(Settings(), (_, _) => Task.FromResult<IOpcUaSession>(session));
            var error = await Assert.ThrowsAsync<InvalidDataException>(() => connection.ConnectAsync());
            Assert.Contains(name, error.Message);
            Assert.Same(error, connection.JoystickCommandError);
            Assert.Null(connection.JoystickCommittedSequence);
            Assert.Empty(session.CommandWrites);
        }
    }

    [Fact]
    public async Task Service_requires_new_interaction_after_permission_loss_and_release_stops_first()
    {
        var session = Session();
        var heartbeat = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.OnHeartbeat = (_, _, _) => { heartbeat.TrySetResult(); return Task.CompletedTask; };
        var order = new List<string>();
        session.OnCommandWrite = (name, _, _) => { lock (order) order.Add(name); return Task.CompletedTask; };
        session.OnControlRequest = (_, value, _) => { lock (order) order.Add(value ? "request" : "release"); return Task.CompletedTask; };
        var timer = new Timer();
        var connection = new OpcUaControllerConnection(Settings(), (_, _) => Task.FromResult<IOpcUaSession>(session),
            joystickPublisherFactory: transport => new JoystickCommandPublisher(transport, () => timer));
        await using var service = new ControllerService(new Factory(connection));
        await service.ConnectAsync(Settings());
        await heartbeat.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await service.SetJoystickPageActiveAsync(true);
        Assert.True(service.JoystickCommandMode);
        Assert.Equal((ushort)1, service.JoystickCommittedSequence);
        Assert.Throws<InvalidOperationException>(() => service.SetJoystickCommand(100, 0, true));
        await service.RequestControlAsync();
        Assert.Throws<InvalidOperationException>(() => service.SetJoystickCommand(100, 0, false));
        var committed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        service.JoystickDiagnosticsChanged += () => { if (service.JoystickCommittedDeadman) committed.TrySetResult(); };
        service.SetJoystickCommand(100, 0, true);
        Assert.False(service.JoystickCommittedDeadman);
        timer.Tick();
        await committed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(service.JoystickCommittedDeadman);
        session.Change(OpcUaField.RemoteDriveEnabled, new DataValue(Variant.From(false)));
        await WaitUntilAsync(() => !service.JoystickCommittedDeadman);
        session.Change(OpcUaField.RemoteDriveEnabled, new DataValue(Variant.From(true)));
        Assert.Throws<InvalidOperationException>(() => service.SetJoystickCommand(100, 0, false));
        service.SetJoystickCommand(100, 0, true);
        await service.ReleaseControlAsync();
        Assert.False(service.JoystickCommittedDeadman);
        var writes = session.CommandWrites.ToArray();
        Assert.Equal(new[] { "ACACommandLinearSpeed", "ACACommandAngularSpeed", "ACADeadman", "ACACommandSequence" }, writes.Take(4).Select(x => x.Name));
        Assert.Equal(false, writes[^2].Value);
        var releaseIndex = order.LastIndexOf("release");
        Assert.Equal("ACACommandSequence", order[releaseIndex - 1]);
        Assert.Throws<InvalidOperationException>(() => service.SetJoystickCommand(100, 0, false));
        await service.RequestControlAsync();
        Assert.Throws<InvalidOperationException>(() => service.SetJoystickCommand(100, 0, false));
        service.SetJoystickCommand(100, 0, true);
        timer.Tick();
        await WaitUntilAsync(() => service.JoystickCommittedDeadman);
    }
    [Fact]
    public async Task Reconnection_never_restores_page_ownership_or_old_drag()
    {
        var first = Session(); var second = Session();
        var sessions = new Queue<IOpcUaSession>([first, second]);
        var heartbeat = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        first.OnHeartbeat = (_, _, _) => { heartbeat.TrySetResult(); return Task.CompletedTask; };
        await using var connection = new OpcUaControllerConnection(Settings(), (_, _) => Task.FromResult(sessions.Dequeue()),
            (_, _) => Task.CompletedTask);
        await connection.ConnectAsync();
        await heartbeat.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await connection.RequestControlAsync();
        await connection.SetJoystickPageActiveAsync(true);
        connection.SetJoystickCommand(100, 20, true);
        first.Lose();
        await WaitUntilAsync(() => second.CommandWrites.Any(x => x.Name == "ACACommandSequence"));
        Assert.True(connection.JoystickCommandMode);
        Assert.Equal((ushort)1, connection.JoystickCommittedSequence);
        Assert.Throws<InvalidOperationException>(() => connection.SetJoystickCommand(100, 20, false));
        Assert.Throws<InvalidOperationException>(() => connection.SetJoystickCommand(100, 20, true));
        Assert.All(second.CommandWrites, x => { if (x.Name == "ACADeadman") Assert.Equal(false, x.Value); });
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!condition()) await Task.Delay(10, timeout.Token);
    }

    [Fact]
    public async Task Only_remote_drive_enabled_controls_permission_after_explicit_request()
    {
        var session = Session();
        session.InitialValues = [.. session.InitialValues.Take(3), .. OpcUaRemoteTestData.Values(
            OpcUaRemoteTestData.State with { ControlOwner = 0, ACAControlAccepted = false, ACAControlActive = false,
                RemoteDriveEnabled = true, SafetyOk = false, RemoteFault = true })];
        var heartbeat = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.OnHeartbeat = (_, _, _) => { heartbeat.TrySetResult(); return Task.CompletedTask; };
        await using var connection = new OpcUaControllerConnection(Settings(), (_, _) => Task.FromResult<IOpcUaSession>(session));
        await connection.ConnectAsync();
        await heartbeat.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await connection.SetJoystickPageActiveAsync(true);
        await connection.RequestControlAsync();
        connection.SetJoystickCommand(10, 0, true);
        session.Change(OpcUaField.SafetyOk, new DataValue(Variant.From(true)));
        connection.SetJoystickCommand(20, 0, false);
        session.Change(OpcUaField.RemoteDriveEnabled, new DataValue(Variant.From(false)));
        Assert.Throws<InvalidOperationException>(() => connection.SetJoystickCommand(20, 0, false));
    }

    [Theory]
    [InlineData("ACACommandLinearSpeed")]
    [InlineData("ACACommandAngularSpeed")]
    [InlineData("ACADeadman")]
    public async Task Precommit_failure_attempts_stop_on_same_session(string failingNode)
    {
        var session = Session(); var timer = new Timer();
        var heartbeat = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.OnHeartbeat = (_, _, _) => { heartbeat.TrySetResult(); return Task.CompletedTask; };
        await using var connection = new OpcUaControllerConnection(Settings(), (_, _) => Task.FromResult<IOpcUaSession>(session),
            joystickPublisherFactory: transport => new JoystickCommandPublisher(transport, () => timer));
        await connection.ConnectAsync(); await heartbeat.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await connection.SetJoystickPageActiveAsync(true); await connection.RequestControlAsync();
        var fail = true;
        session.OnCommandWrite = (name, _, _) =>
        {
            if (name == failingNode && fail) { fail = false; return Task.FromException(new IOException("precommit")); }
            return Task.CompletedTask;
        };
        connection.SetJoystickCommand(20, 10, true); timer.Tick();
        await WaitUntilAsync(() => connection.JoystickCommandError is not null && connection.JoystickCommittedSequence == 2);
        Assert.Equal(ControllerConnectionState.Connected, connection.State);
        var writes = session.CommandWrites.ToArray();
        Assert.Equal(new[] { "ACACommandLinearSpeed", "ACACommandAngularSpeed", "ACADeadman", "ACACommandSequence" }, writes.TakeLast(4).Select(x => x.Name));
        Assert.Equal(false, writes[^2].Value);
        Assert.Throws<InvalidOperationException>(() => connection.SetJoystickCommand(10, 0, true));
    }

    [Theory]
    [InlineData("ACACommandLinearSpeed")]
    [InlineData("ACACommandAngularSpeed")]
    [InlineData("ACADeadman")]
    [InlineData("ACACommandSequence")]
    public async Task Timed_out_inflight_write_invalidates_session_without_overlapping_stop(string blockedNode)
    {
        var session = Session(); var timer = new Timer(); var heartbeatTimer = new HeartbeatTimer();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lateCompletion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var settings = Settings() with { OpcUaConnectionTimeout = TimeSpan.FromMilliseconds(300) };
        await using var connection = new OpcUaControllerConnection(settings, (_, _) => Task.FromResult<IOpcUaSession>(session),
            (_, token) => Task.Delay(Timeout.InfiniteTimeSpan, token), () => heartbeatTimer,
            transport => new JoystickCommandPublisher(transport, () => timer));
        await connection.ConnectAsync(); heartbeatTimer.Tick();
        await heartbeatTimer.CompletedTick.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await connection.SetJoystickPageActiveAsync(true); await connection.RequestControlAsync();
        var baseline = session.CommandWrites.Count;
        session.OnCommandWrite = (name, _, _) =>
        {
            if (name != blockedNode) return Task.CompletedTask;
            started.TrySetResult();
            return lateCompletion.Task;
        };
        connection.SetJoystickCommand(100, 25, true); timer.Tick();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await WaitUntilAsync(() => connection.State == ControllerConnectionState.Reconnecting);
        var writesAtLoss = session.CommandWrites.ToArray();
        Assert.Equal(blockedNode, writesAtLoss[^1].Name);
        Assert.Equal(baseline + Array.IndexOf(new[] { "ACACommandLinearSpeed", "ACACommandAngularSpeed", "ACADeadman", "ACACommandSequence" }, blockedNode) + 1, writesAtLoss.Length);
        await WaitUntilAsync(() => session.Disposed == 1);
        lateCompletion.SetResult();
        await Assert.ThrowsAsync<InvalidOperationException>(() => connection.RequestControlAsync());
        Assert.Equal(writesAtLoss, session.CommandWrites.ToArray());
        Assert.Throws<InvalidOperationException>(() => connection.SetJoystickCommand(1, 0, true));
    }

    [Fact]
    public async Task Loss_cancels_wait_without_overlapping_inflight_write_ignoring_cancellation()
    {
        var session = Session(); var timer = new Timer(); var heartbeatTimer = new HeartbeatTimer();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lateCompletion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var connection = new OpcUaControllerConnection(Settings(), (_, _) => Task.FromResult<IOpcUaSession>(session),
            (_, token) => Task.Delay(Timeout.InfiniteTimeSpan, token), () => heartbeatTimer,
            transport => new JoystickCommandPublisher(transport, () => timer));
        await connection.ConnectAsync(); heartbeatTimer.Tick();
        await heartbeatTimer.CompletedTick.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await connection.SetJoystickPageActiveAsync(true); await connection.RequestControlAsync();
        session.OnCommandWrite = (name, _, _) =>
        {
            if (name != "ACACommandLinearSpeed") return Task.CompletedTask;
            started.TrySetResult(); return lateCompletion.Task;
        };
        connection.SetJoystickCommand(50, 0, true); timer.Tick();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        session.Lose();
        Assert.Equal(ControllerConnectionState.Reconnecting, connection.State);
        await WaitUntilAsync(() => session.Disposed == 1);
        var writes = session.CommandWrites.ToArray();
        Assert.Equal("ACACommandLinearSpeed", writes[^1].Name);
        lateCompletion.SetException(new IOException("late failure"));
        Assert.Equal(writes, session.CommandWrites.ToArray());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Invalid_remote_drive_enabled_invalidates_session_and_cannot_reauthorize_stale_true(bool badStatus)
    {
        var session = Session(); var heartbeatTimer = new HeartbeatTimer();
        var requests = new List<bool>();
        session.OnControlRequest = (_, value, _) => { requests.Add(value); return Task.CompletedTask; };
        await using var connection = new OpcUaControllerConnection(Settings(), (_, _) => Task.FromResult<IOpcUaSession>(session),
            (_, token) => Task.Delay(Timeout.InfiniteTimeSpan, token), () => heartbeatTimer);
        await connection.ConnectAsync(); heartbeatTimer.Tick();
        await heartbeatTimer.CompletedTick.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await connection.SetJoystickPageActiveAsync(true); await connection.RequestControlAsync();
        connection.SetJoystickCommand(1, 0, true);
        session.Change(OpcUaField.RemoteDriveEnabled, badStatus
            ? new DataValue(Variant.From(true)).WithStatus(StatusCodes.Bad)
            : new DataValue(Variant.From(1)));
        Assert.Equal(ControllerConnectionState.Reconnecting, connection.State);
        session.Change(OpcUaField.SafetyOk, new DataValue(Variant.From(true)));
        await Assert.ThrowsAsync<InvalidOperationException>(() => connection.RequestControlAsync());
        Assert.Equal(new[] { false, true }, requests);
        Assert.Throws<InvalidOperationException>(() => connection.SetJoystickCommand(1, 0, true));
    }

    [Fact]
    public async Task Release_attempts_control_false_even_when_stop_fails()
    {
        var session = Session();
        var heartbeat = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.OnHeartbeat = (_, _, _) => { heartbeat.TrySetResult(); return Task.CompletedTask; };
        var requests = new List<bool>();
        session.OnControlRequest = (_, value, _) => { requests.Add(value); return Task.CompletedTask; };
        await using var connection = new OpcUaControllerConnection(Settings(), (_, _) => Task.FromResult<IOpcUaSession>(session));
        await connection.ConnectAsync(); await heartbeat.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await connection.SetJoystickPageActiveAsync(true); await connection.RequestControlAsync();
        session.OnCommandWrite = (_, _, _) => Task.FromException(new IOException("stop"));
        var error = await Assert.ThrowsAnyAsync<Exception>(() => connection.ReleaseControlAsync());
        Assert.True(error is IOException || error is AggregateException);
        Assert.False(requests[^1]);
        session.OnCommandWrite = null;
    }

    [Fact]
    public async Task Reconnect_reinitializes_sequence_before_fresh_ownership()
    {
        var first = Session(); var second = Session();
        second.CommandValues["ACACommandSequence"] = new DataValue(Variant.From((ushort)123));
        var sessions = new Queue<IOpcUaSession>([first, second]);
        var retry = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstTimer = new HeartbeatTimer(); var secondTimer = new HeartbeatTimer();
        var timers = new Queue<HeartbeatTimer>([firstTimer, secondTimer]);
        await using var connection = new OpcUaControllerConnection(Settings(), (_, _) => Task.FromResult(sessions.Dequeue()),
            (_, token) => retry.Task.WaitAsync(token), () => timers.Dequeue());
        await connection.ConnectAsync(); firstTimer.Tick();
        await firstTimer.CompletedTick.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await connection.SetJoystickPageActiveAsync(true); await connection.RequestControlAsync();
        connection.SetJoystickCommand(10, 0, true);
        first.Lose();
        Assert.True(connection.JoystickCommandMode);
        retry.SetResult();
        await WaitUntilAsync(() => connection.JoystickCommittedSequence == 124);
        Assert.Equal((ushort)124, second.CommandWrites.Last(x => x.Name == "ACACommandSequence").Value);
        Assert.Equal(false, second.CommandWrites.Last(x => x.Name == "ACADeadman").Value);
        Assert.Throws<InvalidOperationException>(() => connection.SetJoystickCommand(10, 0, true));
        secondTimer.Tick();
        await secondTimer.CompletedTick.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await connection.RequestControlAsync();
        Assert.Throws<InvalidOperationException>(() => connection.SetJoystickCommand(10, 0, false));
        connection.SetJoystickCommand(10, 0, true);
    }

    [Fact]
    public async Task Page_closed_during_reconnect_does_not_restart_publisher()
    {
        var first = Session(); var second = Session();
        var next = new TaskCompletionSource<IOpcUaSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondOpen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        await using var connection = new OpcUaControllerConnection(Settings(), (_, token) =>
        {
            if (Interlocked.Increment(ref calls) == 1) return Task.FromResult<IOpcUaSession>(first);
            secondOpen.TrySetResult();
            return next.Task.WaitAsync(token);
        }, (_, _) => Task.CompletedTask);
        await connection.ConnectAsync();
        await connection.SetJoystickPageActiveAsync(true);
        first.Lose();
        await secondOpen.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(connection.JoystickCommandMode);
        await connection.SetJoystickPageActiveAsync(false);
        next.TrySetResult(second);
        await WaitUntilAsync(() => connection.State == ControllerConnectionState.Connected);
        await WaitUntilAsync(() => second.CommandWrites.Count == 4);
        Assert.Equal(false, second.CommandWrites.ToArray()[2].Value);
        Assert.Throws<InvalidOperationException>(() => connection.SetJoystickCommand(1, 0, true));
    }

    [Fact]
    public async Task Invalid_command_type_after_reconnect_is_reported_without_any_command_write()
    {
        var first = Session(); var second = Session();
        second.CommandValues["ACADeadman"] = new DataValue(Variant.From(0));
        var sessions = new Queue<IOpcUaSession>([first, second]);
        await using var connection = new OpcUaControllerConnection(Settings(), (_, _) => Task.FromResult(sessions.Dequeue()),
            (_, _) => Task.CompletedTask);
        await connection.ConnectAsync(); await connection.SetJoystickPageActiveAsync(true);
        first.Lose();
        await WaitUntilAsync(() => connection.JoystickCommandError is InvalidDataException);
        Assert.Empty(second.CommandWrites);
        Assert.Contains("ACADeadman", connection.JoystickCommandError!.Message);
        Assert.Throws<InvalidOperationException>(() => connection.SetJoystickCommand(1, 0, true));
    }

    [Fact]
    public async Task Release_serializes_new_request_behind_pending_stop()
    {
        var session = Session(); var heartbeat = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.OnHeartbeat = (_, _, _) => { heartbeat.TrySetResult(); return Task.CompletedTask; };
        var stopStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowStop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var connection = new OpcUaControllerConnection(Settings(), (_, _) => Task.FromResult<IOpcUaSession>(session));
        await connection.ConnectAsync(); await heartbeat.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await connection.SetJoystickPageActiveAsync(true); await connection.RequestControlAsync();
        connection.SetJoystickCommand(1, 0, true);
        var block = 1;
        session.OnCommandWrite = async (name, _, token) =>
        {
            if (name == "ACACommandLinearSpeed" && Interlocked.Exchange(ref block, 0) == 1)
            { stopStarted.TrySetResult(); await allowStop.Task.WaitAsync(token); }
        };
        var release = connection.ReleaseControlAsync();
        await stopStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var request = connection.RequestControlAsync();
        Assert.False(request.IsCompleted);
        Assert.Throws<InvalidOperationException>(() => connection.SetJoystickCommand(1, 0, false));
        allowStop.TrySetResult();
        await release.WaitAsync(TimeSpan.FromSeconds(5));
        await request.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Throws<InvalidOperationException>(() => connection.SetJoystickCommand(1, 0, false));
        connection.SetJoystickCommand(1, 0, true);
    }

    [Fact]
    public async Task Ambiguous_sequence_write_invalidates_session_without_reusing_sequence()
    {
        var session = Session();
        session.OnCommandWrite = (name, _, _) => name == "ACACommandSequence"
            ? Task.FromException(new IOException("ambiguous write")) : Task.CompletedTask;
        await using var connection = new OpcUaControllerConnection(Settings(), (_, _) => Task.FromResult<IOpcUaSession>(session),
            (_, token) => Task.Delay(Timeout.InfiniteTimeSpan, token));
        await Assert.ThrowsAsync<IOException>(() => connection.ConnectAsync());
        Assert.Equal(ControllerConnectionState.Faulted, connection.State);
        Assert.Single(session.CommandWrites, x => x.Name == "ACACommandSequence");
        Assert.False(connection.JoystickCommittedDeadman);
    }
#endif
}
