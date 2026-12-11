using KionController.Core.Connections;
using KionController.Core.Connections.OpcUa;
using KionController.Core.Services;
using KionController.App.ViewModels;
using Opc.Ua;
using System.Text.Json;
using System.Threading.Channels;

namespace KionController.Core.Tests;

public class OpcUaJoystickCommandTests
{
    private static ConnectionSettings Settings(string endpoint = "opc.tcp://192.168.100.2:4840", bool enabled = true) => new("unused")
    {
        Type = ControllerConnectionType.OpcUa, OpcUaEndpointUrl = endpoint,
        OpcUaAllowUnsecuredEndpoint = true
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

    private static OpcUaConnectionTests.FakeSession Session(byte mode = (byte)ControllerOperatingMode.Maintenance)
    {
        var session = new OpcUaConnectionTests.FakeSession();
        session.InitialValues = [.. session.InitialValues.Take(3), .. OpcUaRemoteTestData.Values(
            OpcUaRemoteTestData.State with { ACAControlActive = true, RemoteDriveEnabled = true, OperatingMode = mode })];
        session.InitialOptionalValues[OpcUaField.RemoteHasLinearSpeedSetpoint] = new DataValue(Variant.From(true));
        session.InitialOptionalValues[OpcUaField.RemoteHasAngularSpeedSetpoint] = new DataValue(Variant.From(true));
        return session;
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


    [Fact]
    public async Task Connect_commits_safe_stop_before_page_without_starting_publisher_loop()
    {
        var session = Session();
        session.CommandValues["JoystickHeartbeat"] = new DataValue(Variant.From((int)42));
        var timersCreated = 0;
        await using var connection = new OpcUaControllerConnection(Settings(), (_, _) => Task.FromResult<IOpcUaSession>(session),
            joystickPublisherFactory: transport => new JoystickCommandPublisher(transport, () => { timersCreated++; return new Timer(); }));
        await connection.ConnectAsync();
        Assert.Equal(ControllerConnectionState.Connected, connection.State);
        var writes = session.CommandWrites.ToArray();
        Assert.Equal(new[] { "SetpointLinearSpeed", "HasLinearSpeed", "SetpointAngularSpeed", "HasAngularSpeed", "ACADeadman", "JoystickHeartbeat" }, writes.Select(x => x.Name));
        Assert.Equal(new object[] { (int)0, true, (int)0, true, false, (int)43 }, writes.Select(x => x.Value));
        Assert.Equal((int)43, connection.JoystickCommittedSequence);
        Assert.False(connection.JoystickCommittedDeadman);
        Assert.Equal(0, timersCreated);
        Assert.Throws<InvalidOperationException>(() => connection.SetJoystickCommand(1, 0, true));
        await connection.SetJoystickPageActiveAsync(true);
        Assert.Equal(1, timersCreated);
        Assert.Equal(6, session.CommandWrites.Count);
    }

    [Fact]
    public async Task Joystick_writes_dint_setpoints_and_presence_flags_before_deadman_and_heartbeat()
    {
        var session = Session();
        var heartbeat = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.OnHeartbeat = (_, _, _) => { heartbeat.TrySetResult(); return Task.CompletedTask; };
        var timer = new Timer();
        await using var connection = new OpcUaControllerConnection(Settings(), (_, _) => Task.FromResult<IOpcUaSession>(session),
            joystickPublisherFactory: transport => new JoystickCommandPublisher(transport, () => timer));
        await connection.ConnectAsync();
        await heartbeat.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await connection.SetJoystickPageActiveAsync(true);
        await connection.RequestControlAsync();
        connection.SetJoystickCommand(short.MinValue, short.MaxValue, true);
        timer.Tick();
        await WaitUntilAsync(() => connection.JoystickCommittedDeadman);
        var writes = session.CommandWrites.ToArray().TakeLast(6).ToArray();
        Assert.Equal(new[] { "SetpointLinearSpeed", "HasLinearSpeed", "SetpointAngularSpeed", "HasAngularSpeed", "ACADeadman", "JoystickHeartbeat" }, writes.Select(x => x.Name));
        Assert.Equal(new object[] { (int)short.MinValue, true, (int)short.MaxValue * 10, true, true, 2 }, writes.Select(x => x.Value));
    }

    [Theory]
    [InlineData(100, 10000)]
    [InlineData(-100, -10000)]
    [InlineData(50, 5000)]
    [InlineData(0, 0)]
    public async Task Angular_limit_in_milliradians_is_written_in_tenths_and_round_trips_to_feedback(double percent, int expectedRaw)
    {
        var session = Session();
        session.InitialValues[14] = new DataValue(Variant.From(1000));
        var heartbeat = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.OnHeartbeat = (_, _, _) => { heartbeat.TrySetResult(); return Task.CompletedTask; };
        var timer = new Timer();
        await using var connection = new OpcUaControllerConnection(Settings(), (_, _) => Task.FromResult<IOpcUaSession>(session),
            joystickPublisherFactory: transport => new JoystickCommandPublisher(transport, () => timer));
        await connection.ConnectAsync();
        var initial = Assert.IsType<ControllerTelemetry>(await connection.ReceiveAsync());
        var requested = JoystickMath.RequestedSpeed(percent, 100, initial.KinematicLimits!.MaxAngularSpeed)!.Value;
        await heartbeat.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await connection.SetJoystickPageActiveAsync(true);
        await connection.RequestControlAsync();
        connection.SetJoystickCommand(0, requested, true);
        timer.Tick();
        await WaitUntilAsync(() => connection.JoystickCommittedDeadman);
        var writtenRaw = Assert.IsType<int>(session.CommandWrites.Last(write => write.Name == "SetpointAngularSpeed").Value);
        Assert.Equal(expectedRaw, writtenRaw);

        // AMR_Main_OB divides by ten for the FB (mrad/s), then multiplies by ten for AMRSystem.
        var fbCommand = writtenRaw / 10;
        session.Change(OpcUaField.RemoteAngularSpeed, new DataValue(Variant.From((short)fbCommand)));
        session.Change(OpcUaField.RemoteAngularSpeedSetpoint, new DataValue(Variant.From(fbCommand * 10)));
        session.Change(OpcUaField.RemoteHasAngularSpeedSetpoint, new DataValue(Variant.From(true)));
        session.Change(OpcUaField.RemoteActualAngularSpeed, new DataValue(Variant.From(fbCommand * 10)));
        ControllerTelemetry feedback;
        do { feedback = Assert.IsType<ControllerTelemetry>(await connection.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(5))); }
        while (feedback.RemoteActualAngularSpeed != requested);
        Assert.Equal(requested, feedback.RemoteAngularSpeed);
        Assert.Equal(expectedRaw, feedback.RemoteAngularSpeedSetpoint);
        Assert.True(feedback.RemoteHasAngularSpeedSetpoint);
        Assert.Equal(ControllerDisplay.Speed(requested),
            ControllerDisplay.AcceptedSpeed(feedback.RemoteAngularSpeedSetpoint, feedback.RemoteHasAngularSpeedSetpoint, 10000));
        Assert.Equal(ControllerDisplay.Speed(requested), ControllerDisplay.Speed(feedback.RemoteActualAngularSpeed));
    }

    [Theory]
    [InlineData("SetpointLinearSpeed")]
    [InlineData("SetpointAngularSpeed")]
    public async Task Int16_setpoint_is_rejected(string name)
    {
        var session = Session();
        session.CommandValues[name] = new DataValue(Variant.From((short)0));
        await using var connection = new OpcUaControllerConnection(Settings(), (_, _) => Task.FromResult<IOpcUaSession>(session));
        await Assert.ThrowsAsync<InvalidDataException>(() => connection.ConnectAsync());
        Assert.Empty(session.CommandWrites);
    }

    [Theory]
    [InlineData("SetpointLinearSpeed")]
    [InlineData("SetpointAngularSpeed")]
    [InlineData("HasLinearSpeed")]
    [InlineData("HasAngularSpeed")]
    [InlineData("ACADeadman")]
    [InlineData("JoystickHeartbeat")]
    public async Task Connect_fails_closed_when_joystick_node_is_missing(string missing)
    {
        var session = Session();
        session.RemoteChildren = session.RemoteChildren.Where(x => OpcUaRemoteTestData.Key(x) != missing).ToArray();
        await using var connection = new OpcUaControllerConnection(Settings(), (_, _) => Task.FromResult<IOpcUaSession>(session));
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => connection.ConnectAsync());
        Assert.Contains(OpcUaRemoteTestData.DisplayName(missing), error.Message);
        Assert.Equal(ControllerConnectionState.Faulted, connection.State);
        Assert.Empty(session.CommandWrites);
        Assert.Equal(1, session.Disposed);
    }

