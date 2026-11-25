using KionController.Core.Protocol;
using KionController.Core.Transport;

namespace KionController.Core.Services;

public enum LinkState { Disconnected, Connecting, Connected, Lost }

public sealed class ControllerService : IAsyncDisposable
{
    public const int SendPeriodMs = 100;
    public const int StatusTimeoutMs = 500;

    private TlsTcpTransport _transport = new();
    private readonly object _lock = new();
    private readonly SemaphoreSlim _sendGate = new(1, 1);
    private CancellationTokenSource? _cts;
    private CancellationTokenSource? _supervisorCts;
    private Task? _sendLoop, _recvLoop, _supervisor;

    private short _speed, _rotation;
    private bool _enable, _estop, _reset;
    private uint _seq;
    private long _lastStatusTicks;

    public LinkState State { get; private set; } = LinkState.Disconnected;
    public AgvFrame? LastStatus { get; private set; }

    public event Action<LinkState>? StateChanged;
    public event Action<AgvFrame>? StatusReceived;
    public event Action<AgvTelemetry>? TelemetryReceived;
    public AgvTelemetry? LastTelemetry { get; private set; }
    public event Action<AgvIdentity>? IdentityReceived;
    public AgvIdentity? LastIdentity { get; private set; }

    public async Task ConnectAsync(ConnectionSettings s)
    {
        await DisconnectAsync();
        SetState(LinkState.Connecting);
        try
        {
            await OpenSessionAsync(s, fresh: true);
        }
        catch
        {
            SetState(LinkState.Disconnected);
            throw;
        }

        _supervisorCts = new CancellationTokenSource();
        var supCt = _supervisorCts.Token;
        _supervisor = Task.Run(() => SupervisorAsync(s, supCt));
    }

    private async Task OpenSessionAsync(ConnectionSettings s, bool fresh)
    {
        var transport = new TlsTcpTransport();
        var cts = new CancellationTokenSource();
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            await transport.ConnectAsync(s.Host, s.Port, s.UseTls, s.PinnedThumbprint, timeout.Token);
            if (!string.IsNullOrWhiteSpace(s.Pin)) await AuthenticateAsync(transport, s.Pin, timeout.Token);
        }
        catch
        {
            await transport.DisposeAsync();
            cts.Dispose();
            throw;
        }

