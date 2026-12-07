using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace MCP.Companion
{
    /// <summary>
    /// Usage:
    ///   MCP.Companion.exe bridge
    ///       stdio MCP server for Claude Desktop. Finds the Revit sessions that have the MCP connection
    ///       started and sends each call to the selected one.
    ///   MCP.Companion.exe bridge --url http://localhost:48884/mcp/
    ///       Same, fixed to one endpoint.
    ///   MCP.Companion.exe chat [--url ...] [--model claude-opus-5-5] [--parent-pid N]
    ///       Claude chat agent driven by the add-in over stdin/stdout (needs ANTHROPIC_API_KEY).
    ///   MCP.Companion.exe compile
    ///       Compiles C# for execute_code and the command library: request on stdin, answer on stdout.
    /// Environment: MCP_TOKEN (optional X-MCP-Token for the endpoint).
    /// </summary>
    internal static class Program
    {
        private const string DefaultUrl = "http://localhost:48884/mcp/";

        private static async Task<int> Main(string[] args)
        {
            var mode = args.Length > 0 && !args[0].StartsWith("--", StringComparison.Ordinal) ? args[0].ToLowerInvariant() : "bridge";
            var url = Option(args, "--url");
            var model = Option(args, "--model") ?? "claude-opus-5-5";

            if (mode == "compile") return CodeCompiler.Run();

            if (int.TryParse(Option(args, "--parent-pid"), out var parentPid)) WatchParent(parentPid);

            try
            {
                switch (mode)
                {
                    case "bridge":
                        // No --url: route between every Revit session on this computer.
                        return await StdioBridge.RunAsync(url).ConfigureAwait(false);
                    case "chat":
                        return await ChatAgent.RunAsync(url ?? DefaultUrl, model).ConfigureAwait(false);
                    default:
                        Console.Error.WriteLine("Usage: MCP.Companion.exe bridge|chat [--url URL] [--model MODEL] [--parent-pid PID]");
                        return 1;
                }
            }
            catch (Exception ex)
            {
                StdioBridge.Log("fatal: " + ex);
                return 1;
            }
        }

        private static string Option(string[] args, string name)
        {
            for (var i = 0; i < args.Length - 1; i++)
                if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase)) return args[i + 1];
            return null;
        }

        /// <summary>Exit when Revit (the parent) exits, so no orphan process is left behind.</summary>
        private static void WatchParent(int pid)
        {
            var thread = new Thread(() =>
            {
                try
                {
                    using (var parent = Process.GetProcessById(pid))
                        parent.WaitForExit();
                }
                catch (ArgumentException)
                {
                    // already gone
                }
                Environment.Exit(0);
            }) { IsBackground = true, Name = "parent-watch" };
            thread.Start();
        }
    }
}
