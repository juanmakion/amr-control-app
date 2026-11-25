namespace KionController.Core.Protocol;

/// <summary>
/// PIN handshake. App sends an Auth frame (type 4) with the numeric PIN in TimestampMs.
/// PLC answers with AuthResult (type 5): Flags = 1 accepted, 0 rejected. Until accepted, the PLC ignores Command frames.
/// </summary>
public static class AuthFrames
{
    public const ushort Accepted = 1;

    public static bool TryParsePin(string? pin, out long value)
    {
        value = 0;
        pin = pin?.Trim();
        return !string.IsNullOrEmpty(pin) && pin.Length is >= 4 and <= 12 && long.TryParse(pin, out value) && value >= 0;
    }

    public static AgvFrame CreateAuth(long pin) => new(FrameType.Auth, 0, pin, 0, 0, 0);

    public static AgvFrame CreateResult(bool ok) =>
        new(FrameType.AuthResult, 0, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), 0, 0, ok ? Accepted : (ushort)0);
}
