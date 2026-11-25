using KionController.Core.Services;
using Opc.Ua;
using System.Diagnostics;
using System.Threading.Channels;

namespace KionController.Core.Connections.OpcUa;

/// <summary>Read-only OPC UA subscription; the caller owns the receive loop and reconnection.</summary>
public sealed class OpcUaControllerConnection : IControllerConnection
{
    private sealed class Epoch
    {
        internal readonly CancellationTokenSource Cancellation = new();
        internal readonly Channel<ControllerTelemetry> Updates = Channel.CreateBounded<ControllerTelemetry>(new BoundedChannelOptions(1)
        { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true, AllowSynchronousContinuations = false });
        internal readonly Dictionary<OpcUaField, DataValue> Pending = [];
        internal ControllerTelemetry? Snapshot, Initial;
        internal IOpcUaSession? Session;
        internal IOpcUaSubscription? Subscription;
        internal Action? LostHandler;
        internal Exception? Error;
        internal bool Closed;
    }

    private readonly ConnectionSettings _settings;
    private readonly Func<ConnectionSettings, CancellationToken, Task<IOpcUaSession>> _open;
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private readonly object _sync = new();
    private Epoch? _epoch;
    private CancellationTokenSource? _connectingCts;
    private TaskCompletionSource? _receiveFinished;
    private ControllerConnectionState _state;
    private bool _disposed, _disconnectRequested;

    public OpcUaControllerConnection(ConnectionSettings settings) : this(settings, SdkOpcUaSession.OpenAsync) { }
    internal OpcUaControllerConnection(ConnectionSettings settings, Func<ConnectionSettings, CancellationToken, Task<IOpcUaSession>> open)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(open);
        _settings = settings;
        _open = open;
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

    private void ValidateSettings()
    {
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
    }

