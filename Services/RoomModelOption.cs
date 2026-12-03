using System.Text.Json;

namespace AIMaster.Services;

internal sealed record RoomModelOption(string Id, string Label)
{
    internal static RoomModelOption Named(string id, string? name = null) =>
        new(id, string.IsNullOrWhiteSpace(name) || name == id ? id : $"{name} · {id}");

    internal static List<RoomModelOption> ReadCatalog(JsonElement payload, string idField, string nameField)
    {
        var models = new List<RoomModelOption>();
        if (payload.ValueKind != JsonValueKind.Object || !payload.TryGetProperty("data", out var entries)
            || entries.ValueKind != JsonValueKind.Array)
            throw new JsonException("模型列表格式不受支持。");

        foreach (var entry in entries.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object ||
                (entry.TryGetProperty("hidden", out var hidden) && hidden.ValueKind == JsonValueKind.True))
                continue;
            var id = Value(entry, idField) ?? Value(entry, "id");
            if (!string.IsNullOrWhiteSpace(id) && id.Length <= 80)
                models.Add(Named(id, Value(entry, nameField)));
        }
        return models;
    }

    private static string? Value(JsonElement entry, string field) =>
        entry.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
