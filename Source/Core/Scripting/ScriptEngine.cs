using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using MCP.Core.Compat;

namespace MCP.Core.Scripting
{
    /// <summary>An error of the code and library tools, answered as {"ok": false, "error": code, "message": ...}.</summary>
    public static class ScriptError
    {
        public static McpException Create(string code, string message, IDictionary<string, object> extra = null)
        {
            var body = new Dictionary<string, object> { ["ok"] = false, ["error"] = code, ["message"] = message };
            if (extra != null) foreach (var pair in extra) body[pair.Key] = pair.Value;
            return new McpException(McpErrorCodes.InvalidParams, JsonCompat.Serialize(body));
        }
    }

    /// <summary>
    /// Turns C# statements into something that can run: checks them against the forbidden list, has
    /// the Companion compile them, loads the result and runs it. Compiled code is kept for the session,
    /// so the same text is compiled once.
    /// </summary>
    public static class ScriptEngine
    {
        private const int CompileSeconds = 60;

        /// <summary>Calls that code may not contain. Checked on the text, before anything is compiled.</summary>
        private static readonly string[] Forbidden =
        {
            "File.Delete", "File.WriteAll", "Directory.Delete", "Process.Start", "Registry.", "Environment.Exit",
            "AppDomain", "DllImport", "WebClient", "HttpClient", "Assembly.Load"
        };

        private const string Header =
            "using System;\nusing System.Collections.Generic;\nusing System.Linq;\nusing System.Text;\n" +
            "using Autodesk.Revit.DB;\nusing Autodesk.Revit.DB.Architecture;\nusing Autodesk.Revit.DB.Structure;\n" +
            "using Autodesk.Revit.UI;\nusing Autodesk.Revit.UI.Selection;\n" +
            "public sealed class McpScript : MCP.Core.Scripting.ScriptGlobals\n{\n    public override object Run()\n    {\n#line 1\n";

        private const string Footer = "\n#line default\n#pragma warning disable CS0162\n        return null;\n    }\n}\n";

        private static readonly Dictionary<string, Type> Compiled = new Dictionary<string, Type>();
        private static bool _resolverAttached;

        public static void CheckAllowed(string code)
        {
            if (string.IsNullOrWhiteSpace(code)) throw ScriptError.Create("invalid_code", "'code' is empty.");
            var compact = new string(code.Where(c => !char.IsWhiteSpace(c)).ToArray());
            foreach (var word in Forbidden)
                if (compact.IndexOf(word, StringComparison.Ordinal) >= 0)
                    throw ScriptError.Create("blocked", "Code contains forbidden keyword: " + word);
        }

        /// <summary>Checks and compiles. Throws compile_failed with the compiler's messages.</summary>
        public static Type Compile(string code)
        {
            CheckAllowed(code);
            var key = Hash(code);
            lock (Compiled)
                if (Compiled.TryGetValue(key, out var known)) return known;

            var request = JsonCompat.Serialize(new Dictionary<string, object>
            {
                ["assemblyName"] = "McpScript_" + key.Substring(0, 16),
                ["source"] = Header + code + Footer,
                ["references"] = References()
            });

            using (var answer = JsonDocument.Parse(RunCompiler(request)))
            {
                var root = answer.RootElement;
                if (!root.TryGetProperty("ok", out var ok) || ok.ValueKind != JsonValueKind.True)
                {
                    if (!root.TryGetProperty("diagnostics", out var list))
                        throw ScriptError.Create("compiler_failed", root.TryGetProperty("message", out var m) ? m.GetString() : "The compiler gave no answer.");

                    var lines = code.Replace("\r\n", "\n").Split('\n');
                    var diagnostics = new List<Dictionary<string, object>>();
                    foreach (var d in list.EnumerateArray())
                    {
                        var line = d.GetProperty("line").GetInt32();
                        diagnostics.Add(new Dictionary<string, object>
                        {
                            ["id"] = d.GetProperty("id").GetString(),
                            ["message"] = d.GetProperty("message").GetString(),
                            ["line"] = line,
                            ["column"] = d.GetProperty("column").GetInt32(),
                            ["code"] = line >= 1 && line <= lines.Length ? lines[line - 1].Trim() : null
                        });
                    }
                    throw ScriptError.Create("compile_failed", "C# compilation failed.", new Dictionary<string, object> { ["diagnostics"] = diagnostics });
                }

                var type = Load(Convert.FromBase64String(root.GetProperty("assembly").GetString())).GetType("McpScript")
                           ?? throw ScriptError.Create("compiler_failed", "The compiled code has no entry point.");
                lock (Compiled) Compiled[key] = type;
                return type;
            }
        }