    [Fact]
    public async Task Reconnect_initializes_stop_without_page_or_publisher_timer()
    {
        var first = Session(); var second = Session();
        second.CommandValues["JoystickHeartbeat"] = new DataValue(Variant.From(int.MaxValue));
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
        Assert.Equal(new object[] { (int)0, true, (int)0, true, false, int.MinValue }, writes.Select(x => x.Value));
        Assert.Equal(int.MinValue, connection.JoystickCommittedSequence);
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
        Assert.Equal(new object[] { (int)0, true, (int)0, true, false, (int)1 }, second.CommandWrites.Select(x => x.Value));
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
            Assert.Equal((int)1, second.CommandWrites.ToArray()[6].Value);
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
            if (name == "JoystickHeartbeat") { started.TrySetResult(); await unblock.Task.WaitAsync(token); }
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
            if (name == "JoystickHeartbeat") { started.TrySetResult(); await unblock.Task.WaitAsync(token); }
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
        Assert.Equal((int)1, connection.JoystickCommittedSequence);
    }

    [Fact]
    public async Task Reconnect_stays_reconnecting_until_initial_stop_is_committed()
    {
        var first = Session(); var second = Session();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var unblock = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        second.OnCommandWrite = async (name, _, token) =>
        {
            if (name == "JoystickHeartbeat") { started.TrySetResult(); await unblock.Task.WaitAsync(token); }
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
        Assert.Equal((int)1, connection.JoystickCommittedSequence);
    }

    [Fact]
    public async Task Disconnect_cancels_initialization_even_if_write_ignores_cancellation()
    {
        var session = Session();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var late = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.OnCommandWrite = (name, _, _) =>
        {
            if (name == "SetpointAngularSpeed") { started.TrySetResult(); return late.Task; }
            return Task.CompletedTask;
        };
        await using var connection = new OpcUaControllerConnection(Settings(), (_, _) => Task.FromResult<IOpcUaSession>(session));
        var connect = connection.ConnectAsync();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await connection.DisconnectAsync().WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connect);
        Assert.Equal(ControllerConnectionState.Disconnected, connection.State);
        Assert.Equal(new[] { "SetpointLinearSpeed", "HasLinearSpeed", "SetpointAngularSpeed" }, session.CommandWrites.Select(x => x.Name));
        late.SetResult();
        Assert.Equal(3, session.CommandWrites.Count);
    }

