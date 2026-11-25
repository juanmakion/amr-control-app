using System.Text.Json;
using KionController.Core.Connections;

namespace KionController.Core.Services;

/// <summary>Persists previously used AGV connections in a JSON file.</summary>
public sealed class KnownAgvStore(string filePath)
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    public IReadOnlyList<ConnectionSettings> Load()
    {
        try
        {
            if (!File.Exists(filePath)) return [];
            return JsonSerializer.Deserialize<List<ConnectionSettings>>(File.ReadAllText(filePath)) ?? [];
        }
        catch { return []; }
    }

    public void Add(ConnectionSettings s)
    {
        var list = Load().Where(x => !SameConnection(x, s)).ToList();
        list.Insert(0, s);
        File.WriteAllText(filePath, JsonSerializer.Serialize(list.Take(20), Options));
    }

    private static bool SameConnection(ConnectionSettings left, ConnectionSettings right)
    {
        if (left.Type != right.Type) return false;
        if (left.Type == ControllerConnectionType.OpcUa)
        {
            var leftHasEndpoint = !string.IsNullOrWhiteSpace(left.OpcUaEndpointUrl);
            var rightHasEndpoint = !string.IsNullOrWhiteSpace(right.OpcUaEndpointUrl);
            if (leftHasEndpoint || rightHasEndpoint)
                return leftHasEndpoint && rightHasEndpoint && left.OpcUaEndpointUrl == right.OpcUaEndpointUrl;
        }
        return left.Host == right.Host && left.Port == right.Port;
    }
}
