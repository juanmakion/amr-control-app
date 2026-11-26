using System.Collections.Concurrent;
using System.Threading.Channels;
using KionController.Core.Services;

namespace KionController.Core.Tests;

public class JoystickCommandPublisherTests
{
    private sealed class Timer : IJoystickPublisherTimer
    {
        private readonly Channel<bool> _ticks = Channel.CreateUnbounded<bool>();
        public void Tick() => _ticks.Writer.TryWrite(true);
        public ValueTask<bool> WaitAsync(CancellationToken cancellationToken) => _ticks.Reader.ReadAsync(cancellationToken);
        public void Dispose() { }
    }

    private sealed class FakePlc : IJoystickCommandTransport
    {
        private readonly Channel<(short Linear, short Angular, bool Deadman, ushort Sequence)> _commits = Channel.CreateUnbounded<(short, short, bool, ushort)>();
        public ConcurrentQueue<string> Writes { get; } = new();
        public string? FailOnce { get; set; }
        public TaskCompletionSource? LinearStarted { get; set; }
        public TaskCompletionSource? ReleaseLinear { get; set; }
        private short _linear, _angular;
        private bool _deadman;
        private void Record(string field)
        {
            Writes.Enqueue(field);
            if (FailOnce == field) { FailOnce = null; throw new IOException($"Simulated {field} failure"); }
        }
        public async Task WriteLinearAsync(short value, CancellationToken cancellationToken)
        {
            Record("linear");
            if (value != 0 && ReleaseLinear is { } release)
            {
                LinearStarted!.TrySetResult();
                await release.Task;
            }
            _linear = value;
        }
        public Task WriteAngularAsync(short value, CancellationToken cancellationToken) { Record("angular"); _angular = value; return Task.CompletedTask; }
        public Task WriteDeadmanAsync(bool value, CancellationToken cancellationToken) { Record("deadman"); _deadman = value; return Task.CompletedTask; }
        public Task WriteSequenceAsync(ushort value, CancellationToken cancellationToken)
        {
            Record("sequence");
            _commits.Writer.TryWrite((_linear, _angular, _deadman, value));
            return Task.CompletedTask;
        }
        public async Task<(short Linear, short Angular, bool Deadman, ushort Sequence)> NextAsync() =>
            await _commits.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Active_hold_publishes_calculated_speeds_and_increments_on_each_tick()
    {
        var plc = new FakePlc(); var timer = new Timer();
        await using var publisher = new JoystickCommandPublisher(plc, () => timer);
        await publisher.ActivateAsync(10);
        Assert.Equal(((short)0, (short)0, false, (ushort)11), await plc.NextAsync());
        await publisher.SetPermissionAsync(true);
        var axes = JoystickMath.ShapeAxes(-0.54, 0.54);
        publisher.BeginOrUpdateInteraction(JoystickMath.RequestedSpeed(axes.Linear, 50, 2000)!.Value,
            JoystickMath.RequestedSpeed(axes.Angular, 50, 1000)!.Value);
        timer.Tick();
        Assert.Equal(((short)250, (short)125, true, (ushort)12), await plc.NextAsync());
        timer.Tick();
        Assert.Equal(((short)250, (short)125, true, (ushort)13), await plc.NextAsync());
        Assert.Equal(new[] { "linear", "angular", "deadman", "sequence", "linear", "angular", "deadman", "sequence", "linear", "angular", "deadman", "sequence" }, plc.Writes.ToArray());
        Assert.Equal((ushort)13, publisher.CommittedSequence);
    }

