using KionController.Core.Services;
using Opc.Ua;
using System.Diagnostics;

namespace KionController.Core.Connections.OpcUa;

public sealed partial class OpcUaControllerConnection
{
    private readonly SemaphoreSlim _simulationGate = new(1, 1);
    private JoystickCommandPublisher? _lastSimulationPublisher;
    private Exception? _simulationSetupError;

    private bool SimulationEnabled
    {
        get
        {
#if SIMULATION
            return _settings.EnableSimulationMotionCommands &&
                Uri.TryCreate(_settings.OpcUaEndpointUrl, UriKind.Absolute, out var uri) &&
                uri.Scheme == "opc.tcp" && uri.Host == "192.168.100.2" && uri.Port == 4840 &&
                uri.AbsolutePath == "/" && string.IsNullOrEmpty(uri.UserInfo) &&
                string.IsNullOrEmpty(uri.Query) && string.IsNullOrEmpty(uri.Fragment);
#else
            return false;
#endif
        }
    }

    public event Action? SimulationDiagnosticsChanged;

    public bool SimulationCommandMode { get { lock (_sync) return SimulationEnabled && _run is not null && _state is ControllerConnectionState.Connected or ControllerConnectionState.Reconnecting; } }
    public ushort? SimulationCommittedSequence { get { lock (_sync) return _lastSimulationPublisher is { HasCommittedSequence: true } publisher ? publisher.CommittedSequence : null; } }
    public bool SimulationDeadman { get { lock (_sync) return _lastSimulationPublisher?.CommittedDeadman == true; } }
    public Exception? SimulationLastError { get { lock (_sync) return _simulationSetupError ?? _lastSimulationPublisher?.LastError; } }

    private static bool Permitted(ControllerRemoteControlState? state) => state?.RemoteDriveEnabled == true;

    private void UpdateSimulationPermissionLocked(Epoch epoch)
    {
        var permitted = epoch.SimulationOwnershipRequested && _run is { } run &&
            IsCurrentLocked(run, epoch) && _state == ControllerConnectionState.Connected && Permitted(epoch.Snapshot?.RemoteControl);
        if (!permitted) epoch.SimulationNeedsNewInteraction = true;
        if (epoch.SimulationPublisher is { } publisher)
            TrackSimulationPermissionLocked(epoch, publisher.SetPermissionAsync(permitted), permitted);
    }

    private void InvalidateSimulationLocked(Epoch epoch)
    {
        epoch.SimulationOwnershipRequested = false;
        epoch.SimulationNeedsNewInteraction = true;
        if (epoch.SimulationPublisher is { } publisher)
            TrackSimulationPermissionLocked(epoch, publisher.SetPermissionAsync(false), false);
    }

    private static void TrackSimulationPermissionLocked(Epoch epoch, Task task, bool permitted)
    {
        if (!permitted && !task.IsCompletedSuccessfully)
            epoch.SimulationPendingStops = Task.WhenAll(epoch.SimulationPendingStops, task);
        ObserveSimulationStop(task);
    }

    private static void ObserveSimulationStop(Task task)
    {
        _ = ObserveAsync(task);
        static async Task ObserveAsync(Task pending)
        {
            try { await pending.ConfigureAwait(false); }
            catch (Exception ex) { Trace.TraceWarning("Simulation stop failed: {0}", ex.GetType().Name); }
        }
    }

