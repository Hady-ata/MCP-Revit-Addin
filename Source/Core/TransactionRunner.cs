using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;

namespace MCP.Core
{
    /// <summary>
    /// Runs a delegate inside a single Revit <c>Transaction</c>:
    ///   Start → work → Commit, or RollBack on any exception / failed commit.
    ///
    /// Because every model change made by the add-in goes through a named Transaction, each request
    /// appears as one entry in Revit's Undo list and can be reverted with Ctrl+Z.
    ///
    /// Failure handling: Revit warnings (e.g. "walls overlap") are collected into the response and
    /// dismissed so they never block on a modal dialog; Revit errors cause a roll back and are
    /// reported as a TransactionFailed error.
    /// </summary>
    public static class TransactionRunner
    {
        /// <param name="preview">
        /// True to run the change under <see cref="ChangePreview"/>: the user sees it coloured and
        /// chooses Commit or Roll back. Ignored when a transaction is already open.
        /// </param>
        public static T Run<T>(Document doc, string name, Func<T> work, IList<string> warnings, bool preview = false)
        {
            if (doc == null) throw McpException.NoDocument();
            if (preview && !doc.IsReadOnly && !doc.IsModifiable)
                return ChangePreview.Run(doc, name, () => Run(doc, name, work, warnings, false));

            if (doc.IsReadOnly)
                throw new McpException(McpErrorCodes.TransactionFailed, "The active document is read-only.");
            if (doc.IsModifiable)
            {
                // Already inside a transaction (e.g. a manual-mode handler composing other handlers):
                // just run the work, the outer transaction owns commit / rollback.
                return work();
            }

            var collector = new FailureCollector();
            using (var tx = new Transaction(doc, name))
            {
                var options = tx.GetFailureHandlingOptions();
                options.SetFailuresPreprocessor(collector);
                options.SetClearAfterRollback(true);
                tx.SetFailureHandlingOptions(options);

                tx.Start();
                try
                {
                    var result = work();

                    var status = tx.Commit();
                    AppendWarnings(warnings, collector);
                    if (status != TransactionStatus.Committed)
                    {
                        throw new McpException(McpErrorCodes.TransactionFailed,
                            $"Revit rejected the change (transaction status: {status}).",
                            collector.Errors.Count > 0 ? collector.Errors.ToList() : null);
                    }
                    return result;
                }
                catch
                {
                    if (tx.HasStarted() && !tx.HasEnded()) tx.RollBack();
                    AppendWarnings(warnings, collector);
                    throw;
                }
            }
        }

        public static void Run(Document doc, string name, Action work, IList<string> warnings, bool preview = false) =>
            Run<object>(doc, name, () => { work(); return null; }, warnings, preview);

        /// <summary>Attaches a <see cref="FailureCollector"/> to a transaction the caller owns.</summary>
        public static FailureCollector AttachCollector(Transaction tx)
        {
            var collector = new FailureCollector();
            var options = tx.GetFailureHandlingOptions();
            options.SetFailuresPreprocessor(collector);
            tx.SetFailureHandlingOptions(options);
            return collector;
        }

        public static void AppendWarnings(IList<string> target, FailureCollector collector)
        {
            if (target == null) return;
            foreach (var w in collector.Warnings) target.Add(w);
            foreach (var e in collector.Errors) target.Add("ERROR: " + e);
            collector.Clear();
        }
    }

    /// <summary>
    /// <c>IFailuresPreprocessor</c> that never shows UI:
    ///   * warnings → recorded and deleted (the change goes through);
    ///   * errors   → recorded and the transaction is rolled back.
    /// </summary>
    public sealed class FailureCollector : IFailuresPreprocessor
    {
        public List<string> Warnings { get; } = new List<string>();
        public List<string> Errors { get; } = new List<string>();

        public FailureProcessingResult PreprocessFailures(FailuresAccessor failuresAccessor)
        {
            var hasErrors = false;
            foreach (var failure in failuresAccessor.GetFailureMessages())
            {
                var text = failure.GetDescriptionText();
                if (failure.GetSeverity() == FailureSeverity.Warning)
                {
                    Warnings.Add(text);
                    failuresAccessor.DeleteWarning(failure);
                }
                else
                {
                    Errors.Add(text);
                    hasErrors = true;
                }
            }

            return hasErrors ? FailureProcessingResult.ProceedWithRollBack : FailureProcessingResult.Continue;
        }

        public void Clear()
        {
            Warnings.Clear();
            Errors.Clear();
        }
    }
}
