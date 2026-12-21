using Gladhen3.Models;
using PdfSharp.Drawing;
using PdfSharp.Pdf;
using System;
using System.Collections.Generic;
using System.IO;
using Windows.Graphics.Imaging;

namespace Gladhen3.Services;

// Adding pages to the new PDF: image files, blank pages and pages from other PDFs.
// Also page sizes and page rotation.
public static partial class PdfService
{
    /// <summary>
    /// Adds a page showing an image file.
    /// </summary>
    /// <param name="preparedImages">Image files that were already re-encoded, by path.</param>
    /// <param name="rotation">Extra clockwise rotation chosen by the user: 0, 90, 180 or 270.</param>
    /// <returns>True if the image went in already compressed with the chosen method.</returns>
    private static bool AddImagePage(PdfDocument output, string imagePath, Dictionary<string, PreparedImage> preparedImages,
        bool useCustomPageSize, int rotation)
    {
        XImage image;
        MemoryStream? preparedBytes = null;
        var isFinal = false;

        // A re-encoded image was decoded the right way up already. An original file goes in as it
        // is stored, so its EXIF orientation has to be applied here.
        var exif = ExifOrientation.None;
        if (preparedImages.TryGetValue(imagePath, out var prepared) && prepared.Bytes.Length > 0)
        {
            preparedBytes = new MemoryStream(prepared.Bytes, writable: false);
            image = XImage.FromStream(preparedBytes);
            isFinal = prepared.IsFinal;
        }
        else
        {
            image = XImage.FromFile(imagePath);
            exif = ExifOrientation.Read(imagePath);
        }

        try
        {
            var imageWidth = image.PixelWidth;
            var imageHeight = image.PixelHeight;
            var totalRotation = DocumentItem.NormaliseRotation(exif.Rotation + rotation);
            var layout = PageLayout.For(imageWidth, imageHeight, totalRotation, useCustomPageSize);

            var page = output.AddPage();
            layout.ApplySize(page);

            using (var gfx = XGraphics.FromPdfPage(page))
            {
                var (left, top, width, height, _) = layout.FitContent(imageWidth, imageHeight, useCustomPageSize);
                if (exif.Mirrored)
                    gfx.ScaleAtTransform(-1, 1, left + (width / 2), top);

                gfx.DrawImage(image, left, top, width, height);
            }

            layout.ApplyRotation(page);
            return isFinal;
        }
        finally
        {
            image.Dispose();
            preparedBytes?.Dispose();
        }
    }

    /// <summary>
    /// Adds an empty page, the same size and rotation as the page before it.
    /// </summary>
    /// <remarks>
    /// If the user chose a paper size in Settings, the blank page is that size instead. If it is
    /// the first page, it is A4, turned to landscape if the Orientation setting says so.
    /// </remarks>
    /// <param name="rotation">Extra clockwise rotation chosen by the user: 0, 90, 180 or 270.</param>
    private static void AddBlankPage(PdfDocument output, bool useCustomPageSize, int rotation)
    {
        double width, height;
        var totalRotation = rotation;

        if (useCustomPageSize)
        {
            (width, height) = GetPaperSizeInPoints(ChooseLandscape(contentIsLandscape: false));
        }
        else if (output.PageCount > 0)
        {
            var previous = output.Pages[output.PageCount - 1];
            width = previous.Width.Point;
            height = previous.Height.Point;
            totalRotation += GetRotation(previous);
        }
        else
        {
            var (a4Width, a4Height) = PaperSizes.A4;
            (width, height) = ChooseLandscape(contentIsLandscape: false) ? (a4Height, a4Width) : (a4Width, a4Height);
        }

        var page = output.AddPage();
        page.Width = XUnit.FromPoint(width);
        page.Height = XUnit.FromPoint(height);

        totalRotation = DocumentItem.NormaliseRotation(totalRotation);
        if (totalRotation != 0)
            page.Elements.SetInteger("/Rotate", totalRotation);
    }

