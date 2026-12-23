using System.Runtime.Serialization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ExtractorGate.App;

public class Product
{
    [JsonConstructor]
    internal Product() { }

    [JsonPropertyName("product_name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("static_count")]
    public static int StaticCount { get; set; }
}

public class NoContract
{
    [DataMember]
    internal int IgnoredDataMember { get; set; }

    [JsonPropertyName("ignored_name")]
    internal int IgnoredStjName { get; set; }
}

[DataContract]
public class WithContract
{
    [DataMember]
    internal int IncludedDataMember { get; set; }

    [DataMember]
    public static int StaticDataMember { get; set; }
}

public class SeedOptions
{
    public SeedOptions() { }
    public SeedOptions(int limit) => Limit = limit;

    public int Limit { get; set; }
}

[JsonSerializable(typeof(Product))]
[JsonSerializable(typeof(WithContract))]
internal partial class GateJsonContext
{
}

public class SeedEntry
{
    public int Id { get; set; }
    public string Name { get; private set; } = "";
}

public record SeedRow(int Id);

public class SeedRows : System.Collections.Generic.List<SeedRow>
{
    public SeedRows() { }
}

internal static class Seed
{
    internal static SeedEntry[] Read(string json) => JsonSerializer.Deserialize<SeedEntry[]>(json) ?? [];

    internal static SeedOptions? ReadOptions(string json) => JsonSerializer.Deserialize<SeedOptions>(json);

    internal static SeedRows? ReadRows(string json) => JsonSerializer.Deserialize<SeedRows>(json);

    internal static string Write(Product product) => JsonSerializer.Serialize(product);
}
