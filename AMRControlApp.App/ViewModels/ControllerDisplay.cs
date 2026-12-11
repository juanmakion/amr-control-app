using System.Globalization;
using KionController.Core.Connections;

namespace KionController.App.ViewModels;

internal static class ControllerDisplay
{
    public static string Speed(double? value, double unitsPerSi = 1000) =>
        value is { } number ? (number / unitsPerSi).ToString("0.000", CultureInfo.InvariantCulture) : "--";

    public static string AcceptedSpeed(int? value, bool? valid, double unitsPerSi = 1000) =>
        Speed(valid == true ? value : null, unitsPerSi);

    public static string Brand(short? code) => code switch
    {
        0 => "",
        1 => "Linde",
        2 => "STILL",
        _ => "--"
    };

    public static string Mode(int? mode) => mode is null ? "Mode: --" : $"Mode: {mode switch
    {
        (int)ControllerOperatingMode.OperationModeNotInitialized => nameof(ControllerOperatingMode.OperationModeNotInitialized),
        (int)ControllerOperatingMode.Auto => nameof(ControllerOperatingMode.Auto),
        (int)ControllerOperatingMode.Maintenance => nameof(ControllerOperatingMode.Maintenance),
        (int)ControllerOperatingMode.MBFree => nameof(ControllerOperatingMode.MBFree),
        _ => "Unknown"
    }}";
}
