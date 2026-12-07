using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Events;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Events;
using MCP.Core.Compat;
using MCP.Core.Tools.Library;

namespace MCP.Core.Recording
{
    /// <summary>
    /// Records what the user does in Revit as steps. One committed transaction is one step: what was
    /// added, changed (parameter old → new, type, position) and deleted. "Before" values come from
    /// snapshots taken of whatever the user has selected, so a change to an element that was never
    /// selected is only counted. Changes made by the add-in's own tools are left out.
    /// Everything here runs on Revit's main thread.
    /// </summary>
    public static class StepRecorder
    {
        private const int MaxSteps = 500;
        private const int MaxListed = 50;
        private const int MaxSnapshotSelection = 300;

        public static readonly string[] NotCaptured =
        {
            "Choices made in dialogs (options, settings, which file, view or sheet was picked): only the model change that followed is recorded.",
            "Sketch edits: the boundary or profile lines drawn while editing a floor, roof, ceiling, region or opening are not listed, only the finished element.",
            "Navigation and selection alone (zoom, pan, temporary hide or isolate): they change nothing in the model.",
            "Before values exist only for elements the user had selected, and their types. A change to anything else is counted under sideEffects, not described."
        };

        private sealed class Snapshot
        {
            public Dictionary<string, object> Info;
            public long TypeId;
            public string TypeName;
            public XYZ Point, Start, End;
            public Dictionary<string, string> Values = new Dictionary<string, string>(StringComparer.Ordinal);
        }

        private static UIApplication _app;
        private static Dictionary<string, object> _current;
        private static List<object> _steps;
        private static readonly Dictionary<long, Snapshot> Snapshots = new Dictionary<long, Snapshot>();
        private static HashSet<long> _lastSelection = new HashSet<long>();

        public static bool IsRecording => _current != null;
        public static string CurrentId => _current == null ? null : (string)_current["id"];

        public static string Folder =>
            Directory.CreateDirectory(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MCP", "Library", "Recordings")).FullName;

        // ───────────────────────────── start and stop ─────────────────────────────

        public static Dictionary<string, object> Start(UIApplication app, string name, string goal)
        {
            if (IsRecording) throw new InvalidOperationException($"'{_current["name"]}' is already being recorded. Stop it first with stop_recording.");
            var doc = app.ActiveUIDocument?.Document ?? throw new InvalidOperationException("Open a model before recording.");

            var id = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
            _current = new Dictionary<string, object>
            {
                ["id"] = id,
                ["name"] = string.IsNullOrWhiteSpace(name) ? "Recording " + id : name.Trim(),
                ["goal"] = string.IsNullOrWhiteSpace(goal) ? null : goal.Trim(),
                ["document"] = doc.Title,
                ["revitVersion"] = app.Application.VersionNumber,
                ["startedUtc"] = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture)
            };
            _steps = new List<object>();
            Snapshots.Clear();
            _lastSelection = new HashSet<long>();

            _app = app;
            app.Application.DocumentChanged += OnDocumentChanged;
            app.Idling += OnIdling;
            SnapshotSelection(app);
            return _current;
        }

        /// <summary>Stops, and keeps the recording on disk when it has steps. Returns it in full.</summary>
        public static Dictionary<string, object> Stop()
        {
            if (!IsRecording) throw new InvalidOperationException("Nothing is being recorded.");

            _app.Application.DocumentChanged -= OnDocumentChanged;
            _app.Idling -= OnIdling;

            var recording = _current;
            recording["endedUtc"] = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
            recording["steps"] = _steps;
            _current = null;
            _steps = null;
            _app = null;
            Snapshots.Clear();

            // Through JSON once, so that a recording just made and one read from disk have the same shape.
            var plain = (Dictionary<string, object>)LibrarySupport.Plain(JsonCompat.Parse(JsonCompat.Serialize(recording)));
            var steps = Steps(plain);
            plain["patterns"] = Patterns(steps);
            plain["canDraftCommand"] = Edits(steps).Any();
            plain["notCaptured"] = NotCaptured;
            plain["summary"] = Summary(plain);

            if (steps.Count > 0)
                File.WriteAllText(Path.Combine(Folder, (string)plain["id"] + ".json"), JsonCompat.Serialize(plain, true), new UTF8Encoding(false));
            return plain;
        }

        // ───────────────────────────── the saved recordings ─────────────────────────────

