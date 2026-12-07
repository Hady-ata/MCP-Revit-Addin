using System.Collections.Generic;

namespace MCP.Core
{
    /// <summary>
    /// Builds the JSON Schema a tool publishes as its <c>inputSchema</c> (tools/list), so an MCP client
    /// knows the argument names, types, defaults and which ones are required.
    ///
    ///   ToolSchema.Create()
    ///       .String("type", "View type to keep, e.g. 'FloorPlan'.")
    ///       .Paging(300, "views")
    ///       .Build();
    ///
    /// Properties are listed in the order they are added.
    /// </summary>
    public sealed class ToolSchema
    {
        private readonly Dictionary<string, object> _properties = new Dictionary<string, object>();
        private readonly List<string> _required = new List<string>();
        private bool _allowOther;

        public static ToolSchema Create() => new ToolSchema();

        /// <summary>Schema of a tool that has not declared its arguments: any object is accepted.</summary>
        public static readonly IReadOnlyDictionary<string, object> Open = new Dictionary<string, object>
        {
            ["type"] = "object",
            ["properties"] = new Dictionary<string, object>(),
            ["additionalProperties"] = true
        };

        public ToolSchema String(string name, string description, bool required = false, string @default = null,
                                 params string[] oneOf)
        {
            var p = Property("string", description);
            if (@default != null) p["default"] = @default;
            if (oneOf != null && oneOf.Length > 0) p["enum"] = oneOf;
            return Add(name, p, required);
        }

        public ToolSchema Integer(string name, string description, bool required = false, long? @default = null)
        {
            var p = Property("integer", description);
            if (@default.HasValue) p["default"] = @default.Value;
            return Add(name, p, required);
        }

        public ToolSchema Number(string name, string description, bool required = false, double? @default = null)
        {
            var p = Property("number", description);
            if (@default.HasValue) p["default"] = @default.Value;
            return Add(name, p, required);
        }

        public ToolSchema Boolean(string name, string description, bool required = false, bool? @default = null)
        {
            var p = Property("boolean", description);
            if (@default.HasValue) p["default"] = @default.Value;
            return Add(name, p, required);
        }

        /// <summary>Array of simple values: <paramref name="itemType"/> is "string", "integer" or "number".</summary>
        public ToolSchema Array(string name, string description, string itemType, bool required = false)
        {
            var p = Property("array", description);
            p["items"] = new Dictionary<string, object> { ["type"] = itemType };
            return Add(name, p, required);
        }

        /// <summary>Array of objects described by <paramref name="item"/>.</summary>
        public ToolSchema ArrayOf(string name, string description, ToolSchema item, bool required = false)
        {
            var p = Property("array", description);
            p["items"] = item == null ? (object)new Dictionary<string, object> { ["type"] = "object" } : item.Build();
            return Add(name, p, required);
        }

        /// <summary>An argument that takes more than one kind of value (a word or an object).</summary>
        public ToolSchema Any(string name, string description, bool required = false) =>
            Add(name, new Dictionary<string, object> { ["description"] = description }, required);

        public ToolSchema Object(string name, string description, ToolSchema shape = null, bool required = false)
        {
            var p = shape == null ? new Dictionary<string, object> { ["type"] = "object" } : shape.Build();
            if (!string.IsNullOrEmpty(description)) p["description"] = description;
            return Add(name, p, required);
        }

        /// <summary>The <c>limit</c> / <c>offset</c> pair read by <see cref="Utilities.Paging"/>.</summary>
        public ToolSchema Paging(int defaultLimit, string noun) =>
            Integer("limit", $"Most {noun} to return (default {defaultLimit}, 0 = all).", false, defaultLimit)
                .Integer("offset", $"Index of the first of the {noun} to return (default 0).", false, 0);

        /// <summary>Accept arguments the schema does not list.</summary>
        public ToolSchema AllowOther()
        {
            _allowOther = true;
            return this;
        }

        public Dictionary<string, object> Build()
        {
            var schema = new Dictionary<string, object> { ["type"] = "object", ["properties"] = _properties };
            if (_required.Count > 0) schema["required"] = _required;
            if (_allowOther) schema["additionalProperties"] = true;
            return schema;
        }

        private static Dictionary<string, object> Property(string type, string description)
        {
            var p = new Dictionary<string, object>();
            if (!string.IsNullOrEmpty(description)) p["description"] = description;
            p["type"] = type;
            return p;
        }

        private ToolSchema Add(string name, Dictionary<string, object> property, bool required)
        {
            _properties[name] = property;
            if (required && !_required.Contains(name)) _required.Add(name);
            return this;
        }
    }
}