    [Fact]
    public async Task Initial_write_timeout_fails_connection_and_never_issues_overlapping_stop()
    {
        var session = Session();
        var late = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.OnCommandWrite = (name, _, _) => name == "SetpointAngularSpeed" ? late.Task : Task.CompletedTask;
        await using var connection = new OpcUaControllerConnection(Settings() with { OpcUaConnectionTimeout = TimeSpan.FromMilliseconds(300) },
            (_, _) => Task.FromResult<IOpcUaSession>(session));
        await Assert.ThrowsAnyAsync<Exception>(() => connection.ConnectAsync());
        Assert.Equal(ControllerConnectionState.Faulted, connection.State);
        Assert.Equal(new[] { "SetpointLinearSpeed", "HasLinearSpeed", "SetpointAngularSpeed" }, session.CommandWrites.Select(x => x.Name));
        late.SetResult();
        Assert.Equal(3, session.CommandWrites.Count);
    }

    [Theory]
    [InlineData("SetpointLinearSpeed")]
    [InlineData("SetpointAngularSpeed")]
    [InlineData("HasLinearSpeed")]
    [InlineData("HasAngularSpeed")]
    [InlineData("ACADeadman")]
    [InlineData("JoystickHeartbeat")]
    public async Task Invalid_command_type_or_quality_fails_before_any_write(string name)
    {
        foreach (var bad in new[] { new DataValue(Variant.From("wrong")), new DataValue(Variant.From(0f)), new DataValue(Variant.From(0)).WithStatus(StatusCodes.Bad) })
        {
            var session = Session(); session.CommandValues[name] = bad;
            await using var connection = new OpcUaControllerConnection(Settings(), (_, _) => Task.FromResult<IOpcUaSession>(session));
            var error = await Assert.ThrowsAsync<InvalidDataException>(() => connection.ConnectAsync());
            Assert.Contains(OpcUaRemoteTestData.DisplayName(name), error.Message);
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
        Assert.Equal((int)1, service.JoystickCommittedSequence);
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
        Assert.Equal(new[] { "SetpointLinearSpeed", "HasLinearSpeed", "SetpointAngularSpeed", "HasAngularSpeed", "ACADeadman", "JoystickHeartbeat" }, writes.Take(6).Select(x => x.Name));
        Assert.Equal(false, writes[^2].Value);
        var releaseIndex = order.LastIndexOf("release");
        Assert.Equal("JoystickHeartbeat", order[releaseIndex - 1]);
        Assert.Throws<InvalidOperationException>(() => service.SetJoystickCommand(100, 0, false));
        await service.RequestControlAsync();
        Assert.Throws<InvalidOperationException>(() => service.SetJoystickCommand(100, 0, false));
        service.SetJoystickCommand(100, 0, true);
        timer.Tick();
        await WaitUntilAsync(() => service.JoystickCommittedDeadman);
    }

    [Theory]
    [InlineData((byte)ControllerOperatingMode.OperationModeNotInitialized)]
    [InlineData((byte)ControllerOperatingMode.Auto)]
    [InlineData((byte)ControllerOperatingMode.MBFree)]
    public async Task Non_maintenance_mode_rejects_motion_even_if_plc_permission_is_true(byte mode)
    {
        var session = Session(mode);
        var heartbeat = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.OnHeartbeat = (_, _, _) => { heartbeat.TrySetResult(); return Task.CompletedTask; };
        var timer = new Timer();
        await using var connection = new OpcUaControllerConnection(Settings(), (_, _) => Task.FromResult<IOpcUaSession>(session),
            joystickPublisherFactory: transport => new JoystickCommandPublisher(transport, () => timer));

        await connection.ConnectAsync();
        var initial = Assert.IsType<ControllerTelemetry>(await connection.ReceiveAsync());
        Assert.Equal(mode, initial.RemoteControl!.OperatingMode);
        Assert.True(initial.RemoteControl.RemoteDriveEnabled);
        await heartbeat.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await connection.SetJoystickPageActiveAsync(true);
        await connection.RequestControlAsync();

        Assert.Throws<InvalidOperationException>(() => connection.SetJoystickCommand(250, -500, true));
        Assert.All(session.CommandWrites, write =>
        {
            if (write.Name == "SetpointLinearSpeed" || write.Name == "SetpointAngularSpeed")
                Assert.Equal(0, write.Value);
            if (write.Name == "ACADeadman") Assert.Equal(false, write.Value);
        });
    }

    [Fact]
    public async Task Leaving_maintenance_publishes_safe_stop_and_return_requires_a_new_interaction_while_telemetry_continues()
    {
        var session = Session();
        session.InitialOptionalValues[OpcUaField.RemoteActualLinearSpeed] = new DataValue(Variant.From(250));
        var heartbeat = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.OnHeartbeat = (_, _, _) => { heartbeat.TrySetResult(); return Task.CompletedTask; };
        var timer = new Timer();
        await using var connection = new OpcUaControllerConnection(Settings(), (_, _) => Task.FromResult<IOpcUaSession>(session),
            joystickPublisherFactory: transport => new JoystickCommandPublisher(transport, () => timer));
        await connection.ConnectAsync();
        var initial = Assert.IsType<ControllerTelemetry>(await connection.ReceiveAsync());
        Assert.Equal((byte)ControllerOperatingMode.Maintenance, initial.RemoteControl!.OperatingMode);
        Assert.Equal(250f, initial.RemoteActualLinearSpeed);
        await heartbeat.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await connection.SetJoystickPageActiveAsync(true);
        await connection.RequestControlAsync();
        connection.SetJoystickCommand(125, -250, true);
        timer.Tick();
        await WaitUntilAsync(() => connection.JoystickCommittedDeadman);

        session.Change(OpcUaField.OperatingMode, new DataValue(Variant.From((byte)ControllerOperatingMode.Auto)));
        var auto = Assert.IsType<ControllerTelemetry>(await connection.ReceiveAsync());
        Assert.Equal((byte)ControllerOperatingMode.Auto, auto.RemoteControl!.OperatingMode);
        Assert.True(auto.RemoteControl.RemoteDriveEnabled);
        Assert.Equal(250f, auto.RemoteActualLinearSpeed);
        await WaitUntilAsync(() => !connection.JoystickCommittedDeadman);
        session.Change(OpcUaField.RemoteHasLinearSpeedSetpoint, new DataValue(Variant.From(false)));
        session.Change(OpcUaField.RemoteHasAngularSpeedSetpoint, new DataValue(Variant.From(false)));

        var stop = session.CommandWrites.TakeLast(6).ToArray();
        Assert.Equal(new[] { "SetpointLinearSpeed", "HasLinearSpeed", "SetpointAngularSpeed", "HasAngularSpeed", "ACADeadman", "JoystickHeartbeat" },
            stop.Select(write => write.Name));
        Assert.Equal(new object[] { 0, true, 0, true, false, stop[^1].Value }, stop.Select(write => write.Value));
        Assert.Throws<InvalidOperationException>(() => connection.SetJoystickCommand(125, -250, true));

        session.Change(OpcUaField.RemoteActualLinearSpeed, new DataValue(Variant.From(300)));
        session.Change(OpcUaField.OperatingMode, new DataValue(Variant.From((byte)ControllerOperatingMode.Maintenance)));
        session.Change(OpcUaField.RemoteHasLinearSpeedSetpoint, new DataValue(Variant.From(true)));
        session.Change(OpcUaField.RemoteHasAngularSpeedSetpoint, new DataValue(Variant.From(true)));
        var maintenance = Assert.IsType<ControllerTelemetry>(await connection.ReceiveAsync());
        Assert.Equal((byte)ControllerOperatingMode.Maintenance, maintenance.RemoteControl!.OperatingMode);
        Assert.Equal(300f, maintenance.RemoteActualLinearSpeed);
        Assert.False(connection.JoystickCommittedDeadman);
        Assert.Throws<InvalidOperationException>(() => connection.SetJoystickCommand(125, -250, false));

        connection.SetJoystickCommand(125, -250, true);
        timer.Tick();
        await WaitUntilAsync(() => connection.JoystickCommittedDeadman);
    }

    [Fact]
    public async Task Remote_effective_setpoint_validity_blocks_commands_until_plc_rearms_even_when_drive_enabled_stays_true()
    {
        var session = Session();
        var heartbeat = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.OnHeartbeat = (_, _, _) => { heartbeat.TrySetResult(); return Task.CompletedTask; };
        var timer = new Timer();
        await using var connection = new OpcUaControllerConnection(Settings(), (_, _) => Task.FromResult<IOpcUaSession>(session),
            joystickPublisherFactory: transport => new JoystickCommandPublisher(transport, () => timer));
        await connection.ConnectAsync();
        await connection.ReceiveAsync();
        await heartbeat.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await connection.SetJoystickPageActiveAsync(true);
        await connection.RequestControlAsync();
        connection.SetJoystickCommand(100, 100, true);
        timer.Tick();
        await WaitUntilAsync(() => connection.JoystickCommittedDeadman);

        session.Change(OpcUaField.RemoteHasLinearSpeedSetpoint, new DataValue(Variant.From(false)));
        var blocked = Assert.IsType<ControllerTelemetry>(await connection.ReceiveAsync());
        Assert.True(blocked.RemoteControl!.RemoteDriveEnabled);
        Assert.False(blocked.RemoteHasLinearSpeedSetpoint);
        await WaitUntilAsync(() => !connection.JoystickCommittedDeadman);
        Assert.Throws<InvalidOperationException>(() => connection.SetJoystickCommand(100, 100, false));

        session.Change(OpcUaField.RemoteHasLinearSpeedSetpoint, new DataValue(Variant.From(true)));
        var rearmed = Assert.IsType<ControllerTelemetry>(await connection.ReceiveAsync());
        Assert.True(rearmed.RemoteControl!.RemoteDriveEnabled);
        Assert.True(rearmed.RemoteHasLinearSpeedSetpoint);
        Assert.False(connection.JoystickCommittedDeadman);
        Assert.Throws<InvalidOperationException>(() => connection.SetJoystickCommand(100, 100, false));
        connection.SetJoystickCommand(100, 100, true);
        timer.Tick();
        await WaitUntilAsync(() => connection.JoystickCommittedDeadman);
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
        await WaitUntilAsync(() => second.CommandWrites.Any(x => x.Name == "JoystickHeartbeat"));
        Assert.True(connection.JoystickConnected);
        Assert.Equal((int)1, connection.JoystickCommittedSequence);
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
                RemoteDriveEnabled = true, SafetyOk = false, RemoteFault = true, OperatingMode = (byte)ControllerOperatingMode.Maintenance })];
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
    [InlineData("SetpointLinearSpeed")]
    [InlineData("SetpointAngularSpeed")]
    [InlineData("HasLinearSpeed")]
    [InlineData("HasAngularSpeed")]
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
        Assert.Equal(new[] { "SetpointLinearSpeed", "HasLinearSpeed", "SetpointAngularSpeed", "HasAngularSpeed", "ACADeadman", "JoystickHeartbeat" }, writes.TakeLast(6).Select(x => x.Name));
        Assert.Equal(false, writes[^2].Value);
        Assert.Throws<InvalidOperationException>(() => connection.SetJoystickCommand(10, 0, true));
    }

    [Theory]
    [InlineData("SetpointLinearSpeed")]
    [InlineData("SetpointAngularSpeed")]
    [InlineData("HasLinearSpeed")]
    [InlineData("HasAngularSpeed")]
    [InlineData("ACADeadman")]
    [InlineData("JoystickHeartbeat")]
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
        Assert.Equal(baseline + Array.IndexOf(new[] { "SetpointLinearSpeed", "HasLinearSpeed", "SetpointAngularSpeed", "HasAngularSpeed", "ACADeadman", "JoystickHeartbeat" }, blockedNode) + 1, writesAtLoss.Length);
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
            if (name != "SetpointLinearSpeed") return Task.CompletedTask;
            started.TrySetResult(); return lateCompletion.Task;
        };
        connection.SetJoystickCommand(50, 0, true); timer.Tick();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        session.Lose();
        Assert.Equal(ControllerConnectionState.Reconnecting, connection.State);
        await WaitUntilAsync(() => session.Disposed == 1);
        var writes = session.CommandWrites.ToArray();
        Assert.Equal("SetpointLinearSpeed", writes[^1].Name);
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
        second.CommandValues["JoystickHeartbeat"] = new DataValue(Variant.From((int)123));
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
        Assert.True(connection.JoystickConnected);
        retry.SetResult();
        await WaitUntilAsync(() => connection.JoystickCommittedSequence == 124);
        Assert.Equal((int)124, second.CommandWrites.Last(x => x.Name == "JoystickHeartbeat").Value);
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
        Assert.True(connection.JoystickConnected);
        await connection.SetJoystickPageActiveAsync(false);
        next.TrySetResult(second);
        await WaitUntilAsync(() => connection.State == ControllerConnectionState.Connected);
        await WaitUntilAsync(() => second.CommandWrites.Count == 6);
        Assert.Equal(false, second.CommandWrites.ToArray()[4].Value);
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
            if (name == "SetpointLinearSpeed" && Interlocked.Exchange(ref block, 0) == 1)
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
        session.OnCommandWrite = (name, _, _) => name == "JoystickHeartbeat"
            ? Task.FromException(new IOException("ambiguous write")) : Task.CompletedTask;
        await using var connection = new OpcUaControllerConnection(Settings(), (_, _) => Task.FromResult<IOpcUaSession>(session),
            (_, token) => Task.Delay(Timeout.InfiniteTimeSpan, token));
        await Assert.ThrowsAsync<IOException>(() => connection.ConnectAsync());
        Assert.Equal(ControllerConnectionState.Faulted, connection.State);
        Assert.Single(session.CommandWrites, x => x.Name == "JoystickHeartbeat");
        Assert.False(connection.JoystickCommittedDeadman);
    }

}
