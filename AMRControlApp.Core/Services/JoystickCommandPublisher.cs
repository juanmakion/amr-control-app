using System.Diagnostics;

namespace KionController.Core.Services;

/// <summary>Ordered command transport; linear input is mm/s and angular input is mrad/s, before wire conversion.</summary>
public interface IJoystickCommandTransport
{
    Task WriteLinearAsync(short value, CancellationToken cancellationToken);
    Task WriteAngularAsync(short value, CancellationToken cancellationToken);
    Task WriteDeadmanAsync(bool value, CancellationToken cancellationToken);
    Task WriteSequenceAsync(int value, CancellationToken cancellationToken);
}

internal interface IJoystickGuardedCommitTransport
{
    Task<bool> WriteSequenceIfCurrentAsync(int value, Func<bool> isCurrent, CancellationToken cancellationToken);
}

internal interface IJoystickPublisherTimer : IDisposable
{
    ValueTask<bool> WaitAsync(CancellationToken cancellationToken);
}

internal sealed class JoystickPublisherTimer : IJoystickPublisherTimer
{
    private readonly PeriodicTimer _timer = new(TimeSpan.FromMilliseconds(100));
    public ValueTask<bool> WaitAsync(CancellationToken cancellationToken) => _timer.WaitForNextTickAsync(cancellationToken);
    public void Dispose() => _timer.Dispose();
}

/// <summary>Publishes ordered command cycles and fail-closed stops.</summary>
public sealed class JoystickCommandPublisher : IAsyncDisposable
{
    private readonly IJoystickCommandTransport _transport;
    private readonly Func<IJoystickPublisherTimer> _timerFactory;
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private readonly SemaphoreSlim _writes = new(1, 1);
    private readonly object _sync = new();
    private CancellationTokenSource? _cancellation;
    private Task? _loop;
    private bool _disposed, _pageActive, _permitted, _interaction, _faulted;
    private short _linear, _angular;
    private int _sequence;
    private bool _hasCommittedSequence, _committedDeadman, _sequenceUncertain;
    private long _generation;
    private Exception? _lastError;

    public JoystickCommandPublisher(IJoystickCommandTransport transport) : this(transport, () => new JoystickPublisherTimer()) { }

    internal JoystickCommandPublisher(IJoystickCommandTransport transport, Func<IJoystickPublisherTimer> timerFactory)
    {
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        _timerFactory = timerFactory ?? throw new ArgumentNullException(nameof(timerFactory));
    }

    public event Action? DiagnosticsChanged;

    private void NotifyDiagnostics() => ThreadPool.QueueUserWorkItem(_ =>
    {
        try { DiagnosticsChanged?.Invoke(); } catch (Exception ex) { Trace.TraceWarning("Joystick diagnostics callback failed: {0}", ex.GetType().Name); }
    });

    public bool HasCommittedSequence { get { lock (_sync) return _hasCommittedSequence; } }
    public bool CommittedDeadman { get { lock (_sync) return _hasCommittedSequence && _committedDeadman; } }
    public int CommittedSequence { get { lock (_sync) return _sequence; } }
    public (short Linear, short Angular, bool Deadman) Requested { get { lock (_sync) return (_linear, _angular, _interaction); } }
    public Exception? LastError { get { lock (_sync) return _lastError; } }

