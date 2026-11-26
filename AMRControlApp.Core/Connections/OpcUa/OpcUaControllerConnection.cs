using KionController.Core.Services;
using Opc.Ua;
using System.Diagnostics;
using System.Threading.Channels;

namespace KionController.Core.Connections.OpcUa;

internal interface IHeartbeatTimer : IDisposable
{
    ValueTask<bool> WaitForNextTickAsync(CancellationToken cancellationToken);
}

internal sealed class PeriodicHeartbeatTimer : IHeartbeatTimer
{
    private readonly PeriodicTimer _timer = new(TimeSpan.FromMilliseconds(100));
    public ValueTask<bool> WaitForNextTickAsync(CancellationToken cancellationToken) => _timer.WaitForNextTickAsync(cancellationToken);
    public void Dispose() => _timer.Dispose();
}

/// <summary>OPC UA subscriptions and session heartbeat with fresh-session recovery.</summary>
public sealed partial class OpcUaControllerConnection : IControllerConnection, IRemoteControlConnection, ISimulationCommandConnection
{
    private sealed class Run
    {
        internal readonly CancellationTokenSource Cancellation = new();
        internal readonly Channel<(Epoch Epoch, ControllerTelemetry Telemetry)> Updates =
            Channel.CreateBounded<(Epoch, ControllerTelemetry)>(new BoundedChannelOptions(1)
            { FullMode = BoundedChannelFullMode.DropOldest, AllowSynchronousContinuations = false });
        internal Epoch? Epoch;
        internal ControllerTelemetry? Initial;
        internal Task? Recovery;
        internal TaskCompletionSource? ReceiveFinished;
        internal bool SimulationPageActive;
    }

    private sealed class Epoch(IOpcUaSession session)
    {
        internal readonly IOpcUaSession Session = session;
        internal readonly CancellationTokenSource Cancellation = new();
        internal readonly TaskCompletionSource Lost = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly Dictionary<OpcUaField, DataValue> Pending = [];
        internal ControllerTelemetry? Snapshot;
        internal IOpcUaSubscription? Subscription;
        internal Task? Heartbeat;
        internal NodeId? ControlRequest;
        internal bool HeartbeatWritten;
        internal Action? LostHandler;
        internal Exception? Error;
        internal bool Closed;
        internal bool SimulationOwnershipRequested;
        internal bool SimulationNeedsNewInteraction = true;
        internal bool SimulationReady;
        internal bool SimulationInitializing;
        internal JoystickCommandPublisher? SimulationPublisher;
        internal Task SimulationPendingStops = Task.CompletedTask;
    }

    private readonly ConnectionSettings _settings;
    private readonly Func<ConnectionSettings, CancellationToken, Task<IOpcUaSession>> _open;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly Func<IHeartbeatTimer> _heartbeatTimer;
    private readonly Func<IJoystickCommandTransport, JoystickCommandPublisher> _simulationPublisherFactory;
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private readonly SemaphoreSlim _ownershipGate = new(1, 1);
    private readonly object _sync = new();
    private Run? _run;
    private ControllerConnectionState _state;
    private long _disconnectVersion;
    private bool _disposed;

    public OpcUaControllerConnection(ConnectionSettings settings) : this(settings, SdkOpcUaSession.OpenAsync) { }
    internal OpcUaControllerConnection(ConnectionSettings settings, Func<ConnectionSettings, CancellationToken, Task<IOpcUaSession>> open,
        Func<TimeSpan, CancellationToken, Task>? delay = null, Func<IHeartbeatTimer>? heartbeatTimer = null,
        Func<IJoystickCommandTransport, JoystickCommandPublisher>? simulationPublisherFactory = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(open);
        _settings = settings;
        _open = open;
        _delay = delay ?? ((duration, token) => Task.Delay(duration, token));
        _heartbeatTimer = heartbeatTimer ?? (() => new PeriodicHeartbeatTimer());
        _simulationPublisherFactory = simulationPublisherFactory ?? (transport => new JoystickCommandPublisher(transport));
    }
    public ControllerConnectionState State { get { lock (_sync) return _state; } }
    public bool IsConnected => State == ControllerConnectionState.Connected;
    public bool SupportsDriveCommands => false;
    public event Action<ControllerConnectionState>? StateChanged;

