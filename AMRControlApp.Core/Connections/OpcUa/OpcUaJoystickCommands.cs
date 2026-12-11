using KionController.Core.Services;
using Opc.Ua;
using System.Diagnostics;

namespace KionController.Core.Connections.OpcUa;

public sealed partial class OpcUaControllerConnection
{
    private readonly SemaphoreSlim _joystickGate = new(1, 1);
    private JoystickCommandPublisher? _lastJoystickPublisher;
    private Exception? _joystickSetupError;


    public event Action? JoystickDiagnosticsChanged;

    public bool JoystickConnected { get { lock (_sync) return  _run is not null && _state is ControllerConnectionState.Connected or ControllerConnectionState.Reconnecting; } }
    public int? JoystickCommittedSequence { get { lock (_sync) return _lastJoystickPublisher is { HasCommittedSequence: true } publisher ? publisher.CommittedSequence : null; } }
    public bool JoystickCommittedDeadman { get { lock (_sync) return _lastJoystickPublisher?.CommittedDeadman == true; } }
    public Exception? JoystickCommandError { get { lock (_sync) return _joystickSetupError ?? _lastJoystickPublisher?.LastError; } }

    private static bool Permitted(ControllerTelemetry? telemetry) =>
        telemetry?.RemoteControl is { IsMaintenance: true, RemoteDriveEnabled: true } &&
        telemetry.RemoteHasLinearSpeedSetpoint == true && telemetry.RemoteHasAngularSpeedSetpoint == true;

    private void UpdateJoystickPermissionLocked(Epoch epoch)
    {
        var run = _run;
        var permitted = epoch.JoystickOwnershipRequested && run is not null &&
            IsCurrentLocked(run, epoch) && _state == ControllerConnectionState.Connected && Permitted(epoch.Snapshot);
        if (!permitted) epoch.JoystickNeedsNewInteraction = true;
        if (epoch.JoystickPublisher is not { } publisher) return;

        if (!permitted)
        {
            TrackJoystickPermissionLocked(epoch, publisher.SetPermissionAsync(false), false);
            return;
        }

        var stops = epoch.JoystickPendingStops;
        if (epoch.JoystickEnableAfterStopPending) return;
        if (stops.IsCompleted && !stops.IsCompletedSuccessfully) return;
        if (stops.IsCompletedSuccessfully)
        {
            TrackJoystickPermissionLocked(epoch, publisher.SetPermissionAsync(true), true);
            return;
        }

        epoch.JoystickEnableAfterStopPending = true;
        ObserveJoystickStop(EnableJoystickAfterStopsAsync(run!, epoch, publisher, stops));
    }

    private async Task EnableJoystickAfterStopsAsync(Run run, Epoch epoch, JoystickCommandPublisher publisher, Task stops)
    {
        try
        {
            await stops;
        }
        catch (Exception ex) { Trace.TraceWarning("Joystick safe-stop failed; permission remains disabled ({0}).", ex.GetType().Name); }
        finally
        {
            lock (_sync)
            {
                epoch.JoystickEnableAfterStopPending = false;
                if (IsCurrentLocked(run, epoch) && ReferenceEquals(epoch.JoystickPublisher, publisher))
                    UpdateJoystickPermissionLocked(epoch);
            }
        }
    }

    private void InvalidateJoystickLocked(Epoch epoch)
    {
        epoch.JoystickOwnershipRequested = false;
        epoch.JoystickNeedsNewInteraction = true;
        if (epoch.JoystickPublisher is { } publisher)
            TrackJoystickPermissionLocked(epoch, publisher.SetPermissionAsync(false), false);
    }

    private static void TrackJoystickPermissionLocked(Epoch epoch, Task task, bool permitted)
    {
        if (!permitted && !task.IsCompletedSuccessfully)
            epoch.JoystickPendingStops = Task.WhenAll(epoch.JoystickPendingStops, task);
        ObserveJoystickStop(task);
    }

    private static void ObserveJoystickStop(Task task)
    {
        _ = ObserveAsync(task);
        static async Task ObserveAsync(Task pending)
        {
            try { await pending.ConfigureAwait(false); }
            catch (Exception ex) { Trace.TraceWarning("Joystick stop failed: {0}", ex.GetType().Name); }
        }
    }