    /// <summary>
    /// Adds a copy of a page from another PDF.
    /// </summary>
    /// <param name="sourcePath">The file <paramref name="sourcePage"/> comes from.</param>
    /// <param name="pageNumber">The 1-based number of <paramref name="sourcePage"/> in that file.</param>
    /// <param name="rotation">Extra clockwise rotation chosen by the user: 0, 90, 180 or 270.</param>
    /// <param name="formCache">Source files already opened as XPdfForm, by path. See below.</param>
    /// <returns>The new page, and how positions on the source page map onto it.</returns>
    /// <remarks>
    /// <para>
    /// When the page keeps its own size, it is copied as it is: content, links, annotations and
    /// all. Rotating it only changes its /Rotate value.
    /// </para>
    /// <para>
    /// When the user chose a paper size or orientation, the source page is instead drawn, scaled
    /// to fit, onto a new page of that size, using PDFsharp's XPdfForm. Opening an XPdfForm reads
    /// the whole source file, so each file is opened once and kept in
    /// <paramref name="formCache"/>. The page is drawn unrotated, so that positions on it stay in
    /// the source page's own coordinates (which is what bookmarks point at), and the new page's
    /// /Rotate does the rotation.
    /// </para>
    /// </remarks>
    private static ImportedPage AddPdfPage(PdfDocument output, PdfPage sourcePage, bool useCustomPageSize, string sourcePath,
        int pageNumber, int rotation, Dictionary<string, XPdfForm> formCache)
    {
        if (!useCustomPageSize && AppSettings.Current.Orientation == PdfPaperOrientation.Automatic)
        {
            var copy = output.AddPage(sourcePage);
            if (rotation != 0)
                AddRotation(copy, rotation);

            return new ImportedPage(copy, PageTransform.Identity);
        }

        var sourceWidth = sourcePage.Width.Point;
        var sourceHeight = sourcePage.Height.Point;
        var totalRotation = DocumentItem.NormaliseRotation(GetRotation(sourcePage) + rotation);
        var layout = PageLayout.For(sourceWidth, sourceHeight, totalRotation, useCustomPageSize);

        var page = output.AddPage();
        layout.ApplySize(page);

        if (!formCache.TryGetValue(sourcePath, out var form))
        {
            form = XPdfForm.FromFile(sourcePath);
            formCache[sourcePath] = form;
        }

        form.PageNumber = pageNumber;

        var (left, top, width, height, scale) = layout.FitContent(sourceWidth, sourceHeight, useCustomPageSize);
        using (var gfx = XGraphics.FromPdfPage(page))
        {
            gfx.DrawImage(form, left, top, width, height);
        }

        if (GetRotation(sourcePage) != 0)
            RemoveRotationFromDrawnForms(page);

        layout.ApplyRotation(page);

        // The content was scaled and moved, so bookmark positions have to move with it.
        // XGraphics measures from the top of the page and PDF from the bottom, so the vertical
        // offset is flipped.
        return new ImportedPage(page, new PageTransform(scale, left, layout.Height - top - height));
    }

    /// <summary>
    /// Returns a page's /Rotate value: 0, 90, 180 or 270 degrees clockwise.
    /// </summary>
    /// <remarks>
    /// A value that isn't a multiple of 90 is invalid and is treated as 0. /Rotate can be set on a
    /// parent node of the page tree instead of the page itself, but PDFsharp copies it onto each
    /// page when a file is opened, so reading the page's own value is enough.
    /// </remarks>
    private static int GetRotation(PdfPage page)
    {
        var degrees = PdfValueReader.ReadInteger(page, "/Rotate");
        if (degrees % 90 != 0)
            return 0;

        return DocumentItem.NormaliseRotation(degrees);
    }

    /// <summary>
    /// Rotates a page a further <paramref name="degrees"/> clockwise.
    /// </summary>
    private static void AddRotation(PdfPage page, int degrees)
    {
        page.Elements.SetInteger("/Rotate", DocumentItem.NormaliseRotation(GetRotation(page) + degrees));
    }

    /// <summary>
    /// Works around a PDFsharp bug when a rotated source page is drawn with XPdfForm.
    /// </summary>
    /// <remarks>
    /// For a source page with /Rotate, XPdfForm adds the rotation to the form's /Matrix but still
    /// reports the unrotated width and height, so the content is drawn half off the new page.
    /// Removing the /Matrix makes the form match the unrotated page, and the new page's own
    /// /Rotate then rotates the result. The new page holds only the one form just drawn on it,
    /// so nothing else is affected.
    /// </remarks>
    private static void RemoveRotationFromDrawnForms(PdfPage page)
    {
        var xobjects = page.Resources.Elements.GetDictionary("/XObject");
        if (xobjects == null)
            return;

        foreach (var key in xobjects.Elements.Keys)
        {
            if (xobjects.Elements.GetDictionary(key) is { } xobject && PdfValueReader.ReadName(xobject, "/Subtype") == "/Form")
                xobject.Elements.Remove("/Matrix");
        }
    }

