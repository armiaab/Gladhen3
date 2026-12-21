using Gladhen3.Models;
using PdfSharp.Drawing;
using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;
using Serilog;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Gladhen3.Services;

/// <summary>
/// Builds a PDF file from the user's list of pages.
/// </summary>
/// <remarks>
/// <para>
/// The list can mix pages from PDF files, image files and blank pages. The code is split over
/// several files:
/// - PdfService.cs (this file): the entry point and the overall steps of a build.
/// - PdfService.Pages.cs: adding each kind of page, page sizes and page rotation.
/// - PdfService.ImageFiles.cs: re-encoding image files before they are added.
/// - PdfService.EmbeddedImages.cs: recompressing the images inside PDF pages.
/// - PdfService.Bookmarks.cs: copying bookmarks and document information.
/// - PdfService.Saving.cs: writing the file to disk safely.
/// - PdfService.SizeEstimate.cs: estimating the output size, shown before saving.
/// </para>
/// <para>
/// A PDF is built in one of two ways:
/// - If the list is exactly all the pages of one PDF, in their original order, and no paper
///   size or orientation is set in Settings, that PDF is opened, changed (rotations and image
///   compression) and saved under the new name. This keeps everything in the file as it was,
///   and uses much less memory than copying every page.
/// - Otherwise a new PDF is assembled page by page.
/// </para>
/// </remarks>
public static partial class PdfService
{
    /// <summary>
    /// The number of images worked on at the same time is limited so that together they need
    /// about this much memory.
    /// </summary>
    private const long ImageMemoryBudgetBytes = 384L * 1024 * 1024;

    /// <summary>
    /// The most a single stream is decompressed to. Larger streams are left as they are.
    /// </summary>
    /// <remarks>
    /// Compressed data can expand about 1000 times, so without a limit a small stream could
    /// take gigabytes.
    /// </remarks>
    internal const long MaxDecompressedStreamBytes = 1L << 30;

    /// <summary>
    /// The largest image we decode, in pixels: 16384 × 16384. At 4 bytes per pixel that is 1 GB.
    /// </summary>
    internal const long MaxDecodedPixels = 16384L * 16384;

