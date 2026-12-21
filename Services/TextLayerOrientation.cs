using PdfSharp.Pdf;
using PdfSharp.Pdf.Advanced;
using PdfSharp.Pdf.Content;
using PdfSharp.Pdf.Content.Objects;
using PdfSharp.Pdf.Filters;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Gladhen3.Services;

/// <summary>Which way a PDF page's text runs, as its content stream draws it.</summary>
internal sealed class TextLayerReading
{
    /// <summary>Character counts by the clockwise turn that would make them upright (index 0 = already upright).</summary>
    public double[] ByTurn { get; } = new double[4];

    /// <summary>Invisible characters, i.e. an OCR layer over a scan.</summary>
    public double Invisible { get; set; }

    /// <summary>Share of the page area covered by images; overlaps count twice.</summary>
    public double ImageCoverage { get; set; }

    public double Total => ByTurn.Sum();

    /// <summary>The turn that most of the text asks for, if enough of it agrees.</summary>
    /// <returns>Null when there are fewer than <paramref name="minimum"/> characters or no clear majority.</returns>
    public int? Turn(double minimum)
    {
        var total = Total;
        if (total < minimum) return null;

        var best = Array.IndexOf(ByTurn, ByTurn.Max());
        return ByTurn[best] >= total * MajorityShare ? best * 90 : null;
    }

    /// <summary>Body text dominates; rotated headings, margin notes and labels never make a majority.</summary>
    private const double MajorityShare = 0.8;
}

/// <summary>Reads text direction from a page's content stream, via each text matrix's baseline.</summary>
/// <remarks>Exact for born-digital or OCR'd pages; blind to outlined text or scans without a text layer.</remarks>
internal static class TextLayerOrientation
{
    /// <summary>Form XObjects nest; a malformed file can make them nest forever.</summary>
    private const int MaxFormDepth = 12;

    /// <summary>How far a baseline may lean from a quarter turn and still count; a 45° watermark counts as none.</summary>
    private const double QuarterTolerance = 25;

    /// <summary>Decoded content one page may have, its forms included, each time one is drawn.</summary>
    /// <remarks>
    /// PDFsharp inflates without a limit, and a few KB of deflate can claim gigabytes. The parsed
    /// operators take several times the bytes, so this stays well under what a lane can hold;
    /// a page past it has its pixels read instead.
    /// </remarks>
    internal const long MaxContentBytes = 32L * 1024 * 1024;

    /// <exception cref="PdfSharpException">The content cannot be parsed, or decodes past <see cref="MaxContentBytes"/>.</exception>
    public static TextLayerReading Read(PdfPage page) => Read(page, MaxContentBytes);

    /// <inheritdoc cref="Read(PdfPage)"/>
    internal static TextLayerReading Read(PdfPage page, long contentLimit)
    {
        ArgumentNullException.ThrowIfNull(page);

        var reading = new TextLayerReading();
        var rotate = PdfValueReader.ReadInteger(page, "/Rotate");
        var walker = new Walker(reading, rotate % 90 == 0 ? Models.DocumentItem.NormaliseRotation(rotate) : 0, PageArea(page), contentLimit);
        walker.Walk(ContentReader.ReadContent(walker.PageContent(page)), page.Elements.GetDictionary("/Resources") ?? page.Resources, Matrix.Identity, 0);
        return reading;
    }

    private static double PageArea(PdfPage page)
    {
        var area = page.Width.Point * page.Height.Point;
        return area > 0 ? area : 612d * 792d;
    }

    /// <summary>The linear part of a PDF matrix, [a b c d]; translation never changes a direction.</summary>
    /// <remarks>Row vectors, as PDF writes them: a point maps as [x y] × M.</remarks>
    private readonly record struct Matrix(double A, double B, double C, double D)
    {
        public static Matrix Identity => new(1, 0, 0, 1);

        /// <summary>This, then <paramref name="next"/>.</summary>
        public Matrix Then(Matrix next) => new(
            (A * next.A) + (B * next.C), (A * next.B) + (B * next.D),
            (C * next.A) + (D * next.C), (C * next.B) + (D * next.D));

        public double Area => Math.Abs((A * D) - (B * C));
    }

    /// <summary>The graphics state that matters here, saved by q and restored by Q.</summary>
    private struct State
    {
        public Matrix Ctm;
        public double FontSize;
        public double HorizontalScale;
        public int RenderMode;
    }

    private sealed class Walker(TextLayerReading reading, int pageRotate, double pageArea, long contentLimit)
    {
        private readonly long _limit = contentLimit;

        /// <summary>Decoded bytes still allowed for this page.</summary>
        private long _left = contentLimit;

