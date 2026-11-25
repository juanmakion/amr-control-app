using KionController.Core.Connections;

namespace KionController.Core.Services;

public sealed record ConnectionSettings(
    string Host,
    int Port = 5840,
    bool UseTls = true,
    string? PinnedThumbprint = null)
{
    /// <summary>Defaults to TCP so existing JSON connection files remain compatible.</summary>
    public ControllerConnectionType Type { get; init; } = ControllerConnectionType.Tcp;
    public string? OpcUaEndpointUrl { get; init; }
    public string? OpcUaUsername { get; init; }

    /// <summary>Requested OPC UA publishing interval; defaults to 100 milliseconds.</summary>
    public TimeSpan OpcUaPublishingInterval { get; init; } = TimeSpan.FromMilliseconds(100);

    /// <summary>Delay before an OPC UA reconnect attempt; defaults to one second.</summary>
    public TimeSpan OpcUaReconnectDelay { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>OPC UA connection timeout; defaults to five seconds.</summary>
    public TimeSpan OpcUaConnectionTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>AGV PIN (verified by the PLC). Never persisted.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? Pin { get; init; }

    public override string ToString() => $"{Host}:{Port}";
}