    /// <summary>
    /// Builds the PDF and saves it as <paramref name="outputPath"/>.
    /// </summary>
    /// <param name="settings">
    /// The settings to build with, or null for the current ones. They are fixed for the whole
    /// build, so the user can change Settings while a save is running.
    /// </param>
    /// <returns>How many pages were written, and which items had to be skipped.</returns>
    /// <exception cref="PdfOperationException">The PDF couldn't be built or saved; the reason says why.</exception>
    public static PdfBuildResult CreatePdfFromDocuments(List<DocumentItem> items, string outputPath, AppSettings? settings = null)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);

        if (items.Any(item => item.Type == DocumentType.SectionBreak))
            throw new ArgumentException("Section dividers must be removed before building a PDF.", nameof(items));

        using var pin = AppSettings.Pin(settings ?? AppSettings.Current);

        EnsureFileIsWritable(outputPath);
        return BuildPdf(items, outputPath);
    }

    private static PdfBuildResult BuildPdf(List<DocumentItem> items, string outputPath)
    {
        var compression = AppSettings.Current.ImageCompression;
        var compress = compression != PdfImageCompression.None;
        var useCustomPageSize = AppSettings.Current.PaperSize != PdfPaperSize.Automatic;
        var dpi = GetImageDpi();
        var quality = GetImageQuality();

        Log.Information("PDF build start: mode={Mode} codec={Codec} quality={Q}% dpi={Dpi} customPageSize={Custom} items={Count}",
            compression, compress ? AppSettings.Current.ImageCodec : "-", Math.Round(quality * 100), dpi, useCustomPageSize, items.Count);

        using var codec = compress ? OpenSelectedCodec(outputPath) : null;

        var wholeDocumentPath = GetWholeDocumentSource(items, useCustomPageSize);
        if (wholeDocumentPath != null && TrySaveWholeDocument(wholeDocumentPath, outputPath, items, codec, dpi, quality, out var codecFailures))
            return new PdfBuildResult(items.Count, [], codecFailures);

        return AssembleNewDocument(items, outputPath, codec, dpi, quality, useCustomPageSize);
    }

    /// <summary>
    /// Returns the PDF that the list is made of, if the list is exactly its pages in order.
    /// </summary>
    /// <returns>The file's path, or null if a new PDF has to be assembled instead.</returns>
    /// <remarks>
    /// Pages may still be rotated. Whether the list has all of the file's pages is checked once
    /// the file is open, in <see cref="TrySaveWholeDocument"/>.
    /// </remarks>
    private static string? GetWholeDocumentSource(List<DocumentItem> items, bool useCustomPageSize)
    {
        // A paper size or orientation setting means pages are redrawn, which only assembly does.
        if (useCustomPageSize || AppSettings.Current.Orientation != PdfPaperOrientation.Automatic)
            return null;

        if (items.Count == 0)
            return null;

        string? sourcePath = null;
        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            if (item.Type != DocumentType.PdfPage || item.PageNumber != i + 1)
                return null;

            var path = item.SourcePdfPath ?? item.FilePath;
            if (string.IsNullOrEmpty(path))
                return null;

            if (sourcePath == null)
                sourcePath = path;
            else if (!string.Equals(sourcePath, path, StringComparison.OrdinalIgnoreCase))
                return null;
        }

        return sourcePath;
    }

    /// <summary>
    /// Opens the source PDF, rotates its pages, compresses its images if asked, and saves it as
    /// <paramref name="outputPath"/>.
    /// </summary>
    /// <returns>
    /// False if the file can't be opened for changing, or doesn't have exactly the listed pages.
    /// The caller then assembles a new PDF instead.
    /// </returns>
    private static bool TrySaveWholeDocument(string sourcePath, string outputPath, List<DocumentItem> items,
        IImageCodec? codec, int dpi, double quality, out int codecFailures)
    {
        codecFailures = 0;

        PdfDocument document;
        try
        {
            document = PdfReader.Open(sourcePath, PdfDocumentOpenMode.Modify);
        }
        catch (Exception ex)
        {
            // Assembling a new PDF may still work for a file that can't be opened for changing.
            Log.Warning(ex, "In-place rewrite unavailable for {Path}; importing pages instead", sourcePath);
            return false;
        }

        try
        {
            if (document.PageCount != items.Count)
                return false;

            ConfigureForSaving(document);

            // Rotating a page only changes its /Rotate value, so links, annotations and form
            // fields stay as they are.
            for (var i = 0; i < items.Count; i++)
            {
                if (items[i].Rotation != 0)
                    AddRotation(document.Pages[i], items[i].Rotation);
            }

            if (codec != null)
                codecFailures = CompressDocumentImages(document, dpi, quality, codec);

            // PageCount can't be read after the document is saved, so read it now.
            var pageCount = document.PageCount;

            SaveDocument(document, outputPath);

            Log.Information("PDF saved (in place): {Path} pages={Pages} size={Size}B", outputPath, pageCount, new FileInfo(outputPath).Length);
            return true;
        }
        finally
        {
            DisposeAll([document]);
        }
    }

    /// <summary>
    /// Builds a new PDF page by page from the items, and saves it as <paramref name="outputPath"/>.
    /// </summary>
    /// <param name="codec">The chosen compression method, or null when compression is off.</param>
    private static PdfBuildResult AssembleNewDocument(List<DocumentItem> items, string outputPath, IImageCodec? codec,
        int dpi, double quality, bool useCustomPageSize)
    {
        var compress = codec != null;

        using var output = new PdfDocument();
        ConfigureForSaving(output);

        // Source PDFs opened so far, by path. Each file is opened once, however many of its pages
        // are used.
        var sourceDocuments = new Dictionary<string, PdfDocument>(StringComparer.OrdinalIgnoreCase);

        // Source PDFs opened for redrawing pages at a new size. See AddPdfPage.
        var sourceForms = new Dictionary<string, XPdfForm>(StringComparer.OrdinalIgnoreCase);

        // Where each source page ended up, so that bookmarks can point at the new pages. The key
        // includes the file because two files can use the same object numbers for their pages.
        var importedPages = new Dictionary<(string Source, int PageNumber), ImportedPage>();

        // Indexes of pages whose image is already compressed with the chosen method, so that it
        // isn't compressed a second time at the end.
        var pagesWithFinalImages = new HashSet<int>();

        var skippedItems = new List<string>();
        var pagesAdded = 0;
        var imagePagesAdded = 0;

        // Image files are re-encoded several at a time, a batch at a time, just before their pages
        // are added. To decide how many at a time, estimate the memory one image needs. Image sizes
        // aren't known before decoding, so assume at least 12 megapixels, about a phone photo.
        var pageLongEdgeInches = useCustomPageSize ? GetPaperLongEdgeInches() : 11.0;
        var maxLongEdge = dpi > 0 ? (int)Math.Ceiling(pageLongEdgeInches * dpi) : 0;
        var assumedSourcePixels = Math.Max((long)maxLongEdge * maxLongEdge, 12_000_000L);
        var parallelJobs = compress
            ? ParallelJobsFor((assumedSourcePixels * 4) + ((long)maxLongEdge * maxLongEdge * 8))
            : ParallelJobsFor(assumedSourcePixels * 8);
        var batchSize = compress ? Math.Max(parallelJobs * 4, 32) : 32;

        try
        {
            foreach (var batch in items.Chunk(batchSize))
            {
                var preparedImages = PrepareImageFiles(ImageFilesToPrepare(batch, compress), maxLongEdge, quality, parallelJobs, codec);

                foreach (var item in batch)
                {
                    // Per-item isolation: an item that can't be added is skipped and reported to
                    // the user, and the rest of the PDF is still made.
                    try
                    {
                        if (item.Type == DocumentType.Image)
                        {
                            if (AddImagePage(output, item.FilePath, preparedImages, useCustomPageSize, item.Rotation))
                                pagesWithFinalImages.Add(output.PageCount - 1);

                            imagePagesAdded++;
                            pagesAdded++;
                        }
                        else if (item.Type == DocumentType.BlankPage)
                        {
                            AddBlankPage(output, useCustomPageSize, item.Rotation);
                            pagesAdded++;
                        }
                        else if (item.Type == DocumentType.PdfPage)
                        {
                            // SourcePdfPath is set when the original file was replaced by an
                            // earlier save. It then points at a copy of the original.
                            var sourcePath = item.SourcePdfPath ?? item.FilePath;
                            if (string.IsNullOrEmpty(sourcePath))
                            {
                                skippedItems.Add(item.FileName);
                                continue;
                            }

                            if (!sourceDocuments.TryGetValue(sourcePath, out var sourceDocument))
                            {
                                sourceDocument = PdfReader.Open(sourcePath, PdfDocumentOpenMode.Import);
                                sourceDocuments[sourcePath] = sourceDocument;
                            }

                            var index = item.PageNumber - 1;
                            if (index < 0 || index >= sourceDocument.PageCount)
                            {
                                Log.Warning("Page {Page} is outside {Path} ({Count} pages)", item.PageNumber, sourcePath, sourceDocument.PageCount);
                                skippedItems.Add(item.FileName);
                                continue;
                            }

                            // If the same page is added twice, bookmarks point at the later copy.
                            importedPages[(sourcePath, item.PageNumber)] = AddPdfPage(output, sourceDocument.Pages[index], useCustomPageSize,
                                sourcePath, item.PageNumber, item.Rotation, sourceForms);
                            pagesAdded++;
                        }
                    }
                    catch (Exception ex)
                    {
                        Log.Error(ex, "Failed to add item to PDF: {Path}", item.FilePath);
                        skippedItems.Add(item.FileName);
                    }
                }
            }

            // Both of these read the source documents, so they have to run before those are closed.
            CopyBookmarks(output, sourceDocuments, importedPages);
            CopyDocumentInfo(output, sourceDocuments, fromSingleSource: imagePagesAdded == 0 && sourceDocuments.Count == 1);
        }
        finally
        {
            // Close the source files now, before compressing and saving, to free their memory.
            DisposeAll(sourceForms.Values);
            DisposeAll(sourceDocuments.Values);
        }

        if (pagesAdded == 0)
            throw new PdfOperationException(PdfFailureReason.NoPages, "None of the selected items could be turned into a page.") { Path = outputPath };

        var codecFailures = codec != null ? CompressDocumentImages(output, dpi, quality, codec, pagesWithFinalImages) : 0;

        SaveDocument(output, outputPath);

        Log.Information("PDF saved: {Path} pages={Pages} skipped={Skipped} codecFailures={CodecFailures} size={Size}B",
            outputPath, pagesAdded, skippedItems.Count, codecFailures, new FileInfo(outputPath).Length);

        return new PdfBuildResult(pagesAdded, skippedItems, codecFailures);
    }

    /// <summary>
    /// Sets the PDFsharp options used for every document we save.
    /// </summary>
    private static void ConfigureForSaving(PdfDocument document)
    {
        // Page content is compressed by AddMissingZlibChecksums instead (see PdfService.Saving.cs).
        document.Options.CompressContentStreams = false;

        // Let PDFsharp compress the images it adds, as tightly as it can, and use CCITT
        // compression (the fax standard, which suits black-and-white scans) for 1-bit images.
        document.Options.NoCompression = false;
        document.Options.FlateEncodeMode = PdfFlateEncodeMode.BestCompression;
        document.Options.EnableCcittCompressionForBilevelImages = true;
    }

    /// <summary>
    /// Opens the compression method chosen in Settings.
    /// </summary>
    /// <exception cref="PdfOperationException">The method is a plugin that can't be loaded.</exception>
    private static IImageCodec OpenSelectedCodec(string? outputPath)
    {
        var id = AppSettings.Current.ImageCodec;
        try
        {
            return ImageCodecs.Open(id);
        }
        catch (CodecException ex)
        {
            // Never quietly use a different method than the one the user chose.
            throw new PdfOperationException(PdfFailureReason.CodecUnavailable, $"The compression method '{id}' could not be loaded.", ex)
            {
                Path = outputPath,
                CodecReason = ex.Reason,
            };
        }
    }

    /// <summary>
    /// The resolution images are reduced to at the chosen Image Compression level, in dots per
    /// inch of the page. 0 means images keep their resolution.
    /// </summary>
    private static int GetImageDpi() => AppSettings.Current.ImageCompression switch
    {
        PdfImageCompression.Low => 300,
        PdfImageCompression.Medium => 150,
        PdfImageCompression.High => 96,
        _ => 0,
    };

    /// <summary>
    /// The quality, from 0 to 1, that the compression method is asked for at the chosen level.
    /// </summary>
    private static double GetImageQuality() => AppSettings.Current.ImageCompression switch
    {
        PdfImageCompression.Low => 0.85,
        PdfImageCompression.Medium => 0.70,
        PdfImageCompression.High => 0.50,
        _ => 0.92,
    };

    /// <summary>
    /// How many images can be worked on at the same time, if each needs up to
    /// <paramref name="bytesPerJob"/> of memory. At least 1, and at most one per processor.
    /// </summary>
    private static int ParallelJobsFor(long bytesPerJob)
    {
        if (bytesPerJob <= 0)
            return 1;

        return Math.Clamp((int)(ImageMemoryBudgetBytes / bytesPerJob), 1, Environment.ProcessorCount);
    }

    /// <summary>
    /// Disposes every item. Failures are only logged: this runs during cleanup, where throwing
    /// would hide the real result or the original error.
    /// </summary>
    private static void DisposeAll<T>(IEnumerable<T> disposables) where T : IDisposable
    {
        foreach (var item in disposables)
        {
            try
            {
                item.Dispose();
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "Ignoring a failure disposing {Type} during cleanup", typeof(T).Name);
            }
        }
    }
}