    private void SetStateLocked(ControllerConnectionState state)
    {
        if (_state == state) return;
        _state = state;
        StateChanged?.Invoke(state);
    }

    private bool IsCurrentLocked(Run run, Epoch epoch) => ReferenceEquals(_run, run) &&
        ReferenceEquals(run.Epoch, epoch) && !run.Cancellation.IsCancellationRequested && !epoch.Closed && epoch.Error is null;

    private void ValidateSettings()
    {
        if (_settings.EnableSimulationMotionCommands && !SimulationEnabled)
            throw new InvalidOperationException("Simulation motion commands require a Simulation build and endpoint opc.tcp://192.168.100.2:4840.");
        if (!_settings.OpcUaAllowUnsecuredEndpoint)
            throw new InvalidOperationException("OPC UA SecurityMode None requires explicit permission; traffic and credentials may be unencrypted.");
        if (!Uri.TryCreate(_settings.OpcUaEndpointUrl, UriKind.Absolute, out var uri) ||
            !string.Equals(uri.Scheme, "opc.tcp", StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrEmpty(uri.Host) || !string.IsNullOrEmpty(uri.UserInfo))
            throw new ArgumentException("OPC UA endpoint must be an absolute opc.tcp URL without user information.");
        if (_settings.OpcUaPublishingInterval <= TimeSpan.Zero || _settings.OpcUaPublishingInterval.TotalMilliseconds > int.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(_settings.OpcUaPublishingInterval));
        if (_settings.OpcUaSamplingInterval < TimeSpan.Zero || _settings.OpcUaSamplingInterval.TotalMilliseconds > int.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(_settings.OpcUaSamplingInterval));
        if (_settings.OpcUaQueueSize == 0) throw new ArgumentOutOfRangeException(nameof(_settings.OpcUaQueueSize));
        if (_settings.OpcUaConnectionTimeout <= TimeSpan.Zero || _settings.OpcUaConnectionTimeout.TotalMilliseconds > uint.MaxValue - 1)
            throw new ArgumentOutOfRangeException(nameof(_settings.OpcUaConnectionTimeout));
        if (_settings.OpcUaReconnectDelay <= TimeSpan.Zero || _settings.OpcUaMaxReconnectDelay < _settings.OpcUaReconnectDelay ||
            _settings.OpcUaMaxReconnectDelay.TotalMilliseconds > int.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(_settings.OpcUaReconnectDelay));
    }

    public async Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        long version;
        lock (_sync) version = _disconnectVersion;
        await _lifecycle.WaitAsync(cancellationToken);
        try
        {
            lock (_sync)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (version != _disconnectVersion) throw new OperationCanceledException("Connection canceled by disconnect.");
            }
            await StopRunAsync();
            Run run;
            lock (_sync)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                cancellationToken.ThrowIfCancellationRequested();
                if (version != _disconnectVersion) throw new OperationCanceledException("Connection canceled by disconnect.");
                _run = run = new Run();
                SetStateLocked(ControllerConnectionState.Connecting);
            }
            try
            {
                ValidateSettings();
                using var initialization = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, run.Cancellation.Token);
                await OpenEpochAsync(run, initialization.Token);
                lock (_sync)
                {
                    run.Cancellation.Token.ThrowIfCancellationRequested();
                    // A single owned worker observes all subsequent failures, never one task per callback.
                    run.Recovery = Task.Run(() => RecoverAsync(run));
                }
            }
            catch
            {
                var canceled = run.Cancellation.IsCancellationRequested || cancellationToken.IsCancellationRequested;
                await StopRunAsync();
                lock (_sync) SetStateLocked(canceled ? ControllerConnectionState.Disconnected : ControllerConnectionState.Faulted);
                throw;
            }
        }
        finally { _lifecycle.Release(); }
    }

    private async Task OpenEpochAsync(Run run, CancellationToken cancellationToken)
    {
        var simulationGateHeld = false;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_settings.OpcUaConnectionTimeout);
        Epoch? epoch = null;
        try
        {
            timeout.Token.ThrowIfCancellationRequested();
            epoch = new Epoch(await _open(_settings, timeout.Token));
            lock (_sync) { timeout.Token.ThrowIfCancellationRequested(); run.Epoch = epoch; }
            epoch.LostHandler = () => OnLost(run, epoch);
            epoch.Session.Lost += epoch.LostHandler;
            using var initialization = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, epoch.Cancellation.Token);
            initialization.Token.ThrowIfCancellationRequested();
            var nodes = await OpcUaMapping.ResolveAsync(epoch.Session, initialization.Token);
            await epoch.Session.WriteControlRequestAsync(nodes.Remote.ACAControlRequest, false, initialization.Token);
            epoch.ControlRequest = nodes.Remote.ACAControlRequest;
            epoch.Subscription = await epoch.Session.SubscribeAsync(nodes, _settings,
                (field, value) => OnChange(run, epoch, field, value), () => OnLost(run, epoch), initialization.Token);
            var initial = OpcUaMapping.Convert(await epoch.Session.ReadAsync(nodes, initialization.Token));
            lock (_sync)
            {
                initialization.Token.ThrowIfCancellationRequested();
                if (epoch.Error is not null) throw epoch.Error;
                epoch.Snapshot = initial;
                foreach (var (field, value) in epoch.Pending) epoch.Snapshot = OpcUaMapping.Apply(epoch.Snapshot, field, value);
                epoch.Pending.Clear();
            }
            if (SimulationEnabled)
            {
                await _simulationGate.WaitAsync(initialization.Token);
                simulationGateHeld = true;
                await InitializeEpochSimulationAsync(run, epoch, initialization.Token);
            }
            lock (_sync)
            {
                initialization.Token.ThrowIfCancellationRequested();
                if (!IsCurrentLocked(run, epoch)) throw new IOException("OPC UA session changed during initialization.");
                run.Initial = initial;
                run.Updates.Writer.TryWrite((epoch, epoch.Snapshot!));
                SetStateLocked(ControllerConnectionState.Connected);
                epoch.Heartbeat = Task.Run(() => HeartbeatAsync(run, epoch, nodes.Remote.ACAHeartbeat));
            }
        }
        catch (Exception ex)
        {
            var loss = epoch?.Error;
            if (simulationGateHeld) { _simulationGate.Release(); simulationGateHeld = false; }
            if (epoch is not null) await CloseEpochAsync(run, epoch);
            if (cancellationToken.IsCancellationRequested) throw new OperationCanceledException(cancellationToken);
            if (timeout.IsCancellationRequested)
                throw new TimeoutException("OPC UA connection timed out during session or simulation initialization.", ex);
            if (loss is not null) throw new IOException("OPC UA session failed during initialization; simulation commands were not enabled.", ex);
            throw;
        }
        finally { if (simulationGateHeld) _simulationGate.Release(); }
    }

    private async Task RecoverAsync(Run run)
    {
        var token = run.Cancellation.Token;
        try
        {
            while (true)
            {
                Epoch epoch;
                lock (_sync) epoch = run.Epoch ?? throw new InvalidOperationException("Missing OPC UA session.");
                await epoch.Lost.Task.WaitAsync(token);
                await CloseEpochAsync(run, epoch);
                var delay = _settings.OpcUaReconnectDelay;
                while (true)
                {
                    await _delay(delay, token);
                    token.ThrowIfCancellationRequested();
                    try
                    {
                        await OpenEpochAsync(run, token);
                        break;
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                    catch (Exception)
                    {
                        Trace.TraceWarning("OPC UA reconnect attempt failed; retrying with backoff.");
                        delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, _settings.OpcUaMaxReconnectDelay.Ticks));
                    }
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception)
        {
            Trace.TraceError("OPC UA recovery worker failed.");
            lock (_sync)
            {
                if (ReferenceEquals(_run, run) && !token.IsCancellationRequested)
                {
                    SetStateLocked(ControllerConnectionState.Faulted);
                    run.Updates.Writer.TryComplete(new IOException("OPC UA recovery failed."));
                }
            }
        }
    }

    internal static int NextHeartbeat(int value) => unchecked(value + 1);

    private async Task HeartbeatAsync(Run run, Epoch epoch, NodeId node)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(run.Cancellation.Token, epoch.Cancellation.Token);
        var token = cancellation.Token;
        var value = 0;
        try
        {
            using var timer = _heartbeatTimer();
            while (await timer.WaitForNextTickAsync(token))
            {
                Task write;
                lock (_sync)
                {
                    token.ThrowIfCancellationRequested();
                    if (!IsCurrentLocked(run, epoch) || _state != ControllerConnectionState.Connected) return;
                    write = epoch.Session.WriteHeartbeatAsync(node, value, token);
                }
                await write;
                lock (_sync) { if (IsCurrentLocked(run, epoch)) epoch.HeartbeatWritten = true; }
                value = NextHeartbeat(value);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            var reason = ex is ServiceResultException serviceError ? serviceError.StatusCode.ToString() : ex.GetType().Name;
            Trace.TraceWarning("OPC UA ACAHeartbeat write failed ({0}); reconnecting.", reason);
            OnLost(run, epoch);
        }
    }

    private void OnChange(Run run, Epoch epoch, OpcUaField field, DataValue value)
    {
        lock (_sync)
        {
            if (!IsCurrentLocked(run, epoch)) return;
            try
            {
                if (epoch.Snapshot is null)
                {
                    _ = OpcUaMapping.Apply(new ControllerTelemetry(), field, value);
                    epoch.Pending[field] = value;
                }
                else
                {
                    epoch.Snapshot = OpcUaMapping.Apply(epoch.Snapshot, field, value);
                    UpdateSimulationPermissionLocked(epoch);
                    if (_state == ControllerConnectionState.Connected)
                        run.Updates.Writer.TryWrite((epoch, epoch.Snapshot));
                }
            }
            catch (InvalidDataException)
            {
                if (field == OpcUaField.RemoteDriveEnabled) OnLost(run, epoch);
                Trace.TraceWarning("Invalid OPC UA data change for {0}.", field);
            }
        }
    }

    private void OnLost(Run run, Epoch epoch)
    {
        lock (_sync)
        {
            if (!IsCurrentLocked(run, epoch)) return;
            epoch.Error = new IOException("OPC UA session keepalive, subscription or command failed.");
            InvalidateSimulationLocked(epoch);
            run.Initial = null;
            while (run.Updates.Reader.TryRead(out _)) { }
            epoch.Cancellation.Cancel();
            epoch.Lost.TrySetResult();
            if (epoch.Snapshot is not null) SetStateLocked(ControllerConnectionState.Reconnecting);
        }
        Trace.TraceWarning("OPC UA session lost; creating a new session.");
    }

    public async Task RequestControlAsync(CancellationToken cancellationToken = default)
    {
        await _simulationGate.WaitAsync(cancellationToken);
        try { await SetControlRequestAsync(true, cancellationToken); }
        finally { _simulationGate.Release(); }
    }

    public async Task ReleaseControlAsync(CancellationToken cancellationToken = default)
    {
        await _simulationGate.WaitAsync(cancellationToken);
        try
        {
            Epoch? epoch;
            JoystickCommandPublisher? publisher;
            lock (_sync)
            {
                epoch = _run?.Epoch;
                if (epoch is not null) InvalidateSimulationLocked(epoch);
                publisher = epoch?.SimulationPublisher;
                if (epoch is not null) epoch.SimulationReady = false;
            }
            Exception? stopError = null;
            if (publisher is not null)
            {
                try { await epoch!.SimulationPendingStops; }
                catch (Exception ex) { stopError = ex; }
                try { await publisher.DeactivateAsync(); }
                catch (Exception ex) { stopError = stopError is null ? ex : new AggregateException(stopError, ex); }
            }
            if (stopError is null && publisher?.LastError is { } publisherError) stopError = publisherError;
            Exception? releaseError = null;
            try { await SetControlRequestAsync(false, cancellationToken); }
            catch (Exception ex) { releaseError = ex; }
            if (stopError is not null && releaseError is not null) throw new AggregateException(stopError, releaseError);
            if (releaseError is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(releaseError).Throw();
            if (stopError is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(stopError).Throw();
            if (publisher is not null && epoch is not null && _run?.SimulationPageActive == true)
            {
                await publisher.ActivateAsync(publisher.CommittedSequence);
                lock (_sync)
                {
                    if (_run is not { } run || !IsCurrentLocked(run, epoch))
                        throw new InvalidOperationException("OPC UA session changed.");
                    epoch.SimulationReady = true;
                    UpdateSimulationPermissionLocked(epoch);
                }
            }
        }
        finally { _simulationGate.Release(); }
    }

    public ControllerRemoteControlState? GetRemoteControlStatus()
    {
        lock (_sync)
            return _run?.Epoch is { } epoch && IsCurrentLocked(_run, epoch) && _state == ControllerConnectionState.Connected
                ? epoch.Snapshot?.RemoteControl : null;
    }

    private async Task SetControlRequestAsync(bool requested, CancellationToken cancellationToken)
    {
        Run run; Epoch epoch;
        lock (_sync)
        {
            run = _run ?? throw new InvalidOperationException("OPC UA is not connected.");
            epoch = run.Epoch ?? throw new InvalidOperationException("OPC UA is not connected.");
            if (!IsCurrentLocked(run, epoch) || _state != ControllerConnectionState.Connected)
                throw new InvalidOperationException("OPC UA is not connected.");
        }
        await _ownershipGate.WaitAsync(cancellationToken);
        try
        {
            CancellationTokenSource linked;
            lock (_sync)
            {
                if (!IsCurrentLocked(run, epoch) || _state != ControllerConnectionState.Connected || epoch.ControlRequest is null)
                    throw new InvalidOperationException("OPC UA session changed before the request was sent.");
                if (requested && (!epoch.HeartbeatWritten || epoch.Heartbeat?.IsCompleted != false || epoch.Snapshot?.RemoteControl?.ACACommunicationOk != true))
                    throw new InvalidOperationException("OPC UA heartbeat or PLC communication is not ready.");
                linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, run.Cancellation.Token, epoch.Cancellation.Token);
            }
            using (linked)
            {
                linked.Token.ThrowIfCancellationRequested();
                try
                {
                    Task write;
                    lock (_sync)
                    {
                        linked.Token.ThrowIfCancellationRequested();
                        if (!IsCurrentLocked(run, epoch) || _state != ControllerConnectionState.Connected)
                            throw new OperationCanceledException("OPC UA session changed.");
                        write = epoch.Session.WriteControlRequestAsync(epoch.ControlRequest!.Value, requested, linked.Token);
                    }
                    await write;
                    linked.Token.ThrowIfCancellationRequested();
                    lock (_sync)
                    {
                        if (!IsCurrentLocked(run, epoch)) throw new OperationCanceledException("OPC UA session changed.");
                        epoch.SimulationOwnershipRequested = requested;
                        UpdateSimulationPermissionLocked(epoch);
                    }
                }
                catch (Exception ex)
                {
                    Trace.TraceWarning("OPC UA control request write failed or was canceled ({0}); invalidating the session.", ex.GetType().Name);
                    OnLost(run, epoch);
                    throw;
                }
            }
        }
        finally { _ownershipGate.Release(); }
    }

    public Task SendCommandAsync(DriveCommand command, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("OPC UA drive commands are not implemented yet.");

    public async Task<ControllerUpdate?> ReceiveAsync(CancellationToken cancellationToken = default)
    {
        Run run; TaskCompletionSource finished;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            run = _run ?? throw new InvalidOperationException("Not connected");
            if (run.ReceiveFinished is not null) throw new InvalidOperationException("Only one receiver may be active.");
            run.ReceiveFinished = finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, run.Cancellation.Token);
        try
        {
            while (true)
            {
                lock (_sync)
                {
                    linked.Token.ThrowIfCancellationRequested();
                    if (run.Initial is not null)
                    {
                        var initial = run.Initial;
                        run.Initial = null;
                        // The channel also wakes an already waiting receiver after reconnect.
                        if (run.Updates.Reader.TryPeek(out var queued) && queued.Telemetry == initial) run.Updates.Reader.TryRead(out _);
                        return initial;
                    }
                }
                var update = await run.Updates.Reader.ReadAsync(linked.Token);
                lock (_sync)
                {
                    linked.Token.ThrowIfCancellationRequested();
                    if (!IsCurrentLocked(run, update.Epoch)) continue;
                    if (run.Initial is not null)
                    {
                        var initial = run.Initial;
                        run.Initial = null;
                        if (update.Telemetry != initial && !run.Updates.Reader.TryPeek(out _)) run.Updates.Writer.TryWrite(update);
                        return initial;
                    }
                    return update.Telemetry;
                }
            }
        }
        catch (ChannelClosedException ex) when (ex.InnerException is not null)
        {
            linked.Token.ThrowIfCancellationRequested();
            throw ex.InnerException;
        }
        finally { lock (_sync) { run.ReceiveFinished = null; finished.TrySetResult(); } }
    }

    public async Task DisconnectAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try { await StopSimulationForDisconnectAsync(); } catch (Exception ex) { Trace.TraceWarning("Simulation stop failed during disconnect: {0}", ex.GetType().Name); }
        lock (_sync) { _disconnectVersion++; _run?.Cancellation.Cancel(); }
        await _lifecycle.WaitAsync();
        try { await StopRunAsync(); lock (_sync) SetStateLocked(ControllerConnectionState.Disconnected); }
        finally { _lifecycle.Release(); }
    }

    private async Task CloseEpochAsync(Run run, Epoch epoch)
    {
        lock (_sync)
        {
            if (ReferenceEquals(run.Epoch, epoch)) run.Epoch = null;
            InvalidateSimulationLocked(epoch);
            epoch.Closed = true;
            epoch.Cancellation.Cancel();
        }
        try
        {
            try { await DisposeSimulationAsync(epoch); } catch (Exception ex) { Trace.TraceWarning("Simulation cleanup failed: {0}", ex.GetType().Name); }
            if (epoch.Heartbeat is not null) await epoch.Heartbeat;
            await _ownershipGate.WaitAsync();
            _ownershipGate.Release();
            if (epoch.LostHandler is not null) epoch.Session.Lost -= epoch.LostHandler;
            try { if (epoch.Subscription is not null) await epoch.Subscription.DisposeAsync(); }
            finally { await epoch.Session.DisposeAsync(); }
        }
        catch (Exception) { Trace.TraceWarning("OPC UA session cleanup failed; continuing after disposal."); }
        finally { epoch.Cancellation.Dispose(); }
    }

    private async Task StopRunAsync()
    {
        Run? run;
        lock (_sync) { run = _run; run?.Cancellation.Cancel(); }
        if (run is null) return;
        if (run.Recovery is not null) await run.Recovery;
        if (run.Epoch is { } epoch) await CloseEpochAsync(run, epoch);
        Task? receiving;
        lock (_sync) { run.Updates.Writer.TryComplete(); receiving = run.ReceiveFinished?.Task; }
        if (receiving is not null) await receiving;
        lock (_sync) { if (ReferenceEquals(_run, run)) _run = null; }
        run.Cancellation.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        try { await StopSimulationForDisconnectAsync(); } catch (Exception ex) { Trace.TraceWarning("Simulation stop failed during disposal: {0}", ex.GetType().Name); }
        lock (_sync) { _disposed = true; _disconnectVersion++; _run?.Cancellation.Cancel(); }
        await _lifecycle.WaitAsync();
        try { await StopRunAsync(); lock (_sync) SetStateLocked(ControllerConnectionState.Disconnected); }
        finally { _lifecycle.Release(); }
    }
}
