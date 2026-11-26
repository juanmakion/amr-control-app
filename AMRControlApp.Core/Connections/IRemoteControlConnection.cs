namespace KionController.Core.Connections;

/// <summary>Optional ownership capability; status remains authoritative PLC telemetry.</summary>
public interface IRemoteControlConnection
{
    Task RequestControlAsync(CancellationToken cancellationToken = default);
    Task ReleaseControlAsync(CancellationToken cancellationToken = default);
    ControllerRemoteControlState? GetRemoteControlStatus();
}
