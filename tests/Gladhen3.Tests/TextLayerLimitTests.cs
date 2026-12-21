using System;
using System.Text;
using Gladhen3.Services;
using PdfSharp;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Advanced;
using Xunit;

namespace Gladhen3.Tests;

/*
 * Normalize reads a page's text layer through its own decoder, so a few KB
 * of deflate cannot claim gigabytes.  These go through the reader itself,
 * not just the bounded-inflate helper under it.
 */
public sealed class TextLayerLimitTests
{
    private const string Upright = "BT /F1 12 Tf 72 700 Td (Upright) Tj ET\n";

    private static PdfDictionary Stream(PdfDocument doc, string content, bool deflate)
    {
        PdfDictionary dict;
        byte[] bytes;

        bytes = Encoding.ASCII.GetBytes(content);
        dict = new PdfDictionary(doc);
        if (deflate)
        {
            dict.CreateStream(Zlib.Compress(bytes));
            dict.Elements.SetName("/Filter", "/FlateDecode");
        }
        else
        {
            dict.CreateStream(bytes);
        }
        doc.Internals.AddObject(dict);
        return dict;
    }

    private static PdfPage PageWith(PdfDocument doc, string content, bool deflate)
    {
        PdfPage page;

        page = doc.AddPage();
        page.Elements["/Contents"] =
            Stream(doc, content, deflate).Reference;
        return page;
    }

    /* A form drawn "draws" times, its content "padding" spaces long. */
    private static PdfPage PageWithForm(PdfDocument doc, int padding, int draws)
    {
        PdfDictionary form, resources, xobjects;
        StringBuilder calls;
        PdfPage page;
        int i;

        form = Stream(doc, new string(' ', padding) + Upright, true);
        form.Elements.SetName("/Subtype", "/Form");
        xobjects = new PdfDictionary(doc);
        xobjects.Elements["/Fm1"] = form.Reference;
        resources = new PdfDictionary(doc);
        resources.Elements["/XObject"] = xobjects;

        calls = new StringBuilder();
        for (i = 0; i < draws; i++)
            calls.Append("/Fm1 Do\n");

        page = PageWith(doc, calls.ToString(), true);
        page.Elements["/Resources"] = resources;
        return page;
    }

    [Fact]
    public void ReadsDeflatedContent()
    {
        TextLayerReading reading;
        PdfDocument doc;

        doc = new PdfDocument();
        reading = TextLayerOrientation.Read(PageWith(doc, Upright,
            true));
        Assert.Equal(7, reading.ByTurn[0]);
        doc.Dispose();
    }

    [Fact]
    public void ReadsUnfilteredContent()
    {
        TextLayerReading reading;
        PdfDocument doc;

        doc = new PdfDocument();
        reading = TextLayerOrientation.Read(PageWith(doc,
            "BT 0 1 -1 0 72 72 Tm (Side) Tj ET", false));
        Assert.Equal(4, reading.ByTurn[1]);
        doc.Dispose();
    }

    /*
	 * The review's reproduction: 16 MiB of spaces deflate to about 16 KB.
	 * Under a 1 MiB allowance the reader refuses it as unparsable, which
	 * the detector already answers by reading the pixels.
	 */
    [Fact]
    public void RefusesContentPastTheLimit()
    {
        PdfDocument doc;
        PdfPage page;

        doc = new PdfDocument();
        page = PageWith(doc, new string(' ', 16 << 20) + Upright, true);
        Assert.ThrowsAny<PdfSharpException>(() =>
            TextLayerOrientation.Read(page, 1 << 20));
        doc.Dispose();
    }

    /* A small form drawn many times adds up like one large one. */
    [Fact]
    public void RepeatedFormsShareTheLimit()
    {
        TextLayerReading reading;
        PdfDocument doc;

        doc = new PdfDocument();
        reading = TextLayerOrientation.Read(
            PageWithForm(doc, 300 << 10, 2), 1 << 20);
        Assert.Equal(14, reading.ByTurn[0]);

        Assert.ThrowsAny<PdfSharpException>(() =>
            TextLayerOrientation.Read(PageWithForm(doc, 300 << 10, 4),
            1 << 20));
        doc.Dispose();
    }

    /* An array of content streams is joined, and charged as a whole. */
    [Fact]
    public void JoinsContentArrays()
    {
        TextLayerReading reading;
        PdfDocument doc;
        PdfArray parts;
        PdfPage page;

        doc = new PdfDocument();
        page = doc.AddPage();
        parts = new PdfArray(doc);
        parts.Elements.Add(Stream(doc, Upright, true).Reference!);
        parts.Elements.Add(Stream(doc, Upright, false).Reference!);
        page.Elements["/Contents"] = parts;

        reading = TextLayerOrientation.Read(page);
        Assert.Equal(14, reading.ByTurn[0]);
        doc.Dispose();
    }

    // A page whose values have unexpected types: /Rotate written as 90.0, a form /Matrix that
    // contains a name, /Predictor written as 1.0, and /DecodeParms written inline. Reading the
    // direction of the page's text must still work.
    [Fact]
    public void ReadsOddlyTypedNumbers()
    {
        using var doc = new PdfDocument();
        var page = PageWithForm(doc, 0, 1);
        page.Elements["/Rotate"] = new PdfReal(90);
        var form = page.Elements.GetDictionary("/Resources")!.Elements.GetDictionary("/XObject")!.Elements.GetDictionary("/Fm1")!;
        form.Elements["/Matrix"] = new PdfArray(doc, new PdfName("/X"), new PdfInteger(0), new PdfInteger(0),
            new PdfInteger(1), new PdfInteger(0), new PdfInteger(0));
        var parms = new PdfDictionary(doc);
        parms.Elements["/Predictor"] = new PdfReal(1);
        form.Elements["/DecodeParms"] = parms;

        var reading = TextLayerOrientation.Read(page);

        // The text is upright on the page, and the page is displayed rotated 90° clockwise, so
        // rotating it a further 270° makes the text upright again. The broken /Matrix is
        // ignored, as if the form had no /Matrix at all.
        Assert.Equal(7, reading.ByTurn[3]);
    }

    [Fact]
    public void RefusesUnboundedFilters()
    {
        PdfDictionary dict;
        PdfDocument doc;
        PdfPage page;

        doc = new PdfDocument();
        dict = Stream(doc, Upright, false);
        dict.Elements.SetName("/Filter", "/JBIG2Decode");
        page = doc.AddPage();
        page.Elements["/Contents"] = dict.Reference;
        Assert.ThrowsAny<PdfSharpException>(() =>
            TextLayerOrientation.Read(page));
        doc.Dispose();
    }
}
