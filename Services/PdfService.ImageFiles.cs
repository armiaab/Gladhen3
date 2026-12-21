using Gladhen3.Models;
using Serilog;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Windows.Graphics.Imaging;

namespace Gladhen3.Services;

// Preparing image files (photos, scans, screenshots) before they are added as pages.
public static partial class PdfService
{
    /// <summary>
    /// An image file, re-encoded so that it can be placed on a page.
    /// </summary>
    /// <param name="Bytes">The encoded image: a JPEG or PNG file.</param>
    /// <param name="IsFinal">
    /// False if this is a lossless stand-in. That happens when the chosen compression method
    /// doesn't produce a JPEG file, which PDFsharp can't place directly. The image is then
    /// compressed with the chosen method later, together with the other images in the document.
    /// </param>
    private sealed record PreparedImage(byte[] Bytes, bool IsFinal);

    /// <summary>
    /// The image files in <paramref name="items"/> that have to be re-encoded before they can be
    /// placed, without duplicates.
    /// </summary>
    /// <remarks>
    /// With compression on, every image file is re-encoded. With it off, only formats that
    /// PDFsharp can't read (such as GIF or TIFF) are.
    /// </remarks>
    private static List<string> ImageFilesToPrepare(IEnumerable<DocumentItem> items, bool compress)
    {
        var paths = new List<string>();
        foreach (var item in items)
        {
            if (item.Type != DocumentType.Image)
                continue;

            if (!compress && CanBePlacedUnchanged(item.FilePath))
                continue;

            if (!paths.Contains(item.FilePath, StringComparer.OrdinalIgnoreCase))
                paths.Add(item.FilePath);
        }

        return paths;
    }

