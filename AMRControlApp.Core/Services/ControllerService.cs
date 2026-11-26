using KionController.Core.Connections;
using KionController.Core.Protocol;

namespace KionController.Core.Services;

public enum LinkState { Disconnected, Connecting, Connected, Lost, Reconnecting, Faulted }

public sealed class ControllerService : IAsyncDisposable
{
    public const int SendPeriodMs = 100;
    public const int StatusTimeoutMs = 500;

    private readonly IControllerConnectionFactory _connectionFactory;
    private readonly TimeProvider _timeProvider;
    private IControllerConnection? _connection;
    private readonly object _lock = new();
    private readonly SemaphoreSlim _sendGate = new(1, 1);
    private CancellationTokenSource? _cts;
    private CancellationTokenSource? _supervisorCts;
    private Task? _sendLoop, _recvLoop, _supervisor;
    private Action<ControllerConnectionState>? _opcUaStateHandler;
    private Action? _simulationDiagnosticsHandler;

    public ControllerService() : this(new ControllerConnectionFactory(), TimeProvider.System) { }

    public ControllerService(IControllerConnectionFactory connectionFactory) : this(connectionFactory, TimeProvider.System) { }

    public ControllerService(IControllerConnectionFactory connectionFactory, TimeProvider timeProvider)
    {
        _connectionFactory = connectionFactory ?? throw new ArgumentNullException(nameof(connectionFactory));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
    }

    private short _speed, _rotation;
    private bool _enable, _estop, _reset;
    private uint _seq;
    private long _lastStatusTicks;

    public LinkState State { get; private set; } = LinkState.Disconnected;
    public ControllerConnectionType ConnectionType { get; private set; } = ControllerConnectionType.Tcp;
    public bool SupportsDriveCommands => _connection?.SupportsDriveCommands == true;
    public AgvFrame? LastStatus { get; private set; }

    public event Action<LinkState>? StateChanged;
    public event Action<AgvFrame>? StatusReceived;
    public event Action<AgvTelemetry>? TelemetryReceived;
    public AgvTelemetry? LastTelemetry { get; private set; }
    public event Action<AgvIdentity>? IdentityReceived;
    public AgvIdentity? LastIdentity { get; private set; }

    public event Action<ControllerTelemetry>? ControllerTelemetryReceived;
    public ControllerTelemetry? LastControllerTelemetry { get; private set; }
    public event Action<ControllerIdentity>? ControllerIdentityReceived;
    public ControllerIdentity? LastControllerIdentity { get; private set; }
    public event Action<Exception>? ConnectionError;
    /// <summary>Raised asynchronously when simulation diagnostics may have changed; re-read the properties.</summary>
    public event Action? SimulationDiagnosticsChanged;
    /// <summary>True only for a connected OPC UA simulation-capable configuration; not proof of server identity or PLC authorization.</summary>
    public bool SimulationCommandMode => (_connection as ISimulationCommandConnection)?.SimulationCommandMode == true;
    /// <summary>Last sequence successfully written, or null until a sequence write succeeds.</summary>
    public ushort? SimulationCommittedSequence => (_connection as ISimulationCommandConnection)?.SimulationCommittedSequence;
    /// <summary>Deadman in the last successfully committed sequence; false if none has committed. Not PLC acceptance.</summary>
    public bool SimulationDeadman => (_connection as ISimulationCommandConnection)?.SimulationDeadman == true;
    /// <summary>Most recent simulation setup or publishing error for this connection.</summary>
    public Exception? SimulationLastError => (_connection as ISimulationCommandConnection)?.SimulationLastError;

    public Task SetSimulationPageActiveAsync(bool active) =>
        (_connection as ISimulationCommandConnection ?? throw new NotSupportedException("Simulation commands are unavailable."))
            .SetSimulationPageActiveAsync(active);

    /// <summary>Updates an existing interaction; use the overload with isNewInteraction to start one.</summary>
    public void SetSimulationJoystick(short linear, short angular) => SetSimulationJoystick(linear, angular, false);
    /// <summary>Pass true only on a fresh touch; updates must pass false. Values are PLC Int16 units.</summary>
    public void SetSimulationJoystick(short linear, short angular, bool isNewInteraction) =>
        (_connection as ISimulationCommandConnection ?? throw new NotSupportedException("Simulation commands are unavailable."))
            .SetSimulationJoystick(linear, angular, isNewInteraction);
    public Task EndSimulationJoystickAsync() =>
        (_connection as ISimulationCommandConnection)?.EndSimulationJoystickAsync() ?? Task.CompletedTask;

