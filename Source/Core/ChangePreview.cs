using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Events;
using Autodesk.Revit.UI;
using MCP.Core.Compat;

namespace MCP.Core
{
    /// <summary>What one previewed change did, and what the user decided.</summary>
    public sealed class PreviewOutcome
    {
        public int Added { get; set; }
        public int Modified { get; set; }
        public int Deleted { get; set; }
        public bool Committed { get; set; }

        public Dictionary<string, object> ToDictionary() => new Dictionary<string, object>
        {
            ["previewed"] = true,
            ["committed"] = Committed,
            ["added"] = Added,
            ["modified"] = Modified,
            ["deleted"] = Deleted
        };
    }

    /// <summary>Thrown out of a previewed change when the user chose Roll back. Not an error: nothing was kept.</summary>
    public sealed class PreviewRolledBackException : Exception
    {
        public PreviewOutcome Outcome { get; }

        public PreviewRolledBackException(PreviewOutcome outcome) : base("The user rolled the change back.")
        {
            Outcome = outcome;
        }
    }

    /// <summary>
    /// "Preview AI changes": a dry run the user switches on. A model change is made inside a
    /// transaction group, the elements it added are coloured green and the ones it modified yellow in
    /// the active view, and Revit asks the user to Commit or Roll back before anything is kept.
    ///
    ///   TransactionGroup
    ///     ├─ Transaction: the change itself          (DocumentChanged tells us what it touched)
    ///     ├─ Transaction: colour overrides            (so the user can see it)
    ///     │      … the user decides …
    ///     ├─ Transaction: restore the overrides       (Commit only)
    ///     └─ Assimilate → one Undo step, or RollBack → nothing kept
    ///
    /// Deleted elements are gone by the time the user looks, so they are counted in the prompt, not coloured.
    /// Main thread only.
    /// </summary>
    public static class ChangePreview
    {
        /// <summary>Colouring thousands of elements one by one is slow and unreadable; past this only counts are shown.</summary>
        private const int MaxColoured = 3000;

        private static readonly Color AddedColor = new Color(0, 170, 80);
        private static readonly Color ModifiedColor = new Color(240, 190, 0);

        [ThreadStatic] private static PreviewOutcome _last;

        /// <summary>Forgets the outcome of the previous request.</summary>
        public static void Begin() => _last = null;

        /// <summary>
        /// Adds "preview" to the result of a change the user reviewed and committed. Results that are
        /// not JSON objects, and changes that were not previewed, are returned as they are.
        /// </summary>
        public static object Decorate(object result)
        {
            var outcome = _last;
            _last = null;
            if (outcome == null) return result;

            var node = JsonNode.Parse(JsonCompat.Serialize(result ?? new Dictionary<string, object>()));
            if (!(node is JsonObject obj)) return result;
            obj["preview"] = JsonNode.Parse(JsonCompat.Serialize(outcome.ToDictionary()));
            return obj;
        }

        /// <summary>The result of a call whose change the user rolled back.</summary>
        public static object RolledBack(PreviewOutcome outcome) => new Dictionary<string, object>
        {
            ["status"] = "rolled_back_by_user",
            ["preview"] = outcome.ToDictionary(),
            ["message"] = "The user looked at this change in Revit and rolled it back. Nothing was kept. " +
                          "Ask what they want changed before trying again."
        };

        /// <summary>Runs <paramref name="change"/> (which opens and commits its own transaction) under review.</summary>
        internal static T Run<T>(Document doc, string name, Func<T> change)
        {
            var added = new HashSet<ElementId>();
            var modified = new HashSet<ElementId>();
            var deleted = 0;

            EventHandler<DocumentChangedEventArgs> listener = (s, e) =>
            {
                if (!doc.Equals(e.GetDocument())) return;
                foreach (var id in e.GetAddedElementIds()) added.Add(id);
                foreach (var id in e.GetModifiedElementIds()) modified.Add(id);
                deleted += e.GetDeletedElementIds().Count;
            };

            using (var group = new TransactionGroup(doc, name))
            {
                group.Start();
                T result;
                doc.Application.DocumentChanged += listener;
                try
                {
                    result = change();
                }
                catch
                {
                    if (group.HasStarted() && !group.HasEnded()) group.RollBack();
                    throw;
                }
                finally
                {
                    doc.Application.DocumentChanged -= listener;
                }

                modified.ExceptWith(added);
                var outcome = new PreviewOutcome { Added = added.Count, Modified = modified.Count, Deleted = deleted };

                if (outcome.Added + outcome.Modified + outcome.Deleted == 0)
                {
                    // Nothing changed, so there is nothing to review.
                    group.Assimilate();
                    return result;
                }

                var restore = Colour(doc, added, modified);
                var commit = Ask(name, outcome, restore != null);

                if (!commit)
                {
                    group.RollBack();
                    throw new PreviewRolledBackException(outcome);
                }

                Restore(doc, restore);
                group.Assimilate();
                outcome.Committed = true;
                _last = outcome;
                return result;
            }
        }