    internal async Task InitializeAsync(int currentSequence)
    {
        await _lifecycle.WaitAsync();
        try
        {
            lock (_sync)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_pageActive || _hasCommittedSequence) throw new InvalidOperationException("Publisher is already initialized.");
                _sequence = currentSequence;
                _committedDeadman = false;
                _sequenceUncertain = false;
                _permitted = false;
                _faulted = false;
                _lastError = null;
                ClearLocked();
            }
            await PublishStopAsync();
        }
        finally { _lifecycle.Release(); }
    }

    internal async Task StartInitializedAsync()
    {
        await _lifecycle.WaitAsync();
        try
        {
            lock (_sync)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_pageActive) return;
                if (!_hasCommittedSequence || _faulted || _sequenceUncertain)
                    throw new InvalidOperationException("Publisher is not safely initialized.");
                _pageActive = true;
                _permitted = false;
                ClearLocked();
            }
            var cancellation = new CancellationTokenSource();
            var loop = RunAsync(cancellation.Token);
            lock (_sync) { _cancellation = cancellation; _loop = loop; }
        }
        finally { _lifecycle.Release(); }
    }

    /// <summary>Starts a page lifecycle with a sequence obtained from the simulated transport.</summary>
    public async Task ActivateAsync(int currentSequence)
    {
        await _lifecycle.WaitAsync();
        try
        {
            lock (_sync)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_pageActive) return;
                _sequence = currentSequence;
                _hasCommittedSequence = false;
                _committedDeadman = false;
                _sequenceUncertain = false;
                _pageActive = true;
                _permitted = false;
                _faulted = false;
                _lastError = null;
                ClearLocked();
            }
            try { await PublishStopAsync(); }
            catch
            {
                lock (_sync) _pageActive = false;
                throw;
            }
            var cancellation = new CancellationTokenSource();
            var loop = RunAsync(cancellation.Token);
            lock (_sync) { _cancellation = cancellation; _loop = loop; }
        }
        finally { _lifecycle.Release(); }
    }

    /// <summary>Allows a new interaction only while PLC permission and the page are active.</summary>
    public void BeginOrUpdateInteraction(short linear, short angular)
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_pageActive || !_permitted) throw new InvalidOperationException("The simulated joystick is not enabled.");
            _linear = linear; _angular = angular; _interaction = true;
            NotifyDiagnostics();
        }
    }

    public async Task SetPermissionAsync(bool permitted)
    {
        bool stop;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (permitted && _faulted) throw new InvalidOperationException("The simulated publisher must be restarted after a failure.");
            stop = _pageActive && _permitted && !permitted;
            _permitted = permitted && _pageActive;
            if (!permitted) ClearLocked();
        }
        if (stop) await PublishStopAsync();
    }

    public async Task EndInteractionAsync()
    {
        bool stop;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            stop = _pageActive && _interaction;
            ClearLocked();
        }
        if (stop) await PublishStopAsync();
    }

    /// <summary>Stops publication before a simulated release, page deactivation or disconnect.</summary>
    public async Task DeactivateAsync()
    {
        await _lifecycle.WaitAsync();
        try { await DeactivateCoreAsync(); }
        finally { _lifecycle.Release(); }
    }

    private async Task DeactivateCoreAsync()
    {
        CancellationTokenSource? cancellation;
        Task? loop;
        bool wasActive;
        lock (_sync)
        {
            wasActive = _pageActive;
            _pageActive = false; _permitted = false;
            ClearLocked();
            cancellation = _cancellation; loop = _loop;
            _cancellation = null; _loop = null;
        }
        cancellation?.Cancel();
        if (loop is not null) await loop;
        cancellation?.Dispose();
        if (wasActive) await PublishStopAsync();
    }

    private void ClearLocked()
    {
        _linear = 0; _angular = 0; _interaction = false; _generation++;
        NotifyDiagnostics();
    }

    private async Task RunAsync(CancellationToken token)
    {
        try
        {
            using var timer = _timerFactory();
            while (await timer.WaitAsync(token))
            {
                await _writes.WaitAsync(token);
                try
                {
                    short linear, angular; long generation;
                    lock (_sync)
                    {
                        if (!_pageActive || !_permitted || !_interaction) continue;
                        linear = _linear; angular = _angular; generation = _generation;
                    }
                    try { await PublishAsync(linear, angular, true, generation); }
                    catch (Exception ex)
                    {
                        lock (_sync) { _lastError = ex; _faulted = true; _permitted = false; ClearLocked(); }
                        Trace.TraceError("Simulated joystick publication failed: {0}", ex);
                        try { if (!SequenceUncertain) await PublishAsync(0, 0, false, null); }
                        catch (Exception stopError) { Trace.TraceError("Simulated joystick stop failed: {0}", stopError); }
                    }
                }
                finally { _writes.Release(); }
            }
            if (!token.IsCancellationRequested) throw new IOException("Simulated joystick timer stopped unexpectedly.");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            lock (_sync) { _lastError = ex; _faulted = true; _permitted = false; ClearLocked(); }
            Trace.TraceError("Simulated joystick publisher stopped: {0}", ex);
            try { await PublishStopAsync(); }
            catch (Exception stopError) { Trace.TraceError("Simulated joystick cleanup failed: {0}", stopError); }
        }
    }

    private bool SequenceUncertain { get { lock (_sync) return _sequenceUncertain; } }

    private async Task PublishStopAsync()
    {
        await _writes.WaitAsync();
        try
        {
            if (SequenceUncertain) throw new InvalidOperationException("Command sequence is uncertain; a new session is required.");
            await PublishAsync(0, 0, false, null);
        }
        catch (Exception ex)
        {
            if (!SequenceUncertain)
            {
                try { await PublishAsync(0, 0, false, null); }
                catch (Exception stopError) { Trace.TraceError("Simulated joystick retry stop failed: {0}", stopError); }
            }
            lock (_sync) { _lastError = ex; _faulted = true; _permitted = false; ClearLocked(); }
            Trace.TraceError("Simulated joystick stop failed: {0}", ex);
            throw;
        }
        finally { _writes.Release(); }
    }

    private async Task PublishAsync(short linear, short angular, bool deadman, long? generation)
    {
        await _transport.WriteLinearAsync(linear, CancellationToken.None);
        await _transport.WriteAngularAsync(angular, CancellationToken.None);
        await _transport.WriteDeadmanAsync(deadman, CancellationToken.None);
        int next;
        lock (_sync)
        {
            if (generation is { } current && (current != _generation || !_pageActive || !_permitted || !_interaction)) return;
            next = unchecked(_sequence + 1);
        }
        try
        {
            if (generation is { } expected && _transport is IJoystickGuardedCommitTransport guarded)
            {
                bool IsCurrent() { lock (_sync) return expected == _generation && _pageActive && _permitted && _interaction; }
                if (!await guarded.WriteSequenceIfCurrentAsync(next, IsCurrent, CancellationToken.None)) return;
            }
            else await _transport.WriteSequenceAsync(next, CancellationToken.None);
        }
        catch { lock (_sync) _sequenceUncertain = true; throw; }
        lock (_sync) { _sequence = next; _hasCommittedSequence = true; _committedDeadman = deadman; }
        NotifyDiagnostics();
    }

    public async ValueTask DisposeAsync()
    {
        await _lifecycle.WaitAsync();
        try
        {
            lock (_sync) { if (_disposed) return; _disposed = true; }
            await DeactivateCoreAsync();
        }
        finally { _lifecycle.Release(); }
    }
}
