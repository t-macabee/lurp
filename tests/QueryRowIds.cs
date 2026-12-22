using System.Text.Json;

namespace Lurp.Tests;

internal static class QueryRowIds
{
    internal static string Source(JsonElement row) => IdOrSymbol(row, "relationship_source_id");

    internal static string Target(JsonElement row) => IdOrSymbol(row, "relationship_target_id");

    private static string IdOrSymbol(JsonElement row, string name) =>
        (row.TryGetProperty(name, out var id) ? id : row.GetProperty("symbol").GetProperty("symbol_id")).GetString()!;
}
