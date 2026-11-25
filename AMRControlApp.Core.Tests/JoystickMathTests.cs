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
}