    public async Task ConnectAsync(ConnectionSettings s)
    {
        ArgumentNullException.ThrowIfNull(s);
        if (s.EnableSimulationMotionCommands && s.Type != ControllerConnectionType.OpcUa)
            throw new InvalidOperationException("Simulation motion commands require an OPC UA connection, a Simulation build and endpoint opc.tcp://192.168.100.2:4840.");
        await DisconnectAsync();
        ConnectionType = s.Type;
        LastControllerTelemetry = null;
        LastControllerIdentity = null;
        LastTelemetry = null;
        LastIdentity = null;
        LastStatus = null;
        SetState(LinkState.Connecting);
        try
        {
            await OpenSessionAsync(s, fresh: true);
        }
        catch
        {
            SetState(s.Type == ControllerConnectionType.OpcUa ? LinkState.Faulted : LinkState.Disconnected);
            throw;
        }

        if (SupportsDriveCommands)
        {
            _supervisorCts = new CancellationTokenSource();
            var supCt = _supervisorCts.Token;
            _supervisor = Task.Run(() => SupervisorAsync(s, supCt));
        }
    }

    private async Task OpenSessionAsync(ConnectionSettings s, bool fresh, CancellationToken cancellationToken = default)
    {
        var connection = _connectionFactory.Create(s);
        var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        try
        {
            await connection.ConnectAsync(cts.Token);
            cts.Token.ThrowIfCancellationRequested();
        }
        catch
        {
            await connection.DisposeAsync();
            cts.Dispose();
            throw;
        }

        _connection = connection;
        _cts = cts;
        if (connection is ISimulationCommandConnection simulation)
        {
            _simulationDiagnosticsHandler = () => { if (ReferenceEquals(_connection, connection)) SimulationDiagnosticsChanged?.Invoke(); };
            simulation.SimulationDiagnosticsChanged += _simulationDiagnosticsHandler;
        }
        lock (_lock)
        {
            _speed = 0; _rotation = 0;
            if (fresh) { _estop = false; _reset = false; _enable = true; }
        }
        Interlocked.Exchange(ref _lastStatusTicks, _timeProvider.GetTimestamp());
        var ct = cts.Token;
        if (s.Type == ControllerConnectionType.OpcUa)
        {
            var stateChanged = false;
            _opcUaStateHandler = state =>
            {
                lock (_lock)
                {
                    if (!ReferenceEquals(_connection, connection) || ct.IsCancellationRequested) return;
                    stateChanged = true;
                    SetState(MapOpcUaState(state));
                }
            };
            connection.StateChanged += _opcUaStateHandler;
            var initialState = connection.State;
            lock (_lock) { if (!stateChanged) SetState(MapOpcUaState(initialState)); }
        }
        else SetState(LinkState.Connected);
        _sendLoop = connection.SupportsDriveCommands ? Task.Run(() => SendLoopAsync(connection, ct)) : null;
        _recvLoop = Task.Run(() => ReceiveLoopAsync(connection, ct));
    }

    private static LinkState MapOpcUaState(ControllerConnectionState state) => state switch
    {
        ControllerConnectionState.Connecting => LinkState.Connecting,
        ControllerConnectionState.Connected => LinkState.Connected,
        ControllerConnectionState.Reconnecting => LinkState.Reconnecting,
        ControllerConnectionState.Faulted => LinkState.Faulted,
        ControllerConnectionState.Lost => LinkState.Lost,
        _ => LinkState.Disconnected
    };

