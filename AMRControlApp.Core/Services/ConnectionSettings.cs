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

    /// <summary>Non-persistent opt-in for simulation motion commands.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool EnableSimulationMotionCommands { get; init; }

    /// <summary>Development-only opt-in to an endpoint with no message security.</summary>
    public bool OpcUaAllowUnsecuredEndpoint { get; init; }

    // TODO: Obtain credentials through SecureStorage instead of an in-memory settings field.
    [System.Text.Json.Serialization.JsonIgnore]
    public string? OpcUaPassword { get; init; }

    /// <summary>Requested OPC UA subscription publishing interval.</summary>
    public TimeSpan OpcUaPublishingInterval { get; init; } = TimeSpan.FromMilliseconds(100);
    public TimeSpan OpcUaSamplingInterval { get; init; } = TimeSpan.FromMilliseconds(50);
    public uint OpcUaQueueSize { get; init; } = 1;
    public bool OpcUaDiscardOldest { get; init; } = true;

    /// <summary>Base delay for fresh-session OPC UA recovery; resets after success.</summary>
    public TimeSpan OpcUaReconnectDelay { get; init; } = TimeSpan.FromSeconds(1);
    public TimeSpan OpcUaMaxReconnectDelay { get; init; } = TimeSpan.FromSeconds(8);

    /// <summary>OPC UA connection timeout; defaults to five seconds.</summary>
    public TimeSpan OpcUaConnectionTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>AGV PIN (verified by the PLC). Never persisted.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? Pin { get; init; }

    public override string ToString() => Type == ControllerConnectionType.OpcUa
        ? $"OPC UA: {OpcUaEndpointUrl}" : $"{Host}:{Port}";
}
