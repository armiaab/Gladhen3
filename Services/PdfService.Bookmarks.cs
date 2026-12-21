using PdfSharp.Pdf;
using PdfSharp.Pdf.Advanced;
using Serilog;
using System;
using System.Collections.Generic;
using System.Linq;

namespace Gladhen3.Services;

// Copying bookmarks and document information (title, author and so on) from the source PDFs.
//
// Both belong to the document as a whole, not to any page, so copying pages into a new PDF
// doesn't bring them along. They have to be copied separately.
public static partial class PdfService
{
    /// <summary>
    /// Stops at this depth, in case a damaged file has bookmarks that loop back on themselves.
    /// Real documents are nowhere near this deep.
    /// </summary>
    private const int MaxBookmarkDepth = 32;

    /// <summary>
    /// Copies the bookmarks of every source PDF into the new document.
    /// </summary>
    /// <param name="importedPages">Where each source page ended up in the new document.</param>
    /// <remarks>
    /// Each bookmark is pointed at the new copy of its page. Bookmarks for pages that weren't
    /// included are dropped, and their child bookmarks move up a level.
    /// </remarks>
    private static void CopyBookmarks(
        PdfDocument output,
        Dictionary<string, PdfDocument> sourceDocuments,
        Dictionary<(string Source, int PageNumber), ImportedPage> importedPages)
    {
        var copiedCount = 0;

        foreach (var (path, sourceDocument) in sourceDocuments)
        {
            PdfOutlineCollection bookmarks;
            try
            {
                bookmarks = sourceDocument.Outlines;
            }
            catch (Exception ex)
            {
                // Per-item isolation: one file with unreadable bookmarks must not stop the
                // other files' bookmarks from being copied.
                Log.Warning(ex, "Could not read the bookmarks of {Path}", path);
                continue;
            }

            if (bookmarks.Count == 0)
                continue;

            // A bookmark refers to its page by the page's object number, so map object numbers
            // back to page numbers.
            var pageNumbers = new Dictionary<PdfObjectID, int>();
            for (var i = 0; i < sourceDocument.PageCount; i++)
            {
                var reference = sourceDocument.Pages[i].Reference;
                if (reference != null)
                    pageNumbers[reference.ObjectID] = i + 1;
            }

            copiedCount += CopyBookmarkLevel(bookmarks, output.Outlines, path, pageNumbers, importedPages, depth: 0);
        }

        if (copiedCount > 0)
            Log.Information("Bookmarks carried over: {Count}", copiedCount);
    }

    /// <summary>
    /// Copies one level of bookmarks, and the levels below it.
    /// </summary>
    /// <returns>How many bookmarks were copied.</returns>
    private static int CopyBookmarkLevel(
        PdfOutlineCollection source,
        PdfOutlineCollection target,
        string sourcePath,
        Dictionary<PdfObjectID, int> pageNumbers,
        Dictionary<(string Source, int PageNumber), ImportedPage> importedPages,
        int depth)
    {
        if (depth >= MaxBookmarkDepth)
        {
            Log.Warning("Stopped copying bookmarks of {Path} at depth {Depth}", sourcePath, depth);
            return 0;
        }

        var copiedCount = 0;

        foreach (var bookmark in source)
        {
            var newPage = FindNewPage(bookmark, sourcePath, pageNumbers, importedPages);
            if (newPage == null)
            {
                // Its page isn't in the new document. Keep its children, one level up.
                copiedCount += CopyBookmarkLevel(bookmark.Outlines, target, sourcePath, pageNumbers, importedPages, depth + 1);
                continue;
            }

            var copy = target.Add(bookmark.Title ?? string.Empty, newPage.Value.Page, bookmark.Opened, bookmark.Style);
            if (!bookmark.TextColor.IsEmpty)
                copy.TextColor = bookmark.TextColor;

            CopyBookmarkPosition(copy, bookmark, newPage.Value.Transform);
            copiedCount++;

            copiedCount += CopyBookmarkLevel(bookmark.Outlines, copy.Outlines, sourcePath, pageNumbers, importedPages, depth + 1);
        }

        return copiedCount;
    }