        /// <summary>Saved recordings, newest first.</summary>
        public static List<Dictionary<string, object>> All()
        {
            var list = new List<Dictionary<string, object>>();
            foreach (var file in Directory.GetFiles(Folder, "*.json").OrderByDescending(f => Path.GetFileName(f), StringComparer.Ordinal))
                try
                {
                    if (LibrarySupport.Plain(JsonCompat.Parse(File.ReadAllText(file, Encoding.UTF8))) is Dictionary<string, object> recording) list.Add(recording);
                }
                catch (Exception ex) when (ex is IOException || ex is JsonException || ex is UnauthorizedAccessException)
                {
                    Logger.Warn($"Recording '{file}' could not be read: {ex.Message}");
                }
            return list;
        }

        /// <summary>A saved recording by id or name; with nothing given, the most recent.</summary>
        public static Dictionary<string, object> Find(string idOrName)
        {
            var all = All();
            if (string.IsNullOrWhiteSpace(idOrName)) return all.FirstOrDefault();
            var wanted = idOrName.Trim();
            return all.FirstOrDefault(r => string.Equals(r["id"] as string, wanted, StringComparison.OrdinalIgnoreCase))
                   ?? all.FirstOrDefault(r => string.Equals(r["name"] as string, wanted, StringComparison.OrdinalIgnoreCase));
        }

        public static bool Delete(Dictionary<string, object> recording)
        {
            var file = Path.Combine(Folder, Path.GetFileName((string)recording["id"]) + ".json");
            if (!File.Exists(file)) return false;
            File.Delete(file);
            return true;
        }

        /// <summary>The recording being made, as far as it has got. Null when nothing is recording.</summary>
        public static Dictionary<string, object> Live()
        {
            if (!IsRecording) return null;
            var plain = (Dictionary<string, object>)LibrarySupport.Plain(JsonCompat.Parse(JsonCompat.Serialize(_current)));
            plain["steps"] = LibrarySupport.Plain(JsonCompat.Parse(JsonCompat.Serialize(_steps)));
            var steps = Steps(plain);
            plain["recording"] = true;
            plain["patterns"] = Patterns(steps);
            plain["canDraftCommand"] = Edits(steps).Any();
            plain["notCaptured"] = NotCaptured;
            plain["summary"] = Summary(plain);
            return plain;
        }

        // ───────────────────────────── listening ─────────────────────────────

        private static void OnIdling(object sender, IdlingEventArgs e)
        {
            try
            {
                if (_app != null) SnapshotSelection(_app);
            }
            catch (Exception ex)
            {
                // An event handler must not throw into Revit; the recording just misses these before values.
                Logger.Warn("Recorder: the selection could not be read: " + ex.Message);
            }
        }

        private static void SnapshotSelection(UIApplication app)
        {
            var uidoc = app.ActiveUIDocument;
            if (uidoc == null) return;
            var ids = uidoc.Selection.GetElementIds();
            if (ids.Count == 0 || ids.Count > MaxSnapshotSelection)
            {
                if (ids.Count == 0) _lastSelection.Clear();
                return;
            }

            var now = new HashSet<long>(ids.Select(id => id.GetIdValue()));
            if (now.SetEquals(_lastSelection)) return;
            _lastSelection = now;

            var doc = uidoc.Document;
            foreach (var id in ids)
            {
                var element = doc.GetElement(id);
                if (element == null) continue;
                Snapshots[id.GetIdValue()] = Take(doc, element, false);
                var type = doc.GetElement(element.GetTypeId());
                if (type != null && !Snapshots.ContainsKey(type.Id.GetIdValue())) Snapshots[type.Id.GetIdValue()] = Take(doc, type, false);
            }
        }

        private static void OnDocumentChanged(object sender, DocumentChangedEventArgs e)
        {
            try
            {
                if (!IsRecording || CommandDispatcher.Dispatching || _steps.Count >= MaxSteps) return;
                var step = Describe(e);
                if (step != null) _steps.Add(step);
            }
            catch (Exception ex)
            {
                // As above: a step that cannot be described is lost, Revit carries on.
                Logger.Warn("Recorder: a step could not be recorded: " + ex.Message);
            }
        }

