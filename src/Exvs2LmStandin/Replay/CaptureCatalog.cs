using System.Text.Json;
using System.Text.Json.Serialization;

namespace Exvs2LmStandin.Replay;

public sealed class CaptureCatalog
{
    [JsonPropertyName("description")]
    public string Description { get; set; } = "";

    [JsonPropertyName("channel")]
    public int Channel { get; set; }

    [JsonPropertyName("events")]
    public List<CatalogEvent> Events { get; set; } = new();

    public static CaptureCatalog Load(string path)
    {
        var json = File.ReadAllText(path);
        return JsonSerializer.Deserialize<CaptureCatalog>(json, new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        }) ?? throw new InvalidOperationException("Catalog was empty.");
    }
}

public sealed class CatalogEvent
{
    [JsonPropertyName("dir")]
    public string Direction { get; set; } = "";

    [JsonPropertyName("id")]
    public ushort Id { get; set; }

    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("flag")]
    public ushort Flag { get; set; }

    [JsonPropertyName("len")]
    public int Length { get; set; }

    [JsonPropertyName("count")]
    public int Count { get; set; }

    public bool FromCabinet => Direction.StartsWith("cab>", StringComparison.OrdinalIgnoreCase);
}
