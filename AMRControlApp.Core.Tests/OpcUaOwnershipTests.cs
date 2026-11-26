using System.Threading.Channels;
using KionController.Core.Connections;
using KionController.Core.Connections.OpcUa;
using KionController.Core.Services;
using Opc.Ua;
using Opc.Ua.Client;
using System.Reflection;

namespace KionController.Core.Tests;

public class OpcUaOwnershipTests
{
    private static ConnectionSettings Settings() => new("unused")
    {
        OpcUaAllowUnsecuredEndpoint = true,
        OpcUaEndpointUrl = "opc.tcp://localhost:4840"
    };

    private sealed class Timer : IHeartbeatTimer
    {
        private readonly Channel<bool> _ticks = Channel.CreateUnbounded<bool>();
        public void Tick() => _ticks.Writer.TryWrite(true);
        public async ValueTask<bool> WaitForNextTickAsync(CancellationToken token) => await _ticks.Reader.ReadAsync(token);
        public void Dispose() { }
    }

    [Fact]
    public async Task Initial_false_then_explicit_request_and_release_do_not_change_plc_feedback()
    {
        var session = new OpcUaConnectionTests.FakeSession();
        var writes = new List<(NodeId, bool)>();
        session.OnControlRequest = (node, value, _) => { writes.Add((node, value)); return Task.CompletedTask; };
        var heartbeat = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.OnHeartbeat = (_, _, _) => { heartbeat.TrySetResult(); return Task.CompletedTask; };
        var timer = new Timer();
        await using var connection = new OpcUaControllerConnection(Settings(), (_, _) => Task.FromResult<IOpcUaSession>(session), heartbeatTimer: () => timer);
        await connection.ConnectAsync();
        Assert.Equal([(new NodeId("node-ACAControlRequest", 2), false)], writes);
        Assert.Equal(OpcUaRemoteTestData.State, connection.GetRemoteControlStatus());
        await Assert.ThrowsAsync<InvalidOperationException>(() => connection.RequestControlAsync());
        timer.Tick();
        await heartbeat.Task.WaitAsync(TimeSpan.FromSeconds(5));
        // The next timer wait begins only after the successful write has been recorded by the adapter.
        await WaitUntilAsync(async () => { try { await connection.RequestControlAsync(); return true; } catch (InvalidOperationException) { return false; } });
        Assert.Equal(OpcUaRemoteTestData.State, connection.GetRemoteControlStatus());
        session.Change(OpcUaField.ACAControlActive, new DataValue(Variant.From(true)));
        Assert.True(connection.GetRemoteControlStatus()!.ACAControlActive);
        await connection.ReleaseControlAsync();
        Assert.True(connection.GetRemoteControlStatus()!.ACAControlActive);
        session.Change(OpcUaField.ACAControlActive, new DataValue(Variant.From(false)));
        Assert.False(connection.GetRemoteControlStatus()!.ACAControlActive);
        Assert.Equal(new[] { false, true, false }, writes.Select(w => w.Item2));
    }

    [Fact]
    public async Task Unhealthy_communication_rejects_request_but_allows_release()
    {
        var session = new OpcUaConnectionTests.FakeSession();
        var writes = new List<bool>();
        session.OnControlRequest = (_, value, _) => { writes.Add(value); return Task.CompletedTask; };
        var heartbeat = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.OnHeartbeat = (_, _, _) => { heartbeat.TrySetResult(); return Task.CompletedTask; };
        var timer = new Timer();
        await using var connection = new OpcUaControllerConnection(Settings(), (_, _) => Task.FromResult<IOpcUaSession>(session), heartbeatTimer: () => timer);
        await connection.ConnectAsync();
        session.Change(OpcUaField.ACACommunicationOk, new DataValue(Variant.From(false)));
        timer.Tick();
        await heartbeat.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAsync<InvalidOperationException>(() => connection.RequestControlAsync());
        await connection.ReleaseControlAsync();
        Assert.Equal(new[] { false, false }, writes);
        await connection.DisconnectAsync();
        Assert.Null(connection.GetRemoteControlStatus());
        await Assert.ThrowsAsync<InvalidOperationException>(() => connection.RequestControlAsync());
    }