    /// <summary>
    /// Re-encodes image files, several at a time.
    /// </summary>
    /// <param name="maxLongEdge">The longest side, in pixels, to reduce images to. 0 keeps their size.</param>
    /// <param name="parallelJobs">How many images to work on at the same time.</param>
    /// <param name="codec">The chosen compression method, or null to convert to PNG without compression.</param>
    /// <returns>
    /// The prepared images, by path. A file that couldn't be re-encoded, or would only get
    /// bigger, is left out, and its original file is used instead.
    /// </returns>
    private static Dictionary<string, PreparedImage> PrepareImageFiles(List<string> paths, int maxLongEdge, double quality, int parallelJobs, IImageCodec? codec)
    {
        var results = new ConcurrentDictionary<string, PreparedImage>(StringComparer.OrdinalIgnoreCase);
        if (paths.Count == 0)
            return new Dictionary<string, PreparedImage>(results, StringComparer.OrdinalIgnoreCase);

        // Start with the largest files, so that a big one isn't left running alone at the end.
        // NoBuffering hands out one file at a time, in that order.
        var largestFirst = paths.OrderByDescending(FileLengthOrZero).ToList();
        var options = new ParallelOptions { MaxDegreeOfParallelism = Math.Min(paths.Count, Math.Max(1, parallelJobs)) };

        Parallel.ForEach(Partitioner.Create(largestFirst, EnumerablePartitionerOptions.NoBuffering), options, path =>
        {
            // Per-item isolation: if one file can't be re-encoded, its original file is used and
            // the others go on.
            try
            {
                var bytes = EncodeImageFile(path, maxLongEdge, quality, codec, out var isFinal);
                if (bytes == null || bytes.Length == 0)
                    return;

                var originalLength = new FileInfo(path).Length;

                // A format PDFsharp can't read has to be converted, even if that makes it bigger.
                if (bytes.Length < originalLength || !CanBePlacedUnchanged(path))
                {
                    results[path] = new PreparedImage(bytes, isFinal);
                    Log.Information("Pre-encoded {Name}: {Src}B -> {Dst}B ({Ratio:P0}){Stage}",
                        Path.GetFileName(path), originalLength, bytes.Length, (double)bytes.Length / originalLength, isFinal ? "" : ", final encoding to follow");
                }
                else
                {
                    Log.Information("Pre-encode skipped (would grow) {Name}: {Src}B -> {Dst}B",
                        Path.GetFileName(path), originalLength, bytes.Length);
                }
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Using {Name} as-is: it could not be re-encoded", Path.GetFileName(path));
            }
        });

        return new Dictionary<string, PreparedImage>(results, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Whether PDFsharp's XImage.FromFile can read the file as it is.
    /// </summary>
    private static bool CanBePlacedUnchanged(string path)
    {
        return Path.GetExtension(path).ToLowerInvariant() is ".jpg" or ".jpeg" or ".png" or ".bmp";
    }

    /// <summary>
    /// Decodes an image file, reduces it to <paramref name="maxLongEdge"/>, and encodes it again.
    /// </summary>
    /// <param name="isFinal">False if the result is a lossless stand-in. See <see cref="PreparedImage"/>.</param>
    /// <returns>A JPEG or PNG file, or null if the image couldn't be decoded.</returns>
    private static byte[]? EncodeImageFile(string path, int maxLongEdge, double quality, IImageCodec? codec, out bool isFinal)
    {
        isFinal = true;

        using var file = File.OpenRead(path);
        using var stream = file.AsRandomAccessStream();
        var decoder = BitmapDecoder.CreateAsync(stream).GetAwaiter().GetResult();

        var hasTransparency = decoder.BitmapAlphaMode != BitmapAlphaMode.Ignore;
        var alphaMode = hasTransparency ? BitmapAlphaMode.Premultiplied : BitmapAlphaMode.Ignore;

        using var bitmap = DecodeScaled(decoder, maxLongEdge, alphaMode);
        if (bitmap == null)
            return null;

        // Images with transparency stay PNG: JPEG has no transparency, so it would turn the
        // transparent areas black. Without compression, PNG keeps the image exactly as it was.
        if (hasTransparency || codec == null)
            return Wic.EncodePng(bitmap);

        if (codec.ProducesJpegFile)
            return codec.Encode(bitmap, quality)?.Data;

        isFinal = false;
        return Wic.EncodePng(bitmap);
    }

    /// <summary>
    /// Decodes an image, reduced so its longest side is at most <paramref name="maxLongEdge"/>
    /// pixels (0 keeps its size), as 32-bit BGRA in the sRGB color space.
    /// </summary>
    /// <exception cref="InvalidDataException">The decoded image would be larger than <see cref="MaxDecodedPixels"/>.</exception>
    /// <remarks>
    /// WIC reduces the image while decoding it. That uses less memory than decoding at full size
    /// and reducing afterwards, and only the reduced size has to fit within the pixel limit.
    /// </remarks>
    private static SoftwareBitmap? DecodeScaled(BitmapDecoder decoder, int maxLongEdge, BitmapAlphaMode alphaMode,
        ExifOrientationMode exif = ExifOrientationMode.RespectExifOrientation)
    {
        var transform = new BitmapTransform();

        var width = (int)decoder.PixelWidth;
        var height = (int)decoder.PixelHeight;
        long outputWidth = width;
        long outputHeight = height;

        var longEdge = Math.Max(width, height);
        if (maxLongEdge > 0 && longEdge > maxLongEdge)
        {
            var scale = (double)maxLongEdge / longEdge;
            transform.ScaledWidth = (uint)Math.Max(1, (int)Math.Round(width * scale));
            transform.ScaledHeight = (uint)Math.Max(1, (int)Math.Round(height * scale));
            transform.InterpolationMode = BitmapInterpolationMode.Fant;
            outputWidth = transform.ScaledWidth;
            outputHeight = transform.ScaledHeight;
        }

        if (outputWidth * outputHeight > MaxDecodedPixels)
            throw new InvalidDataException($"A {outputWidth}x{outputHeight} decode is over the {MaxDecodedPixels}-pixel limit.");

        return decoder.GetSoftwareBitmapAsync(
            BitmapPixelFormat.Bgra8,
            alphaMode,
            transform,
            exif,
            ColorManagementMode.ColorManageToSRgb).GetAwaiter().GetResult();
    }
}
