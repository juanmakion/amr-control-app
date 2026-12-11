using KionController.App.ViewModels;

namespace KionController.Core.Tests;

public class ControllerDisplayTests
{
    [Theory]
    [InlineData(0.0, "0.000")]
    [InlineData(1000.0, "1.000")]
    [InlineData(-125.0, "-0.125")]
    [InlineData(1.0, "0.001")]
    [InlineData(null, "--")]
    public void Millimetres_or_milliradians_are_shown_in_si_with_three_decimals(double? value, string expected) =>
        Assert.Equal(expected, ControllerDisplay.Speed(value));

    [Theory]
    [InlineData(10000, true, "1.000")]
    [InlineData(-10000, true, "-1.000")]
    [InlineData(0, true, "0.000")]
    [InlineData(10000, false, "--")]
    [InlineData(10000, null, "--")]
    [InlineData(null, true, "--")]
    public void Accepted_angular_dint_uses_tenths_of_milliradians_and_validity(int? value, bool? valid, string expected) =>
        Assert.Equal(expected, ControllerDisplay.AcceptedSpeed(value, valid, 10000));

    [Theory]
    [InlineData((short)0, "")]
    [InlineData((short)1, "Linde")]
    [InlineData((short)2, "STILL")]
    [InlineData((short)3, "--")]
    [InlineData(null, "--")]
    public void Only_known_brand_codes_get_a_literal(short? code, string expected) =>
        Assert.Equal(expected, ControllerDisplay.Brand(code));

    [Theory]
    [InlineData(0, "Mode: OperationModeNotInitialized")]
    [InlineData(1, "Mode: Auto")]
    [InlineData(2, "Mode: Maintenance")]
    [InlineData(3, "Mode: MBFree")]
    [InlineData(99, "Mode: Unknown")]
    [InlineData(null, "Mode: --")]
    public void Mode_has_no_numeric_prefix(int? mode, string expected) =>
        Assert.Equal(expected, ControllerDisplay.Mode(mode));
}
