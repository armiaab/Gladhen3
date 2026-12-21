using PdfSharp.Pdf;
using Serilog;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace Gladhen3.Services;

// Recompressing the images inside PDF pages, when Image Compression is turned on.
//
// Two kinds of image are recompressed:
// - JPEG images (/DCTDecode) of any kind. WIC decodes them, CMYK ones included, to RGB.
// - zlib-compressed images (/FlateDecode), but only with 8-bit gray or RGB colors.
// Anything else, such as a zlib image in CMYK or with a color profile, is left as it is.
public static partial class PdfService
{
    /// <summary>
    /// Recompresses the images in a document with the chosen compression method, reducing their
    /// resolution to <paramref name="targetDpi"/>.
    /// </summary>
    /// <param name="pagesToSkip">Indexes of pages whose images are already compressed.</param>
    /// <returns>How many images the compression method failed on. Those images are kept as they were.</returns>
    internal static int CompressDocumentImages(PdfDocument document, int targetDpi, double quality, IImageCodec codec, HashSet<int>? pagesToSkip = null)
    {
        if (targetDpi <= 0)
            return 0;

        var jobs = new List<ImageJob>();
        var alreadyFound = new HashSet<object>(ReferenceEqualityComparer.Instance);

        for (var i = 0; i < document.PageCount; i++)
        {
            if (pagesToSkip != null && pagesToSkip.Contains(i))
                continue;

            var page = document.Pages[i];
            var pageLongEdgeInches = Math.Max(page.Width.Inch, page.Height.Inch);
            if (pageLongEdgeInches <= 0)
                pageLongEdgeInches = 11.0;

            var resources = page.Elements.GetDictionary("/Resources") ?? page.Resources;
            FindImages(resources, pageLongEdgeInches, alreadyFound, jobs, depth: 0);
        }

        if (jobs.Count == 0)
        {
            Log.Information("Embedded image recompression: no eligible images found");
            return 0;
        }

        // Start with the largest images, so that a big one isn't left running alone at the end.
        var orderedJobs = jobs.OrderByDescending(job => job.EstimateMemoryBytes(targetDpi)).ToList();
        var parallelJobs = ParallelJobsFor(orderedJobs[0].EstimateMemoryBytes(targetDpi));

        Log.Information("Embedded image recompression: {Count} candidate images, {Parallel} at a time", orderedJobs.Count, parallelJobs);

        // Decoded images are held in WIC's unmanaged memory, which the garbage collector doesn't
        // see, so it may not run on its own. Collect before and after to release that memory.
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: false);
        GC.WaitForPendingFinalizers();

        // PDFsharp isn't thread-safe, and reading a stream can touch shared document data, so
        // only one thread reads at a time. Decoding and encoding run in parallel.
        var documentLock = new object();
        var codecFailures = 0;

        Parallel.For(0, orderedJobs.Count, new ParallelOptions { MaxDegreeOfParallelism = parallelJobs }, i =>
        {
            var job = orderedJobs[i];
            lock (documentLock)
            {
                job.ReadStream();
            }

            // Per-item isolation: a failing image is kept as it was, and the others go on.
            // A failure of the compression method is counted, because the user chose that
            // method and is told about it. An image that can't be decoded is only logged.
            try
            {
                job.Recompress(targetDpi, quality, codec);
            }
            catch (CodecException ex)
            {
                Interlocked.Increment(ref codecFailures);
                Log.Warning(ex, "Codec failed on image {Index} of {Total} ({Reason}); keeping the original", i + 1, orderedJobs.Count, ex.Reason);
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Leaving image {Index} of {Total} at its original size", i + 1, orderedJobs.Count);
            }
        });

        long bytesBefore = 0;
        long bytesAfter = 0;
        var replacedCount = 0;