    /// <summary>
    /// How a photo's EXIF orientation says it should be shown: mirrored or not, then rotated clockwise.
    /// </summary>
    /// <param name="Rotation">Clockwise rotation in degrees: 0, 90, 180 or 270.</param>
    /// <param name="Mirrored">Whether the image is flipped left to right before rotating.</param>
    private readonly record struct ExifOrientation(int Rotation, bool Mirrored)
    {
        private const string OrientationProperty = "System.Photo.Orientation";

        public static ExifOrientation None => default;

        /// <summary>
        /// Converts the EXIF orientation value (1 to 8) to a rotation and mirroring.
        /// </summary>
        public static ExifOrientation FromTag(ushort tag) => tag switch
        {
            2 => new(0, true),
            3 => new(180, false),
            4 => new(180, true),
            5 => new(270, true),
            6 => new(90, false),
            7 => new(90, true),
            8 => new(270, false),
            _ => None,
        };

        /// <summary>
        /// Reads the EXIF orientation of a JPEG file.
        /// </summary>
        /// <remarks>
        /// Only JPEG files are checked. The other formats that are placed in the PDF without
        /// re-encoding (PNG and BMP) don't have an orientation that WIC reads.
        /// </remarks>
        public static ExifOrientation Read(string path)
        {
            if (Path.GetExtension(path).ToLowerInvariant() is not (".jpg" or ".jpeg"))
                return None;

            using var file = File.OpenRead(path);
            using var stream = file.AsRandomAccessStream();
            var decoder = BitmapDecoder.CreateAsync(stream).GetAwaiter().GetResult();
            var found = decoder.BitmapProperties.GetPropertiesAsync([OrientationProperty]).GetAwaiter().GetResult();

            if (found.TryGetValue(OrientationProperty, out var value) && value.Value is ushort tag)
                return FromTag(tag);

            return None;
        }
    }

    /// <summary>
    /// The size and rotation of a new page, worked out from the content that goes on it.
    /// </summary>
    /// <param name="Width">The page width before rotation, in points (1/72 inch).</param>
    /// <param name="Height">The page height before rotation, in points.</param>
    /// <param name="Rotation">The page's /Rotate value: 0, 90, 180 or 270 degrees clockwise.</param>
    /// <remarks>
    /// <para>
    /// A PDF page has a size and a /Rotate value that tells viewers to show it rotated clockwise.
    /// Content is always drawn on the page as if it weren't rotated.
    /// </para>
    /// <para>
    /// The paper size and orientation are chosen for the page as the user will see it, after
    /// rotation. For a 90 or 270 degree rotation, width and height are then swapped, so that
    /// <see cref="Width"/> and <see cref="Height"/> describe the page before rotation. Content is
    /// drawn on that unrotated page, and /Rotate is set once drawing is finished.
    /// </para>
    /// </remarks>
    private readonly record struct PageLayout(double Width, double Height, int Rotation)
    {
        /// <param name="contentWidth">The content's width before rotation.</param>
        /// <param name="contentHeight">The content's height before rotation.</param>
        /// <param name="rotation">How far the content will be rotated: 0, 90, 180 or 270 degrees clockwise.</param>
        public static PageLayout For(double contentWidth, double contentHeight, int rotation, bool useCustomPageSize)
        {
            var sidewaysRotation = rotation is 90 or 270;
            var (shownWidth, shownHeight) = sidewaysRotation ? (contentHeight, contentWidth) : (contentWidth, contentHeight);

            var contentIsLandscape = shownWidth > shownHeight;
            var pageIsLandscape = ChooseLandscape(contentIsLandscape);

            var (pageWidth, pageHeight) = useCustomPageSize
                ? GetPaperSizeInPoints(pageIsLandscape)
                : FitPageToContent(shownWidth, shownHeight, contentIsLandscape, pageIsLandscape);

            if (sidewaysRotation)
                return new PageLayout(pageHeight, pageWidth, rotation);

            return new PageLayout(pageWidth, pageHeight, rotation);
        }

        public void ApplySize(PdfPage page)
        {
            page.Width = XUnit.FromPoint(Width);
            page.Height = XUnit.FromPoint(Height);
        }

        /// <summary>
        /// Sets the page's /Rotate. Call this only after the content has been drawn, so that
        /// PDFsharp draws on the page while it is still unrotated.
        /// </summary>
        public void ApplyRotation(PdfPage page)
        {
            if (Rotation != 0)
                page.Elements.SetInteger("/Rotate", Rotation);
        }

        /// <summary>
        /// Scales content to fit inside the page margins, keeping its proportions, and centers it.
        /// </summary>
        /// <returns>
        /// Where to draw the content and how big, in XGraphics coordinates (measured from the
        /// top-left corner), and the scale factor used.
        /// </returns>
        /// <remarks>Margins are only used when the user chose a paper size.</remarks>
        public (double Left, double Top, double Width, double Height, double Scale) FitContent(
            double contentWidth, double contentHeight, bool useCustomPageSize)
        {
            var (left, top, right, bottom) = useCustomPageSize ? MarginsBeforeRotation() : (0d, 0d, 0d, 0d);
            var availableWidth = Math.Max(1d, Width - left - right);
            var availableHeight = Math.Max(1d, Height - top - bottom);

            var scale = Math.Min(availableWidth / contentWidth, availableHeight / contentHeight);
            var drawWidth = contentWidth * scale;
            var drawHeight = contentHeight * scale;

            var drawLeft = left + ((availableWidth - drawWidth) / 2d);
            var drawTop = top + ((availableHeight - drawHeight) / 2d);
            return (drawLeft, drawTop, drawWidth, drawHeight, scale);
        }

        /// <summary>
        /// The user's margins, moved to the sides of the unrotated page.
        /// </summary>
        /// <remarks>
        /// The margins in Settings are for the page as the user sees it. When a page is rotated
        /// 90 degrees clockwise, its left side is shown at the top, so it gets the top margin,
        /// and so on for the other sides and rotations.
        /// </remarks>
        private (double Left, double Top, double Right, double Bottom) MarginsBeforeRotation()
        {
            var (left, top, right, bottom) = AppSettings.Current.GetMarginsInPoints();
            return Rotation switch
            {
                90 => (top, right, bottom, left),
                180 => (right, bottom, left, top),
                270 => (bottom, left, top, right),
                _ => (left, top, right, bottom),
            };
        }
    }