    public async Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        await _lifecycle.WaitAsync(cancellationToken);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            lock (_sync)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                _disconnectRequested = false;
                _connectingCts = timeout;
            }
            Epoch? epoch = null;
            try
            {
                await CloseAsync();
                lock (_sync) { timeout.Token.ThrowIfCancellationRequested(); SetStateLocked(ControllerConnectionState.Connecting); }
                ValidateSettings();
                timeout.CancelAfter(_settings.OpcUaConnectionTimeout);
                var session = await _open(_settings, timeout.Token);
                epoch = new Epoch { Session = session };
                lock (_sync) { timeout.Token.ThrowIfCancellationRequested(); _epoch = epoch; }
                epoch.LostHandler = () => OnLost(epoch);
                session.Lost += epoch.LostHandler;
                using var initialization = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, epoch.Cancellation.Token);
                initialization.Token.ThrowIfCancellationRequested();
                var nodes = await OpcUaMapping.ResolveAsync(session, initialization.Token);
                epoch.Subscription = await session.SubscribeAsync(nodes, _settings,
                    (field, value) => OnChange(epoch, field, value), initialization.Token);
                var initial = OpcUaMapping.Convert(await session.ReadAsync(nodes, initialization.Token));
                lock (_sync)
                {
                    initialization.Token.ThrowIfCancellationRequested();
                    if (epoch.Error is not null) throw epoch.Error;
                    epoch.Initial = epoch.Snapshot = initial;
                    foreach (var (field, value) in epoch.Pending) epoch.Snapshot = OpcUaMapping.Apply(epoch.Snapshot, field, value);
                    if (epoch.Pending.Count != 0) epoch.Updates.Writer.TryWrite(epoch.Snapshot);
                    epoch.Pending.Clear();
                    SetStateLocked(ControllerConnectionState.Connected);
                }
            }
            catch (Exception ex)
            {
                Exception? loss;
                lock (_sync)
                {
                    loss = epoch?.Error;
                    if (_disconnectRequested || cancellationToken.IsCancellationRequested) SetStateLocked(ControllerConnectionState.Disconnected);
                    else if (loss is null) SetStateLocked(ControllerConnectionState.Faulted);
                }
                if (epoch is not null) await CloseEpochAsync(epoch);
                if (loss is not null && !_disconnectRequested && !cancellationToken.IsCancellationRequested) throw loss;
                if (ex is OperationCanceledException && timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested && !_disconnectRequested)
                    throw new TimeoutException("OPC UA connection timed out.", ex);
                throw;
            }
            finally { lock (_sync) _connectingCts = null; }
        }
        finally { _lifecycle.Release(); }
    }

    private void OnChange(Epoch epoch, OpcUaField field, DataValue value)
    {
        try
        {
            lock (_sync)
            {
                if (!ReferenceEquals(_epoch, epoch) || epoch.Closed || epoch.Error is not null || _disconnectRequested) return;
                if (epoch.Snapshot is null)
                {
                    _ = OpcUaMapping.Apply(new ControllerTelemetry(), field, value);
                    epoch.Pending[field] = value;
                }
                else
                {
                    epoch.Snapshot = OpcUaMapping.Apply(epoch.Snapshot, field, value);
                    epoch.Updates.Writer.TryWrite(epoch.Snapshot);
                }
            }
        }
        catch (Exception) { Trace.TraceWarning($"Invalid OPC UA data change for {field}; retaining the last valid value."); }
    }

    private void OnLost(Epoch epoch)
    {
        try
        {
            lock (_sync)
            {
                if (!ReferenceEquals(_epoch, epoch) || epoch.Closed || epoch.Error is not null || _disconnectRequested) return;
                epoch.Error = new IOException("OPC UA session keepalive failed.");
                epoch.Updates.Writer.TryComplete(epoch.Error);
                if (_state == ControllerConnectionState.Connecting) epoch.Cancellation.Cancel();
                SetStateLocked(ControllerConnectionState.Lost);
            }
        }
        catch { Trace.TraceWarning("OPC UA session health callback failed."); }
    }

    public Task SendCommandAsync(DriveCommand command, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("OPC UA drive commands are not implemented yet.");

    public async Task<ControllerUpdate?> ReceiveAsync(CancellationToken cancellationToken = default)
    {
        Epoch epoch; CancellationTokenSource linked; TaskCompletionSource finished;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_receiveFinished is not null) throw new InvalidOperationException("Only one receiver may be active.");
            if (_epoch is null || _epoch.Closed || (_state != ControllerConnectionState.Connected && _state != ControllerConnectionState.Lost))
                throw new InvalidOperationException("Not connected");
            cancellationToken.ThrowIfCancellationRequested();
            epoch = _epoch;
            linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, epoch.Cancellation.Token);
            _receiveFinished = finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        try
        {
            lock (_sync)
            {
                linked.Token.ThrowIfCancellationRequested();
                if (epoch.Initial is not null) { var initial = epoch.Initial; epoch.Initial = null; return initial; }
            }
            try
            {
                var update = await epoch.Updates.Reader.ReadAsync(linked.Token);
                lock (_sync) { linked.Token.ThrowIfCancellationRequested(); return update; }
            }
            catch (ChannelClosedException ex) when (ex.InnerException is not null)
            {
                linked.Token.ThrowIfCancellationRequested();
                throw ex.InnerException;
            }
        }
        finally
        {
            linked.Dispose();
            lock (_sync) { _receiveFinished = null; finished.TrySetResult(); }
        }
    }

    public async Task DisconnectAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync) { _disconnectRequested = true; _connectingCts?.Cancel(); _epoch?.Cancellation.Cancel(); }
        await _lifecycle.WaitAsync();
        try { await CloseAsync(); }
        finally { _lifecycle.Release(); }
    }

    private async Task CloseAsync()
    {
        Epoch? epoch;
        lock (_sync) { epoch = _epoch; if (epoch is not null) epoch.Closed = true; SetStateLocked(ControllerConnectionState.Disconnected); }
        if (epoch is not null) await CloseEpochAsync(epoch);
    }

    private async Task CloseEpochAsync(Epoch epoch)
    {
        Task? receiving;
        lock (_sync)
        {
            if (ReferenceEquals(_epoch, epoch)) _epoch = null;
            epoch.Closed = true;
            epoch.Cancellation.Cancel();
            epoch.Updates.Writer.TryComplete();
            receiving = _receiveFinished?.Task;
        }
        try
        {
            if (receiving is not null) await receiving;
            if (epoch.Session is not null && epoch.LostHandler is not null) epoch.Session.Lost -= epoch.LostHandler;
            try { if (epoch.Subscription is not null) await epoch.Subscription.DisposeAsync(); }
            finally { if (epoch.Session is not null) await epoch.Session.DisposeAsync(); }
        }
        finally { epoch.Cancellation.Dispose(); }
    }

    public async ValueTask DisposeAsync()
    {
        lock (_sync) { _disconnectRequested = true; _connectingCts?.Cancel(); _epoch?.Cancellation.Cancel(); }
        await _lifecycle.WaitAsync();
        try { lock (_sync) { if (_disposed) return; _disposed = true; } await CloseAsync(); }
        finally { _lifecycle.Release(); }
    }
}