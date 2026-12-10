namespace KionController.Core.Services;

public static class JoystickMath
{
    public const double DefaultDeadzone = 0.08;

    /// <summary>Applies a deadzone and rescales the remaining range to 0..1, then a quadratic curve for finer control at low speed. Input/output in -1..1.</summary>
    public static double Shape(double value, double deadzone = DefaultDeadzone)
    {
        var a = Math.Abs(value);
        if (a <= deadzone) return 0;
        var scaled = Math.Min(1.0, (a - deadzone) / (1.0 - deadzone));
        return Math.Sign(value) * scaled * scaled;
    }

    /// <summary>Returns shaped percentages with forward and left positive.</summary>
    public static (double Linear, double Angular) ShapeAxes(double x, double y) =>
        (Shape(y) * 100.0, -Shape(x) * 100.0);

    /// <summary>Explains why a non-zero joystick output yields a zero setpoint (PLC limit or speed slider at 0), or null.</summary>
    public static string? ZeroSpeedReason(double outputPercent, double speedLimitPercent, short? maximum, string limitName)
    {
        if (!double.IsFinite(outputPercent) || !double.IsFinite(speedLimitPercent) || outputPercent == 0) return null;
        if (maximum == 0) return $"{limitName} is 0 on the PLC, so the speed command is always 0.";
        if (Math.Clamp(speedLimitPercent, 0.0, 100.0) == 0) return "The speed limit slider is 0%, so the speed command is always 0.";
        return null;
    }

    /// <summary>Calculates a diagnostic setpoint from shaped percentage and a PLC limit.</summary>
    public static short? RequestedSpeed(double outputPercent, double speedLimitPercent, short? maximum)
    {
        if (!double.IsFinite(outputPercent) || !double.IsFinite(speedLimitPercent))
            throw new ArgumentOutOfRangeException(nameof(outputPercent), "Joystick and speed limit must be finite.");
        var output = Math.Clamp(outputPercent, -100.0, 100.0);
        var limit = Math.Clamp(speedLimitPercent, 0.0, 100.0);
        if (output == 0 || limit == 0) return 0;
        if (maximum is not >= 0) return null;
        return checked((short)Math.Round(output / 100.0 * (limit / 100.0) * maximum.Value, MidpointRounding.AwayFromZero));
    }
}
