using KionController.Core.Services;

namespace KionController.Core.Tests;

public class JoystickMathTests
{
    [Theory]
    [InlineData(0.0)]
    [InlineData(0.05)]
    [InlineData(-0.08)]
    public void Inside_deadzone_returns_zero(double v) => Assert.Equal(0, JoystickMath.Shape(v));

    [Theory]
    [InlineData(1.0, 1.0)]
    [InlineData(-1.0, -1.0)]
    [InlineData(1.5, 1.0)]
    public void Full_deflection_returns_full_scale(double v, double expected) =>
        Assert.Equal(expected, JoystickMath.Shape(v), 6);

    [Fact]
    public void Curve_is_monotonic_and_keeps_sign()
    {
        var a = JoystickMath.Shape(0.3);
        var b = JoystickMath.Shape(0.6);
        Assert.InRange(a, 0, b);
        Assert.True(JoystickMath.Shape(-0.5) < 0);
    }

    [Theory]
    [InlineData(0, 1, 100, 0)]
    [InlineData(0, -1, -100, 0)]
    [InlineData(-1, 0, 0, 100)]
    [InlineData(1, 0, 0, -100)]
    [InlineData(0, 0, 0, 0)]
    public void Axes_use_forward_and_left_positive(double x, double y, double linear, double angular)
    {
        var result = JoystickMath.ShapeAxes(x, y);
        Assert.Equal(linear, result.Linear, 8);
        Assert.Equal(angular, result.Angular, 8);
    }

    [Theory]
    [InlineData(0, 100, 2000, 0)]
    [InlineData(100, 0, 2000, 0)]
    [InlineData(100, 100, 2000, 2000)]
    [InlineData(-100, 100, 1000, -1000)]
    [InlineData(40, 50, 2000, 400)]
    [InlineData(-25, 50, 1000, -125)]
    [InlineData(100, 150, 1000, 1000)]
    [InlineData(100, -10, 1000, 0)]
    [InlineData(50, 100, 1, 1)]
    [InlineData(-50, 100, 1, -1)]
    public void Requested_speed_uses_shaped_output_once_and_clamps_speed_limit(double output, double speedLimit, short maximum, short expected) =>
        Assert.Equal(expected, JoystickMath.RequestedSpeed(output, speedLimit, maximum));

    [Fact]
    public void Requested_speed_requires_valid_plc_limit_except_for_zero_output()
    {
        Assert.Null(JoystickMath.RequestedSpeed(100, 100, null));
        Assert.Null(JoystickMath.RequestedSpeed(100, 100, -1));
        Assert.Equal((short)0, JoystickMath.RequestedSpeed(0, 100, null));
        Assert.Equal((short)0, JoystickMath.RequestedSpeed(100, 0, null));
    }

    [Fact]
    public void Zero_limit_is_reported_when_output_is_non_zero()
    {
        Assert.Contains("MaxLinearSpeed", JoystickMath.ZeroSpeedReason(50, 100, 0, "MaxLinearSpeed"));
        Assert.Contains("slider", JoystickMath.ZeroSpeedReason(50, 0, 2000, "MaxLinearSpeed"));
        Assert.Null(JoystickMath.ZeroSpeedReason(0, 100, 0, "MaxLinearSpeed"));
        Assert.Null(JoystickMath.ZeroSpeedReason(50, 100, 2000, "MaxLinearSpeed"));
    }

    [Fact]
    public void Shaped_partial_axes_feed_requested_speed_without_reshaping()
    {
        var output = JoystickMath.ShapeAxes(-0.54, 0.54);
        Assert.Equal(25.0, output.Linear, 8);
        Assert.Equal(25.0, output.Angular, 8);
        Assert.Equal((short)250, JoystickMath.RequestedSpeed(output.Linear, 50, 2000));
        Assert.Equal((short)125, JoystickMath.RequestedSpeed(output.Angular, 50, 1000));
    }
}
