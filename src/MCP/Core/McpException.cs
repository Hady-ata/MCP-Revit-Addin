using System;

namespace MCP.Core
{
    /// <summary>
    /// Error codes returned to clients. Values in the -32700..-32600 range follow JSON-RPC 2.0;
    /// the -320xx range is reserved for add-in specific failures.
    /// </summary>
    public static class McpErrorCodes
    {
        public const int ParseError = -32700;
        public const int InvalidRequest = -32600;
        public const int MethodNotFound = -32601;
        public const int InvalidParams = -32602;
        public const int InternalError = -32603;

        public const int NoActiveDocument = -32001;
        public const int NotFound = -32002;
        public const int TransactionFailed = -32003;
        public const int RevitApiError = -32004;
        public const int Timeout = -32005;
        public const int Unauthorized = -32006;
        public const int ServerBusy = -32007;
        public const int Cancelled = -32008;
    }

    /// <summary>
    /// Exception type thrown by command handlers for "expected" failures (bad input, missing
    /// element, no document...). The dispatcher converts it into a structured error response
    /// without logging a stack trace, so handlers can fail fast with a clear message.
    /// </summary>
    public class McpException : Exception
    {
        public int Code { get; }

        /// <summary>Optional machine-readable detail returned in the error's "data" member.</summary>
        public object Data2 { get; }

        public McpException(int code, string message, object data = null, Exception inner = null)
            : base(message, inner)
        {
            Code = code;
            Data2 = data;
        }

        public static McpException InvalidParams(string message, object data = null) =>
            new McpException(McpErrorCodes.InvalidParams, message, data);

        public static McpException NotFound(string message, object data = null) =>
            new McpException(McpErrorCodes.NotFound, message, data);

        public static McpException NoDocument() =>
            new McpException(McpErrorCodes.NoActiveDocument, "No active Revit document is open.");
    }
}