        /// <summary>
        /// Colours the touched elements in the active view. Returns what to put back, or null when the
        /// view cannot show overrides (a schedule, a sheet list) or the change is too large.
        /// </summary>
        private static Dictionary<ElementId, OverrideGraphicSettings> Colour(Document doc, ICollection<ElementId> added, ICollection<ElementId> modified)
        {
            var view = doc.ActiveView;
            if (view == null || view.IsTemplate || added.Count + modified.Count > MaxColoured) return null;
            if (!view.AreGraphicsOverridesAllowed()) return null;

            var solid = new FilteredElementCollector(doc).OfClass(typeof(FillPatternElement)).Cast<FillPatternElement>()
                .FirstOrDefault(f => f.GetFillPattern().IsSolidFill);

            var original = new Dictionary<ElementId, OverrideGraphicSettings>();
            try
            {
                using (var tx = new Transaction(doc, "MCP: preview colours"))
                {
                    tx.Start();
                    Apply(view, added, AddedColor, solid, original);
                    Apply(view, modified, ModifiedColor, solid, original);
                    tx.Commit();
                }
                new UIDocument(doc).RefreshActiveView();
                return original;
            }
            catch (Exception ex)
            {
                Logger.Warn("Preview colours not applied: " + ex.Message);
                return null;
            }
        }

        private static void Apply(View view, IEnumerable<ElementId> ids, Color color, FillPatternElement solid,
                                  Dictionary<ElementId, OverrideGraphicSettings> original)
        {
            foreach (var id in ids)
            {
                try
                {
                    var before = view.GetElementOverrides(id);
                    var ogs = new OverrideGraphicSettings();
                    ogs.SetProjectionLineColor(color);
                    ogs.SetCutLineColor(color);
                    if (solid != null)
                    {
                        ogs.SetSurfaceForegroundPatternId(solid.Id);
                        ogs.SetSurfaceForegroundPatternColor(color);
                        ogs.SetCutForegroundPatternId(solid.Id);
                        ogs.SetCutForegroundPatternColor(color);
                    }
                    view.SetElementOverrides(id, ogs);
                    original[id] = before;
                }
                catch (Autodesk.Revit.Exceptions.ApplicationException)
                {
                    // an element that takes no graphic overrides (a type, a setting): it is still counted
                }
            }
        }

        private static void Restore(Document doc, Dictionary<ElementId, OverrideGraphicSettings> original)
        {
            if (original == null || original.Count == 0) return;
            var view = doc.ActiveView;
            using (var tx = new Transaction(doc, "MCP: clear preview colours"))
            {
                tx.Start();
                foreach (var pair in original)
                {
                    try
                    {
                        view.SetElementOverrides(pair.Key, pair.Value);
                    }
                    catch (Autodesk.Revit.Exceptions.ApplicationException)
                    {
                        // nothing to restore on this one
                    }
                }
                tx.Commit();
            }
        }

        private static bool Ask(string name, PreviewOutcome outcome, bool coloured)
        {
            var dialog = new TaskDialog("Preview AI changes")
            {
                MainInstruction = name,
                MainContent =
                    $"Added: {outcome.Added}\nModified: {outcome.Modified}\nDeleted: {outcome.Deleted}\n\n" +
                    (coloured
                        ? "In the active view, added elements are green and modified elements are yellow. Deleted elements are already removed from view."
                        : "The change is not coloured in this view (the view takes no overrides, or the change is too large)."),
                AllowCancellation = false,
                CommonButtons = TaskDialogCommonButtons.None
            };
            dialog.AddCommandLink(TaskDialogCommandLinkId.CommandLink1, "Commit", "Keep the change. It becomes one step in Undo.");
            dialog.AddCommandLink(TaskDialogCommandLinkId.CommandLink2, "Roll back", "Discard the change. The model stays as it was.");
            dialog.DefaultButton = TaskDialogResult.CommandLink2;

            return dialog.Show() == TaskDialogResult.CommandLink1;
        }
    }
}
