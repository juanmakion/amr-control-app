using KionController.Core.Services;
using Opc.Ua;
using System.Diagnostics;

namespace KionController.Core.Connections.OpcUa;

public sealed partial class OpcUaControllerConnection
{
    private readonly SemaphoreSlim _joystickGate = new(1, 1);
    private JoystickCommandPublisher? _lastJoystickPublisher;
    private Exception? _joystickSetupError;

    private bool JoystickEnabled
    {
        get
        {
            return _settings.EnablePlcSimMotionCommands &&
                Uri.TryCreate(_settings.OpcUaEndpointUrl, UriKind.Absolute, out var uri) &&
                uri.Scheme == "opc.tcp" && uri.Host == "192.168.100.2" && uri.Port == 4840 &&
                uri.AbsolutePath == "/" && string.IsNullOrEmpty(uri.UserInfo) &&
                string.IsNullOrEmpty(uri.Query) && string.IsNullOrEmpty(uri.Fragment);
        }
    }

    public event Action? JoystickDiagnosticsChanged;

    public bool JoystickCommandMode { get { lock (_sync) return JoystickEnabled && _run is not null && _state is ControllerConnectionState.Connected or ControllerConnectionState.Reconnecting; } }
    public ushort? JoystickCommittedSequence { get { lock (_sync) return _lastJoystickPublisher is { HasCommittedSequence: true } publisher ? publisher.CommittedSequence : null; } }
    public bool JoystickCommittedDeadman { get { lock (_sync) return _lastJoystickPublisher?.CommittedDeadman == true; } }
    public Exception? JoystickCommandError { get { lock (_sync) return _joystickSetupError ?? _lastJoystickPublisher?.LastError; } }

    private static bool Permitted(ControllerRemoteControlState? state) => state?.RemoteDriveEnabled == true;

    private void UpdateJoystickPermissionLocked(Epoch epoch)
    {
        var permitted = epoch.JoystickOwnershipRequested && _run is { } run &&
            IsCurrentLocked(run, epoch) && _state == ControllerConnectionState.Connected && Permitted(epoch.Snapshot?.RemoteControl);
        if (!permitted) epoch.JoystickNeedsNewInteraction = true;
        if (epoch.JoystickPublisher is { } publisher)
            TrackJoystickPermissionLocked(epoch, publisher.SetPermissionAsync(permitted), permitted);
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
                if (!JoystickEnabled || run is null || run.Cancellation.IsCancellationRequested ||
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
            if (!JoystickEnabled || !IsCurrentLocked(run, epoch) || _state != ControllerConnectionState.Connected)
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
            var linear = Find("ACACommandLinearSpeed");
            var angular = Find("ACACommandAngularSpeed");
            var deadman = Find("ACADeadman");
            var sequenceNode = Find("ACACommandSequence");
            var linearValue = await epoch.Session.ReadCommandValueAsync(linear, timeout.Token);
            var angularValue = await epoch.Session.ReadCommandValueAsync(angular, timeout.Token);
            var deadmanValue = await epoch.Session.ReadCommandValueAsync(deadman, timeout.Token);
            var value = await epoch.Session.ReadCommandValueAsync(sequenceNode, timeout.Token);
            if (!StatusCode.IsGood(linearValue.StatusCode) || !linearValue.WrappedValue.TryGetValue(out short _))
                throw new InvalidDataException("OPC UA ACACommandLinearSpeed must be a good Int16.");
            if (!StatusCode.IsGood(angularValue.StatusCode) || !angularValue.WrappedValue.TryGetValue(out short _))
                throw new InvalidDataException("OPC UA ACACommandAngularSpeed must be a good Int16.");
            if (!StatusCode.IsGood(deadmanValue.StatusCode) || !deadmanValue.WrappedValue.TryGetValue(out bool _))
                throw new InvalidDataException("OPC UA ACADeadman must be a good Boolean.");
            if (!StatusCode.IsGood(value.StatusCode) || !value.WrappedValue.TryGetValue(out ushort sequence))
                throw new InvalidDataException("OPC UA ACACommandSequence must be a good UInt16.");
            var transport = new JoystickTransport(this, run, epoch, linear, angular, deadman, sequenceNode);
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
            if (!JoystickEnabled || run is null || epoch is null || !IsCurrentLocked(run, epoch) ||
                _state != ControllerConnectionState.Connected || !epoch.JoystickReady || !epoch.JoystickOwnershipRequested || !Permitted(epoch.Snapshot?.RemoteControl))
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
                    if (!owner.JoystickEnabled || !owner.IsCurrentLocked(run, epoch) || (owner._state != ControllerConnectionState.Connected && !epoch.JoystickInitializing))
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
                    if (!owner.JoystickEnabled || !owner.IsCurrentLocked(run, epoch) || (owner._state != ControllerConnectionState.Connected && !epoch.JoystickInitializing))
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
