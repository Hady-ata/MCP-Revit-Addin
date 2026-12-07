using System.Collections.Generic;
using Autodesk.Revit.UI;

namespace MCP.Core.Tools.Platform
{
    /// <summary>
    /// Connection test: the message travels client → bridge → HTTP → request queue → Revit's main
    /// thread, is shown to the user in a dialog, and comes back. The call returns when the user
    /// closes the dialog, which also proves the round trip waits for Revit.
    /// </summary>
    public sealed class TestEchoCommand : QueryCommandBase
    {
        public override string Name => "test_echo_request";
        public override string Category => "Platform";

        public override string Description =>
            "Tests the connection end to end: shows the message in a dialog inside Revit and returns it once the " +
            "user closes the dialog.";

        public override string ExampleParams => "{\"message\":\"hello\"}";

        public override object InputSchema { get; } =
            ToolSchema.Create().String("message", "Text to show in Revit and send back.", required: true).Build();

        public override object Execute(CommandContext context)
        {
            var message = context.Params.RequireString("message");
            TaskDialog.Show("MCP connection test", message);

            return new Dictionary<string, object>
            {
                ["status"] = "success",
                ["echo"] = message,
                ["revitVersion"] = SessionState.RevitVersion,
                ["pid"] = SessionState.ProcessId
            };
        }
    }
}