    public async Task SetJoystickPageActiveAsync(bool active)
    {
        if (!active) { await StopJoystickAsync(); return; }
        await _joystickGate.WaitAsync();
        try
        {
            lock (_sync)
            {
                var run = _run;
                if ( run is null || run.Cancellation.IsCancellationRequested ||
                    _state is not (ControllerConnectionState.Connected or ControllerConnectionState.Reconnecting))
                    throw new InvalidOperationException("Joystick commands are not enabled or OPC UA is not connected or reconnecting.");
                run.JoystickPageActive = true;
                if (_state == ControllerConnectionState.Reconnecting) return;
                if (run.Epoch is not { } epoch || !IsCurrentLocked(run, epoch))
                {
                    run.JoystickPageActive = false;
                    throw new InvalidOperationException("OPC UA session changed.");
                }
            }
            try { await ActivateJoystickCoreAsync(); }
            catch
            {
                lock (_sync)
                {
                    if (_state == ControllerConnectionState.Reconnecting && _run is { } run && !run.Cancellation.IsCancellationRequested)
                        return;
                }
                throw;
            }
        }
        finally { _joystickGate.Release(); }
    }

    private async Task InitializeEpochJoystickAsync(Run run, Epoch epoch, CancellationToken token)
    {
        lock (_sync)
        {
            if (!IsCurrentLocked(run, epoch)) throw new IOException("OPC UA session changed during joystick initialization.");
            epoch.JoystickInitializing = true;
        }
        using var registration = token.Register(() => OnLost(run, epoch));
        try
        {
            await InitializeJoystickCoreAsync(run, epoch, token);
            if (run.JoystickPageActive) await StartJoystickCoreAsync(run, epoch);
        }
        finally { lock (_sync) epoch.JoystickInitializing = false; }
    }

    private async Task StartJoystickCoreAsync(Run run, Epoch epoch)
    {
        var publisher = epoch.JoystickPublisher ?? throw new InvalidOperationException("Joystick publisher is not initialized.");
        await publisher.StartInitializedAsync();
        lock (_sync)
        {
            if (!IsCurrentLocked(run, epoch)) throw new InvalidOperationException("OPC UA session changed.");
            epoch.JoystickReady = true;
            UpdateJoystickPermissionLocked(epoch);
        }
    }

    private async Task ActivateJoystickCoreAsync()
    {
        Run run; Epoch epoch;
        lock (_sync)
        {
            run = _run ?? throw new InvalidOperationException("OPC UA is not connected.");
            epoch = run.Epoch ?? throw new InvalidOperationException("OPC UA is not connected.");
            if (!IsCurrentLocked(run, epoch) || _state != ControllerConnectionState.Connected)
                throw new InvalidOperationException("Joystick commands are not enabled or OPC UA is not connected.");
            if (epoch.JoystickReady) return;
        }
        if (epoch.JoystickPublisher is null) await InitializeJoystickCoreAsync(run, epoch, CancellationToken.None);
        await StartJoystickCoreAsync(run, epoch);
    }

