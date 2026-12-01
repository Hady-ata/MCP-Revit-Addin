using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using MCP.Compat;
using MCP.Core;

namespace MCP.Transport
{
    /// <summary>
    /// Turns the registered command handlers into MCP tool definitions (tools/list).
    /// Every MCP client – Claude Desktop, Claude Code, the in-Revit chat companion and future
    /// DeepSeek / ChatGPT integrations – sees the same tool list.
    /// </summary>
    public static class McpToolCatalog
    {
        /// <summary>Commands that make no sense as LLM tools.</summary>
        private static readonly HashSet<string> Hidden = new HashSet<string> { "list_commands" };

        private static readonly JsonElement InputSchema = JsonCompat.Parse(
            "{\"type\":\"object\"," +
            "\"properties\":{\"units\":{\"type\":\"string\",\"enum\":[\"mm\",\"cm\",\"m\",\"ft\",\"in\"]," +
            "\"description\":\"Length unit for every length/point in this call and its result (default mm).\"}}," +
            "\"additionalProperties\":true}");

        public static List<Dictionary<string, object>> Build(CommandRegistry registry) =>
            registry.All
                .Where(h => !Hidden.Contains(h.Name))
                .Select(h => new Dictionary<string, object>
                {
                    ["name"] = h.Name,
                    ["title"] = Title(h.Name),
                    ["description"] = Describe(h),
                    ["inputSchema"] = InputSchema,
                    ["annotations"] = new Dictionary<string, object>
                    {
                        ["readOnlyHint"] = h.TransactionMode == TransactionMode.None,
                        ["destructiveHint"] = h.Name == "delete_elements",
                        ["openWorldHint"] = false
                    }
                })
                .ToList();

        public static bool IsTool(CommandRegistry registry, string name) =>
            !Hidden.Contains(name ?? string.Empty) && registry.TryGet(name, out _);

        private static string Describe(ICommandHandler h)
        {
            var text = h.Description;
            if (h.TransactionMode != TransactionMode.None)
                text += " Modifies the Revit model; each call is one undoable step.";
            if (!string.IsNullOrWhiteSpace(h.ExampleParams) && h.ExampleParams != "{}")
                text += " Example arguments: " + h.ExampleParams;
            return text;
        }

        private static string Title(string name) =>
            string.Join(" ", name.Split('_').Select(w => w.Length == 0 ? w : char.ToUpperInvariant(w[0]) + w.Substring(1)));
    }
}
