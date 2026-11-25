using KionController.Core.Protocol;
using KionController.Core.Services;
using KionController.Core.Transport;

namespace KionController.Core.Connections.Tcp;

/// <summary>A TCP session adapter. The caller owns reception, heartbeat monitoring and reconnection.</summary>
public sealed class TcpControllerConnection : IControllerConnection
{
    private readonly ConnectionSettings _settings;
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private readonly SemaphoreSlim _sendGate = new(1, 1);
    private readonly object _sync = new();
    private TlsTcpTransport? _transport;
    private CancellationTokenSource? _sessionCts;
    private int _state;
    private int _receiving;
    private bool _disposed;

    public TcpControllerConnection(ConnectionSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        _settings = settings;
    }

    public ControllerConnectionState State => (ControllerConnectionState)Volatile.Read(ref _state);
    public bool IsConnected => State == ControllerConnectionState.Connected && _transport?.IsConnected == true;
    public event Action<ControllerConnectionState>? StateChanged;

    public async Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        await _lifecycleGate.WaitAsync(cancellationToken);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            await CloseSessionAsync();
            SetState(ControllerConnectionState.Connecting);
            var transport = new TlsTcpTransport();
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(5));
                await transport.ConnectAsync(_settings.Host, _settings.Port, _settings.UseTls, _settings.PinnedThumbprint, timeout.Token);
                if (!string.IsNullOrWhiteSpace(_settings.Pin))
                    await AuthenticateAsync(transport, _settings.Pin, timeout.Token, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                lock (_sync)
                {
                    _transport = transport;
                    _sessionCts = new CancellationTokenSource();
                }
            }
            catch
            {
                try { await transport.DisposeAsync(); }
                catch (Exception cleanupError) { System.Diagnostics.Trace.TraceError("TCP cleanup failed: {0}", cleanupError); }
                SetState(cancellationToken.IsCancellationRequested
                    ? ControllerConnectionState.Disconnected : ControllerConnectionState.Faulted);
                throw;
            }
            SetState(ControllerConnectionState.Connected);
        }
        finally { _lifecycleGate.Release(); }
    }

    private static async Task AuthenticateAsync(TlsTcpTransport transport, string pin, CancellationToken timeoutToken, CancellationToken callerToken)
    {
        if (!AuthFrames.TryParsePin(pin, out var value))
            throw new UnauthorizedAccessException("The PIN must be 4 to 12 digits.");

        await transport.SendAsync(AuthFrames.CreateAuth(value), timeoutToken);
        try
        {
            while (true)
            {
                var frame = await transport.ReceiveAsync(timeoutToken) ?? throw new IOException("Connection closed during PIN check.");
                if (frame.Type != FrameType.AuthResult) continue;
                if (frame.Flags == AuthFrames.Accepted) return;
                throw new UnauthorizedAccessException("Incorrect PIN.");
            }
        }
        catch (OperationCanceledException) when (!callerToken.IsCancellationRequested)
        {
            throw new TimeoutException("The AGV did not answer the PIN check.");
        }
    }

    public async Task SendCommandAsync(DriveCommand command, CancellationToken cancellationToken = default)
    {
        var (transport, linked) = GetSession(cancellationToken);
        using (linked)
        {
            await _sendGate.WaitAsync(linked.Token);
            try
            {
                ushort flags = 0;
                if (command.EmergencyStop) flags |= (ushort)CommandFlags.EStop;
                if (command.Reset) flags |= (ushort)CommandFlags.Reset;
                if (command.Enable && !command.EmergencyStop) flags |= (ushort)CommandFlags.Enable;
                var frame = new AgvFrame(FrameType.Command, command.Sequence,
                    DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    command.EmergencyStop ? (short)0 : command.Speed,
                    command.EmergencyStop ? (short)0 : command.Rotation, flags);
                await transport.SendAsync(frame, linked.Token);
            }
            catch (OperationCanceledException) when (linked.IsCancellationRequested) { throw; }
            catch (Exception error)
            {
                MarkFailure(transport, error is IOException or System.Net.Sockets.SocketException
                    ? ControllerConnectionState.Lost : ControllerConnectionState.Faulted);
                throw;
            }
            finally { _sendGate.Release(); }
        }
    }

    public async Task<ControllerUpdate?> ReceiveAsync(CancellationToken cancellationToken = default)
    {
        if (Interlocked.CompareExchange(ref _receiving, 1, 0) != 0)
            throw new InvalidOperationException("Only one receiver may be active.");
        try
        {
            var (transport, linked) = GetSession(cancellationToken);
            using (linked)
            {
                try
                {
                    while (true)
                    {
                        var frame = await transport.ReceiveAsync(linked.Token);
                        if (frame is null)
                        {
                            MarkFailure(transport, ControllerConnectionState.Lost);
                            return null;
                        }
                        var value = frame.Value;
                        switch (value.Type)
                        {
                            case FrameType.Status:
                                return new ControllerTelemetry(Status: new ControllerStatus(value.A, value.B,
                                    (ControllerStatusFlags)value.Flags, value.Seq, value.TimestampMs));
                            case FrameType.Telemetry:
                                return new ControllerTelemetry(Math.Clamp(value.A, (short)0, (short)1000) / 10.0,
                                    (ControllerErrors)value.Flags);
                            case FrameType.Identity:
                                return new ControllerIdentity(AgvIdentity.FromFrame(value).Plate);
                        }
                    }
                }
                catch (OperationCanceledException) when (linked.IsCancellationRequested) { throw; }
                catch (Exception error)
                {
                    var state = error is InvalidDataException ? ControllerConnectionState.Faulted
                        : error is IOException or System.Net.Sockets.SocketException
                            ? ControllerConnectionState.Lost : ControllerConnectionState.Faulted;
                    MarkFailure(transport, state);
                    throw;
                }
            }
        }
        finally { Volatile.Write(ref _receiving, 0); }
    }

    private (TlsTcpTransport Transport, CancellationTokenSource Linked) GetSession(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_transport is null || _sessionCts is null || !IsConnected)
                throw new InvalidOperationException("Not connected");
            return (_transport, CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _sessionCts.Token));
        }
    }

    private void MarkFailure(TlsTcpTransport transport, ControllerConnectionState state)
    {
        lock (_sync)
        {
            if (!ReferenceEquals(_transport, transport) || State != ControllerConnectionState.Connected) return;
            Volatile.Write(ref _state, (int)state);
        }
        StateChanged?.Invoke(state);
    }

    public async Task DisconnectAsync(CancellationToken cancellationToken = default)
    {
        await _lifecycleGate.WaitAsync(cancellationToken);
        try { await CloseSessionAsync(); }
        finally { _lifecycleGate.Release(); }
    }

    private async Task CloseSessionAsync()
    {
        TlsTcpTransport? transport;
        CancellationTokenSource? cts;
        lock (_sync)
        {
            transport = _transport;
            cts = _sessionCts;
            _transport = null;
            _sessionCts = null;
        }
        try
        {
            try { cts?.Cancel(); }
            finally { if (transport is not null) await transport.DisposeAsync(); }
        }
        finally
        {
            cts?.Dispose();
            SetState(ControllerConnectionState.Disconnected);
        }
    }

    private void SetState(ControllerConnectionState state)
    {
        if (Interlocked.Exchange(ref _state, (int)state) != (int)state)
            StateChanged?.Invoke(state);
    }

    public async ValueTask DisposeAsync()
    {
        await _lifecycleGate.WaitAsync();
        try
        {
            if (_disposed) return;
            lock (_sync) { _disposed = true; }
            await CloseSessionAsync();
        }
        finally { _lifecycleGate.Release(); }
    }
}
