using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MCP.Core.Compat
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

        private static JsonSerializerOptions Create(bool indented)
        {
            var options = Plain(indented);
#if NETFRAMEWORK
            options.Converters.Add(new ShortDouble());
#endif
            return options;
        }

#if NETFRAMEWORK
        /// <summary>
        /// On .NET Framework System.Text.Json writes a double with 17 digits, so 52.9 goes out as
        /// 52.899999999999999. This writes the shortest text that reads back as the same number, as
        /// .NET 8 does by itself.
        /// </summary>
        private sealed class ShortDouble : JsonConverter<double>
        {
            public override double Read(ref Utf8JsonReader reader, System.Type typeToConvert, JsonSerializerOptions options)
            {
                if (reader.TokenType != JsonTokenType.String) return reader.GetDouble();
                var text = reader.GetString();
                return text == "NaN" ? double.NaN : text == "Infinity" ? double.PositiveInfinity : text == "-Infinity" ? double.NegativeInfinity
                    : double.Parse(text, System.Globalization.CultureInfo.InvariantCulture);
            }

            public override void Write(Utf8JsonWriter writer, double value, JsonSerializerOptions options)
            {
                if (double.IsNaN(value)) writer.WriteStringValue("NaN");
                else if (double.IsPositiveInfinity(value)) writer.WriteStringValue("Infinity");
                else if (double.IsNegativeInfinity(value)) writer.WriteStringValue("-Infinity");
                else writer.WriteRawValue(value.ToString("R", System.Globalization.CultureInfo.InvariantCulture));
            }
        }
#endif

        private static JsonSerializerOptions Plain(bool indented) => new JsonSerializerOptions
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
