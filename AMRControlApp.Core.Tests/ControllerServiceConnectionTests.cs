using System.Threading.Channels;
using KionController.Core.Connections;
using KionController.Core.Services;

namespace KionController.Core.Tests;

public class ControllerServiceConnectionTests
{
    [Fact]
    public async Task Reset_is_sent_once_and_emergency_stop_is_sent_immediately()
    {
        var clock = new ManualTimeProvider();
        var connection = new FakeConnection();
        await using var service = new ControllerService(new FakeFactory(connection), clock);
        await service.ConnectAsync(new ConnectionSettings("test"));
        await clock.WaitForTimerAsync(TimeSpan.FromMilliseconds(100));

        service.SetMove(500, -250);
        await service.EmergencyStopAsync();
        var stop = await connection.NextCommandAsync();
        Assert.True(stop.EmergencyStop);
        Assert.False(stop.Enable);
        Assert.Equal(0, stop.Speed);
        Assert.Equal(0, stop.Rotation);

        service.RequestReset();
        clock.Advance(TimeSpan.FromMilliseconds(100));
        var reset = await connection.NextCommandAsync();
        Assert.True(reset.Reset);
        Assert.False(reset.EmergencyStop);
        Assert.True(reset.Enable);
        Assert.Equal(stop.Sequence + 1, reset.Sequence);

        clock.Advance(TimeSpan.FromMilliseconds(100));
        var next = await connection.NextCommandAsync();
        Assert.False(next.Reset);
        Assert.True(next.Enable);
        Assert.Equal(reset.Sequence + 1, next.Sequence);
    }

