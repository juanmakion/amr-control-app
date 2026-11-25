namespace KionController.Core.Protocol;

/// <summary>Active error bits reported by the PLC in a Telemetry frame (Flags field).</summary>
[Flags]
public enum AgvErrors : ushort
{
    None = 0,
    SafetyCircuitOpen = 1,
    AgvFault = 2,
    LowBattery = 4,
    CommWatchdog = 8,
    MotorOvertemperature = 16,
    ObstacleDetected = 32,
}

/// <summary>
/// Telemetry frame (PLC to app, type 3): A = battery in 0.1 % units (0..1000), B = reserved, Flags = <see cref="AgvErrors"/> bit mask.
/// Real speed and rotation come from the Status frame (A, B).
/// </summary>
public readonly record struct AgvTelemetry(double BatteryPercent, AgvErrors Errors)
{
    public static AgvTelemetry FromFrame(in AgvFrame f) =>
        new(Math.Clamp(f.A, (short)0, (short)1000) / 10.0, (AgvErrors)f.Flags);

    public AgvFrame ToFrame(uint seq) =>
        new(FrameType.Telemetry, seq, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            (short)Math.Round(Math.Clamp(BatteryPercent, 0, 100) * 10), 0, (ushort)Errors);

    public static string Describe(AgvErrors e) => e switch
    {
        AgvErrors.SafetyCircuitOpen => "Safety circuit open",
        AgvErrors.AgvFault => "AGV fault",
        AgvErrors.LowBattery => "Low battery",
        AgvErrors.CommWatchdog => "Communication watchdog",
        AgvErrors.MotorOvertemperature => "Motor overtemperature",
        AgvErrors.ObstacleDetected => "Obstacle detected",
        _ => e.ToString()
    };

    public IEnumerable<string> ActiveErrorTexts()
    {
        var errors = Errors;
        return Enum.GetValues<AgvErrors>().Where(x => x != AgvErrors.None && errors.HasFlag(x)).Select(Describe);
    }
}