    public async Task SetSimulationPageActiveAsync(bool active)
    {
        if (!active) { await StopSimulationAsync(); return; }
        await _simulationGate.WaitAsync();
        try
        {
            lock (_sync)
            {
                var run = _run;
                if (!SimulationEnabled || run is null || run.Cancellation.IsCancellationRequested ||
                    _state is not (ControllerConnectionState.Connected or ControllerConnectionState.Reconnecting))
                    throw new InvalidOperationException("Simulation commands are not enabled or OPC UA is not connected or reconnecting.");
                run.SimulationPageActive = true;
                if (_state == ControllerConnectionState.Reconnecting) return;
                if (run.Epoch is not { } epoch || !IsCurrentLocked(run, epoch))
                {
                    run.SimulationPageActive = false;
                    throw new InvalidOperationException("OPC UA session changed.");
                }
            }
            try { await ActivateSimulationCoreAsync(); }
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
        finally { _simulationGate.Release(); }
    }

    private async Task InitializeEpochSimulationAsync(Run run, Epoch epoch, CancellationToken token)
    {
        lock (_sync)
        {
            if (!IsCurrentLocked(run, epoch)) throw new IOException("OPC UA session changed during simulation initialization.");
            epoch.SimulationInitializing = true;
        }
        using var registration = token.Register(() => OnLost(run, epoch));
        try
        {
            await InitializeSimulationCoreAsync(run, epoch, token);
            if (run.SimulationPageActive) await StartSimulationCoreAsync(run, epoch);
        }
        finally { lock (_sync) epoch.SimulationInitializing = false; }
    }

    private async Task StartSimulationCoreAsync(Run run, Epoch epoch)
    {
        var publisher = epoch.SimulationPublisher ?? throw new InvalidOperationException("Simulation publisher is not initialized.");
        await publisher.StartInitializedAsync();
        lock (_sync)
        {
            if (!IsCurrentLocked(run, epoch)) throw new InvalidOperationException("OPC UA session changed.");
            epoch.SimulationReady = true;
            UpdateSimulationPermissionLocked(epoch);
        }
    }

    private async Task ActivateSimulationCoreAsync()
    {
        Run run; Epoch epoch;
        lock (_sync)
        {
            run = _run ?? throw new InvalidOperationException("OPC UA is not connected.");
            epoch = run.Epoch ?? throw new InvalidOperationException("OPC UA is not connected.");
            if (!SimulationEnabled || !IsCurrentLocked(run, epoch) || _state != ControllerConnectionState.Connected)
                throw new InvalidOperationException("Simulation commands are not enabled or OPC UA is not connected.");
            if (epoch.SimulationReady) return;
        }
        if (epoch.SimulationPublisher is null) await InitializeSimulationCoreAsync(run, epoch, CancellationToken.None);
        await StartSimulationCoreAsync(run, epoch);
    }

    private async Task InitializeSimulationCoreAsync(Run run, Epoch epoch, CancellationToken token)
    {
        try
        {
            lock (_sync) _simulationSetupError = null;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token, run.Cancellation.Token, epoch.Cancellation.Token);
            timeout.CancelAfter(_settings.OpcUaConnectionTimeout);
            var root = await epoch.Session.BrowseAsync(new NodeId("ServerInterfaces", 3), timeout.Token);
            var remote = OpcUaMapping.Find(root, "AMRRemoteControl", epoch.Session.NamespaceUris);
            var children = await epoch.Session.BrowseAsync(remote, timeout.Token);
            NodeId Find(string name) => OpcUaMapping.Find(children, name, epoch.Session.NamespaceUris);
            var linear = Find("ACACommandLinearSpeed");
            var angular = Find("ACACommandAngularSpeed");
            var deadman = Find("ACADeadman");
            var sequenceNode = Find("ACACommandSequence");
            var linearValue = await epoch.Session.ReadSimulationValueAsync(linear, timeout.Token);
            var angularValue = await epoch.Session.ReadSimulationValueAsync(angular, timeout.Token);
            var deadmanValue = await epoch.Session.ReadSimulationValueAsync(deadman, timeout.Token);
            var value = await epoch.Session.ReadSimulationValueAsync(sequenceNode, timeout.Token);
            if (!StatusCode.IsGood(linearValue.StatusCode) || !linearValue.WrappedValue.TryGetValue(out short _))
                throw new InvalidDataException("OPC UA ACACommandLinearSpeed must be a good Int16.");
            if (!StatusCode.IsGood(angularValue.StatusCode) || !angularValue.WrappedValue.TryGetValue(out short _))
                throw new InvalidDataException("OPC UA ACACommandAngularSpeed must be a good Int16.");
            if (!StatusCode.IsGood(deadmanValue.StatusCode) || !deadmanValue.WrappedValue.TryGetValue(out bool _))
                throw new InvalidDataException("OPC UA ACADeadman must be a good Boolean.");
            if (!StatusCode.IsGood(value.StatusCode) || !value.WrappedValue.TryGetValue(out ushort sequence))
                throw new InvalidDataException("OPC UA ACACommandSequence must be a good UInt16.");
            var transport = new SimulationTransport(this, run, epoch, linear, angular, deadman, sequenceNode);
            var publisher = _simulationPublisherFactory(transport);
            publisher.DiagnosticsChanged += () => SimulationDiagnosticsChanged?.Invoke();
            lock (_sync)
            {
                if (!IsCurrentLocked(run, epoch) || (_state != ControllerConnectionState.Connected && !epoch.SimulationInitializing))
                    throw new InvalidOperationException("OPC UA session changed.");
                epoch.SimulationPublisher = publisher;
                _lastSimulationPublisher = publisher;
            }
            try
            {
                await publisher.InitializeAsync(sequence);
                lock (_sync)
                {
                    if (!IsCurrentLocked(run, epoch) || (_state != ControllerConnectionState.Connected && !epoch.SimulationInitializing))
                        throw new InvalidOperationException("OPC UA session changed.");
                }
            }
            catch
            {
                lock (_sync) { if (ReferenceEquals(epoch.SimulationPublisher, publisher)) epoch.SimulationPublisher = null; }
                try { await publisher.DisposeAsync(); } catch { }
                throw;
            }
        }
        catch (Exception ex)
        {
            lock (_sync) _simulationSetupError = ex;
            ThreadPool.QueueUserWorkItem(_ => { try { SimulationDiagnosticsChanged?.Invoke(); } catch { } });
            throw;
        }
    }