        /// <summary>Runs compiled code. The caller owns the transaction.</summary>
        public static object Run(Type script, UIApplication app, IDictionary<string, object> inputs)
        {
            var instance = (ScriptGlobals)Activator.CreateInstance(script);
            instance.Attach(app, inputs);
            try
            {
                return Plain(instance.Run(), 0);
            }
            catch (McpException)
            {
                throw;
            }
            catch (Exception ex)
            {
                // Whatever the code threw: reported, and the open transaction is rolled back by its owner.
                throw ScriptError.Create("runtime_error", $"{ex.GetType().Name}: {ex.Message}",
                    new Dictionary<string, object> { ["rolledBack"] = true });
            }
        }

        internal static object Plain(object value) => Plain(value, 0);

        /// <summary>A result in shapes that serialise: ids as numbers, points in mm, elements as id and name.</summary>
        private static object Plain(object value, int depth)
        {
            if (value == null || depth > 8) return value is string || value == null ? value : value.ToString();
            if (value is string || value.GetType().IsPrimitive || value is decimal || value is DateTime || value is Guid) return value;
            if (value is Enum) return value.ToString();
            if (value is ElementId id) return id.GetIdValue();
            if (value is XYZ p) return new Dictionary<string, object> { ["x"] = Math.Round(p.X * 304.8, 3), ["y"] = Math.Round(p.Y * 304.8, 3), ["z"] = Math.Round(p.Z * 304.8, 3) };
            if (value is UV uv) return new Dictionary<string, object> { ["u"] = uv.U, ["v"] = uv.V };
            if (value is Element element)
                return new Dictionary<string, object> { ["id"] = element.Id.GetIdValue(), ["name"] = element.Name, ["category"] = element.Category?.Name };
            if (value is IDictionary map)
            {
                var result = new Dictionary<string, object>();
                foreach (DictionaryEntry entry in map) result[Convert.ToString(entry.Key)] = Plain(entry.Value, depth + 1);
                return result;
            }
            if (value is IEnumerable list) return list.Cast<object>().Select(item => Plain(item, depth + 1)).ToList();

            var type = value.GetType();
            if (type.Namespace != null && type.Namespace.StartsWith("Autodesk.", StringComparison.Ordinal)) return value.ToString();
            return value; // anonymous types and plain classes serialise by their properties
        }

        // ───────────────────────────── compiler ─────────────────────────────

        private static string RunCompiler(string request)
        {
            var folder = Path.GetDirectoryName(typeof(ScriptEngine).Assembly.Location) ?? "";
            var exe = Path.Combine(folder, "Companion", "MCP.Companion.exe");
            if (!File.Exists(exe))
                throw ScriptError.Create("compiler_missing", $"The compiler was not found at '{exe}'. Reinstall the add-in.");

            var start = new ProcessStartInfo(exe, "compile")
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8
            };

            using (var process = Process.Start(start))
            {
                var output = Task.Run(() => process.StandardOutput.ReadToEnd());
                var errors = Task.Run(() => process.StandardError.ReadToEnd());
                var bytes = new UTF8Encoding(false).GetBytes(request);
                process.StandardInput.BaseStream.Write(bytes, 0, bytes.Length);
                process.StandardInput.Close();

                if (!process.WaitForExit(CompileSeconds * 1000))
                {
                    try { process.Kill(); } catch (InvalidOperationException) { }
                    throw ScriptError.Create("compiler_failed", $"The compiler did not answer within {CompileSeconds} s.");
                }

                var text = output.Result;
                if (string.IsNullOrWhiteSpace(text))
                    throw ScriptError.Create("compiler_failed", "The compiler gave no answer. " + errors.Result.Trim());
                return text;
            }
        }

