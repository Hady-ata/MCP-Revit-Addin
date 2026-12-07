namespace MCP.Core.Server
{
    /// <summary>
    /// A producer of requests (HTTP, named pipe, WebSocket, stdio bridge...). Implementations run on
    /// their own background threads, MUST NOT call the Revit API, and hand work to Revit exclusively
    /// through <see cref="MCP.Core.RequestQueue.SubmitAsync(MCP.Core.McpRequest)"/>.
    /// </summary>
    public interface IRequestSource
    {
        bool IsRunning { get; }

        /// <summary>Human readable endpoint (shown in the console window).</summary>
        string Endpoint { get; }

        void Start();

        void Stop();
    }
}