    /// <summary>
    /// How positions on a source page map to positions on the new page.
    /// </summary>
    /// <remarks>
    /// Used to move bookmark positions. It is only different from <see cref="Identity"/> when
    /// the source page was drawn at a new size.
    /// </remarks>
    private readonly record struct PageTransform(double Scale, double OffsetX, double OffsetY)
    {
        public static PageTransform Identity => new(1d, 0d, 0d);

        public double MapX(double x) => OffsetX + (x * Scale);

        public double MapY(double y) => OffsetY + (y * Scale);
    }

    /// <summary>
    /// A page added from a source PDF, and how positions on the source page map onto it.
    /// </summary>
    private readonly record struct ImportedPage(PdfPage Page, PageTransform Transform);

    /// <summary>
    /// Decides whether a new page is landscape.
    /// </summary>
    /// <returns>The Orientation setting, or the content's own orientation if the setting is Automatic.</returns>
    private static bool ChooseLandscape(bool contentIsLandscape) => AppSettings.Current.Orientation switch
    {
        PdfPaperOrientation.Portrait => false,
        PdfPaperOrientation.Landscape => true,
        _ => contentIsLandscape,
    };

    /// <summary>
    /// The page size when Paper Size is Automatic: the content's own size, with width and height
    /// swapped if the Orientation setting asks for the other orientation.
    /// </summary>
    private static (double Width, double Height) FitPageToContent(double contentWidth, double contentHeight,
        bool contentIsLandscape, bool pageIsLandscape)
    {
        if (pageIsLandscape == contentIsLandscape)
            return (contentWidth, contentHeight);

        return (contentHeight, contentWidth);
    }

    /// <summary>
    /// The paper size chosen in Settings, in points, turned to landscape if asked.
    /// </summary>
    private static (double Width, double Height) GetPaperSizeInPoints(bool landscape)
    {
        var (width, height) = GetPortraitPaperSize(AppSettings.Current.PaperSize);
        return landscape ? (height, width) : (width, height);
    }

    /// <summary>
    /// The size of a paper size in portrait orientation, in points (1/72 inch).
    /// </summary>
    private static (double Width, double Height) GetPortraitPaperSize(PdfPaperSize size)
    {
        var (width, height) = size switch
        {
            PdfPaperSize.A4 => PaperSizes.A4,
            PdfPaperSize.Letter => PaperSizes.Letter,
            PdfPaperSize.Legal => PaperSizes.Legal,
            PdfPaperSize.A3 => PaperSizes.A3,
            PdfPaperSize.Custom => (AppSettings.Current.GetCustomWidthInPoints(), AppSettings.Current.GetCustomHeightInPoints()),
            _ => PaperSizes.A4,
        };

        // A custom size can be entered wider than it is tall.
        return width > height ? (height, width) : (width, height);
    }

    /// <summary>
    /// The longer side of the paper size chosen in Settings, in inches.
    /// </summary>
    private static double GetPaperLongEdgeInches()
    {
        var (width, height) = GetPortraitPaperSize(AppSettings.Current.PaperSize);
        return Math.Max(width, height) / 72.0;
    }

    /// <summary>
    /// Standard paper sizes in points (1/72 inch). One inch is 25.4 mm.
    /// </summary>
    private static class PaperSizes
    {
        public static readonly (double Width, double Height) A4 = (210.0 * 72.0 / 25.4, 297.0 * 72.0 / 25.4);
        public static readonly (double Width, double Height) Letter = (8.5 * 72.0, 11.0 * 72.0);
        public static readonly (double Width, double Height) Legal = (8.5 * 72.0, 14.0 * 72.0);
        public static readonly (double Width, double Height) A3 = (297.0 * 72.0 / 25.4, 420.0 * 72.0 / 25.4);
    }
}