        _transport = transport;
        _cts = cts;
        lock (_lock)
        {
            _speed = 0; _rotation = 0;
            if (fresh) { _estop = false; _reset = false; _enable = true; }
        }
        Interlocked.Exchange(ref _lastStatusTicks, Environment.TickCount64);
        SetState(LinkState.Connected);
        var ct = cts.Token;
        _sendLoop = Task.Run(() => SendLoopAsync(ct));
        _recvLoop = Task.Run(() => ReceiveLoopAsync(ct));
    }

    private static async Task AuthenticateAsync(TlsTcpTransport transport, string pin, CancellationToken ct)
    {
        if (!AuthFrames.TryParsePin(pin, out var value))
            throw new UnauthorizedAccessException("The PIN must be 4 to 12 digits.");

        await transport.SendAsync(AuthFrames.CreateAuth(value), ct);
        try
        {
            while (true)
            {
                var f = await transport.ReceiveAsync(ct) ?? throw new IOException("Connection closed during PIN check.");
                if (f.Type != FrameType.AuthResult) continue;
                if (f.Flags == AuthFrames.Accepted) return;
                throw new UnauthorizedAccessException("Incorrect PIN.");
            }
        }
        catch (OperationCanceledException)
        {
            throw new TimeoutException("The AGV did not answer the PIN check.");
        }
    }

    private async Task CloseSessionAsync()
    {
        var cts = _cts;
        _cts = null;
        if (cts is null) return;

        cts.Cancel();
        if (_sendLoop is not null) await Task.WhenAny(_sendLoop, Task.Delay(500));
        if (_recvLoop is not null) await Task.WhenAny(_recvLoop, Task.Delay(500));
        await _transport.DisposeAsync();
        cts.Dispose();
    }

    /// <summary>Re-opens the session with exponential backoff while the link is lost. Speed stays 0 until the operator moves again.</summary>
    private async Task SupervisorAsync(ConnectionSettings s, CancellationToken ct)
    {
        const int minDelayMs = 1000, maxDelayMs = 8000;
        var delay = minDelayMs;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(500, ct);
                if (State != LinkState.Lost) { delay = minDelayMs; continue; }

                await Task.Delay(delay, ct);
                if (State != LinkState.Lost) continue;

                try
                {
                    await CloseSessionAsync();
                    await OpenSessionAsync(s, fresh: false);
                    delay = minDelayMs;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (UnauthorizedAccessException)
                {
                    await CloseSessionAsync();
                    SetState(LinkState.Disconnected);
                    return;
                }
                catch
                {
                    delay = Math.Min(delay * 2, maxDelayMs);
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>Values in -1000..1000.</summary>
    public void SetMove(short speed, short rotation)
    {
        lock (_lock)
        {
            _speed = Math.Clamp(speed, (short)-1000, (short)1000);
            _rotation = Math.Clamp(rotation, (short)-1000, (short)1000);
        }
    }

    public Task EmergencyStopAsync()
    {
        lock (_lock) { _estop = true; _enable = false; _speed = 0; _rotation = 0; }
        return SendNowAsync(CancellationToken.None);
    }

    public void RequestReset()
    {
        lock (_lock) { _reset = true; _estop = false; _enable = true; }
    }

    private AgvFrame BuildCommand()
    {
        lock (_lock)
        {
            ushort flags = 0;
            if (_estop) flags |= (ushort)CommandFlags.EStop;
            if (_reset) flags |= (ushort)CommandFlags.Reset;
            if (_enable && !_estop) flags |= (ushort)CommandFlags.Enable;
            _reset = false;

            return new AgvFrame(FrameType.Command, ++_seq,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                _estop ? (short)0 : _speed, _estop ? (short)0 : _rotation, flags);
        }
    }

    private async Task SendNowAsync(CancellationToken ct)
    {
        if (!_transport.IsConnected) return;
        await _sendGate.WaitAsync(ct);
        try { await _transport.SendAsync(BuildCommand(), ct); }
        finally { _sendGate.Release(); }
    }

    private async Task SendLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(SendPeriodMs));
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                await SendNowAsync(ct);

                if (Environment.TickCount64 - Interlocked.Read(ref _lastStatusTicks) > StatusTimeoutMs)
                {
                    lock (_lock) { _speed = 0; _rotation = 0; }
                    SetState(LinkState.Lost);
                }
            }
        }
        catch (OperationCanceledException) { }
        catch
        {
            lock (_lock) { _speed = 0; _rotation = 0; }
            SetState(LinkState.Lost);
        }
    }

    private async Task ReceiveLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var f = await _transport.ReceiveAsync(ct);
                if (f is null) { SetState(LinkState.Lost); return; }
                if (f.Value.Type == FrameType.Identity)
                {
                    var id = AgvIdentity.FromFrame(f.Value);
                    LastIdentity = id;
                    IdentityReceived?.Invoke(id);
                    continue;
                }
                if (f.Value.Type == FrameType.Telemetry)
                {
                    var t = AgvTelemetry.FromFrame(f.Value);
                    LastTelemetry = t;
                    TelemetryReceived?.Invoke(t);
                    continue;
                }
                if (f.Value.Type != FrameType.Status) continue;

                Interlocked.Exchange(ref _lastStatusTicks, Environment.TickCount64);
                LastStatus = f.Value;
                if (State == LinkState.Lost) SetState(LinkState.Connected);
                StatusReceived?.Invoke(f.Value);
            }
        }
        catch (OperationCanceledException) { }
        catch { SetState(LinkState.Lost); }
    }

    public async Task DisconnectAsync()
    {
        var supCts = _supervisorCts;
        _supervisorCts = null;
        if (supCts is not null)
        {
            supCts.Cancel();
            if (_supervisor is not null) await Task.WhenAny(_supervisor, Task.Delay(1000));
            supCts.Dispose();
        }

        await CloseSessionAsync();
        SetState(LinkState.Disconnected);
    }

    private void SetState(LinkState s)
    {
        if (State == s) return;
        State = s;
        StateChanged?.Invoke(s);
    }

    public async ValueTask DisposeAsync() => await DisconnectAsync();
}
