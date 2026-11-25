using System.Reflection;
using System.Threading.Channels;
using KionController.Core.Connections;
using KionController.Core.Connections.OpcUa;
using KionController.Core.Services;
using Opc.Ua;
using Opc.Ua.Client;

namespace KionController.Core.Tests;

public class OpcUaHeartbeatTests
{
    private static ConnectionSettings Settings() => new("unused")
    {
        OpcUaAllowUnsecuredEndpoint = true,
        OpcUaEndpointUrl = "opc.tcp://localhost:4840"
    };

    [Fact]
    public async Task Writes_int32_zero_then_increments_once_per_100ms_period()
    {
        var session = new OpcUaConnectionTests.FakeSession();
        var writes = Channel.CreateUnbounded<(NodeId Node, int Value)>();
        session.OnHeartbeat = (node, value, token) => { writes.Writer.TryWrite((node, value)); return Task.CompletedTask; };
        var timer = new ControlledDelay();
        await using var connection = new OpcUaControllerConnection(Settings(), (_, _) => Task.FromResult<IOpcUaSession>(session), heartbeatTimer: () => new TestHeartbeatTimer(timer));
        await connection.ConnectAsync();
        var tick = await timer.NextAsync();
        Assert.Equal(TimeSpan.FromMilliseconds(100), tick.Duration);
        Assert.False(writes.Reader.TryRead(out _));
        for (var expected = 0; expected < 3; expected++)
        {
            Assert.Equal(TimeSpan.FromMilliseconds(100), tick.Duration);
            tick.Release();
            var write = await writes.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(new NodeId("node-ACAHeartbeat", 2), write.Node);
            Assert.Equal(expected, write.Value);
            tick = await timer.NextAsync();
        }
        await connection.DisconnectAsync();
        Assert.True(tick.Token.IsCancellationRequested);
        tick.Release();
        Assert.False(writes.Reader.TryRead(out _));
    }

    [Fact]
    public void Increment_wraps_signed_int32_without_overflow() =>
        Assert.Equal(int.MinValue, OpcUaControllerConnection.NextHeartbeat(int.MaxValue));