    private async Task CloseSessionAsync()
    {
        var cts = _cts;
        _cts = null;
        if (cts is null) return;

        cts.Cancel();
        var connection = _connection;
        lock (_lock) _connection = null;
        if (connection is not null && _opcUaStateHandler is not null) connection.StateChanged -= _opcUaStateHandler;
        _opcUaStateHandler = null;
        if (connection is ISimulationCommandConnection simulation && _simulationDiagnosticsHandler is not null)
            simulation.SimulationDiagnosticsChanged -= _simulationDiagnosticsHandler;
        _simulationDiagnosticsHandler = null;
        try
        {
            if (connection is not null) await connection.DisposeAsync();
            if (_sendLoop is not null) await Task.WhenAny(_sendLoop, Task.Delay(500));
            if (_recvLoop is not null) await Task.WhenAny(_recvLoop, Task.Delay(500));
        }
        finally { cts.Dispose(); }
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
                await Task.Delay(TimeSpan.FromMilliseconds(500), _timeProvider, ct);
                if (State != LinkState.Lost) { delay = minDelayMs; continue; }

                await Task.Delay(TimeSpan.FromMilliseconds(delay), _timeProvider, ct);
                if (State != LinkState.Lost) continue;

                try
                {
                    await CloseSessionAsync();
                    await OpenSessionAsync(s, fresh: false, ct);
                    delay = minDelayMs;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (UnauthorizedAccessException ex)
                {
                    ReportConnectionError(ex);
                    await CloseSessionAsync();
                    SetState(LinkState.Disconnected);
                    return;
                }
                catch (Exception ex)
                {
                    ReportConnectionError(ex);
                    delay = Math.Min(delay * 2, maxDelayMs);
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    public ControllerRemoteControlState? GetRemoteControlStatus() =>
        (_connection as IRemoteControlConnection)?.GetRemoteControlStatus();

    public Task RequestControlAsync(CancellationToken cancellationToken = default) =>
        (_connection as IRemoteControlConnection ?? throw new NotSupportedException("Remote control ownership is unavailable."))
            .RequestControlAsync(cancellationToken);

    public Task ReleaseControlAsync(CancellationToken cancellationToken = default) =>
        (_connection as IRemoteControlConnection ?? throw new NotSupportedException("Remote control ownership is unavailable."))
            .ReleaseControlAsync(cancellationToken);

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

    private DriveCommand BuildCommand()
    {
        lock (_lock)
        {
            var command = new DriveCommand(_estop ? (short)0 : _speed, _estop ? (short)0 : _rotation,
                _estop, _reset, _enable && !_estop, ++_seq);
            _reset = false;
            return command;
        }
    }

    private Task SendNowAsync(CancellationToken ct) => SendNowAsync(_connection, ct);

    private async Task SendNowAsync(IControllerConnection? connection, CancellationToken ct)
    {
        await _sendGate.WaitAsync(ct);
        try
        {
            ct.ThrowIfCancellationRequested();
            if (connection?.IsConnected == true) await connection.SendCommandAsync(BuildCommand(), ct);
        }
        finally { _sendGate.Release(); }
    }

    private async Task SendLoopAsync(IControllerConnection connection, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(SendPeriodMs), _timeProvider);
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                await SendNowAsync(connection, ct);

                if (_timeProvider.GetElapsedTime(Interlocked.Read(ref _lastStatusTicks)) > TimeSpan.FromMilliseconds(StatusTimeoutMs))
                {
                    lock (_lock) { _speed = 0; _rotation = 0; }
                    SetState(LinkState.Lost);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (ct.IsCancellationRequested) return;
            ReportConnectionError(ex);
            lock (_lock) { _speed = 0; _rotation = 0; }
            SetState(LinkState.Lost);
        }
    }

    private async Task ReceiveLoopAsync(IControllerConnection connection, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var update = await connection.ReceiveAsync(ct);
                if (ct.IsCancellationRequested) return;
                if (update is null)
                {
                    lock (_lock) { _speed = 0; _rotation = 0; }
                    SetState(LinkState.Lost);
                    return;
                }
                if (update is ControllerIdentity identity)
                {
                    LastControllerIdentity = identity;
                    ControllerIdentityReceived?.Invoke(identity);
                    // TODO: Remove protocol compatibility events when existing consumers migrate.
                    LastIdentity = new AgvIdentity(identity.Plate);
                    IdentityReceived?.Invoke(LastIdentity.Value);
                    continue;
                }
                if (update is not ControllerTelemetry telemetry) continue;
                if (telemetry.Status is { } status)
                {
                    Interlocked.Exchange(ref _lastStatusTicks, _timeProvider.GetTimestamp());
                    LastStatus = new AgvFrame(FrameType.Status, status.Sequence, status.TimestampMs,
                        status.ActualSpeed, status.ActualRotation, (ushort)status.Flags);
                    if (State == LinkState.Lost) SetState(LinkState.Connected);
                    StatusReceived?.Invoke(LastStatus.Value);
                }
                var previous = LastControllerTelemetry;
                LastControllerTelemetry = new ControllerTelemetry(
                    telemetry.BatteryPercent ?? previous?.BatteryPercent,
                    telemetry.Errors ?? previous?.Errors,
                    telemetry.Status ?? previous?.Status,
                    telemetry.ActualLinearVelocity ?? previous?.ActualLinearVelocity,
                    telemetry.LifterActualHeightMm ?? previous?.LifterActualHeightMm,
                    telemetry.PlcConnected ?? previous?.PlcConnected)
                {
                    RemoteControl = telemetry.RemoteControl ?? previous?.RemoteControl,
                    RemoteLinearSpeed = telemetry.RemoteLinearSpeed ?? previous?.RemoteLinearSpeed,
                    RemoteAngularSpeed = telemetry.RemoteAngularSpeed ?? previous?.RemoteAngularSpeed,
                    KinematicLimits = telemetry.KinematicLimits ?? previous?.KinematicLimits,
                    ACACommandFresh = telemetry.ACACommandFresh ?? previous?.ACACommandFresh
                };
                if (telemetry.BatteryPercent is { } battery && telemetry.Errors is { } errors)
                {
                    LastTelemetry = new AgvTelemetry(battery, (AgvErrors)errors);
                    TelemetryReceived?.Invoke(LastTelemetry.Value);
                }
                ControllerTelemetryReceived?.Invoke(telemetry);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (ct.IsCancellationRequested) return;
            ReportConnectionError(ex);
            lock (_lock) { _speed = 0; _rotation = 0; }
            SetState(ConnectionType == ControllerConnectionType.OpcUa && connection.State == ControllerConnectionState.Faulted
                ? LinkState.Faulted : LinkState.Lost);
        }
    }

    public async Task DisconnectAsync()
    {
        var supCts = _supervisorCts;
        _supervisorCts = null;
        if (supCts is not null)
        {
            supCts.Cancel();
            if (_supervisor is not null) await _supervisor;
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

    private void ReportConnectionError(Exception exception)
    {
        System.Diagnostics.Trace.TraceError("Controller connection error: {0}", exception);
        ConnectionError?.Invoke(exception);
    }

    public async ValueTask DisposeAsync() => await DisconnectAsync();
}
