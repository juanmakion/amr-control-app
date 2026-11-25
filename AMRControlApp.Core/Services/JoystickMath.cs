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
}
