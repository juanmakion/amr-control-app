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
/// TCP heartbeat: battery-only updates do not imply a status heartbeat. ActualLinearVelocity
/// retains the OPC UA server value without TCP scaling; lifter height is in millimeters.
/// PlcConnected is a reported PLC flag, not the client session state.
/// </summary>
public record ControllerTelemetry(double? BatteryPercent = null, ControllerErrors? Errors = null, ControllerStatus? Status = null,
    float? ActualLinearVelocity = null, float? LifterActualHeightMm = null, bool? PlcConnected = null) : ControllerUpdate
{
    public ControllerRemoteControlState? RemoteControl { get; init; }
    public short? RemoteLinearSpeed { get; init; }
    public short? RemoteAngularSpeed { get; init; }
    public ControllerKinematicLimits? KinematicLimits { get; init; }
    public bool? JoystickOk { get; init; }
    /// <summary>Actual angular velocity of AMRSimulation in mrad/s (PLC 0.1 mrad/s DInt divided by 10).</summary>
    public float? ActualAngularVelocity { get; init; }
    /// <summary>Optional AMRSystemRemote feedback: mm/s and mrad/s.</summary>
    public float? RemoteActualLinearSpeed { get; init; }
    public float? RemoteActualAngularSpeed { get; init; }
    public float? RemoteActualXSpeed { get; init; }
    public float? RemoteActualYSpeed { get; init; }
    public int? RemoteLinearSpeedSetpoint { get; init; }
    /// <summary>Raw PLC effective setpoint in 0.1 mrad/s; unlike RemoteActualAngularSpeed, not converted to mrad/s.</summary>
    public int? RemoteAngularSpeedSetpoint { get; init; }
    public int? RemoteXSpeedSetpoint { get; init; }
    public int? RemoteYSpeedSetpoint { get; init; }
    public bool? RemoteHasLinearSpeedSetpoint { get; init; }
    public bool? RemoteHasAngularSpeedSetpoint { get; init; }
    public bool? RemoteHasXSpeedSetpoint { get; init; }
    public bool? RemoteHasYSpeedSetpoint { get; init; }
    public short? BrandCode { get; init; }
    public string? Model { get; init; }
    public string? SerialNumber { get; init; }

    public void Deconstruct(out double? batteryPercent, out ControllerErrors? errors, out ControllerStatus? status)
    {
        batteryPercent = BatteryPercent;
        errors = Errors;
        status = Status;
    }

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

public sealed record ControllerRemoteControlState(byte ControlOwner, bool ACAControlAccepted, bool ACAControlActive,
    bool CommunicationOk, bool RemoteDriveEnabled, bool SafetyOk, byte OperatingMode, bool RemoteFault)
{
    public bool IsMaintenance => OperatingMode == (byte)ControllerOperatingMode.Maintenance;
}

public enum ControllerOperatingMode : byte
{
    OperationModeNotInitialized = 0,
    Auto = 1,
    Maintenance = 2,
    MBFree = 3
}

/// <summary>PLC limits in mm/s and mrad/s (accelerations in mm/s2 and mrad/s2), not 0.1 mrad/s.</summary>
public sealed record ControllerKinematicLimits(short? MaxLinearSpeed = null, short? MaxAngularSpeed = null,
    short? MaxLinearAcceleration = null, short? MaxLinearDeceleration = null,
    short? MaxAngularAcceleration = null, short? MaxAngularDeceleration = null);

public record ControllerIdentity(string Plate) : ControllerUpdate;
