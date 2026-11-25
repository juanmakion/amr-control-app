using KionController.Core.Services;

namespace KionController.Core.Connections.OpcUa;

/// <summary>Read-only OPC UA polling; the caller owns the receive loop and reconnection.</summary>
public sealed class OpcUaControllerConnection : IControllerConnection
{
    private readonly ConnectionSettings _settings;
    private readonly Func<ConnectionSettings, CancellationToken, Task<IOpcUaSession>> _open;
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private readonly object _sync = new();
    private IOpcUaSession? _session;
    private OpcUaNodeSet? _nodes;
    private ControllerTelemetry? _initial;
    private CancellationTokenSource? _sessionCts, _connectingCts;
    private TaskCompletionSource? _receiveFinished;
    private ControllerConnectionState _state;
    private bool _disposed;
    private bool _disconnectRequested;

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
        if (_settings.OpcUaPublishingInterval <= TimeSpan.Zero || _settings.OpcUaPublishingInterval.TotalMilliseconds > uint.MaxValue - 1)
            throw new ArgumentOutOfRangeException(nameof(_settings.OpcUaPublishingInterval));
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
            IOpcUaSession? session = null;
            try
            {
                await CloseAsync();
                lock (_sync) { timeout.Token.ThrowIfCancellationRequested(); SetStateLocked(ControllerConnectionState.Connecting); }
                ValidateSettings();
                timeout.CancelAfter(_settings.OpcUaConnectionTimeout);
                session = await _open(_settings, timeout.Token);
                var nodes = await OpcUaMapping.ResolveAsync(session, timeout.Token);
                var initial = OpcUaMapping.Convert(await session.ReadAsync(nodes, timeout.Token));
                timeout.Token.ThrowIfCancellationRequested();
                lock (_sync)
                {
                    timeout.Token.ThrowIfCancellationRequested();
                    _session = session; _nodes = nodes; _initial = initial;
                    _sessionCts = new CancellationTokenSource();
                    session = null;
                    SetStateLocked(ControllerConnectionState.Connected);
                }
            }
            catch (Exception ex)
            {
                bool disconnected;
                lock (_sync)
                {
                    disconnected = _disconnectRequested;
                    SetStateLocked(ex is OperationCanceledException && (cancellationToken.IsCancellationRequested || disconnected)
                        ? ControllerConnectionState.Disconnected : ControllerConnectionState.Faulted);
                }
                if (ex is OperationCanceledException && timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested && !disconnected)
                    throw new TimeoutException("OPC UA connection timed out.", ex);
                throw;
            }
            finally
            {
                lock (_sync) _connectingCts = null;
                if (session is not null) await session.DisposeAsync();
            }
        }
        finally { _lifecycle.Release(); }
    }

    public Task SendCommandAsync(DriveCommand command, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("OPC UA drive commands are not implemented yet.");

    public async Task<ControllerUpdate?> ReceiveAsync(CancellationToken cancellationToken = default)
    {
        IOpcUaSession session; OpcUaNodeSet nodes; CancellationTokenSource linked; TaskCompletionSource finished;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_receiveFinished is not null) throw new InvalidOperationException("Only one receiver may be active.");
            if (_session is null || _nodes is null || _sessionCts is null || _state != ControllerConnectionState.Connected)
                throw new InvalidOperationException("Not connected");
            cancellationToken.ThrowIfCancellationRequested();
            session = _session; nodes = _nodes;
            linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _sessionCts.Token);
            _receiveFinished = finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        try
        {
            ControllerTelemetry? initial;
            lock (_sync) { initial = _initial; _initial = null; }
            if (initial is not null) { linked.Token.ThrowIfCancellationRequested(); return initial; }
            await Task.Delay(_settings.OpcUaPublishingInterval, linked.Token);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(linked.Token);
            timeout.CancelAfter(_settings.OpcUaConnectionTimeout);
            try
            {
                var update = OpcUaMapping.Convert(await session.ReadAsync(nodes, timeout.Token));
                timeout.Token.ThrowIfCancellationRequested();
                return update;
            }
            catch (OperationCanceledException ex) when (timeout.IsCancellationRequested && !linked.IsCancellationRequested)
            { throw new TimeoutException("OPC UA read timed out.", ex); }
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested) { throw; }
        catch
        {
            lock (_sync) if (ReferenceEquals(_session, session) && _state == ControllerConnectionState.Connected)
                SetStateLocked(ControllerConnectionState.Lost);
            throw;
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
        lock (_sync) { _disconnectRequested = true; _connectingCts?.Cancel(); _sessionCts?.Cancel(); }
        await _lifecycle.WaitAsync();
        try { await CloseAsync(); }
        finally { _lifecycle.Release(); }
    }

    private async Task CloseAsync()
    {
        IOpcUaSession? session; CancellationTokenSource? cts; Task? receiving;
        lock (_sync)
        {
            session = _session; _session = null; _nodes = null; _initial = null;
            cts = _sessionCts; _sessionCts = null; cts?.Cancel();
            receiving = _receiveFinished?.Task;
            SetStateLocked(ControllerConnectionState.Disconnected);
        }
        try { if (receiving is not null) await receiving; if (session is not null) await session.DisposeAsync(); }
        finally { cts?.Dispose(); }
    }

    public async ValueTask DisposeAsync()
    {
        lock (_sync) { _disconnectRequested = true; _connectingCts?.Cancel(); _sessionCts?.Cancel(); }
        await _lifecycle.WaitAsync();
        try { lock (_sync) { if (_disposed) return; _disposed = true; } await CloseAsync(); }
        finally { _lifecycle.Release(); }
    }
}
