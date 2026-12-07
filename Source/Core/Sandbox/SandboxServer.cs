using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace MCP.Core.Sandbox
{
    /// <summary>
    /// The sandbox viewer's side of the local HTTP endpoint, under /sandbox/. It serves one page, the
    /// scene as JSON, context meshes and overlay images, and takes back the pictures the page renders
    /// for sandbox_capture. Loopback only (the listener's prefix is "localhost"). No Revit API: these
    /// run on thread-pool threads.
    ///
    ///   GET  /sandbox/               the viewer page
    ///   GET  /sandbox/state          {project, rev, capture}; the page asks about once a second
    ///   GET  /sandbox/scene          the scene, with form meshes, sampled curves, colours and metrics
    ///   GET  /sandbox/context/{id}   an imported Revit mesh
    ///   GET  /sandbox/overlay/{id}   an overlay image
    ///   POST /sandbox/capture/{id}   the picture asked for, as a PNG data URL
    /// </summary>
    public static class SandboxServer
    {
        private static readonly object CaptureGate = new object();
        private static long _lastPollTicks;
        private static JsonObject _request;
        private static string _answer;
        private static ManualResetEventSlim _answered;
        private static int _nextCapture;

        /// <summary>The viewer's address, set when the endpoint starts; null while it is stopped.</summary>
        public static string BaseUrl { get; set; }

        /// <summary>True while a viewer page is asking for the state (it does so every 0.7 s).</summary>
        public static bool ViewerOpen => (DateTime.UtcNow.Ticks - Interlocked.Read(ref _lastPollTicks)) < TimeSpan.FromSeconds(3).Ticks;

        public static string ContextFolder =>
            Directory.CreateDirectory(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MCP", "sandbox", "context")).FullName;

        public static string CaptureFolder =>
            Directory.CreateDirectory(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MCP", "sandbox", "captures")).FullName;

        // ───────────────────────────── pictures ─────────────────────────────

        /// <summary>
        /// Asks the open viewer page for a picture and waits for it. Blocks the calling thread (Revit's)
        /// for at most the timeout; the page answers from the browser through the listener's threads.
        /// </summary>
        public static byte[] Capture(JsonObject request, TimeSpan timeout, out string problem)
        {
            problem = null;
            var done = new ManualResetEventSlim(false);
            lock (CaptureGate)
            {
                request["id"] = "p" + Interlocked.Increment(ref _nextCapture).ToString(CultureInfo.InvariantCulture);
                _request = request;
                _answer = null;
                _answered = done;
            }

            var arrived = done.Wait(timeout);
            string answer;
            lock (CaptureGate)
            {
                answer = _answer;
                _request = null;
                _answered = null;
            }

            if (!arrived || answer == null)
            {
                problem = "The viewer did not send a picture in time. Its browser tab may be closed or asleep: call sandbox_open, wait a few seconds, then capture again.";
                return null;
            }
            if (answer.StartsWith("error:", StringComparison.Ordinal))
            {
                problem = "The viewer could not draw the picture: " + answer.Substring(6);
                return null;
            }

            var comma = answer.IndexOf(',');
            try
            {
                return Convert.FromBase64String(comma >= 0 ? answer.Substring(comma + 1) : answer);
            }
            catch (FormatException)
            {
                problem = "The viewer sent something that is not a picture.";
                return null;
            }
        }

        // ───────────────────────────── requests ─────────────────────────────

        public static bool Owns(string absolutePath) =>
            absolutePath != null && (absolutePath.Equals("/sandbox", StringComparison.OrdinalIgnoreCase) || absolutePath.StartsWith("/sandbox/", StringComparison.OrdinalIgnoreCase));

        public static async Task HandleAsync(HttpListenerContext ctx)
        {
            var path = ctx.Request.Url.AbsolutePath.Substring("/sandbox".Length).Trim('/');
            var method = ctx.Request.HttpMethod;
            try
            {
                if (method == "GET" && path.Length == 0)
                {
                    // Relative addresses in the page need the trailing slash.
                    if (!ctx.Request.Url.AbsolutePath.EndsWith("/"))
                    {
                        ctx.Response.Redirect("/sandbox/");
                        ctx.Response.Close();
                        return;
                    }
                    await Write(ctx, 200, "text/html; charset=utf-8", Page()).ConfigureAwait(false);
                }
                else if (method == "GET" && path == "state") await Write(ctx, 200, "application/json", Encoding.UTF8.GetBytes(State())).ConfigureAwait(false);
                else if (method == "GET" && path == "scene") await Write(ctx, 200, "application/json", Encoding.UTF8.GetBytes(SceneForViewer())).ConfigureAwait(false);
                else if (method == "GET" && path.StartsWith("context/", StringComparison.Ordinal)) await File(ctx, "context", Uri.UnescapeDataString(path.Substring(8))).ConfigureAwait(false);
                else if (method == "GET" && path.StartsWith("overlay/", StringComparison.Ordinal)) await File(ctx, "overlays", Uri.UnescapeDataString(path.Substring(8))).ConfigureAwait(false);
                else if (method == "POST" && path.StartsWith("capture/", StringComparison.Ordinal))
                {
                    string body;
                    using (var reader = new StreamReader(ctx.Request.InputStream, Encoding.UTF8)) body = await reader.ReadToEndAsync().ConfigureAwait(false);
                    lock (CaptureGate)
                        if (_request != null && (string)_request["id"] == Uri.UnescapeDataString(path.Substring(8)))
                        {
                            _answer = body;
                            _answered?.Set();
                        }
                    await Write(ctx, 204, null, null).ConfigureAwait(false);
                }
                else await Write(ctx, 404, "text/plain", Encoding.UTF8.GetBytes("Not found.")).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException || ex is JsonException || ex is InvalidOperationException || ex is UnauthorizedAccessException)
            {
                Logger.Warn($"Sandbox viewer request '{path}' failed: {ex.Message}");
                try
                {
                    await Write(ctx, 500, "text/plain", Encoding.UTF8.GetBytes(ex.Message)).ConfigureAwait(false);
                }
                catch (Exception inner) when (inner is HttpListenerException || inner is ObjectDisposedException || inner is InvalidOperationException)
                {
                    // the browser went away
                }
            }
        }

        private static byte[] Page()
        {
            using (var stream = typeof(SandboxServer).Assembly.GetManifestResourceStream("MCP.Sandbox.viewer.html"))
            {
                if (stream == null) return Encoding.UTF8.GetBytes("<p>The viewer page is missing from this build of the add-in.</p>");
                using (var memory = new MemoryStream())
                {
                    stream.CopyTo(memory);
                    return memory.ToArray();
                }
            }
        }

        private static string State()
        {
            Interlocked.Exchange(ref _lastPollTicks, DateTime.UtcNow.Ticks);
            JsonNode capture;
            lock (CaptureGate) capture = _request == null || _answer != null ? null : JsonNode.Parse(_request.ToJsonString());
            lock (SandboxScene.Gate)
                return new JsonObject { ["project"] = SandboxScene.Text(SandboxScene.Scene, "name"), ["rev"] = SandboxScene.Int(SandboxScene.Scene, "rev"), ["capture"] = capture }.ToJsonString();
        }

        /// <summary>The scene with what the page would otherwise have to work out: meshes of the forms, points of the curves, colours and metrics.</summary>
        private static string SceneForViewer()
        {
            lock (SandboxScene.Gate)
            {
                var source = SandboxScene.Scene;
                var scene = (JsonObject)JsonNode.Parse(source.ToJsonString());

                var meshes = new JsonObject();
                foreach (var form in SandboxScene.Items(source, "forms"))
                {
                    var mesh = FormMesh.Build(source, form, out _);
                    if (mesh == null) continue;
                    meshes[SandboxScene.Text(form, "id")] = new JsonObject
                    {
                        ["v"] = new JsonArray(mesh.Vertices.SelectMany(v => v).Select(n => (JsonNode)(long)Math.Round(n)).ToArray()),
                        ["t"] = new JsonArray(mesh.Triangles.SelectMany(t => t).Select(n => (JsonNode)n).ToArray())
                    };
                }
                scene["_formMeshes"] = meshes;

                var curves = new JsonObject();
                foreach (var curve in SandboxScene.Items(source, "curves"))
                {
                    var points = FormMesh.Sample(curve);
                    if (points == null) continue;
                    if (SandboxScene.Flag(curve, "closed")) points.Add(points[0]);
                    curves[SandboxScene.Text(curve, "id")] = SandboxScene.ToJson(points);
                }
                scene["_curves"] = curves;

                var colours = new JsonObject();
                foreach (var pair in SandboxScene.UseColors) colours[pair.Key] = pair.Value;
                scene["_useColors"] = colours;
                scene["_metrics"] = JsonSerializer.SerializeToNode(SandboxScene.Metrics(source), MCP.Core.Compat.JsonCompat.Options);
                return scene.ToJsonString(MCP.Core.Compat.JsonCompat.Options);
            }
        }

        /// <summary>The file behind a context mesh or an overlay image, found by its id in the open scene.</summary>
        private static async Task File(HttpListenerContext ctx, string list, string id)
        {
            string file;
            lock (SandboxScene.Gate)
                file = SandboxScene.Text(SandboxScene.Items(SandboxScene.Scene, list).FirstOrDefault(o => SandboxScene.Text(o, "id") == id), "file");

            var extension = (file == null ? "" : Path.GetExtension(file)).ToLowerInvariant();
            var types = new Dictionary<string, string>
            {
                [".json"] = "application/json", [".png"] = "image/png", [".jpg"] = "image/jpeg", [".jpeg"] = "image/jpeg", [".gif"] = "image/gif", [".bmp"] = "image/bmp"
            };
            if (file == null || !System.IO.File.Exists(file) || !types.TryGetValue(extension, out var type) || (list == "context") != (extension == ".json"))
            {
                await Write(ctx, 404, "text/plain", Encoding.UTF8.GetBytes("Not found.")).ConfigureAwait(false);
                return;
            }
            await Write(ctx, 200, type, System.IO.File.ReadAllBytes(file)).ConfigureAwait(false);
        }

        private static async Task Write(HttpListenerContext ctx, int status, string type, byte[] body)
        {
            ctx.Response.StatusCode = status;
            ctx.Response.Headers["Cache-Control"] = "no-store";
            if (body == null || body.Length == 0)
            {
                ctx.Response.ContentLength64 = 0;
                ctx.Response.OutputStream.Close();
                return;
            }
            ctx.Response.ContentType = type;
            ctx.Response.ContentLength64 = body.Length;
            await ctx.Response.OutputStream.WriteAsync(body, 0, body.Length).ConfigureAwait(false);
            ctx.Response.OutputStream.Close();
        }
    }
}