        /// <summary>The page's content streams, decoded and joined as one.</summary>
        public byte[] PageContent(PdfPage page)
        {
            // Raw, not GetValue: that would coerce a lone stream into PDFsharp's PdfContents.
            var contents = page.Elements["/Contents"] is PdfReference reference ? reference.Value : page.Elements["/Contents"];
            if (contents is PdfArray parts)
            {
                using var joined = new MemoryStream();
                for (var i = 0; i < parts.Elements.Count; i++)
                {
                    if (parts.Elements.GetDictionary(i) is not { } part) continue;
                    joined.Write(Decode(part));
                    // Streams may split anywhere between tokens, never inside one.
                    joined.WriteByte((byte)'\n');
                }
                return joined.ToArray();
            }

            return contents is PdfDictionary single ? Decode(single) : [];
        }

        /// <summary>A content stream's bytes through its filters, charged to this page's allowance.</summary>
        /// <exception cref="ContentReaderException">It decodes past the allowance, or uses a filter that cannot be bounded.</exception>
        public byte[] Decode(PdfDictionary dict)
        {
            var data = dict.Stream?.Value ?? [];
            var filters = PdfValueReader.ReadValue(dict, "/Filter") switch
            {
                PdfArray chain => chain.Elements.Select(e => e is PdfName name ? name.Value : string.Empty).ToArray(),
                PdfName name => [name.Value],
                null => [],
                _ => [string.Empty]
            };

            foreach (var filter in filters)
            {
                data = filter switch
                {
                    "/FlateDecode" or "/Fl" when !HasPredictor(dict) => Inflate(data),
                    // These only shrink.
                    "/ASCIIHexDecode" or "/AHx" or "/ASCII85Decode" or "/A85" => Filtering.Decode(data, filter)
                        ?? throw new ContentReaderException($"Content stream is not valid {filter}."),
                    // Bounded by their worst case: a 12-bit code yields at most 4096 bytes, a run 128.
                    "/LZWDecode" or "/LZW" when Fits(data.LongLength * 4096 * 8 / 9) => Filtering.Decode(data, filter)
                        ?? throw new ContentReaderException($"Content stream is not valid {filter}."),
                    "/RunLengthDecode" or "/RL" when Fits(data.LongLength * 64) => Filtering.Decode(data, filter)
                        ?? throw new ContentReaderException($"Content stream is not valid {filter}."),
                    _ => throw new ContentReaderException($"Content stream filter '{filter}' is not read for orientation.")
                };
            }

            Charge(data.LongLength);
            return data;
        }

        private byte[] Inflate(byte[] zlib)
        {
            if (zlib.Length <= 2) return [];

            using var inflated = new MemoryStream();
            long length;
            try
            {
                length = Zlib.DecompressWithLimit(zlib, _left, chunk => inflated.Write(chunk));
            }
            catch (InvalidDataException ex)
            {
                throw new ContentReaderException("Content stream is not valid deflate data.", ex);
            }

            if (length < 0) throw TooLarge();
            return inflated.ToArray();
        }

        /// <summary>Content streams almost never use a predictor; one that does has its pixels read instead.</summary>
        private static bool HasPredictor(PdfDictionary dict) => PdfValueReader.ReadValue(dict, "/DecodeParms") switch
        {
            PdfDictionary parms => PdfValueReader.ReadInteger(parms, "/Predictor") > 1,
            PdfArray chain => chain.Elements.Any(e => (e is PdfReference r ? r.Value : e) is PdfDictionary p && PdfValueReader.ReadInteger(p, "/Predictor") > 1),
            _ => false
        };

        private bool Fits(long bytes) => bytes <= _left;

        private void Charge(long bytes)
        {
            if (bytes > _left) throw TooLarge();
            _left -= bytes;
        }

        private ContentReaderException TooLarge()
            => new($"Page content decodes past {_limit} bytes; its text layer is not read.");

        public void Walk(CSequence content, PdfDictionary? resources, Matrix ctm, int depth)
        {
            var state = new State { Ctm = ctm, FontSize = 1, HorizontalScale = 1 };
            var saved = new Stack<State>();
            var textMatrix = Matrix.Identity;

            foreach (var op in Operators(content))
            {
                var operands = op.Operands;
                switch (op.Name)
                {
                    case "q":
                        saved.Push(state);
                        break;
                    case "Q":
                        if (saved.Count > 0) state = saved.Pop();
                        break;
                    case "cm" when operands.Count >= 4:
                        state.Ctm = MatrixOf(operands).Then(state.Ctm);
                        break;
                    case "BT":
                        textMatrix = Matrix.Identity;
                        break;
                    case "Tm" when operands.Count >= 4:
                        textMatrix = MatrixOf(operands);
                        break;
                    case "Tf" when operands.Count >= 2:
                        state.FontSize = Number(operands[1]);
                        break;
                    case "Tz" when operands.Count >= 1:
                        state.HorizontalScale = Number(operands[0]) / 100d;
                        break;
                    case "Tr" when operands.Count >= 1:
                        state.RenderMode = (int)Number(operands[0]);
                        break;
                    case "Tj" or "'" when operands.Count >= 1:
                        Show(Characters(operands[^1]), state, textMatrix);
                        break;
                    case "\"" when operands.Count >= 3:
                        Show(Characters(operands[2]), state, textMatrix);
                        break;
                    case "TJ" when operands.Count >= 1:
                        Show(Characters(operands[0]), state, textMatrix);
                        break;
                    case "Do" when operands.Count >= 1 && operands[0] is CName name:
                        Draw(name.Name, resources, state.Ctm, depth);
                        break;
                    case "EI":
                        // An inline image is drawn into the unit square, like any other.
                        reading.ImageCoverage += state.Ctm.Area / pageArea;
                        break;
                }
            }
        }