        private static Dictionary<string, object> Describe(DocumentChangedEventArgs e)
        {
            var doc = e.GetDocument();
            var operation = e.Operation == UndoOperation.TransactionCommitted ? "Commit"
                : e.Operation == UndoOperation.TransactionUndone ? "Undo"
                : e.Operation == UndoOperation.TransactionRedone ? "Redo"
                : e.Operation == UndoOperation.TransactionGroupRolledBack ? "Rolled back"
                : null;
            if (operation == null) return null;

            var command = string.Join(", ", e.GetTransactionNames());
            var addedIds = e.GetAddedElementIds();
            var modifiedIds = e.GetModifiedElementIds();
            var deletedIds = e.GetDeletedElementIds();

            var added = new List<object>();
            foreach (var id in addedIds)
            {
                var element = doc.GetElement(id);
                if (element == null) continue;
                var listed = added.Count < MaxListed && Worth(element);
                var snapshot = Take(doc, element, listed);
                Snapshots[id.GetIdValue()] = snapshot;
                if (listed) added.Add(snapshot.Info);
            }

            var changed = new List<object>();
            var sideEffects = 0;
            foreach (var id in modifiedIds)
            {
                var element = doc.GetElement(id);
                if (element == null) continue;
                if (!Snapshots.TryGetValue(id.GetIdValue(), out var before))
                {
                    if (Worth(element)) sideEffects++;
                    continue;
                }

                var after = Take(doc, element, true);
                Snapshots[id.GetIdValue()] = after;
                var change = Difference(before, after, element is ElementType);
                if (change != null && changed.Count < MaxListed) changed.Add(change);
            }

            var deleted = new List<object>();
            foreach (var id in deletedIds)
            {
                if (Snapshots.TryGetValue(id.GetIdValue(), out var gone))
                {
                    Snapshots.Remove(id.GetIdValue());
                    if (deleted.Count < MaxListed) deleted.Add(gone.Info);
                }
            }

            if (added.Count == 0 && changed.Count == 0 && deletedIds.Count == 0 && sideEffects == 0) return null;

            var uidoc = _app?.ActiveUIDocument;
            var step = new Dictionary<string, object>
            {
                ["index"] = _steps.Count + 1,
                ["timeUtc"] = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture),
                ["command"] = command,
                ["operation"] = operation,
                ["view"] = doc.ActiveView?.Name,
                ["selected"] = uidoc != null && uidoc.Document.Equals(doc) ? uidoc.Selection.GetElementIds().Count : 0,
                ["added"] = added,
                ["addedCount"] = addedIds.Count,
                ["changed"] = changed,
                ["deleted"] = deleted,
                ["deletedCount"] = deletedIds.Count,
                ["sideEffects"] = sideEffects
            };
            step["text"] = Line(step);
            return step;
        }

        /// <summary>Elements a person would call "something in the model": those with a category, and types.</summary>
        private static bool Worth(Element element) => element.Category != null || element is ElementType;

        // ───────────────────────────── snapshots ─────────────────────────────

        private static Snapshot Take(Document doc, Element element, bool withPlace)
        {
            var type = doc.GetElement(element.GetTypeId()) as ElementType;
            var snapshot = new Snapshot { TypeId = element.GetTypeId().GetIdValue(), TypeName = type?.Name };

            if (element.Location is LocationPoint point) snapshot.Point = point.Point;
            else if (element.Location is LocationCurve curve && curve.Curve.IsBound)
            {
                snapshot.Start = curve.Curve.GetEndPoint(0);
                snapshot.End = curve.Curve.GetEndPoint(1);
            }

            foreach (Parameter p in element.Parameters)
            {
                var name = p.Definition?.Name;
                if (name == null || p.IsReadOnly || snapshot.Values.ContainsKey(name)) continue;
                snapshot.Values[name] = !p.HasValue ? "" : (p.StorageType == StorageType.String ? p.AsString() : p.AsValueString()) ?? "";
            }

            var isType = element is ElementType;
            var info = new Dictionary<string, object>
            {
                ["id"] = element.Id.GetIdValue(),
                ["name"] = element.Name,
                ["category"] = element.Category?.Name,
                ["categoryId"] = element.Category == null ? null : element.Category.GetBuiltInCategory().ToString(),
                ["family"] = isType ? (element as ElementType).FamilyName : type?.FamilyName,
                ["type"] = isType ? element.Name : type?.Name,
                ["isType"] = isType
            };
            if (!isType)
            {
                info["level"] = doc.GetElement(element.LevelId)?.Name;
                if (element is FamilyInstance instance && instance.Host != null)
                    info["host"] = instance.Host.Category?.Name + " '" + instance.Host.Name + "' (" + instance.Host.Id.GetIdValue() + ")";

                var at = snapshot.Point ?? (snapshot.Start == null ? null : (snapshot.Start + snapshot.End) / 2.0);
                if (withPlace && at != null)
                {
                    info["room"] = doc.GetRoomAtPoint(at)?.Name;
                    info["grid"] = GridPosition(doc, at);
                }
            }
            snapshot.Info = info;
            return snapshot;
        }