    private async Task InitializeJoystickCoreAsync(Run run, Epoch epoch, CancellationToken token)
    {
        try
        {
            lock (_sync) _joystickSetupError = null;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token, run.Cancellation.Token, epoch.Cancellation.Token);
            timeout.CancelAfter(_settings.OpcUaConnectionTimeout);
            var root = await epoch.Session.BrowseAsync(new NodeId("ServerInterfaces", 3), timeout.Token);
            var remote = OpcUaMapping.Find(root, "AMRRemoteControl", epoch.Session.NamespaceUris);
            var children = await epoch.Session.BrowseAsync(remote, timeout.Token);
            NodeId Find(string name) => OpcUaMapping.Find(children, name, epoch.Session.NamespaceUris);
            var joystickCommunication = Find("JoystickCommunication");
            var joystickChildren = await epoch.Session.BrowseAsync(joystickCommunication, timeout.Token);
            var setpoints = Find("SetpointsRemote");
            var setpointsChildren = await epoch.Session.BrowseAsync(setpoints, timeout.Token);
            var kinematics = OpcUaMapping.Find(setpointsChildren, "Kinematics", epoch.Session.NamespaceUris, "SetpointsRemote/Kinematics");
            var kinematicsChildren = await epoch.Session.BrowseAsync(kinematics, timeout.Token);
            NodeId FindSetpoint(string name) => OpcUaMapping.Find(kinematicsChildren, name, epoch.Session.NamespaceUris, $"SetpointsRemote/Kinematics/{name}");
            var linear = FindSetpoint("LinearSpeed");
            var angular = FindSetpoint("AngularSpeed");
            var hasLinear = FindSetpoint("HasLinearSpeed");
            var hasAngular = FindSetpoint("HasAngularSpeed");
            var deadman = Find("ACADeadman");
            var sequenceNode = OpcUaMapping.Find(joystickChildren, "Heartbeat", epoch.Session.NamespaceUris, "JoystickCommunication/Heartbeat");
            var linearValue = await epoch.Session.ReadCommandValueAsync(linear, timeout.Token);
            var angularValue = await epoch.Session.ReadCommandValueAsync(angular, timeout.Token);
            var hasLinearValue = await epoch.Session.ReadCommandValueAsync(hasLinear, timeout.Token);
            var hasAngularValue = await epoch.Session.ReadCommandValueAsync(hasAngular, timeout.Token);
            var deadmanValue = await epoch.Session.ReadCommandValueAsync(deadman, timeout.Token);
            var value = await epoch.Session.ReadCommandValueAsync(sequenceNode, timeout.Token);
            if (!StatusCode.IsGood(linearValue.StatusCode) || !linearValue.WrappedValue.TryGetValue(out int _))
                throw new InvalidDataException("OPC UA SetpointsRemote/Kinematics/LinearSpeed must be a good Int32.");
            if (!StatusCode.IsGood(angularValue.StatusCode) || !angularValue.WrappedValue.TryGetValue(out int _))
                throw new InvalidDataException("OPC UA SetpointsRemote/Kinematics/AngularSpeed must be a good Int32.");
            if (!StatusCode.IsGood(hasLinearValue.StatusCode) || !hasLinearValue.WrappedValue.TryGetValue(out bool _))
                throw new InvalidDataException("OPC UA SetpointsRemote/Kinematics/HasLinearSpeed must be a good Boolean.");
            if (!StatusCode.IsGood(hasAngularValue.StatusCode) || !hasAngularValue.WrappedValue.TryGetValue(out bool _))
                throw new InvalidDataException("OPC UA SetpointsRemote/Kinematics/HasAngularSpeed must be a good Boolean.");
            if (!StatusCode.IsGood(deadmanValue.StatusCode) || !deadmanValue.WrappedValue.TryGetValue(out bool _))
                throw new InvalidDataException("OPC UA ACADeadman must be a good Boolean.");
            if (!StatusCode.IsGood(value.StatusCode) || !value.WrappedValue.TryGetValue(out int sequence))
                throw new InvalidDataException("OPC UA JoystickCommunication/Heartbeat must be a good Int32.");
            var transport = new JoystickTransport(this, run, epoch, linear, angular, hasLinear, hasAngular, deadman, sequenceNode);
            var publisher = _joystickPublisherFactory(transport);
            publisher.DiagnosticsChanged += () => JoystickDiagnosticsChanged?.Invoke();
            lock (_sync)
            {
                if (!IsCurrentLocked(run, epoch) || (_state != ControllerConnectionState.Connected && !epoch.JoystickInitializing))
                    throw new InvalidOperationException("OPC UA session changed.");
                epoch.JoystickPublisher = publisher;
                _lastJoystickPublisher = publisher;
            }
            try
            {
                await publisher.InitializeAsync(sequence);
                lock (_sync)
                {
                    if (!IsCurrentLocked(run, epoch) || (_state != ControllerConnectionState.Connected && !epoch.JoystickInitializing))
                        throw new InvalidOperationException("OPC UA session changed.");
                }
            }
            catch
            {
                lock (_sync) { if (ReferenceEquals(epoch.JoystickPublisher, publisher)) epoch.JoystickPublisher = null; }
                try { await publisher.DisposeAsync(); } catch { }
                throw;
            }
        }
        catch (Exception ex)
        {
            lock (_sync) _joystickSetupError = ex;
            ThreadPool.QueueUserWorkItem(_ => { try { JoystickDiagnosticsChanged?.Invoke(); } catch { } });
            throw;
        }
    }

    public void SetJoystickCommand(short linear, short angular, bool isNewInteraction)
    {
        lock (_sync)
        {
            var run = _run;
            var epoch = run?.Epoch;
            if (run is null || epoch is null || !IsCurrentLocked(run, epoch) ||
                _state != ControllerConnectionState.Connected || !epoch.JoystickReady || !epoch.JoystickOwnershipRequested || !Permitted(epoch.Snapshot))
                throw new InvalidOperationException("Joystick command is not authorized.");
            var publisher = epoch.JoystickPublisher ?? throw new InvalidOperationException("Joystick page is not active.");
            if (epoch.JoystickNeedsNewInteraction && !isNewInteraction)
                throw new InvalidOperationException("A new joystick interaction is required.");
            publisher.BeginOrUpdateInteraction(linear, angular);
            epoch.JoystickNeedsNewInteraction = false;
        }
    }

    public Task EndJoystickInteractionAsync()
    {
        lock (_sync)
        {
            if (_run?.Epoch is not { } epoch) return Task.CompletedTask;
            epoch.JoystickNeedsNewInteraction = true;
            return epoch.JoystickPublisher?.EndInteractionAsync() ?? Task.CompletedTask;
        }
    }

    private async Task StopJoystickForDisconnectAsync()
    {
        lock (_sync) { if (_run is { } run) { run.JoystickPageActive = false; if (run.Epoch is { } epoch) InvalidateJoystickLocked(epoch); } }
        if (!await _joystickGate.WaitAsync(0))
        {
            lock (_sync) _run?.Cancellation.Cancel();
            await _joystickGate.WaitAsync();
        }
        try
        {
            Epoch? epoch;
            lock (_sync) epoch = _run?.Epoch;
            if (epoch is not null) await DisposeJoystickCoreAsync(epoch);
        }
        finally { _joystickGate.Release(); }
    }

    private async Task StopJoystickAsync()
    {
        await _joystickGate.WaitAsync();
        try
        {
            Epoch? epoch;
            lock (_sync) { if (_run is { } run) run.JoystickPageActive = false; epoch = _run?.Epoch; if (epoch is not null) InvalidateJoystickLocked(epoch); }
            if (epoch is not null) await DisposeJoystickCoreAsync(epoch);
        }
        finally { _joystickGate.Release(); }
    }

    private async Task DisposeJoystickAsync(Epoch epoch)
    {
        await _joystickGate.WaitAsync();
        try { await DisposeJoystickCoreAsync(epoch); }
        finally { _joystickGate.Release(); }
    }

    private async Task DisposeJoystickCoreAsync(Epoch epoch)
    {
        JoystickCommandPublisher? publisher;
        Task stops;
        lock (_sync)
        {
            publisher = epoch.JoystickPublisher; epoch.JoystickPublisher = null;
            epoch.JoystickReady = false; epoch.JoystickNeedsNewInteraction = true;
            stops = epoch.JoystickPendingStops;
        }
        Exception? stopError = null;
        try { await stops; } catch (Exception ex) { stopError = ex; }
        try { if (publisher is not null) await publisher.DisposeAsync(); }
        catch (Exception ex) { if (stopError is not null) throw new AggregateException(stopError, ex); throw; }
        if (stopError is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(stopError).Throw();
    }

    private sealed class JoystickTransport(OpcUaControllerConnection owner, Run run, Epoch epoch,
        NodeId linear, NodeId angular, NodeId hasLinear, NodeId hasAngular, NodeId deadman, NodeId sequence) : IJoystickCommandTransport, IJoystickGuardedCommitTransport
    {
        internal NodeId Sequence => sequence;
        public async Task WriteLinearAsync(short value, CancellationToken token)
        {
            await WriteAsync(linear, Variant.From((int)value), token);
            await WriteAsync(hasLinear, Variant.From(true), token);
        }
        public async Task WriteAngularAsync(short value, CancellationToken token)
        {
            // PLC limits and publisher use mrad/s; SetpointsRemote uses 0.1 mrad/s.
            await WriteAsync(angular, Variant.From((int)value * 10), token);
            await WriteAsync(hasAngular, Variant.From(true), token);
        }
        public Task WriteDeadmanAsync(bool value, CancellationToken token) => WriteAsync(deadman, Variant.From(value), token);
        public async Task WriteSequenceAsync(int value, CancellationToken token)
        {
            try { await WriteAsync(sequence, Variant.From(value), token); }
            catch { owner.OnLost(run, epoch); throw; }
        }

        public async Task<bool> WriteSequenceIfCurrentAsync(int value, Func<bool> isCurrent, CancellationToken token)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token, run.Cancellation.Token, epoch.Cancellation.Token);
            timeout.CancelAfter(owner._settings.OpcUaConnectionTimeout);
            Task? write = null;
            try
            {
                lock (owner._sync)
                {
                    timeout.Token.ThrowIfCancellationRequested();
                    if (!owner.IsCurrentLocked(run, epoch) || (owner._state != ControllerConnectionState.Connected && !epoch.JoystickInitializing))
                        throw new InvalidOperationException("OPC UA session changed.");
                    if (!isCurrent()) return false;
                    write = epoch.Session.WriteCommandValueAsync(sequence, Variant.From(value), timeout.Token);
                }
                await write.WaitAsync(timeout.Token);
                return true;
            }
            catch
            {
                owner.OnLost(run, epoch);
                ObserveLateFault(write);
                throw;
            }
        }

        private static void ObserveLateFault(Task? write)
        {
            if (write is not null)
                _ = write.ContinueWith(t => { _ = t.Exception; }, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }

        private async Task WriteAsync(NodeId node, Variant value, CancellationToken token)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token, run.Cancellation.Token, epoch.Cancellation.Token);
            timeout.CancelAfter(owner._settings.OpcUaConnectionTimeout);
            Task? write = null;
            try
            {
                lock (owner._sync)
                {
                    timeout.Token.ThrowIfCancellationRequested();
                    if (!owner.IsCurrentLocked(run, epoch) || (owner._state != ControllerConnectionState.Connected && !epoch.JoystickInitializing))
                        throw new InvalidOperationException("OPC UA session changed.");
                    write = epoch.Session.WriteCommandValueAsync(node, value, timeout.Token);
                }
                await write.WaitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                owner.OnLost(run, epoch);
                ObserveLateFault(write);
                throw;
            }
        }
    }
}