    /// <summary>
    /// Finds the page in the new document that a source bookmark points at.
    /// </summary>
    /// <returns>Null if the bookmark's page wasn't included, or its target can't be read.</returns>
    private static ImportedPage? FindNewPage(
        PdfOutline bookmark,
        string sourcePath,
        Dictionary<PdfObjectID, int> pageNumbers,
        Dictionary<(string Source, int PageNumber), ImportedPage> importedPages)
    {
        PdfPage? sourcePage;
        try
        {
            sourcePage = bookmark.DestinationPage;
        }
        catch (Exception ex)
        {
            // Per-item isolation: if this bookmark's target can't be read, only this bookmark
            // is dropped.
            Log.Debug(ex, "Bookmark '{Title}' in {Path} has a target that can't be followed", bookmark.Title, sourcePath);
            return null;
        }

        if (sourcePage?.Reference == null)
            return null;

        if (!pageNumbers.TryGetValue(sourcePage.Reference.ObjectID, out var pageNumber))
            return null;

        if (importedPages.TryGetValue((sourcePath, pageNumber), out var newPage))
            return newPage;

        return null;
    }

    /// <summary>
    /// Copies where on the page a bookmark jumps to, moved the same way as the page's content.
    /// </summary>
    /// <remarks>
    /// Each kind of bookmark target uses different coordinates (see the PDF specification,
    /// "Explicit destinations"). Only the ones that kind uses are copied.
    /// </remarks>
    private static void CopyBookmarkPosition(PdfOutline copy, PdfOutline source, PageTransform transform)
    {
        copy.PageDestinationType = source.PageDestinationType;

        switch (source.PageDestinationType)
        {
            case PdfPageDestinationType.Xyz:
                if (source.Left.HasValue)
                    copy.Left = transform.MapX(source.Left.Value);
                if (source.Top.HasValue)
                    copy.Top = transform.MapY(source.Top.Value);
                copy.Zoom = source.Zoom;
                break;

            case PdfPageDestinationType.FitH:
            case PdfPageDestinationType.FitBH:
                if (source.Top.HasValue)
                    copy.Top = transform.MapY(source.Top.Value);
                break;

            case PdfPageDestinationType.FitV:
            case PdfPageDestinationType.FitBV:
                if (source.Left.HasValue)
                    copy.Left = transform.MapX(source.Left.Value);
                break;

            case PdfPageDestinationType.FitR:
                if (source.Left.HasValue)
                    copy.Left = transform.MapX(source.Left.Value);
                if (source.Top.HasValue)
                    copy.Top = transform.MapY(source.Top.Value);
                copy.Right = transform.MapX(source.Right);
                copy.Bottom = transform.MapY(source.Bottom);
                break;

            default:
                // Fit and FitB show the whole page, so they have no coordinates.
                break;
        }
    }

    /// <summary>
    /// Copies the title, author, subject, keywords and creator from the source PDF, when every
    /// page came from that one PDF.
    /// </summary>
    /// <remarks>
    /// A document merged from several files has no single title. This matters because PDF
    /// viewers show the document title instead of the file name when there is one.
    /// </remarks>
    private static void CopyDocumentInfo(PdfDocument output, Dictionary<string, PdfDocument> sourceDocuments, bool fromSingleSource)
    {
        output.Info.Creator = "Gladhen3";

        if (!fromSingleSource)
            return;

        try
        {
            var source = sourceDocuments.Values.First().Info;

            if (!string.IsNullOrEmpty(source.Title))
                output.Info.Title = source.Title;
            if (!string.IsNullOrEmpty(source.Author))
                output.Info.Author = source.Author;
            if (!string.IsNullOrEmpty(source.Subject))
                output.Info.Subject = source.Subject;
            if (!string.IsNullOrEmpty(source.Keywords))
                output.Info.Keywords = source.Keywords;

            // Creator is the program that made the original document. The program that wrote the
            // PDF file is recorded separately, as the Producer.
            if (!string.IsNullOrEmpty(source.Creator))
                output.Info.Creator = source.Creator;
        }
        catch (Exception ex)
        {
            // The document information is optional, and PDFsharp throws if it is malformed.
            // Losing it must not fail the save.
            Log.Debug(ex, "Could not copy the document information");
        }
    }
}
