using Gladhen3.Models;
using PdfSharp.Pdf.IO;
using Serilog;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Windows.Graphics.Imaging;

namespace Gladhen3.Services;

// Estimating how big the saved PDF will be, shown to the user before saving.
//
// The estimate starts from the sizes of the input files. With compression on, a few of the
// largest images are actually compressed to measure how much they shrink, and that ratio is
// applied to the rest.
public static partial class PdfService
{
    /// <summary>A rough size for the parts of a PDF file that every file has.</summary>
    private const long PdfOverheadBytes = 2048;

    /// <summary>How many of the largest images are compressed to measure the ratio.</summary>
    private const int ImagesToSample = 3;

    /// <summary>PDFs larger than this aren't opened for measuring; a rough ratio is used instead.</summary>
    private const long MaxBytesToMeasure = 256L * 1024 * 1024;

    /// <summary>
    /// Estimates the size of the PDF that <paramref name="items"/> would produce, in bytes.
    /// </summary>
    public static long EstimateOutputSize(IReadOnlyList<DocumentItem> items, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(items);
        if (items.Count == 0)
            return 0;

        return EstimateSectionSizes([items], null, cancellationToken)[0];
    }

    /// <summary>
    /// Estimates the size of each PDF when the list is split into several, in bytes.
    /// </summary>
    /// <param name="settings">The settings to estimate with, or null for the current ones.</param>
    /// <remarks>
    /// Files used by several sections are measured once.
    /// </remarks>
    public static IReadOnlyList<long> EstimateSectionSizes(
        IReadOnlyList<IReadOnlyList<DocumentItem>> sections,
        AppSettings? settings = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sections);
        if (sections.Count == 0)
            return [];

        using var pin = AppSettings.Pin(settings ?? AppSettings.Current);

        var compress = AppSettings.Current.ImageCompression != PdfImageCompression.None;
        var dpi = GetImageDpi();
        var quality = GetImageQuality();
        var useCustomPageSize = AppSettings.Current.PaperSize != PdfPaperSize.Automatic;
        var pageLongEdgeInches = useCustomPageSize ? GetPaperLongEdgeInches() : 11.0;
        var maxLongEdge = dpi > 0 ? (int)Math.Ceiling(pageLongEdgeInches * dpi) : 0;

        // First collect every image file and every PDF page used by any section.
        var imagePaths = new List<string>();
        var pdfPages = new Dictionary<string, (SortedSet<int> Pages, int TotalPages)>(StringComparer.OrdinalIgnoreCase);