        /// <summary>Counts the characters under the turn that would make them upright.</summary>
        /// <remarks>
        /// The text rendering matrix's first row is the glyph x axis, which answers this for both
        /// horizontal and vertical writing; the page's /Rotate is applied on top.
        /// </remarks>
        private void Show(int characters, State state, Matrix textMatrix)
        {
            if (characters == 0) return;

            var glyph = new Matrix(state.FontSize * state.HorizontalScale, 0, 0, state.FontSize).Then(textMatrix).Then(state.Ctm);
            if (glyph.A == 0 && glyph.B == 0) return;

            var degrees = Math.Atan2(glyph.B, glyph.A) * 180 / Math.PI;
            var quarters = (int)Math.Round(degrees / 90);
            if (Math.Abs(degrees - (quarters * 90)) > QuarterTolerance) return;

            // Counter-clockwise on the page, less the clockwise turn it is shown with.
            var turn = Models.DocumentItem.NormaliseRotation((quarters * 90) - pageRotate);
            reading.ByTurn[turn / 90] += characters;
            if (state.RenderMode is 3 or 7) reading.Invisible += characters;
        }

        private void Draw(string name, PdfDictionary? resources, Matrix ctm, int depth)
        {
            if (resources?.Elements.GetDictionary("/XObject")?.Elements.GetDictionary(name) is not { } xobject) return;

            switch (PdfValueReader.ReadName(xobject, "/Subtype"))
            {
                case "/Image":
                    reading.ImageCoverage += ctm.Area / pageArea;
                    break;

                case "/Form" when depth < MaxFormDepth && xobject.Stream != null:
                    // A form without resources of its own uses its parent's.
                    Walk(ContentReader.ReadContent(Decode(xobject)),
                        xobject.Elements.GetDictionary("/Resources") ?? resources,
                        FormMatrix(xobject).Then(ctm),
                        depth + 1);
                    break;
            }
        }

        /// <summary>
        /// Returns the rotation and scaling part of a form's /Matrix.
        /// </summary>
        /// <remarks>
        /// A /Matrix has six numbers. Only the first four matter here, because the last two only
        /// move the form and don't change which way its text runs. If the matrix is missing or
        /// contains something other than numbers, this returns the identity matrix (no change).
        /// </remarks>
        private static Matrix FormMatrix(PdfDictionary form)
        {
            var array = form.Elements.GetArray("/Matrix");
            if (array == null || array.Elements.Count < 4)
                return Matrix.Identity;

            var values = new double[4];
            for (var i = 0; i < values.Length; i++)
            {
                var value = PdfValueReader.ToNumber(array.Elements[i]);
                if (value == null)
                    return Matrix.Identity;

                values[i] = value.Value;
            }

            return new Matrix(values[0], values[1], values[2], values[3]);
        }
    }

    /// <summary>Every operator in order, including any the parser grouped into nested sequences.</summary>
    private static IEnumerable<COperator> Operators(CSequence sequence)
    {
        foreach (var item in sequence)
        {
            if (item is COperator op)
            {
                yield return op;
            }
            else if (item is CSequence nested and not CArray)
            {
                foreach (var inner in Operators(nested)) yield return inner;
            }
        }
    }

    private static Matrix MatrixOf(CSequence operands)
        => new(Number(operands[0]), Number(operands[1]), Number(operands[2]), Number(operands[3]));

    private static double Number(CObject value) => value switch
    {
        CInteger integer => integer.Value,
        CReal real => real.Value,
        _ => 0
    };

    /// <summary>Character codes shown by a string or TJ array.</summary>
    /// <remarks>Counts bytes, so two-byte CID fonts count double; that only scales the page total.</remarks>
    private static int Characters(CObject shown) => shown switch
    {
        CString text => text.Value.Length,
        CArray parts => parts.OfType<CString>().Sum(part => part.Value.Length),
        _ => 0
    };
}