    [Theory]
    [InlineData("release")]
    [InlineData("cancel")]
    [InlineData("permission")]
    [InlineData("ownership")]
    [InlineData("page")]
    [InlineData("disconnect")]
    [InlineData("dispose")]
    public async Task Stop_conditions_immediately_publish_zero_without_an_extra_tick(string reason)
    {
        var plc = new FakePlc(); var timer = new Timer();
        var publisher = new JoystickCommandPublisher(plc, () => timer);
        await publisher.ActivateAsync(0); await plc.NextAsync();
        await publisher.SetPermissionAsync(true);
        publisher.BeginOrUpdateInteraction(100, -50); timer.Tick(); await plc.NextAsync();
        if (reason is "release" or "cancel") await publisher.EndInteractionAsync();
        else if (reason == "permission") await publisher.SetPermissionAsync(false);
        else if (reason == "dispose") await publisher.DisposeAsync();
        else await publisher.DeactivateAsync();
        Assert.Equal(((short)0, (short)0, false, (ushort)3), await plc.NextAsync());
        Assert.Equal(((short)0, (short)0, false), publisher.Requested);
        await publisher.DisposeAsync();
    }

    [Fact]
    public async Task Permission_is_required_and_restoration_does_not_resume_interaction()
    {
        var plc = new FakePlc(); var timer = new Timer();
        await using var publisher = new JoystickCommandPublisher(plc, () => timer);
        await publisher.ActivateAsync(0); await plc.NextAsync();
        Assert.Throws<InvalidOperationException>(() => publisher.BeginOrUpdateInteraction(100, 0));
        await publisher.SetPermissionAsync(true);
        publisher.BeginOrUpdateInteraction(100, 0);
        await publisher.SetPermissionAsync(false); await plc.NextAsync();
        await publisher.SetPermissionAsync(true);
        Assert.Equal(((short)0, (short)0, false), publisher.Requested);
    }

    [Fact]
    public async Task Sequence_wraps_and_reactivation_uses_new_synchronized_sequence()
    {
        var plc = new FakePlc(); var timers = new Queue<Timer>([new Timer(), new Timer()]);
        var first = timers.Peek();
        await using var publisher = new JoystickCommandPublisher(plc, () => timers.Dequeue());
        await publisher.ActivateAsync(65533); Assert.Equal((ushort)65534, (await plc.NextAsync()).Sequence);
        await publisher.SetPermissionAsync(true); publisher.BeginOrUpdateInteraction(5, 0);
        first.Tick(); Assert.Equal((ushort)65535, (await plc.NextAsync()).Sequence);
        first.Tick(); Assert.Equal((ushort)0, (await plc.NextAsync()).Sequence);
        first.Tick(); Assert.Equal((ushort)1, (await plc.NextAsync()).Sequence);
        await publisher.DeactivateAsync(); await plc.NextAsync();
        await publisher.ActivateAsync(120); Assert.Equal((ushort)121, (await plc.NextAsync()).Sequence);
        Assert.Equal(((short)0, (short)0, false), publisher.Requested);
        Assert.Throws<InvalidOperationException>(() => publisher.BeginOrUpdateInteraction(1, 0));
    }

    [Theory]
    [InlineData("linear")]
    [InlineData("angular")]
    [InlineData("deadman")]
    public async Task Failed_precommit_write_stops_and_attempts_zero_without_false_commit(string field)
    {
        var plc = new FakePlc(); var timer = new Timer();
        await using var publisher = new JoystickCommandPublisher(plc, () => timer);
        await publisher.ActivateAsync(5); await plc.NextAsync();
        await publisher.SetPermissionAsync(true); publisher.BeginOrUpdateInteraction(300, -20);
        plc.FailOnce = field; timer.Tick();
        var stop = await plc.NextAsync();
        Assert.Equal(((short)0, (short)0, false, (ushort)7), stop);
        Assert.Equal(((short)0, (short)0, false), publisher.Requested);
        Assert.NotNull(publisher.LastError);
        Assert.Throws<InvalidOperationException>(() => publisher.BeginOrUpdateInteraction(1, 0));
        await Assert.ThrowsAsync<InvalidOperationException>(() => publisher.SetPermissionAsync(true));
    }

