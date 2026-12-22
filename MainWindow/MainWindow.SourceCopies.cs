using Gladhen3.Models;
using Serilog;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Gladhen3;

// Keeping a copy of a source PDF when the user saves over it.
//
// The pages in the list are read from their source PDF each time the list is saved. If the user
// saves over that PDF, it then contains the edited pages, and saving again would apply the same
// edits a second time. So the original is copied to a temporary folder first, and the pages are
// read from the copy from then on.
public sealed partial class MainWindow
{
    private static string OriginalsDirectory
        => Path.Combine(Windows.Storage.ApplicationData.Current.TemporaryFolder.Path, "Originals");

    /// <summary>
    /// If pages are read from the file about to be overwritten, copies that file and makes the
    /// pages read from the copy.
    /// </summary>
    /// <remarks>
    /// This includes the pages in the undo history. Only SourcePdfPath changes. FilePath keeps
    /// the original path, which is what the user sees.
    /// </remarks>
    /// <param name="pending">Pages that a running save has yet to write. They are updated too.</param>
    private void PreserveSourceBeforeOverwrite(string outputPath, IEnumerable<DocumentItem>? pending = null)
    {
        var target = Path.GetFullPath(outputPath);
        if (!File.Exists(target))
            return;

        bool ReadsFromTarget(DocumentItem item)
        {
            var source = Path.GetFullPath(item.SourcePdfPath ?? item.FilePath);
            return string.Equals(source, target, StringComparison.OrdinalIgnoreCase);
        }

        var pages = _documentItems
            .Concat(pending ?? [])
            .Concat(_undo.SelectMany(state => state.Items))
            .Concat(_redo.SelectMany(state => state.Items))
            .Where(item => item.Type == DocumentType.PdfPage)
            .Distinct()
            .Where(ReadsFromTarget)
            .ToList();
        if (pages.Count == 0)
            return;

        Directory.CreateDirectory(OriginalsDirectory);
        var copy = Path.Combine(OriginalsDirectory, $"{Guid.NewGuid():N}.pdf");
        File.Copy(target, copy);

        foreach (var page in pages)
            page.SourcePdfPath = copy;

        Log.Information("Saving over a source: {Count} row(s) of {Path} now read from {Copy}", pages.Count, target, copy);
    }

    /// <summary>
    /// Deletes the copies. They are only needed while the app is running.
    /// </summary>
    private static void ClearOriginals()
    {
        if (!Directory.Exists(OriginalsDirectory))
            return;

        try
        {
            Directory.Delete(OriginalsDirectory, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A copy is still in use. The app tries again the next time it starts or closes.
            Log.Debug(ex, "Leaving {Path} for next time", OriginalsDirectory);
        }
    }
}