        /// <summary>The nearest grid in each direction with the offsets from them in mm, e.g. "A/3 (+450, -120)".</summary>
        public static string GridPosition(Document doc, XYZ point)
        {
            Grid first = null, second = null;
            double firstOffset = 0, secondOffset = 0;
            XYZ firstDirection = null;

            var grids = new FilteredElementCollector(doc).OfClass(typeof(Grid)).Cast<Grid>().Where(g => g.Curve is Line).ToList();
            foreach (var grid in grids)
            {
                var offset = Offset((Line)grid.Curve, point);
                if (first == null || Math.Abs(offset) < Math.Abs(firstOffset))
                {
                    first = grid;
                    firstOffset = offset;
                    firstDirection = ((Line)grid.Curve).Direction;
                }
            }
            if (first == null) return null;

            foreach (var grid in grids)
            {
                var line = (Line)grid.Curve;
                if (Math.Abs(line.Direction.DotProduct(firstDirection)) > 0.98) continue;
                var offset = Offset(line, point);
                if (second == null || Math.Abs(offset) < Math.Abs(secondOffset))
                {
                    second = grid;
                    secondOffset = offset;
                }
            }

            string Mm(double feet) => (feet * 304.8).ToString("+0;-0;0", CultureInfo.InvariantCulture);
            return second == null ? $"{first.Name} ({Mm(firstOffset)})" : $"{first.Name}/{second.Name} ({Mm(firstOffset)}, {Mm(secondOffset)})";
        }

        /// <summary>Signed distance in plan from a grid line to a point, in feet.</summary>
        private static double Offset(Line line, XYZ point)
        {
            var d = line.Direction;
            var v = point - line.Origin;
            return d.X * v.Y - d.Y * v.X;
        }

        private static Dictionary<string, object> Difference(Snapshot before, Snapshot after, bool isType)
        {
            var parameters = new List<object>();
            foreach (var pair in after.Values)
                if (before.Values.TryGetValue(pair.Key, out var old) && old != pair.Value)
                    parameters.Add(new Dictionary<string, object> { ["name"] = pair.Key, ["old"] = old, ["new"] = pair.Value });

            var change = new Dictionary<string, object> { ["element"] = after.Info, ["isType"] = isType, ["parameters"] = parameters };
            var any = parameters.Count > 0;

            if (before.TypeId != after.TypeId)
            {
                change["type"] = new Dictionary<string, object> { ["old"] = before.TypeName, ["new"] = after.TypeName };
                any = true;
            }

            if (before.Point != null && after.Point != null && !before.Point.IsAlmostEqualTo(after.Point))
            {
                change["movedMm"] = Delta(before.Point, after.Point);
                any = true;
            }
            else if (before.Start != null && after.Start != null)
            {
                XYZ startMove = after.Start - before.Start, endMove = after.End - before.End;
                if (!startMove.IsZeroLength() || !endMove.IsZeroLength())
                {
                    if (startMove.IsAlmostEqualTo(endMove)) change["movedMm"] = Delta(before.Start, after.Start);
                    else
                        change["lengthMm"] = new Dictionary<string, object>
                        {
                            ["old"] = Math.Round(before.Start.DistanceTo(before.End) * 304.8, 1), ["new"] = Math.Round(after.Start.DistanceTo(after.End) * 304.8, 1)
                        };
                    any = true;
                }
            }
            return any ? change : null;
        }

        private static Dictionary<string, object> Delta(XYZ from, XYZ to) => new Dictionary<string, object>
        {
            ["dx"] = Math.Round((to.X - from.X) * 304.8, 1), ["dy"] = Math.Round((to.Y - from.Y) * 304.8, 1), ["dz"] = Math.Round((to.Z - from.Z) * 304.8, 1)
        };

        // ───────────────────────────── reading a recording ─────────────────────────────

        public static List<Dictionary<string, object>> Steps(Dictionary<string, object> recording) =>
            recording.TryGetValue("steps", out var steps) && steps is List<object> list ? list.OfType<Dictionary<string, object>>().ToList() : new List<Dictionary<string, object>>();

        private static List<Dictionary<string, object>> Rows(Dictionary<string, object> map, string key) =>
            map.TryGetValue(key, out var value) && value is List<object> list ? list.OfType<Dictionary<string, object>>().ToList() : new List<Dictionary<string, object>>();

        private static string Text(Dictionary<string, object> map, string key) => map != null && map.TryGetValue(key, out var value) ? value as string : null;

        private static Dictionary<string, object> Map(Dictionary<string, object> map, string key) =>
            map != null && map.TryGetValue(key, out var value) ? value as Dictionary<string, object> : null;

        /// <summary>One repeatable edit of a recording: a parameter value or a type swap on one element.</summary>
        public sealed class Edit
        {
            public string Category, CategoryId, Parameter, Value;
            public bool OnType, IsTypeSwap;
        }