        foreach (var job in orderedJobs)
        {
            bytesBefore += job.OriginalLength;

            // Replace only if it saves at least 2%. Otherwise a JPEG would lose quality a second
            // time for almost nothing.
            if (job.Encoded == null || job.Encoded.Data.Length >= job.OriginalLength * 0.98)
            {
                bytesAfter += job.OriginalLength;
            }
            else
            {
                job.ReplaceStream();
                bytesAfter += job.Encoded.Data.Length;
                replacedCount++;
            }

            job.Release();
        }

        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: false);
        GC.WaitForPendingFinalizers();

        Log.Information("Embedded image recompression: {Replaced}/{Total} replaced, {Failed} codec failures, image bytes {Before}B -> {After}B ({Ratio:P0})",
            replacedCount, jobs.Count, codecFailures, bytesBefore, bytesAfter, bytesBefore > 0 ? (double)bytesAfter / bytesBefore : 1d);

        return codecFailures;
    }

    /// <summary>
    /// Finds the images in a page's resources that can be recompressed.
    /// </summary>
    /// <param name="alreadyFound">
    /// Images and forms already looked at. An image used on several pages is stored once in the
    /// file, so it must only be recompressed once.
    /// </param>
    /// <remarks>
    /// Images can also sit inside forms (/Subtype /Form), which are reusable pieces of page
    /// content with resources of their own. A page copied from another PDF is often one big
    /// form, so forms are searched too. The depth limit protects against damaged files where
    /// forms contain themselves.
    /// </remarks>
    private static void FindImages(PdfDictionary? resources, double pageLongEdgeInches, HashSet<object> alreadyFound, List<ImageJob> jobs, int depth)
    {
        if (resources == null || depth > 12)
            return;

        var xobjects = resources.Elements.GetDictionary("/XObject");
        if (xobjects == null)
            return;

        foreach (var key in xobjects.Elements.Keys.ToList())
        {
            var xobject = xobjects.Elements.GetDictionary(key);
            if (xobject == null || !alreadyFound.Add(xobject))
                continue;

            var subtype = PdfValueReader.ReadName(xobject, "/Subtype");
            if (subtype == "/Image")
            {
                var job = ImageJob.TryCreate(xobject, pageLongEdgeInches);
                if (job != null)
                    jobs.Add(job);
            }
            else if (subtype == "/Form")
            {
                FindImages(xobject.Elements.GetDictionary("/Resources"), pageLongEdgeInches, alreadyFound, jobs, depth + 1);
            }
        }
    }

    /// <summary>
    /// One image inside a PDF, and the work of recompressing it.
    /// </summary>
    /// <remarks>
    /// The steps are: <see cref="ReadStream"/> (one thread at a time), <see cref="Recompress"/>
    /// (in parallel), <see cref="ReplaceStream"/> if the result is smaller, then
    /// <see cref="Release"/> to free the memory.
    /// </remarks>
    private sealed class ImageJob
    {
        private readonly PdfDictionary _image;
        private readonly bool _isJpeg;
        private readonly int _width;
        private readonly int _height;
        private readonly int _colorComponents;
        private readonly double _pageLongEdgeInches;
        private byte[]? _data;

        private ImageJob(PdfDictionary image, bool isJpeg, int width, int height, int colorComponents, double pageLongEdgeInches, int originalLength)
        {
            _image = image;
            _isJpeg = isJpeg;
            _width = width;
            _height = height;
            _colorComponents = colorComponents;
            _pageLongEdgeInches = pageLongEdgeInches;
            OriginalLength = originalLength;
        }

        /// <summary>The size of the image's stream in the file, in bytes.</summary>
        public int OriginalLength { get; }

        /// <summary>The recompressed image, once <see cref="Recompress"/> has succeeded.</summary>
        public EncodedImage? Encoded { get; private set; }

        /// <summary>
        /// Returns a job for the image, or null if it is a kind of image we don't recompress.
        /// </summary>
        public static ImageJob? TryCreate(PdfDictionary image, double pageLongEdgeInches)
        {
            if (image.Stream == null)
                return null;

            // An image mask is a 1-bit stencil, not a picture.
            if (PdfValueReader.ReadBoolean(image, "/ImageMask"))
                return null;

            var width = PdfValueReader.ReadInteger(image, "/Width");
            var height = PdfValueReader.ReadInteger(image, "/Height");
            if (width <= 0 || height <= 0)
                return null;

            if ((long)width * height > MaxDecodedPixels)
            {
                Log.Warning("Leaving a {Width}x{Height} image as-is: over the {Limit}-pixel limit", width, height, MaxDecodedPixels);
                return null;
            }

            var length = image.Stream.Value?.Length ?? 0;
            if (length == 0)
                return null;

            var filter = PdfValueReader.ReadSingleFilter(image);
            if (filter == "/DCTDecode")
                return new ImageJob(image, isJpeg: true, width, height, colorComponents: 0, pageLongEdgeInches, length);

            if (filter != "/FlateDecode")
                return null;

            if (PdfValueReader.ReadInteger(image, "/BitsPerComponent") != 8)
                return null;

            var colorComponents = PdfValueReader.ReadName(image, "/ColorSpace") switch
            {
                "/DeviceRGB" => 3,
                "/DeviceGray" => 1,
                _ => 0,
            };
            if (colorComponents == 0)
                return null;

            return new ImageJob(image, isJpeg: false, width, height, colorComponents, pageLongEdgeInches, length);
        }

        /// <summary>
        /// Estimates the memory recompressing this image needs: the decoded image, plus the
        /// resized image twice (the bitmap and its encoded copy), at 4 bytes per pixel.
        /// </summary>
        public long EstimateMemoryBytes(int targetDpi)
        {
            var longEdge = Math.Max(_width, _height);
            if (longEdge <= 0)
                return 0;

            var scale = (double)TargetLongEdge(targetDpi) / longEdge;
            var targetPixels = (long)Math.Ceiling(_width * scale) * (long)Math.Ceiling(_height * scale);
            return ((long)_width * _height * 4) + (targetPixels * 4 * 2);
        }

        /// <summary>
        /// Reads the image data out of the document. Not thread-safe: see
        /// <see cref="CompressDocumentImages"/>.
        /// </summary>
        public void ReadStream()
        {
            try
            {
                if (_isJpeg)
                {
                    _data = _image.Stream!.Value;
                    return;
                }

                // PDFsharp decompresses without any size limit, so first check that the data
                // isn't larger than the image it describes: one byte per color component per
                // pixel, plus one byte per row for the PNG predictor that may be in use.
                var expectedBytes = (((long)_width * _colorComponents) + 1) * _height;
                var compressed = _image.Stream!.Value;
                if (compressed == null || compressed.Length <= 2 || Zlib.DecompressWithLimit(compressed, expectedBytes, onChunk: null) < 0)
                {
                    Log.Warning("Leaving a {Width}x{Height} image as-is: its stream is larger than the image", _width, _height);
                    _data = null;
                    return;
                }

                // UnfilteredValue decompresses the data and undoes the predictor.
                _data = _image.Stream!.UnfilteredValue;
            }
            catch (Exception ex)
            {
                // Per-item isolation: an image whose data is damaged is left as it is.
                Log.Warning(ex, "Leaving a {Width}x{Height} image as-is: its stream could not be read", _width, _height);
                _data = null;
            }
        }

        /// <summary>
        /// Decodes the image, reduces it to the target resolution and encodes it with
        /// <paramref name="codec"/>. Sets <see cref="Encoded"/> on success.
        /// </summary>
        /// <exception cref="CodecException">The compression method failed.</exception>
        /// <remarks>Failures to decode the image are thrown as they are.</remarks>
        public void Recompress(int targetDpi, double quality, IImageCodec codec)
        {
            if (_data == null)
                return;

            try
            {
                var targetLongEdge = TargetLongEdge(targetDpi);

                using var bitmap = _isJpeg
                    ? DecodeJpeg(_data, targetLongEdge)
                    : SamplesToBitmap(_data, _width, _height, _colorComponents, targetLongEdge);
                if (bitmap == null)
                    return;

                var encoded = codec.Encode(bitmap, quality);
                if (encoded == null || encoded.Data.Length == 0)
                    return;

                Encoded = encoded;
            }
            finally
            {
                _data = null;
            }
        }

        /// <summary>
        /// Puts the recompressed image into the document in place of the original.
        /// </summary>
        /// <remarks>
        /// Every entry that describes the image data is rewritten, and the ones that no longer
        /// apply are removed. A leftover /ColorSpace or /Decode from the original would show the
        /// new image in the wrong colors.
        /// </remarks>
        public void ReplaceStream()
        {
            var encoded = Encoded!;
            var entries = _image.Elements;

            _image.Stream!.Value = encoded.Data;
            entries.SetName("/Filter", encoded.Filter);
            entries.SetInteger("/Width", encoded.Width);
            entries.SetInteger("/Height", encoded.Height);
            entries.SetInteger("/BitsPerComponent", encoded.BitsPerComponent);
            entries.SetName("/ColorSpace", encoded.Components == 1 ? "/DeviceGray" : "/DeviceRGB");
            entries.SetInteger("/Length", encoded.Data.Length);
            entries.Remove("/DecodeParms");
            entries.Remove("/Decode");
            entries.Remove("/ColorTransform");

            if (encoded.Predictor > 0)
            {
                var decodeParameters = new PdfDictionary();
                decodeParameters.Elements.SetInteger("/Predictor", encoded.Predictor);
                decodeParameters.Elements.SetInteger("/Colors", encoded.Components);
                decodeParameters.Elements.SetInteger("/BitsPerComponent", encoded.BitsPerComponent);
                decodeParameters.Elements.SetInteger("/Columns", encoded.Width);
                entries["/DecodeParms"] = decodeParameters;
            }
        }

        /// <summary>
        /// Frees the image data held by this job.
        /// </summary>
        public void Release()
        {
            _data = null;
            Encoded = null;
        }

        /// <summary>
        /// The longest side, in pixels, that the image needs at <paramref name="targetDpi"/> on
        /// its page. Images are never enlarged.
        /// </summary>
        private int TargetLongEdge(int targetDpi)
        {
            var neededPixels = (int)Math.Ceiling(_pageLongEdgeInches * targetDpi);
            return Math.Min(neededPixels, Math.Max(_width, _height));
        }
    }

    /// <summary>
    /// Decodes a JPEG image taken from inside a PDF, reduced so its longest side is at most
    /// <paramref name="maxLongEdge"/> pixels.
    /// </summary>
    /// <remarks>EXIF orientation is ignored, because PDF viewers ignore it too.</remarks>
    private static SoftwareBitmap? DecodeJpeg(byte[] data, int maxLongEdge)
    {
        using var stream = new InMemoryRandomAccessStream();
        Wic.WriteAll(stream, data);
        var decoder = BitmapDecoder.CreateAsync(stream).GetAwaiter().GetResult();
        return DecodeScaled(decoder, maxLongEdge, BitmapAlphaMode.Ignore, ExifOrientationMode.IgnoreExifOrientation);
    }

    /// <summary>
    /// Turns raw 8-bit gray or RGB samples into a bitmap, reduced so its longest side is at
    /// most <paramref name="maxLongEdge"/> pixels.
    /// </summary>
    /// <param name="colorComponents">1 for gray, 3 for RGB.</param>
    /// <returns>Null if the data isn't exactly the size the image should be.</returns>
    /// <remarks>
    /// When reducing, each new pixel is the average of the block of original pixels it covers.
    /// </remarks>
    private static SoftwareBitmap? SamplesToBitmap(byte[] samples, int width, int height, int colorComponents, int maxLongEdge)
    {
        // Data of any other size would come out sheared or garbled.
        if (samples == null || samples.LongLength != (long)width * height * colorComponents)
            return null;

        var newWidth = width;
        var newHeight = height;
        var longEdge = Math.Max(width, height);
        if (maxLongEdge > 0 && longEdge > maxLongEdge)
        {
            var scale = (double)maxLongEdge / longEdge;
            newWidth = Math.Max(1, (int)Math.Round(width * scale));
            newHeight = Math.Max(1, (int)Math.Round(height * scale));
        }

        var bgra = new byte[(long)newWidth * newHeight * 4];
        var sourceRowBytes = (long)width * colorComponents;
        var outputIndex = 0;

        for (var y = 0; y < newHeight; y++)
        {
            // The rows of the original image that this row covers.
            var firstRow = (int)((long)y * height / newHeight);
            var endRow = Math.Max(firstRow + 1, (int)(((long)y + 1) * height / newHeight));

            for (var x = 0; x < newWidth; x++)
            {
                // The columns of the original image that this pixel covers.
                var firstColumn = (int)((long)x * width / newWidth);
                var endColumn = Math.Max(firstColumn + 1, (int)(((long)x + 1) * width / newWidth));

                int red = 0, green = 0, blue = 0, count = 0;
                for (var row = firstRow; row < endRow; row++)
                {
                    var rowStart = row * sourceRowBytes;
                    for (var column = firstColumn; column < endColumn; column++)
                    {
                        var index = rowStart + ((long)column * colorComponents);
                        if (colorComponents == 3)
                        {
                            red += samples[index];
                            green += samples[index + 1];
                            blue += samples[index + 2];
                        }
                        else
                        {
                            var gray = samples[index];
                            red += gray;
                            green += gray;
                            blue += gray;
                        }

                        count++;
                    }
                }

                bgra[outputIndex++] = (byte)(blue / count);
                bgra[outputIndex++] = (byte)(green / count);
                bgra[outputIndex++] = (byte)(red / count);
                bgra[outputIndex++] = 255;
            }
        }

        var bitmap = new SoftwareBitmap(BitmapPixelFormat.Bgra8, newWidth, newHeight, BitmapAlphaMode.Ignore);
        bitmap.CopyFromBuffer(bgra.AsBuffer());
        return bitmap;
    }
}
