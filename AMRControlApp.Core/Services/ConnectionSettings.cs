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
    public string? OpcUaEndpointUrl { get; init; } = "opc.tcp://192.168.100.2:4840";
    public string? OpcUaUsername { get; init; }

    /// <summary>Development-only opt-in to an endpoint with no message security.</summary>
    public bool OpcUaAllowUnsecuredEndpoint { get; init; }

    // TODO: Obtain credentials through SecureStorage instead of an in-memory settings field.
    [System.Text.Json.Serialization.JsonIgnore]
    public string? OpcUaPassword { get; init; }

    /// <summary>OPC UA read polling interval; no subscriptions are created in this iteration.</summary>
    public TimeSpan OpcUaPublishingInterval { get; init; } = TimeSpan.FromMilliseconds(500);

    /// <summary>Delay before an OPC UA reconnect attempt; defaults to one second.</summary>
    public TimeSpan OpcUaReconnectDelay { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>OPC UA connection timeout; defaults to five seconds.</summary>
    public TimeSpan OpcUaConnectionTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>AGV PIN (verified by the PLC). Never persisted.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? Pin { get; init; }

    public override string ToString() => Type == ControllerConnectionType.OpcUa
        ? $"OPC UA: {OpcUaEndpointUrl}" : $"{Host}:{Port}";
}
