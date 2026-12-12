using System.Text.Json;
using System.Text.Json.Serialization;

namespace Mailtide.Core.Store;

internal static partial class PackedStringList
{
    public static string Encode(IReadOnlyList<string> values) =>
        JsonSerializer.Serialize(values, ListJson.Default.Addresses);

    public static IReadOnlyList<string> Decode(string? encoded) =>
        string.IsNullOrWhiteSpace(encoded) || encoded == "[]"
            ? []
            : JsonSerializer.Deserialize(encoded, ListJson.Default.StringArray) ?? [];

    [JsonSerializable(typeof(IReadOnlyList<string>), TypeInfoPropertyName = "Addresses")]
    [JsonSerializable(typeof(string[]))]
    private sealed partial class ListJson : JsonSerializerContext;
}