        foreach (var section in sections)
        {
            if (section == null)
                continue;

            foreach (var item in section)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (item.Type == DocumentType.Image)
                {
                    if (!imagePaths.Contains(item.FilePath, StringComparer.OrdinalIgnoreCase))
                        imagePaths.Add(item.FilePath);
                }
                else if (item.Type == DocumentType.PdfPage)
                {
                    var sourcePath = item.SourcePdfPath ?? item.FilePath;
                    if (string.IsNullOrEmpty(sourcePath))
                        continue;

                    if (!pdfPages.TryGetValue(sourcePath, out var group))
                    {
                        group = ([], Math.Max(1, item.TotalPages));
                        pdfPages[sourcePath] = group;
                    }

                    group.Pages.Add(item.PageNumber);
                }
            }
        }

        // Measure with the compression method that will really be used.
        using var codec = compress ? OpenSelectedCodec(null) : null;

        var imageFileRatio = codec != null ? MeasureImageFileRatio(imagePaths, maxLongEdge, quality, codec, cancellationToken) : 1.0;

        var profiles = new Dictionary<string, SourceProfile>(StringComparer.OrdinalIgnoreCase);
        foreach (var (path, group) in pdfPages)
            profiles[path] = MeasureSourcePdf(path, group.Pages, group.TotalPages, codec, dpi, quality, cancellationToken);

        // Then add up each section.
        var results = new long[sections.Count];
        for (var i = 0; i < sections.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var section = sections[i];
            if (section == null || section.Count == 0)
            {
                results[i] = 0;
                continue;
            }

            long imageFileBytes = 0;
            var countedImages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var pagesBySource = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);

            foreach (var item in section)
            {
                if (item.Type == DocumentType.Image)
                {
                    if (countedImages.Add(item.FilePath))
                        imageFileBytes += FileLengthOrZero(item.FilePath);
                }
                else if (item.Type == DocumentType.PdfPage)
                {
                    var sourcePath = item.SourcePdfPath ?? item.FilePath;
                    if (string.IsNullOrEmpty(sourcePath))
                        continue;

                    if (!pagesBySource.TryGetValue(sourcePath, out var pages))
                    {
                        pages = [];
                        pagesBySource[sourcePath] = pages;
                    }

                    pages.Add(item.PageNumber);
                }
            }

            var total = PdfOverheadBytes + (long)(imageFileBytes * imageFileRatio);
            foreach (var (path, pages) in pagesBySource)
            {
                if (profiles.TryGetValue(path, out var profile))
                    total += EstimateFromProfile(profile, pages, compress);
            }

            results[i] = total;
        }

        return results;
    }

    /// <summary>
    /// Returns the size of a file, or 0 if it doesn't exist or can't be read.
    /// </summary>
    private static long FileLengthOrZero(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists)
            return 0;

        try
        {
            return info.Length;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Debug(ex, "Skipping {Path} while estimating: its size could not be read", path);
            return 0;
        }
    }

    /// <summary>
    /// Compresses the largest image files and returns how much they shrink on average, as
    /// compressed size divided by original size (at most 1).
    /// </summary>
    private static double MeasureImageFileRatio(List<string> paths, int maxLongEdge, double quality, IImageCodec codec, CancellationToken cancellationToken)
    {
        if (paths.Count == 0)
            return 1.0;

        var files = new List<(string Path, long Length)>(paths.Count);
        foreach (var path in paths)
        {
            var length = FileLengthOrZero(path);
            if (length > 0)
                files.Add((path, length));
        }

        double ratioSum = 0;
        var sampledCount = 0;
        foreach (var file in files.OrderByDescending(f => f.Length).Take(ImagesToSample))
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Per-item isolation: a file that can't be measured is left out of the average.
            try
            {
                var encodedLength = EncodedImageFileLength(file.Path, maxLongEdge, quality, codec);
                if (encodedLength > 0)
                {
                    ratioSum += Math.Min(1.0, (double)encodedLength / file.Length);
                    sampledCount++;
                }
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "Could not sample {Path} while estimating", file.Path);
            }
        }

        return sampledCount > 0 ? ratioSum / sampledCount : 1.0;
    }

    /// <summary>
    /// How many bytes an image file will take up in the PDF after compression.
    /// </summary>
    private static long EncodedImageFileLength(string path, int maxLongEdge, double quality, IImageCodec codec)
    {
        using var file = File.OpenRead(path);
        using var stream = file.AsRandomAccessStream();
        var decoder = BitmapDecoder.CreateAsync(stream).GetAwaiter().GetResult();

        var hasTransparency = decoder.BitmapAlphaMode != BitmapAlphaMode.Ignore;
        using var bitmap = DecodeScaled(decoder, maxLongEdge, hasTransparency ? BitmapAlphaMode.Premultiplied : BitmapAlphaMode.Ignore);
        if (bitmap == null)
            return 0;

        // Images with transparency are kept as PNG (see EncodeImageFile).
        if (hasTransparency)
            return Wic.EncodePng(bitmap).LongLength;

        // If the compression method declines the image, the original file is used.
        return codec.Encode(bitmap, quality)?.Data.LongLength ?? file.Length;
    }

    /// <summary>
    /// What was measured about one source PDF.
    /// </summary>
    private sealed class SourceProfile
    {
        public long FileLength { get; init; }

        public int TotalPages { get; init; }

        /// <summary>Compressed size divided by original size, for the sampled images.</summary>
        public double ImageRatio { get; init; } = 1.0;

        /// <summary>Bytes of recompressible images on each measured page, by page number.</summary>
        public Dictionary<int, long> PageImageBytes { get; init; } = [];

        /// <summary>False if the file couldn't be measured, so only a rough ratio can be used.</summary>
        public bool Measured { get; init; }
    }

    /// <summary>
    /// Measures a source PDF: how many bytes of images each used page has, and how much a few
    /// of the largest of those images shrink when compressed.
    /// </summary>
    private static SourceProfile MeasureSourcePdf(
        string path,
        IReadOnlyCollection<int> pageNumbers,
        int totalPages,
        IImageCodec? codec,
        int dpi,
        double quality,
        CancellationToken cancellationToken)
    {
        var fileLength = FileLengthOrZero(path);
        var notMeasured = new SourceProfile { FileLength = fileLength, TotalPages = totalPages };

        if (fileLength == 0 || codec == null)
            return notMeasured;

        if (fileLength > MaxBytesToMeasure)
        {
            Log.Debug("Estimating {Path} from a rule of thumb: {Size}B is past the parse limit", path, fileLength);
            return notMeasured;
        }

        // Per-item isolation: if the file can't be read, it is estimated with a rough ratio instead.
        try
        {
            using var document = PdfReader.Open(path, PdfDocumentOpenMode.Import);

            var alreadyFound = new HashSet<object>(ReferenceEqualityComparer.Instance);
            var jobs = new List<ImageJob>();
            var pageImageBytes = new Dictionary<int, long>();

            foreach (var pageNumber in pageNumbers)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var index = pageNumber - 1;
                if (index < 0 || index >= document.PageCount)
                    continue;

                var page = document.Pages[index];
                var pageLongEdgeInches = Math.Max(page.Width.Inch, page.Height.Inch);
                if (pageLongEdgeInches <= 0)
                    pageLongEdgeInches = 11.0;

                var jobsBefore = jobs.Count;
                FindImages(page.Elements.GetDictionary("/Resources") ?? page.Resources, pageLongEdgeInches, alreadyFound, jobs, depth: 0);

                long bytesOnPage = 0;
                for (var j = jobsBefore; j < jobs.Count; j++)
                    bytesOnPage += jobs[j].OriginalLength;

                pageImageBytes[pageNumber] = bytesOnPage;
            }

            long sampledBefore = 0;
            long sampledAfter = 0;
            foreach (var job in jobs.OrderByDescending(j => j.OriginalLength).Take(ImagesToSample))
            {
                cancellationToken.ThrowIfCancellationRequested();

                job.ReadStream();
                try
                {
                    job.Recompress(dpi, quality, codec);
                }
                catch (Exception ex)
                {
                    // Per-item isolation: an image that can't be compressed counts as not shrinking.
                    Log.Debug(ex, "Could not sample an image while estimating {Path}", path);
                }

                sampledBefore += job.OriginalLength;
                sampledAfter += job.Encoded != null && job.Encoded.Data.Length > 0 && job.Encoded.Data.Length < job.OriginalLength
                    ? job.Encoded.Data.Length
                    : job.OriginalLength;
                job.Release();
            }

            var profile = new SourceProfile
            {
                FileLength = fileLength,
                TotalPages = totalPages,
                ImageRatio = sampledBefore > 0 ? (double)sampledAfter / sampledBefore : 1.0,
                PageImageBytes = pageImageBytes,
                Measured = true,
            };

            // For a large file, free its memory now instead of whenever the garbage collector next
            // runs: decoded images live in WIC's unmanaged memory, which the collector doesn't see.
            if (fileLength > 32L * 1024 * 1024)
            {
                document.Dispose();
                GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: false);
                GC.WaitForPendingFinalizers();
            }

            return profile;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Debug(ex, "Falling back to a rule of thumb for {Path}", path);
            return notMeasured;
        }
    }

    /// <summary>
    /// Estimates how many bytes some pages of a source PDF will take up in the output.
    /// </summary>
    /// <remarks>
    /// The pages' share of the file is taken as their share of the page count. With compression,
    /// the image part of that is reduced by the measured ratio.
    /// </remarks>
    private static long EstimateFromProfile(SourceProfile profile, List<int> pageNumbers, bool compress)
    {
        if (profile.FileLength == 0 || pageNumbers.Count == 0)
            return 0;

        var shareOfPages = profile.TotalPages > 0
            ? Math.Min(1.0, (double)pageNumbers.Count / profile.TotalPages)
            : 1.0;
        var selectedBytes = profile.FileLength * shareOfPages;

        if (!compress)
            return (long)selectedBytes;

        if (!profile.Measured)
            return (long)(selectedBytes * RoughCompressionRatio());

        long imageBytes = 0;
        var countedPages = new HashSet<int>();
        foreach (var pageNumber in pageNumbers)
        {
            if (countedPages.Add(pageNumber) && profile.PageImageBytes.TryGetValue(pageNumber, out var bytes))
                imageBytes += bytes;
        }

        if (imageBytes == 0)
            return (long)selectedBytes;

        var otherBytes = Math.Max(0, selectedBytes - imageBytes);
        return (long)(otherBytes + (imageBytes * profile.ImageRatio));
    }

    /// <summary>
    /// Rough compressed-to-original ratios for each compression level, used for files that
    /// couldn't be measured.
    /// </summary>
    private static double RoughCompressionRatio() => AppSettings.Current.ImageCompression switch
    {
        PdfImageCompression.Low => 0.60,
        PdfImageCompression.Medium => 0.30,
        PdfImageCompression.High => 0.15,
        _ => 1.0,
    };
}