    [Fact]
    public async Task Watchdog_uses_status_not_battery_and_marks_link_lost_after_500ms()
    {
        var clock = new ManualTimeProvider();
        var connection = new FakeConnection();
        await using var service = new ControllerService(new FakeFactory(connection), clock);
        await service.ConnectAsync(new ConnectionSettings("test"));
        await clock.WaitForTimerAsync(TimeSpan.FromMilliseconds(100));
        var batteryReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        service.ControllerTelemetryReceived += _ => batteryReceived.TrySetResult();
        connection.Publish(new ControllerTelemetry(BatteryPercent: 70, Errors: ControllerErrors.None));
        await batteryReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));
        service.SetMove(500, 300);
        for (var i = 0; i < 5; i++)
        {
            clock.Advance(TimeSpan.FromMilliseconds(100));
            await connection.NextCommandAsync();
        }
        Assert.Equal(LinkState.Connected, service.State);
        var lost = WaitForState(service, LinkState.Lost);
        clock.Advance(TimeSpan.FromMilliseconds(100));
        await lost;
        Assert.Equal(LinkState.Lost, service.State);
        clock.Advance(TimeSpan.FromMilliseconds(100));
        var stopped = await connection.NextCommandAsync();
        if (stopped.Speed != 0) stopped = await connection.NextCommandAsync();
        Assert.Equal(0, stopped.Speed);
        Assert.Equal(0, stopped.Rotation);
    }

    [Fact]
    public async Task Status_refreshes_watchdog_and_preserves_legacy_status_event()
    {
        var clock = new ManualTimeProvider();
        var connection = new FakeConnection();
        await using var service = new ControllerService(new FakeFactory(connection), clock);
        await service.ConnectAsync(new ConnectionSettings("test"));
        await clock.WaitForTimerAsync(TimeSpan.FromMilliseconds(100));
        clock.Advance(TimeSpan.FromMilliseconds(400));
        await connection.NextCommandAsync();
        var received = new TaskCompletionSource<ControllerTelemetry>(TaskCreationOptions.RunContinuationsAsynchronously);
        service.ControllerTelemetryReceived += telemetry => received.TrySetResult(telemetry);
        var status = new ControllerStatus(42, -7, ControllerStatusFlags.Ready | ControllerStatusFlags.Enabled, 23, 456);
        connection.Publish(new ControllerTelemetry(Status: status));
        Assert.Equal(status, (await received.Task.WaitAsync(TimeSpan.FromSeconds(5))).Status);
        Assert.NotNull(service.LastStatus);
        Assert.Equal((uint)23, service.LastStatus.Value.Seq);
        Assert.Equal(456, service.LastStatus.Value.TimestampMs);
        Assert.Equal((short)42, service.LastStatus.Value.A);
        Assert.Equal((short)-7, service.LastStatus.Value.B);
        Assert.Equal((ushort)status.Flags, service.LastStatus.Value.Flags);
        clock.Advance(TimeSpan.FromMilliseconds(400));
        await connection.NextCommandAsync();
        Assert.Equal(LinkState.Connected, service.State);
    }

    [Fact]
    public async Task Reconnection_creates_new_session_and_starts_with_zero_motion()
    {
        var clock = new ManualTimeProvider();
        var first = new FakeConnection();
        var second = new FakeConnection();
        var factory = new FakeFactory(first, second);
        await using var service = new ControllerService(factory, clock);
        await service.ConnectAsync(new ConnectionSettings("test"));
        await clock.WaitForTimerAsync(TimeSpan.FromMilliseconds(100));
        await clock.WaitForTimerAsync(TimeSpan.FromMilliseconds(500));
        service.SetMove(700, -400);
        clock.Advance(TimeSpan.FromMilliseconds(100));
        var moving = await first.NextCommandAsync();
        Assert.Equal(700, moving.Speed);
        Assert.Equal(-400, moving.Rotation);

        var lost = WaitForState(service, LinkState.Lost);
        first.Lose();
        await lost;
        clock.Advance(TimeSpan.FromMilliseconds(400));
        await clock.WaitForTimerAsync(TimeSpan.FromSeconds(1));
        var connected = WaitForState(service, LinkState.Connected);
        clock.Advance(TimeSpan.FromSeconds(1));
        await connected;
        await clock.WaitForTimerAsync(TimeSpan.FromMilliseconds(100));
        clock.Advance(TimeSpan.FromMilliseconds(100));
        var initial = await second.NextCommandAsync();
        Assert.Equal(0, initial.Speed);
        Assert.Equal(0, initial.Rotation);
        Assert.Equal(2, factory.Created);
    }

    [Fact]
    public async Task Read_only_session_has_no_drive_timer_watchdog_or_automatic_reconnect()
    {
        var clock = new ManualTimeProvider();
        var connection = new FakeConnection { SupportsDriveCommands = false };
        var factory = new FakeFactory(connection);
        await using var service = new ControllerService(factory, clock);
        await service.ConnectAsync(new ConnectionSettings(string.Empty) { Type = ControllerConnectionType.OpcUa });
        Assert.False(service.SupportsDriveCommands);
        Assert.Equal(ControllerConnectionType.OpcUa, service.ConnectionType);
        Assert.Equal(0, clock.ActiveTimerCount);
        var received = new TaskCompletionSource<ControllerTelemetry>(TaskCreationOptions.RunContinuationsAsynchronously);
        service.ControllerTelemetryReceived += telemetry => received.TrySetResult(telemetry);
        var expected = new ControllerTelemetry(ActualLinearVelocity: 1.25f, LifterActualHeightMm: 120, PlcConnected: false);
        connection.Publish(expected);
        Assert.Equal(expected, await received.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(expected, service.LastControllerTelemetry);
        Assert.Null(service.LastStatus);
        clock.Advance(TimeSpan.FromSeconds(30));
        Assert.Equal(LinkState.Connected, service.State);
        var lost = WaitForState(service, LinkState.Lost);
        connection.Lose();
        await lost;
        clock.Advance(TimeSpan.FromSeconds(30));
        Assert.Equal(1, factory.Created);
        Assert.Equal(0, clock.ActiveTimerCount);
    }

    [Fact]
    public async Task OpcUa_metadata_does_not_survive_loss_or_a_snapshot_with_missing_fields()
    {
        var connection = new FakeConnection { SupportsDriveCommands = false };
        await using var service = new ControllerService(new FakeFactory(connection));
        var updates = Channel.CreateUnbounded<ControllerTelemetry>();
        service.ControllerTelemetryReceived += telemetry => updates.Writer.TryWrite(telemetry);
        await service.ConnectAsync(new ConnectionSettings("test") { Type = ControllerConnectionType.OpcUa });
        connection.Publish(new ControllerTelemetry(BatteryPercent: 70) { BrandCode = 1, Model = "old", SerialNumber = "old-serial" });
        await updates.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));

        connection.SetState(ControllerConnectionState.Reconnecting);
        Assert.Null(service.LastControllerTelemetry!.BrandCode);
        Assert.Null(service.LastControllerTelemetry.Model);
        Assert.Null(service.LastControllerTelemetry.SerialNumber);
        Assert.Null(service.LastControllerTelemetry.BatteryPercent);

        connection.SetState(ControllerConnectionState.Connected);
        connection.Publish(new ControllerTelemetry(BatteryPercent: 50) { BrandCode = 2, Model = "new", SerialNumber = "new-serial" });
        await updates.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("new", service.LastControllerTelemetry!.Model);
        connection.Publish(new ControllerTelemetry());
        await updates.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Null(service.LastControllerTelemetry!.BrandCode);
        Assert.Null(service.LastControllerTelemetry.Model);
        Assert.Null(service.LastControllerTelemetry.SerialNumber);
        Assert.Null(service.LastControllerTelemetry.BatteryPercent);
    }

    private static async Task WaitForState(ControllerService service, LinkState target)
    {
        if (service.State == target) return;
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnState(LinkState state) { if (state == target) completion.TrySetResult(); }
        service.StateChanged += OnState;
        try
        {
            if (service.State == target) return;
            await completion.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally { service.StateChanged -= OnState; }
    }

    private sealed class FakeFactory(params FakeConnection[] connections) : IControllerConnectionFactory
    {
        public int Created { get; private set; }
        public IControllerConnection Create(ConnectionSettings settings) => connections[Created++];
    }

    private sealed class FakeConnection : IControllerConnection
    {
        private readonly Channel<ControllerUpdate> _updates = Channel.CreateUnbounded<ControllerUpdate>();
        private readonly Channel<DriveCommand> _commands = Channel.CreateUnbounded<DriveCommand>();
        public ControllerConnectionState State { get; private set; }
        public bool IsConnected => State == ControllerConnectionState.Connected;
        public bool SupportsDriveCommands { get; init; } = true;
        public event Action<ControllerConnectionState>? StateChanged;
        public Task ConnectAsync(CancellationToken cancellationToken = default)
        {
            SetState(ControllerConnectionState.Connected);
            return Task.CompletedTask;
        }
        public Task DisconnectAsync(CancellationToken cancellationToken = default)
        {
            SetState(ControllerConnectionState.Disconnected);
            return Task.CompletedTask;
        }
        public Task SendCommandAsync(DriveCommand command, CancellationToken cancellationToken = default) =>
            _commands.Writer.WriteAsync(command, cancellationToken).AsTask();
        public async Task<ControllerUpdate?> ReceiveAsync(CancellationToken cancellationToken = default) =>
            await _updates.Reader.WaitToReadAsync(cancellationToken) ? await _updates.Reader.ReadAsync(cancellationToken) : null;
        public void Publish(ControllerUpdate update) => _updates.Writer.TryWrite(update);
        public void Lose() => _updates.Writer.TryComplete();
        public async Task<DriveCommand> NextCommandAsync() => await _commands.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        public async ValueTask DisposeAsync() => await DisconnectAsync();
        public void SetState(ControllerConnectionState state) { State = state; StateChanged?.Invoke(state); }
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        private readonly object _gate = new();
        private readonly List<ManualTimer> _timers = [];
        private TaskCompletionSource _changed = NewSignal();
        private long _ticks;
        public int ActiveTimerCount { get { lock (_gate) return _timers.Count; } }
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() { lock (_gate) return _ticks; }
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch + TimeSpan.FromTicks(GetTimestamp());

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(this, callback, state);
            lock (_gate) { _timers.Add(timer); timer.ChangeCore(dueTime, period); Signal(); }
            return timer;
        }

        public void Advance(TimeSpan amount)
        {
            List<ManualTimer> due;
            lock (_gate)
            {
                _ticks += amount.Ticks;
                due = _timers.Where(t => t.Due <= _ticks).ToList();
                foreach (var timer in due) timer.Due = timer.Period > 0 ? _ticks + timer.Period : long.MaxValue;
                Signal();
            }
            foreach (var timer in due) timer.Invoke();
        }

        public async Task WaitForTimerAsync(TimeSpan dueIn)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (true)
            {
                Task changed;
                lock (_gate)
                {
                    if (_timers.Any(t => t.Due != long.MaxValue && t.Due - _ticks == dueIn.Ticks)) return;
                    changed = _changed.Task;
                }
                await changed.WaitAsync(timeout.Token);
            }
        }

        private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
        private void Signal() { var old = _changed; _changed = NewSignal(); old.TrySetResult(); }

        private sealed class ManualTimer(ManualTimeProvider owner, TimerCallback callback, object? state) : ITimer
        {
            public long Due { get; set; } = long.MaxValue;
            public long Period { get; private set; }
            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                lock (owner._gate) { ChangeCore(dueTime, period); owner.Signal(); }
                return true;
            }
            public void ChangeCore(TimeSpan dueTime, TimeSpan period)
            {
                Due = dueTime == Timeout.InfiniteTimeSpan ? long.MaxValue : owner._ticks + dueTime.Ticks;
                Period = period == Timeout.InfiniteTimeSpan ? 0 : period.Ticks;
            }
            public void Invoke() => callback(state);
            public void Dispose() { lock (owner._gate) { Due = long.MaxValue; owner._timers.Remove(this); owner.Signal(); } }
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }
}
