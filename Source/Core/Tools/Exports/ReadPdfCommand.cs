using System;
using System.IO;
using System.Text;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;

namespace MCP.Core.Tools.Exports
{
    /// <summary>read_pdf: the text of a PDF file, page by page. Reads a file only; the model is not touched.</summary>
    public sealed class ReadPdfCommand : QueryCommandBase
    {
        private const int MaxCharacters = 400000;

        public override string Name => "read_pdf";
        public override string Category => ExportSupport.Category;
        public override bool ReadOnly => false; // as in the reference

        public override string Description =>
            "Returns the text of a PDF file, page by page, so it can be read and checked: title block fields, drawing " +
            "numbers, revisions, notes. filePath is the full path of the PDF, e.g. one of exportedFiles from export_pdf. " +
            "Only text is read: a scanned page or text drawn as lines gives nothing. Words of one block often come out " +
            "joined without spaces.";

        public override object InputSchema { get; } = ToolSchema.Create()
            .String("filePath", "Full path of the PDF file.", required: true)
            .Build();

        public override object Execute(CommandContext context)
        {
            var path = context.Params.RequireString("filePath");
            if (!File.Exists(path)) throw McpException.NotFound($"There is no file '{path}'.");

            var text = new StringBuilder();
            try
            {
                using (var pdf = PdfDocument.Open(path))
                {
                    var multiple = pdf.NumberOfPages > 1;
                    foreach (Page page in pdf.GetPages())
                    {
                        if (multiple) text.Append("--- Page ").Append(page.Number).Append(" ---\n");
                        text.Append(page.Text).Append('\n');
                        if (text.Length > MaxCharacters)
                        {
                            text.Length = MaxCharacters;
                            text.Append($"\n[cut at {MaxCharacters} characters; the file has {pdf.NumberOfPages} pages]");
                            break;
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is InvalidOperationException ||
                                       ex is ArgumentException || ex.GetType().Namespace?.StartsWith("UglyToad", StringComparison.Ordinal) == true)
            {
                throw McpException.InvalidParams($"'{path}' could not be read as a PDF: {ex.Message}");
            }

            return text.ToString().TrimEnd();
        }
    }
}
