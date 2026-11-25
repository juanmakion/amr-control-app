using System.Text.Json;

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
        var list = Load().Where(x => !(x.Host == s.Host && x.Port == s.Port)).ToList();
        list.Insert(0, s);
        File.WriteAllText(filePath, JsonSerializer.Serialize(list.Take(20), Options));
    }
}