    [Fact]
    public async Task Reconnect_initializes_false_on_new_node_and_never_replays_request()
    {
        var first = new OpcUaConnectionTests.FakeSession();
        var second = new OpcUaConnectionTests.FakeSession();
        second.RemoteChildren.Single(x => x.BrowseName.Name == "ACAControlRequest").NodeId = new NodeId("new-request", 7);
        var writes = Channel.CreateUnbounded<(string, NodeId, bool)>();
        first.OnControlRequest = (node, value, _) => { writes.Writer.TryWrite(("old", node, value)); return Task.CompletedTask; };
        second.OnControlRequest = (node, value, _) => { writes.Writer.TryWrite(("new", node, value)); return Task.CompletedTask; };
        var heartbeat = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        first.OnHeartbeat = (_, _, _) => { heartbeat.TrySetResult(); return Task.CompletedTask; };
        var timer = new Timer();
        var sessions = new Queue<IOpcUaSession>([first, second]);
        var retry = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var connection = new OpcUaControllerConnection(Settings(), (_, _) => Task.FromResult(sessions.Dequeue()),
            (_, token) => retry.Task.WaitAsync(token), () => timer);
        await connection.ConnectAsync();
        Assert.Equal(("old", new NodeId("node-ACAControlRequest", 2), false), await writes.Reader.ReadAsync());
        timer.Tick();
        await heartbeat.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await WaitUntilAsync(async () => { try { await connection.RequestControlAsync(); return true; } catch (InvalidOperationException) { return false; } });
        Assert.True((await writes.Reader.ReadAsync()).Item3);
        first.Lose();
        Assert.Null(connection.GetRemoteControlStatus());
        retry.TrySetResult();
        Assert.Equal(("new", new NodeId("new-request", 7), false), await writes.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
        await WaitUntilAsync(() => Task.FromResult(connection.State == ControllerConnectionState.Connected));
        await Assert.ThrowsAsync<InvalidOperationException>(() => connection.RequestControlAsync());
        Assert.False(writes.Reader.TryRead(out _));
    }

    [Fact]
    public async Task Failed_request_invalidates_session_and_does_not_claim_ownership()
    {
        var session = new OpcUaConnectionTests.FakeSession();
        session.OnControlRequest = (_, value, _) => value ? Task.FromException(new IOException("write failed")) : Task.CompletedTask;
        var heartbeat = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.OnHeartbeat = (_, _, _) => { heartbeat.TrySetResult(); return Task.CompletedTask; };
        var timer = new Timer();
        var retry = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var connection = new OpcUaControllerConnection(Settings(), (_, _) => Task.FromResult<IOpcUaSession>(session),
            (_, token) => retry.Task.WaitAsync(token), () => timer);
        await connection.ConnectAsync();
        timer.Tick();
        await heartbeat.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await WaitUntilAsync(async () => { try { await connection.RequestControlAsync(); return false; } catch (InvalidOperationException) { return false; } catch (IOException) { return true; } });
        Assert.Equal(ControllerConnectionState.Reconnecting, connection.State);
        Assert.Null(connection.GetRemoteControlStatus());
    }

    [Fact]
    public async Task Initialization_write_failure_never_reports_connected()
    {
        var session = new OpcUaConnectionTests.FakeSession();
        session.OnControlRequest = (_, _, _) => Task.FromException(new IOException("write failed"));
        await using var connection = new OpcUaControllerConnection(Settings(), (_, _) => Task.FromResult<IOpcUaSession>(session));
        await Assert.ThrowsAsync<IOException>(() => connection.ConnectAsync());
        Assert.Equal(ControllerConnectionState.Faulted, connection.State);
        Assert.Null(session.SubscribedNodes);
        Assert.Equal(1, session.Disposed);
    }

    [Fact]
    public async Task Disconnect_cancels_an_inflight_release_and_waits_for_session_cleanup()
    {
        var session = new OpcUaConnectionTests.FakeSession();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        session.OnControlRequest = async (_, _, token) =>
        {
            if (Interlocked.Increment(ref calls) == 1) return;
            started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
        };
        await using var connection = new OpcUaControllerConnection(Settings(), (_, _) => Task.FromResult<IOpcUaSession>(session));
        await connection.ConnectAsync();
        var release = connection.ReleaseControlAsync();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await connection.DisconnectAsync().WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => release);
        Assert.Equal(ControllerConnectionState.Disconnected, connection.State);
        Assert.Equal(1, session.Disposed);
    }

    [Fact]
    public async Task Sdk_writes_boolean_and_validates_node_status()
    {
        var native = DispatchProxy.Create<ISession, OpcUaHeartbeatTests.WriteSessionProxy>();
        var proxy = (OpcUaHeartbeatTests.WriteSessionProxy)(object)native;
        await using var session = new SdkOpcUaSession(native, null);
        var node = new NodeId("request", 5);
        await session.WriteControlRequestAsync(node, true, CancellationToken.None);
        Assert.Equal(node, proxy.Request!.NodeId);
        Assert.True(proxy.Request.Value.WrappedValue.TryGetValue(out bool value));
        Assert.True(value);
        proxy.Status = StatusCodes.BadNotWritable;
        await Assert.ThrowsAsync<ServiceResultException>(() => session.WriteControlRequestAsync(node, false, CancellationToken.None));
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!await condition()) await Task.Delay(1, timeout.Token);
    }
}
