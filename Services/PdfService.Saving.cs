using PdfSharp.Pdf;
using Serilog;
using System;
using System.Buffers.Binary;
using System.IO;

namespace Gladhen3.Services;

// Writing the finished PDF to disk.
public static partial class PdfService
{
    /// <summary>
    /// Checks, before any work is done, that the output file can be written.
    /// </summary>
    /// <exception cref="PdfOperationException">
    /// The folder doesn't exist, the file is open in another program, or we aren't allowed to write it.
    /// </exception>
    internal static void EnsureFileIsWritable(string filePath)
    {
        if (!File.Exists(filePath))
        {
            var folder = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrEmpty(folder) && !Directory.Exists(folder))
                throw new PdfOperationException(PdfFailureReason.DirectoryNotFound, $"The folder '{folder}' does not exist.") { Path = filePath };

            return;
        }

        try
        {
            // Opening for writing with no sharing fails if another program has the file open.
            using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Write, FileShare.None);
        }
        catch (IOException ex)
        {
            throw new PdfOperationException(PdfFailureReason.FileInUse, $"'{Path.GetFileName(filePath)}' is open in another application.", ex) { Path = filePath };
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new PdfOperationException(PdfFailureReason.AccessDenied, $"'{Path.GetFileName(filePath)}' cannot be written to.", ex) { Path = filePath };
        }
    }

    /// <summary>
    /// Saves the document to a temporary file next to <paramref name="outputPath"/>, then replaces
    /// the output file with it.
    /// </summary>
    /// <remarks>
    /// If saving fails halfway, the original file is left untouched. That matters when the user
    /// saves over the only copy of a PDF. File.Replace also keeps the original file's creation
    /// time and permissions.
    /// </remarks>
    private static void SaveDocument(PdfDocument document, string outputPath)
    {
        AddMissingZlibChecksums(document);

        var fullPath = Path.GetFullPath(outputPath);
        var temporaryPath = Path.Combine(Path.GetDirectoryName(fullPath)!, $".{Path.GetFileName(fullPath)}.{Guid.NewGuid():N}.tmp");

        try
        {
            document.Save(temporaryPath);

            if (File.Exists(fullPath))
                File.Replace(temporaryPath, fullPath, destinationBackupFileName: null, ignoreMetadataErrors: true);
            else
                File.Move(temporaryPath, fullPath);
        }
        catch (IOException ex)
        {
            throw new PdfOperationException(PdfFailureReason.FileInUse, $"'{Path.GetFileName(outputPath)}' could not be written.", ex) { Path = outputPath };
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new PdfOperationException(PdfFailureReason.AccessDenied, $"'{Path.GetFileName(outputPath)}' could not be written.", ex) { Path = outputPath };
        }
        finally
        {
            DeleteTemporaryFile(temporaryPath);
        }
    }

    /// <summary>
    /// Deletes a leftover temporary file. A failure is only logged, so that it doesn't hide the
    /// error that caused the save to fail.
    /// </summary>
    private static void DeleteTemporaryFile(string path)
    {
        if (!File.Exists(path))
            return;

        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warning(ex, "Could not remove the temporary file {Path}", path);
        }
    }

    /// <summary>
    /// Makes sure every zlib-compressed stream in the document ends with its checksum.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Streams hold a PDF's page content, images, fonts and so on, and are usually compressed with
    /// zlib (the PDF name for it is /FlateDecode). Correct zlib data ends with a 4-byte checksum
    /// called Adler-32. PDFsharp 6.2.4 leaves that checksum out of every stream it compresses.
    /// Most viewers don't notice, but strict ones such as SumatraPDF report an error for each stream.
    /// </para>
    /// <para>
    /// So, just before saving, this method:
    /// 1. compresses streams that aren't compressed yet, with the checksum. Otherwise PDFsharp
    ///    would compress them during Save, without it. This is why the documents we save have
    ///    Options.CompressContentStreams turned off.
    /// 2. adds the checksum to zlib streams that are missing it.
    /// Streams with any other filter, or with more than one, are left as they are.
    /// </para>
    /// </remarks>
    private static void AddMissingZlibChecksums(PdfDocument document)
    {
        var compressedCount = 0;
        var fixedCount = 0;

        foreach (var obj in document.Internals.GetAllObjects())
        {
            if (obj is not PdfDictionary dict || dict.Stream == null)
                continue;

            if (!dict.Elements.ContainsKey("/Filter"))
            {
                if (CompressStream(dict))
                    compressedCount++;
            }
            else if (PdfValueReader.ReadSingleFilter(dict) == "/FlateDecode")
            {
                if (AddZlibChecksum(dict))
                    fixedCount++;
            }
        }

        Log.Debug("Before saving: compressed {Compressed} streams, added a checksum to {Fixed}", compressedCount, fixedCount);
    }

    /// <summary>
    /// Compresses an uncompressed stream with zlib, if that makes it smaller.
    /// </summary>
    /// <returns>True if the stream was compressed.</returns>
    private static bool CompressStream(PdfDictionary dict)
    {
        // XMP metadata is normally left uncompressed so that other tools can read it.
        if (PdfValueReader.ReadName(dict, "/Type") == "/Metadata")
            return false;

        var data = dict.Stream!.Value;
        if (data == null || data.Length == 0)
            return false;

        // Very short streams get bigger when compressed, because zlib adds a few bytes of its own.
        var compressed = Zlib.Compress(data);
        if (compressed.Length >= data.Length)
            return false;

        dict.Stream.Value = compressed;
        dict.Elements.SetName("/Filter", "/FlateDecode");
        dict.Elements.SetInteger("/Length", compressed.Length);
        return true;
    }

    /// <summary>
    /// Adds the Adler-32 checksum to the end of a zlib stream if it's missing.
    /// </summary>
    /// <returns>True if the checksum was added.</returns>
    private static bool AddZlibChecksum(PdfDictionary dict)
    {
        var data = dict.Stream!.Value;
        if (!Zlib.StartsWithHeader(data))
            return false;

        // The checksum is calculated from the uncompressed bytes, so the stream has to be
        // decompressed to work it out. The limit stops a small, maliciously crafted stream from
        // making us decompress gigabytes of data.
        uint checksum;
        try
        {
            if (!Zlib.TryCalculateChecksum(data, MaxDecompressedStreamBytes, out checksum))
            {
                Log.Warning("Left a {Length}-byte stream unchanged: it decompresses to more than {Limit} bytes", data.Length, MaxDecompressedStreamBytes);
                return false;
            }
        }
        catch (InvalidDataException ex)
        {
            // The compressed data is damaged. Leave it exactly as it was.
            Log.Debug(ex, "Left a {Length}-byte stream unchanged: its compressed data is damaged", data.Length);
            return false;
        }

        // Streams copied from other PDFs usually have the checksum already.
        if (data.Length >= 6 && BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(data.Length - 4)) == checksum)
            return false;

        var withChecksum = new byte[data.Length + 4];
        data.CopyTo(withChecksum, 0);
        BinaryPrimitives.WriteUInt32BigEndian(withChecksum.AsSpan(data.Length), checksum);

        dict.Stream.Value = withChecksum;
        dict.Elements.SetInteger("/Length", withChecksum.Length);
        return true;
    }
}