    [Fact]
    public async Task Stop_during_inflight_write_prevents_old_cycle_commit_and_serializes_stop()
    {
        var plc = new FakePlc { LinearStarted = new(TaskCreationOptions.RunContinuationsAsynchronously), ReleaseLinear = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        var timer = new Timer();
        await using var publisher = new JoystickCommandPublisher(plc, () => timer);
        await publisher.ActivateAsync(0); await plc.NextAsync();
        await publisher.SetPermissionAsync(true); publisher.BeginOrUpdateInteraction(100, 25);
        timer.Tick(); await plc.LinearStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        timer.Tick();
        var stop = publisher.EndInteractionAsync();
        Assert.False(stop.IsCompleted);
        plc.ReleaseLinear.SetResult();
        await stop.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(((short)0, (short)0, false, (ushort)2), await plc.NextAsync());
        Assert.Equal((ushort)2, publisher.CommittedSequence);
    }

    private sealed class GuardedPlc(FakePlc inner) : IJoystickCommandTransport, IJoystickGuardedCommitTransport
    {
        public TaskCompletionSource CommitStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource AllowCommit { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task WriteLinearAsync(short value, CancellationToken token) => inner.WriteLinearAsync(value, token);
        public Task WriteAngularAsync(short value, CancellationToken token) => inner.WriteAngularAsync(value, token);
        public Task WriteDeadmanAsync(bool value, CancellationToken token) => inner.WriteDeadmanAsync(value, token);
        public Task WriteSequenceAsync(ushort value, CancellationToken token) => inner.WriteSequenceAsync(value, token);
        public async Task<bool> WriteSequenceIfCurrentAsync(ushort value, Func<bool> isCurrent, CancellationToken token)
        {
            CommitStarted.TrySetResult();
            await AllowCommit.Task;
            if (!isCurrent()) return false;
            await inner.WriteSequenceAsync(value, token);
            return true;
        }
    }

    [Fact]
    public async Task Invalidation_at_commit_guard_prevents_old_command_commit()
    {
        var plc = new FakePlc(); var guarded = new GuardedPlc(plc); var timer = new Timer();
        await using var publisher = new JoystickCommandPublisher(guarded, () => timer);
        await publisher.ActivateAsync(0); await plc.NextAsync();
        await publisher.SetPermissionAsync(true); publisher.BeginOrUpdateInteraction(100, 10);
        timer.Tick(); await guarded.CommitStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var stop = publisher.SetPermissionAsync(false);
        guarded.AllowCommit.TrySetResult();
        await stop.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(((short)0, (short)0, false, (ushort)2), await plc.NextAsync());
        Assert.Equal((ushort)2, publisher.CommittedSequence);
        Assert.False(publisher.CommittedDeadman);
    }

    [Fact]
    public async Task Failed_sequence_is_never_reused_and_deadman_is_last_confirmed_commit()
    {
        var plc = new FakePlc(); var timer = new Timer();
        var publisher = new JoystickCommandPublisher(plc, () => timer);
        await publisher.ActivateAsync(0); await plc.NextAsync();
        await publisher.SetPermissionAsync(true); publisher.BeginOrUpdateInteraction(100, 0);
        Assert.False(publisher.CommittedDeadman);
        timer.Tick(); await plc.NextAsync();
        Assert.True(publisher.CommittedDeadman);
        plc.FailOnce = "sequence"; timer.Tick();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (publisher.LastError is null) await Task.Delay(10, timeout.Token);
        Assert.True(publisher.CommittedDeadman);
        Assert.Equal((ushort)2, publisher.CommittedSequence);
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await publisher.DisposeAsync());
        Assert.Equal(3, plc.Writes.Count(x => x == "sequence"));
    }

    [Fact]
    public async Task Repeated_activation_does_not_start_multiple_timers()
    {
        var plc = new FakePlc(); var timer = new Timer(); var created = 0;
        await using var publisher = new JoystickCommandPublisher(plc, () => { created++; return timer; });
        await publisher.ActivateAsync(0); await plc.NextAsync();
        await publisher.ActivateAsync(900);
        Assert.Equal(1, created);
        await publisher.SetPermissionAsync(true); publisher.BeginOrUpdateInteraction(50, 0);
        timer.Tick(); Assert.Equal((ushort)2, (await plc.NextAsync()).Sequence);
    }
}
