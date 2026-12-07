using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MCP.Compat
{
    /// <summary>
    /// Shared System.Text.Json configuration. System.Text.Json is in-box on .NET 8 (Revit 2025+)
    /// and referenced as a NuGet package on .NET Framework 4.8 (Revit 2022–2024); the API surface
    /// used here is identical on both.
    /// </summary>
    public static class JsonCompat
    {
        public static readonly JsonSerializerOptions Options = Create(false);
        public static readonly JsonSerializerOptions Indented = Create(true);

        private static JsonSerializerOptions Create(bool indented) => new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DictionaryKeyPolicy = null,
            PropertyNameCaseInsensitive = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            // NaN / Infinity can come out of geometry maths; never let them crash serialisation.
            NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
            // Keep non-ASCII element names (Arabic, etc.) readable in the payload.
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            WriteIndented = indented,
            MaxDepth = 64
        };

        public static string Serialize(object value, bool indented = false) =>
            JsonSerializer.Serialize(value, value?.GetType() ?? typeof(object), indented ? Indented : Options);

        public static JsonElement ToElement(object value) =>
            JsonSerializer.SerializeToElement(value, value?.GetType() ?? typeof(object), Options);

        public static JsonElement Parse(string json)
        {
            using (var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json))
                return doc.RootElement.Clone();
        }
    }
}
