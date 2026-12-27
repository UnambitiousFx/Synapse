using System.Text.Json;
using System.Text.Json.Serialization;

namespace UnambitiousFx.Synapse.Abstractions;

/// <summary>
///     Converts the headers of an <see cref="OutboxEntry" /> to and from JSON without reflection, for storages that
///     persist them as text.
/// </summary>
public static partial class OutboxHeaders
{
    /// <summary>
    ///     Converts headers to a JSON object.
    /// </summary>
    /// <param name="headers">The headers to store.</param>
    /// <returns>The JSON object.</returns>
    public static string Serialize(IReadOnlyDictionary<string, string> headers)
    {
        return JsonSerializer.Serialize(headers, HeadersJsonContext.Default.IReadOnlyDictionaryStringString);
    }

    /// <summary>
    ///     Converts a JSON object back to headers, whose keys are compared case-insensitively.
    /// </summary>
    /// <param name="json">The stored JSON object.</param>
    /// <returns>The headers, empty for a JSON <c>null</c>.</returns>
    /// <exception cref="JsonException"><paramref name="json" /> is not a JSON object of strings.</exception>
    public static IReadOnlyDictionary<string, string> Deserialize(string json)
    {
        // System.Text.Json does not round-trip a dictionary's comparer. Copied key by key because stored keys may
        // differ only by case, which the copy constructor rejects.
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (JsonSerializer.Deserialize(json, HeadersJsonContext.Default.DictionaryStringString) is { } stored)
        {
            foreach (var (key, value) in stored)
            {
                headers[key] = value;
            }
        }

        return headers;
    }

    [JsonSerializable(typeof(IReadOnlyDictionary<string, string>))]
    [JsonSerializable(typeof(Dictionary<string, string>))]
    private sealed partial class HeadersJsonContext : JsonSerializerContext;
}