    [Fact]
    public async Task Lost_session_cancels_pending_write_and_never_uses_old_node_after_reconnection()
    {
        var first = new OpcUaConnectionTests.FakeSession();
        var second = new OpcUaConnectionTests.FakeSession();
        second.RemoteChildren.Single(x => x.BrowseName.Name == "ACAHeartbeat").NodeId = new NodeId("new-heartbeat", 7);
        var writes = Channel.CreateUnbounded<(string Session, NodeId Node, int Value)>();
        var pendingWrite = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        first.OnHeartbeat = async (node, value, token) =>
        {
            writes.Writer.TryWrite(("old", node, value));
            if (value == 1) await pendingWrite.Task.WaitAsync(token);
        };
        second.OnHeartbeat = (node, value, token) => { writes.Writer.TryWrite(("new", node, value)); return Task.CompletedTask; };
        var sessions = new Queue<IOpcUaSession>([first, second]);
        var heartbeat = new ControlledDelay();
        var retry = new ControlledDelay();
        await using var connection = new OpcUaControllerConnection(Settings(), (_, _) => Task.FromResult(sessions.Dequeue()), retry.DelayAsync, () => new TestHeartbeatTimer(heartbeat));
        await connection.ConnectAsync();
        (await heartbeat.NextAsync()).Release();
        Assert.Equal(("old", new NodeId("node-ACAHeartbeat", 2), 0), await writes.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
        (await heartbeat.NextAsync()).Release();
        Assert.Equal(("old", new NodeId("node-ACAHeartbeat", 2), 1), await writes.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
        first.Lose();
        Assert.Equal(ControllerConnectionState.Reconnecting, connection.State);
        var backoff = await retry.NextAsync();
        Assert.Equal(new[] { "subscription", "session" }, first.DisposalOrder);
        Assert.False(writes.Reader.TryRead(out _));
        pendingWrite.TrySetResult();
        backoff.Release();
        var tick = await heartbeat.NextAsync();
        Assert.Equal(ControllerConnectionState.Connected, connection.State);
        tick.Release();
        Assert.Equal(("new", new NodeId("new-heartbeat", 7), 0), await writes.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
        (await heartbeat.NextAsync()).Release();
        Assert.Equal(("new", new NodeId("new-heartbeat", 7), 1), await writes.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(writes.Reader.TryRead(out _));
    }

    [Fact]
    public async Task Write_failure_and_simultaneous_loss_notifications_start_only_one_retry_loop()
    {
        var session = new OpcUaConnectionTests.FakeSession();
        var attempts = 0;
        session.OnHeartbeat = (node, value, token) =>
        {
            Interlocked.Increment(ref attempts);
            session.Lose();
            session.Lose();
            throw new IOException("connection lost");
        };
        var openCount = 0;
        var heartbeat = new ControlledDelay();
        var retry = new ControlledDelay();
        await using var connection = new OpcUaControllerConnection(Settings(), (_, _) =>
        {
            Interlocked.Increment(ref openCount);
            return Task.FromResult<IOpcUaSession>(session);
        }, retry.DelayAsync, () => new TestHeartbeatTimer(heartbeat));
        await connection.ConnectAsync();
        (await heartbeat.NextAsync()).Release();
        var backoff = await retry.NextAsync();
        Assert.Equal(TimeSpan.FromSeconds(1), backoff.Duration);
        Assert.Equal(ControllerConnectionState.Reconnecting, connection.State);
        Assert.Equal(1, attempts);
        Assert.Equal(1, openCount);
        Assert.Equal(1, retry.Requests);
        await connection.DisconnectAsync();
        Assert.True(backoff.Token.IsCancellationRequested);
    }

    [Fact]
    public async Task Async_write_failures_alone_recover_once_per_session()
    {
        var first = new OpcUaConnectionTests.FakeSession();
        var second = new OpcUaConnectionTests.FakeSession();
        var writes = Channel.CreateUnbounded<int>();
        first.OnHeartbeat = (node, value, token) => { writes.Writer.TryWrite(value); return Task.FromException(new IOException("disconnected")); };
        second.OnHeartbeat = (node, value, token) => { writes.Writer.TryWrite(value); return Task.FromException(new IOException("disconnected")); };
        var sessions = new Queue<IOpcUaSession>([first, second]);
        var heartbeat = new ControlledDelay();
        var retry = new ControlledDelay();
        var opened = 0;
        await using var connection = new OpcUaControllerConnection(Settings(), (_, _) =>
        {
            Interlocked.Increment(ref opened);
            return Task.FromResult(sessions.Dequeue());
        }, retry.DelayAsync, () => new TestHeartbeatTimer(heartbeat));
        await connection.ConnectAsync();
        (await heartbeat.NextAsync()).Release();
        Assert.Equal(0, await writes.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
        var firstRetry = await retry.NextAsync();
        Assert.Equal(ControllerConnectionState.Reconnecting, connection.State);
        Assert.Equal(1, retry.Requests);
        firstRetry.Release();
        (await heartbeat.NextAsync()).Release();
        Assert.Equal(0, await writes.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
        var secondRetry = await retry.NextAsync();
        Assert.Equal(ControllerConnectionState.Reconnecting, connection.State);
        Assert.Equal(2, opened);
        Assert.Equal(2, retry.Requests);
        await connection.DisconnectAsync();
        Assert.True(secondRetry.Token.IsCancellationRequested);
    }

    [Fact]
    public async Task Missing_heartbeat_is_not_satisfied_by_simulation_node()
    {
        var session = new OpcUaConnectionTests.FakeSession();
        session.Children = [.. session.Children, session.RemoteChildren.Last()];
        session.RemoteChildren = session.RemoteChildren.Where(x => x.BrowseName.Name != "ACAHeartbeat").ToArray();
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => OpcUaMapping.ResolveAsync(session, CancellationToken.None));
        Assert.Contains("ACAHeartbeat", error.Message);
    }

    [Fact]
    public async Task Sdk_writes_int32_value_and_checks_per_node_status()
    {
        var native = DispatchProxy.Create<ISession, WriteSessionProxy>();
        var proxy = (WriteSessionProxy)(object)native;
        await using var session = new SdkOpcUaSession(native, null);
        var node = new NodeId("dynamic-heartbeat", 5);
        await session.WriteHeartbeatAsync(node, int.MinValue, CancellationToken.None);
        Assert.NotNull(proxy.Request);
        Assert.Equal(node, proxy.Request.NodeId);
        Assert.Equal(Attributes.Value, proxy.Request.AttributeId);
        Assert.True(proxy.Request.Value.WrappedValue.TryGetValue(out int actual));
        Assert.Equal(int.MinValue, actual);
        proxy.Status = StatusCodes.BadNotWritable;
        await Assert.ThrowsAsync<ServiceResultException>(() => session.WriteHeartbeatAsync(node, 1, CancellationToken.None));
        proxy.Status = StatusCodes.Good;
        proxy.ServiceStatus = StatusCodes.BadCommunicationError;
        await Assert.ThrowsAsync<InvalidDataException>(() => session.WriteHeartbeatAsync(node, 1, CancellationToken.None));
        proxy.ServiceStatus = StatusCodes.Good;
        proxy.EmptyResults = true;
        await Assert.ThrowsAsync<InvalidDataException>(() => session.WriteHeartbeatAsync(node, 1, CancellationToken.None));
    }

    public class WriteSessionProxy : DispatchProxy
    {
        public WriteValue? Request { get; private set; }
        public StatusCode Status { get; set; } = StatusCodes.Good;
        public StatusCode ServiceStatus { get; set; } = StatusCodes.Good;
        public bool EmptyResults { get; set; }
        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            switch (method!.Name)
            {
                case "add_KeepAlive":
                case "remove_KeepAlive":
                case "Dispose": return null;
                case "CloseAsync": return Task.FromResult(StatusCodes.Good);
                case "WriteAsync":
                    var requests = (ArrayOf<WriteValue>)args![1]!;
                    Request = ((WriteValue[]?)requests)!.Single();
                    return ValueTask.FromResult(new WriteResponse
                    {
                        ResponseHeader = new ResponseHeader { ServiceResult = ServiceStatus },
                        Results = EmptyResults ? Array.Empty<StatusCode>() : new StatusCode[] { Status }
                    });
                default: throw new NotSupportedException(method.Name);
            }
        }
    }

    private sealed class TestHeartbeatTimer(ControlledDelay ticks) : IHeartbeatTimer
    {
        public async ValueTask<bool> WaitForNextTickAsync(CancellationToken cancellationToken)
        {
            await ticks.DelayAsync(TimeSpan.FromMilliseconds(100), cancellationToken);
            return true;
        }
        public void Dispose() { }
    }

    private sealed class ControlledDelay
    {
        private readonly Channel<Request> _requests = Channel.CreateUnbounded<Request>();
        private int _count;
        public int Requests => Volatile.Read(ref _count);
        public async Task DelayAsync(TimeSpan duration, CancellationToken token)
        {
            Interlocked.Increment(ref _count);
            var request = new Request(duration, token);
            _requests.Writer.TryWrite(request);
            await request.Completion.Task.WaitAsync(token);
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
}
