using System.Collections.Generic;

namespace MCP.Core
{
    /// <summary>Error payload, shaped like a JSON-RPC 2.0 error object.</summary>
    public sealed class McpError
    {
        public int Code { get; set; }
        public string Message { get; set; }
        public object Data { get; set; }
    }

    /// <summary>
    /// Result of executing one <see cref="McpRequest"/>. Exactly one of <see cref="Result"/> /
    /// <see cref="Error"/> is meaningful, depending on <see cref="Success"/>.
    /// </summary>
    public sealed class McpResponse
    {
        public object Id { get; set; }
        public bool Success { get; set; }
        public object Result { get; set; }
        public McpError Error { get; set; }

        /// <summary>Non-fatal Revit warnings raised while the transaction was committed.</summary>
        public IList<string> Warnings { get; set; }

        /// <summary>Wall-clock time spent on the Revit main thread.</summary>
        public double DurationMs { get; set; }

        public static McpResponse Ok(object id, object result, IList<string> warnings = null) =>
            new McpResponse { Id = id, Success = true, Result = result, Warnings = warnings != null && warnings.Count > 0 ? warnings : null };

        public static McpResponse Fail(object id, int code, string message, object data = null) =>
            new McpResponse { Id = id, Success = false, Error = new McpError { Code = code, Message = message, Data = data } };
    }
}