        /// <summary>The assemblies code may use: .NET itself, WPF, the Revit API and this add-in (for the helpers).</summary>
        private static List<string> References()
        {
            var paths = new List<string>();
            var runtime = Path.GetDirectoryName(typeof(object).Assembly.Location) ?? "";

#if NET8_0_OR_GREATER
            foreach (var folder in new[] { runtime, Path.GetDirectoryName(typeof(System.Windows.Window).Assembly.Location) })
            {
                if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder)) continue;
                paths.AddRange(Directory.GetFiles(folder, "*.dll").Where(f =>
                {
                    var name = Path.GetFileName(f);
                    return name.StartsWith("System.", StringComparison.OrdinalIgnoreCase) || name.StartsWith("Microsoft.", StringComparison.OrdinalIgnoreCase) ||
                           name.Equals("netstandard.dll", StringComparison.OrdinalIgnoreCase) || name.Equals("mscorlib.dll", StringComparison.OrdinalIgnoreCase) ||
                           name.Equals("WindowsBase.dll", StringComparison.OrdinalIgnoreCase) || name.StartsWith("Presentation", StringComparison.OrdinalIgnoreCase);
                }));
            }
#else
            foreach (var name in new[] { "mscorlib.dll", "System.dll", "System.Core.dll", "System.Xml.dll", "System.Xml.Linq.dll", "System.Data.dll",
                         "System.Drawing.dll", "System.Windows.Forms.dll", "System.Xaml.dll", "Microsoft.CSharp.dll",
                         @"WPF\WindowsBase.dll", @"WPF\PresentationCore.dll", @"WPF\PresentationFramework.dll" })
                paths.Add(Path.Combine(runtime, name));
#endif

            paths.Add(typeof(Document).Assembly.Location);
            paths.Add(typeof(UIApplication).Assembly.Location);
            paths.Add(typeof(ScriptGlobals).Assembly.Location);

            // One file per assembly name: the same name twice stops the compiler.
            return paths.Where(p => !string.IsNullOrEmpty(p) && File.Exists(p))
                .GroupBy(p => Path.GetFileName(p), StringComparer.OrdinalIgnoreCase).Select(g => g.First()).ToList();
        }

        private static Assembly Load(byte[] bytes)
        {
#if NET8_0_OR_GREATER
            // Beside the add-in, so that the code finds the add-in's own types.
            var context = System.Runtime.Loader.AssemblyLoadContext.GetLoadContext(typeof(ScriptEngine).Assembly);
            if (context != null)
                using (var stream = new MemoryStream(bytes))
                    return context.LoadFromStream(stream);
#endif
            if (!_resolverAttached)
            {
                // Code loaded from bytes asks for this add-in by name; hand it the copy Revit already loaded.
                var own = typeof(ScriptEngine).Assembly;
                AppDomain.CurrentDomain.AssemblyResolve += (sender, e) =>
                    new AssemblyName(e.Name).Name == own.GetName().Name ? own : null;
                _resolverAttached = true;
            }
            return Assembly.Load(bytes);
        }

        private static string Hash(string text)
        {
            using (var sha = SHA256.Create())
                return string.Concat(sha.ComputeHash(Encoding.UTF8.GetBytes(text)).Select(b => b.ToString("x2")));
        }
    }

    /// <summary>
    /// The user's say before code runs: Revit shows what is about to run and the user allows it or not.
    /// "Do not ask again" lasts for this Revit session only.
    /// </summary>
    public static class CodeApproval
    {
        private static bool _allowedForSession;

        public static void Require(string title, string what, string code)
        {
            if (_allowedForSession) return;

            var shown = code ?? "";
            if (shown.Length > 3000) shown = shown.Substring(0, 3000) + "\n… (" + (code.Length - 3000) + " more characters)";

            var dialog = new TaskDialog("MCP")
            {
                TitleAutoPrefix = false,
                MainInstruction = title,
                MainContent = what,
                ExpandedContent = shown,
                CommonButtons = TaskDialogCommonButtons.Cancel,
                DefaultButton = TaskDialogResult.Cancel,
                ExtraCheckBoxText = "Do not ask again in this Revit session"
            };
            dialog.AddCommandLink(TaskDialogCommandLinkId.CommandLink1, "Run it", "One Undo step in Revit takes it back.");

            var answer = dialog.Show();
            if (answer != TaskDialogResult.CommandLink1)
                throw ScriptError.Create("rejected_by_user", "The user did not approve running this. Nothing was changed; ask what they want instead of sending it again.");
            if (dialog.WasExtraCheckBoxChecked()) _allowedForSession = true;
        }
    }
}
