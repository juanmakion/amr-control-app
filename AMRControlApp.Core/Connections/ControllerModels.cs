namespace KionController.Core.Connections;

public enum ControllerConnectionState { Disconnected, Connecting, Connected, Reconnecting, Lost, Faulted }

public enum ControllerConnectionType { Tcp = 0, OpcUa = 1 }

/// <summary>Speed and rotation use -1000..1000, in tenths of a percent.</summary>
public readonly record struct DriveCommand(short Speed, short Rotation, bool EmergencyStop, bool Reset, bool Enable, uint Sequence);

[Flags]
public enum ControllerStatusFlags : ushort { None = 0, EStopActive = 1, Ready = 2, Fault = 4, Enabled = 8 }

[Flags]
public enum ControllerErrors : ushort
{
    None = 0,
    SafetyCircuitOpen = 1,
    AgvFault = 2,
    LowBattery = 4,
    CommWatchdog = 8,
    MotorOvertemperature = 16,
    ObstacleDetected = 32,
}

/// <summary>Actual speed and rotation use -1000..1000, in tenths of a percent.</summary>
public record ControllerStatus(short ActualSpeed, short ActualRotation, ControllerStatusFlags Flags, uint Sequence, long TimestampMs);

public abstract record ControllerUpdate;

/// <summary>
/// A partial update leaves fields that were not reported null. Status is an independent
/// heartbeat: battery-only updates do not imply a status heartbeat.
/// </summary>
public record ControllerTelemetry(double? BatteryPercent = null, ControllerErrors? Errors = null, ControllerStatus? Status = null) : ControllerUpdate
{
    public static string Describe(ControllerErrors error) => error switch
    {
        ControllerErrors.SafetyCircuitOpen => "Safety circuit open",
        ControllerErrors.AgvFault => "AGV fault",
        ControllerErrors.LowBattery => "Low battery",
        ControllerErrors.CommWatchdog => "Communication watchdog",
        ControllerErrors.MotorOvertemperature => "Motor overtemperature",
        ControllerErrors.ObstacleDetected => "Obstacle detected",
        _ => error.ToString()
    };

    public IEnumerable<string> ActiveErrorTexts()
    {
        var errors = Errors;
        return Enum.GetValues<ControllerErrors>()
            .Where(error => error != ControllerErrors.None && errors.HasValue && errors.Value.HasFlag(error))
            .Select(Describe);
    }
}

public record ControllerIdentity(string Plate) : ControllerUpdate;
