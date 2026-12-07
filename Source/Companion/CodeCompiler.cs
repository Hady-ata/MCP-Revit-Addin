using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace MCP.Companion
{
    /// <summary>
    /// "compile" mode: turns C# source into an assembly for the add-in. The compiler (Roslyn) lives
    /// here and not inside Revit because its own dependencies clash with the versions Revit loads.
    ///
    /// stdin : {"assemblyName": "...", "source": "...", "references": ["C:\...\RevitAPI.dll", ...]}
    /// stdout: {"ok": true, "assembly": "&lt;base64&gt;"}
    ///      or {"ok": false, "diagnostics": [{"id": "CS0103", "message": "...", "line": 1, "column": 18}]}
    /// Lines and columns follow the #line directives in the source, so they count in the user's code.
    /// Nothing is executed here; the source is only compiled.
    /// </summary>
    internal static class CodeCompiler
    {
        public static int Run()
        {
            Console.InputEncoding = new UTF8Encoding(false);
            var output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false));
            string answer;
            try
            {
                using (var request = JsonDocument.Parse(Console.In.ReadToEnd()))
                    answer = Compile(request.RootElement);
            }
            catch (Exception ex)
            {
                answer = JsonSerializer.Serialize(new Dictionary<string, object>
                {
                    ["ok"] = false, ["error"] = "compiler_failed", ["message"] = ex.GetType().Name + ": " + ex.Message
                });
            }
            output.Write(answer);
            output.Flush();
            return 0;
        }

        private static string Compile(JsonElement request)
        {
            var source = request.GetProperty("source").GetString() ?? "";
            var name = request.TryGetProperty("assemblyName", out var n) ? n.GetString() : null;

            var references = new List<MetadataReference>();
            foreach (var item in request.GetProperty("references").EnumerateArray())
            {
                var path = item.GetString();
                if (string.IsNullOrEmpty(path) || !File.Exists(path)) continue;
                try
                {
                    AssemblyName.GetAssemblyName(path); // throws for a native DLL
                    references.Add(MetadataReference.CreateFromFile(path));
                }
                catch (BadImageFormatException)
                {
                    // not a .NET assembly: nothing to reference
                }
                catch (FileLoadException)
                {
                }
            }

            var tree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Latest));
            var options = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary,
                optimizationLevel: OptimizationLevel.Release, assemblyIdentityComparer: DesktopAssemblyIdentityComparer.Default);
            var compilation = CSharpCompilation.Create(name ?? "McpScript_" + Guid.NewGuid().ToString("N"), new[] { tree }, references, options);

            using (var stream = new MemoryStream())
            {
                var result = compilation.Emit(stream);
                if (result.Success)
                    return JsonSerializer.Serialize(new Dictionary<string, object> { ["ok"] = true, ["assembly"] = Convert.ToBase64String(stream.ToArray()) });

                var diagnostics = result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Take(30).Select(d =>
                {
                    var position = d.Location.GetMappedLineSpan().StartLinePosition;
                    return new Dictionary<string, object>
                    {
                        ["id"] = d.Id,
                        ["message"] = d.GetMessage(System.Globalization.CultureInfo.InvariantCulture),
                        ["line"] = position.Line + 1,
                        ["column"] = position.Character + 1
                    };
                }).ToList();
                return JsonSerializer.Serialize(new Dictionary<string, object> { ["ok"] = false, ["diagnostics"] = diagnostics });
            }
        }
    }
}
