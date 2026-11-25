namespace KionController.Core.Connections;

public interface IControllerConnection : IAsyncDisposable
{
    ControllerConnectionState State { get; }
    bool IsConnected { get; }
    bool SupportsDriveCommands => true;
    event Action<ControllerConnectionState>? StateChanged;

    Task ConnectAsync(CancellationToken cancellationToken = default);
    Task DisconnectAsync(CancellationToken cancellationToken = default);
    Task SendCommandAsync(DriveCommand command, CancellationToken cancellationToken = default);

    /// <summary>
    /// Delivers sequential telemetry or identity updates, equivalent to update events in
    /// a caller-owned receive loop. Null signals connection loss/EOF; exceptions propagate.
    /// Only one receiver may be active. Status updates, not battery updates, are heartbeats.
    /// </summary>
    Task<ControllerUpdate?> ReceiveAsync(CancellationToken cancellationToken = default);
}