        /// <summary>The parameter and type edits of the steps that were not undone.</summary>
        public static IEnumerable<Edit> Edits(List<Dictionary<string, object>> steps)
        {
            foreach (var step in steps.Where(s => Text(s, "operation") == "Commit"))
                foreach (var change in Rows(step, "changed"))
                {
                    var element = Map(change, "element");
                    var category = Text(element, "category");
                    if (category == null) continue;
                    var onType = change.TryGetValue("isType", out var flag) && flag is bool b && b;

                    foreach (var parameter in Rows(change, "parameters"))
                        yield return new Edit { Category = category, CategoryId = Text(element, "categoryId"), Parameter = Text(parameter, "name"), Value = Text(parameter, "new"), OnType = onType };
                    var type = Map(change, "type");
                    if (type != null)
                        yield return new Edit { Category = category, CategoryId = Text(element, "categoryId"), Value = Text(type, "new"), IsTypeSwap = true };
                }
        }

        /// <summary>For every edit made more than once: whether its value was the same each time or varied.</summary>
        public static List<object> Patterns(List<Dictionary<string, object>> steps)
        {
            var patterns = new List<object>();
            foreach (var group in Edits(steps).GroupBy(e => e.Category + "|" + (e.IsTypeSwap ? "<type>" : e.Parameter) + "|" + e.OnType))
            {
                var first = group.First();
                var values = group.Select(e => e.Value ?? "").Distinct().ToList();
                var row = new Dictionary<string, object>
                {
                    ["category"] = first.Category,
                    ["what"] = first.IsTypeSwap ? "type changed" : (first.OnType ? "type parameter '" : "parameter '") + first.Parameter + "'",
                    ["times"] = group.Count(),
                    ["constant"] = values.Count == 1
                };
                if (values.Count == 1) row["value"] = values[0];
                else row["values"] = values.Take(10).ToList();
                patterns.Add(row);
            }
            return patterns;
        }

        private static string Line(Dictionary<string, object> step)
        {
            var parts = new List<string>();
            int Number(string key) => step.TryGetValue(key, out var value) && value != null ? Convert.ToInt32(value, CultureInfo.InvariantCulture) : 0;
            string Named(Dictionary<string, object> info) => (Text(info, "category") ?? "Element") + " '" + (Text(info, "type") ?? Text(info, "name")) + "'";

            var added = Rows(step, "added");
            if (Number("addedCount") > 0)
                parts.Add("added " + Number("addedCount") + (added.Count > 0 ? " (" + string.Join(", ", added.Take(3).Select(Named)) + (added.Count > 3 ? ", …" : "") + ")" : ""));

            foreach (var change in Rows(step, "changed").Take(4))
            {
                var what = new List<string>();
                foreach (var p in Rows(change, "parameters").Take(4)) what.Add($"{Text(p, "name")}: '{Text(p, "old")}' → '{Text(p, "new")}'");
                var type = Map(change, "type");
                if (type != null) what.Add($"type '{Text(type, "old")}' → '{Text(type, "new")}'");
                var moved = Map(change, "movedMm");
                if (moved != null) what.Add($"moved ({moved["dx"]}, {moved["dy"]}, {moved["dz"]}) mm");
                var length = Map(change, "lengthMm");
                if (length != null) what.Add($"length {length["old"]} → {length["new"]} mm");
                parts.Add(Named(Map(change, "element")) + " " + string.Join("; ", what));
            }
            if (Rows(step, "changed").Count > 4) parts.Add("… " + (Rows(step, "changed").Count - 4) + " more changed");

            if (Number("deletedCount") > 0) parts.Add("deleted " + Number("deletedCount"));
            if (Number("sideEffects") > 0) parts.Add(Number("sideEffects") + " other element(s) changed with it");

            var operation = Text(step, "operation");
            return $"{step["index"]}. {(operation == "Commit" ? "" : "[" + operation + "] ")}{Text(step, "command")}: {string.Join(" | ", parts)}";
        }

        private static string Summary(Dictionary<string, object> recording)
        {
            var steps = Steps(recording);
            var text = new StringBuilder();
            text.Append($"Recording '{recording["name"]}' in '{recording["document"]}' (Revit {recording["revitVersion"]}), {steps.Count} step(s).");
            if (Text(recording, "goal") != null) text.Append("\nUser's goal: \"").Append(Text(recording, "goal")).Append('"');
            foreach (var step in steps) text.Append('\n').Append(Text(step, "text"));
            text.Append("\nNot captured (ask the user when it matters):");
            foreach (var line in NotCaptured) text.Append("\n- ").Append(line);
            return text.ToString();
        }
    }
}