    public void SetSimulationJoystick(short linear, short angular, bool isNewInteraction)
    {
        lock (_sync)
        {
            var run = _run;
            var epoch = run?.Epoch;
            if (!SimulationEnabled || run is null || epoch is null || !IsCurrentLocked(run, epoch) ||
                _state != ControllerConnectionState.Connected || !epoch.SimulationReady || !epoch.SimulationOwnershipRequested || !Permitted(epoch.Snapshot?.RemoteControl))
                throw new InvalidOperationException("Simulation joystick is not authorized.");
            var publisher = epoch.SimulationPublisher ?? throw new InvalidOperationException("Simulation page is not active.");
            if (epoch.SimulationNeedsNewInteraction && !isNewInteraction)
                throw new InvalidOperationException("A new joystick interaction is required.");
            publisher.BeginOrUpdateInteraction(linear, angular);
            epoch.SimulationNeedsNewInteraction = false;
        }
    }

    public Task EndSimulationJoystickAsync()
    {
        lock (_sync)
        {
            if (_run?.Epoch is not { } epoch) return Task.CompletedTask;
            epoch.SimulationNeedsNewInteraction = true;
            return epoch.SimulationPublisher?.EndInteractionAsync() ?? Task.CompletedTask;
        }
    }

    private async Task StopSimulationForDisconnectAsync()
    {
        lock (_sync) { if (_run is { } run) { run.SimulationPageActive = false; if (run.Epoch is { } epoch) InvalidateSimulationLocked(epoch); } }
        if (!await _simulationGate.WaitAsync(0))
        {
            lock (_sync) _run?.Cancellation.Cancel();
            await _simulationGate.WaitAsync();
        }
        try
        {
            Epoch? epoch;
            lock (_sync) epoch = _run?.Epoch;
            if (epoch is not null) await DisposeSimulationCoreAsync(epoch);
        }
        finally { _simulationGate.Release(); }
    }

    private async Task StopSimulationAsync()
    {
        await _simulationGate.WaitAsync();
        try
        {
            Epoch? epoch;
            lock (_sync) { if (_run is { } run) run.SimulationPageActive = false; epoch = _run?.Epoch; if (epoch is not null) InvalidateSimulationLocked(epoch); }
            if (epoch is not null) await DisposeSimulationCoreAsync(epoch);
        }
        finally { _simulationGate.Release(); }
    }

    private async Task DisposeSimulationAsync(Epoch epoch)
    {
        await _simulationGate.WaitAsync();
        try { await DisposeSimulationCoreAsync(epoch); }
        finally { _simulationGate.Release(); }
    }

    private async Task DisposeSimulationCoreAsync(Epoch epoch)
    {
        JoystickCommandPublisher? publisher;
        Task stops;
        lock (_sync)
        {
            publisher = epoch.SimulationPublisher; epoch.SimulationPublisher = null;
            epoch.SimulationReady = false; epoch.SimulationNeedsNewInteraction = true;
            stops = epoch.SimulationPendingStops;
        }
        Exception? stopError = null;
        try { await stops; } catch (Exception ex) { stopError = ex; }
        try { if (publisher is not null) await publisher.DisposeAsync(); }
        catch (Exception ex) { if (stopError is not null) throw new AggregateException(stopError, ex); throw; }
        if (stopError is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(stopError).Throw();
    }

    private sealed class SimulationTransport(OpcUaControllerConnection owner, Run run, Epoch epoch,
        NodeId linear, NodeId angular, NodeId deadman, NodeId sequence) : IJoystickCommandTransport, IJoystickGuardedCommitTransport
    {
        internal NodeId Sequence => sequence;
        public Task WriteLinearAsync(short value, CancellationToken token) => WriteAsync(linear, Variant.From(value), token);
        public Task WriteAngularAsync(short value, CancellationToken token) => WriteAsync(angular, Variant.From(value), token);
        public Task WriteDeadmanAsync(bool value, CancellationToken token) => WriteAsync(deadman, Variant.From(value), token);
        public async Task WriteSequenceAsync(ushort value, CancellationToken token)
        {
            try { await WriteAsync(sequence, Variant.From(value), token); }
            catch { owner.OnLost(run, epoch); throw; }
        }

        public async Task<bool> WriteSequenceIfCurrentAsync(ushort value, Func<bool> isCurrent, CancellationToken token)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token, run.Cancellation.Token, epoch.Cancellation.Token);
            timeout.CancelAfter(owner._settings.OpcUaConnectionTimeout);
            Task? write = null;
            try
            {
                lock (owner._sync)
                {
                    timeout.Token.ThrowIfCancellationRequested();
                    if (!owner.SimulationEnabled || !owner.IsCurrentLocked(run, epoch) || (owner._state != ControllerConnectionState.Connected && !epoch.SimulationInitializing))
                        throw new InvalidOperationException("OPC UA session changed.");
                    if (!isCurrent()) return false;
                    write = epoch.Session.WriteSimulationValueAsync(sequence, Variant.From(value), timeout.Token);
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
                    if (!owner.SimulationEnabled || !owner.IsCurrentLocked(run, epoch) || (owner._state != ControllerConnectionState.Connected && !epoch.SimulationInitializing))
                        throw new InvalidOperationException("OPC UA session changed.");
                    write = epoch.Session.WriteSimulationValueAsync(node, value, timeout.Token);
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
