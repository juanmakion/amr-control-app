namespace KionController.Core.Services;

public sealed record ConnectionSettings(
    string Host,
    int Port = 5840,
    bool UseTls = true,
    string? PinnedThumbprint = null)
{
    /// <summary>AGV PIN (verified by the PLC). Never persisted.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? Pin { get; init; }

    public override string ToString() => $"{Host}:{Port}";
}
