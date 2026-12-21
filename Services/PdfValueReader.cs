using PdfSharp.Pdf;
using PdfSharp.Pdf.Advanced;
using System;

namespace Gladhen3.Services;

/// <summary>
/// Reads values from PDF dictionaries without throwing exceptions.
/// </summary>
/// <remarks>
/// PDF files made by other programs don't always store values the way the PDF specification says.
/// For example, a page's rotation should be a whole number such as 90, but some programs write 90.0.
/// PDFsharp's own getters (GetName, GetInteger, GetBoolean and so on) throw an exception when a value
/// has an unexpected type, and that exception would stop the whole operation, such as saving the
/// PDF. These methods return null or a default value instead.
/// </remarks>
internal static class PdfValueReader
{
    /// <summary>
    /// Returns the value stored under <paramref name="key"/>, or null if there is none.
    /// </summary>
    /// <remarks>
    /// A value can be written directly in the dictionary, or stored elsewhere in the file with a
    /// reference to it. This follows the reference. It doesn't use PDFsharp's GetValue, because
    /// GetValue can throw a NullReferenceException when the value is a dictionary written inline,
    /// for example <c>/DecodeParms &lt;&lt; /Predictor 12 &gt;&gt;</c>.
    /// </remarks>
    public static PdfItem? ReadValue(PdfDictionary dict, string key)
    {
        return FollowReference(dict.Elements[key]);
    }

    /// <summary>
    /// Returns a name value such as "/FlateDecode", or null if the value is missing or isn't a name.
    /// </summary>
    public static string? ReadName(PdfDictionary dict, string key)
    {
        return NameOf(ReadValue(dict, key));
    }

    /// <summary>
    /// Returns a whole number, or <paramref name="fallback"/> if the value is missing or isn't a number.
    /// </summary>
    /// <remarks>
    /// A decimal number such as 90.0 is rounded to the nearest whole number.
    /// </remarks>
    public static int ReadInteger(PdfDictionary dict, string key, int fallback = 0)
    {
        var number = ToNumber(ReadValue(dict, key));
        if (number == null)
            return fallback;

        var rounded = Math.Round(number.Value);
        if (rounded < int.MinValue || rounded > int.MaxValue)
            return fallback;

        return (int)rounded;
    }

    /// <summary>
    /// Returns true only if the value is the PDF boolean <c>true</c>.
    /// </summary>
    public static bool ReadBoolean(PdfDictionary dict, string key)
    {
        return ReadValue(dict, key) switch
        {
            PdfBoolean flag => flag.Value,
            PdfBooleanObject flag => flag.Value,
            _ => false,
        };
    }

    /// <summary>
    /// Returns the number a PDF value holds, or null if it isn't a number.
    /// </summary>
    /// <remarks>
    /// Use this for numbers inside an array, such as the six numbers of a /Matrix.
    /// </remarks>
    public static double? ToNumber(PdfItem? item)
    {
        double value = FollowReference(item) switch
        {
            PdfInteger number => number.Value,
            PdfLongInteger number => number.Value,
            PdfReal number => number.Value,
            PdfIntegerObject number => number.Value,
            PdfLongIntegerObject number => number.Value,
            PdfRealObject number => number.Value,
            _ => double.NaN,
        };

        if (!double.IsFinite(value))
            return null;

        return value;
    }

    /// <summary>
    /// Returns a stream's filter, such as "/FlateDecode", when the stream has exactly one.
    /// </summary>
    /// <remarks>
    /// The filter says how a stream's bytes are compressed or encoded. /Filter can be a single name
    /// or an array of names, and some programs write a single filter as an array with one name in
    /// it. Both forms mean the same thing. Returns null when there is no filter, more than one, or
    /// the value isn't a name.
    /// </remarks>
    public static string? ReadSingleFilter(PdfDictionary stream)
    {
        var filter = ReadValue(stream, "/Filter");

        if (filter is PdfArray { Elements.Count: 1 } array)
            filter = FollowReference(array.Elements[0]);

        return NameOf(filter);
    }

    private static PdfItem? FollowReference(PdfItem? item)
    {
        if (item is PdfReference reference)
            return reference.Value;

        return item;
    }

    private static string? NameOf(PdfItem? item)
    {
        return item switch
        {
            PdfName name => name.Value,
            PdfNameObject name => name.Value,
            _ => null,
        };
    }
}
