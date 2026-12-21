using System;
using System.Buffers;
using System.IO;
using System.IO.Compression;

namespace Gladhen3.Services;

/// <summary>
/// Compresses and decompresses zlib data, the compression PDF calls /FlateDecode.
/// </summary>
/// <remarks>
/// zlib data (RFC 1950) is a 2-byte header, then the compressed data itself (deflate, RFC 1951),
/// then a 4-byte Adler-32 checksum of the uncompressed bytes.
/// </remarks>
internal static class Zlib
{
    /// <summary>
    /// Receives one piece of decompressed data. Pieces arrive in order.
    /// </summary>
    public delegate void ChunkHandler(ReadOnlySpan<byte> chunk);

    /// <summary>
    /// Compresses <paramref name="data"/> as zlib, checksum included, at the highest compression level.
    /// </summary>
    public static byte[] Compress(byte[] data)
    {
        using var output = new MemoryStream();
        using (var zlib = new ZLibStream(output, CompressionLevel.SmallestSize, leaveOpen: true))
        {
            zlib.Write(data, 0, data.Length);
        }

        return output.ToArray();
    }

    /// <summary>
    /// Decompresses zlib data one piece at a time, without holding the whole result in memory.
    /// </summary>
    /// <param name="zlibData">The zlib data. It must be longer than its 2-byte header.</param>
    /// <param name="maxBytes">Stop once the decompressed data is larger than this.</param>
    /// <param name="onChunk">Receives each decompressed piece. Pass null to only measure the size.</param>
    /// <returns>The decompressed size, or -1 if it is larger than <paramref name="maxBytes"/>.</returns>
    /// <exception cref="InvalidDataException">The compressed data is damaged.</exception>
    /// <remarks>
    /// The checksum at the end is not checked, because PDFsharp writes zlib data without one.
    /// The limit matters because a few kilobytes of compressed data can expand to gigabytes.
    /// </remarks>
    public static long DecompressWithLimit(byte[] zlibData, long maxBytes, ChunkHandler? onChunk)
    {
        const int HeaderLength = 2;
        using var input = new MemoryStream(zlibData, HeaderLength, zlibData.Length - HeaderLength, writable: false);
        using var deflate = new DeflateStream(input, CompressionMode.Decompress);

        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            long total = 0;
            int read;
            while ((read = deflate.Read(buffer, 0, buffer.Length)) > 0)
            {
                total += read;
                if (total > maxBytes)
                    return -1;

                onChunk?.Invoke(buffer.AsSpan(0, read));
            }

            return total;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>
    /// Calculates the Adler-32 checksum that belongs at the end of a zlib stream.
    /// </summary>
    /// <param name="zlibData">The zlib data, with or without its checksum.</param>
    /// <param name="maxBytes">Give up if the data decompresses to more than this.</param>
    /// <param name="checksum">The checksum of the decompressed data.</param>
    /// <returns>False if the data decompresses to more than <paramref name="maxBytes"/>.</returns>
    /// <exception cref="InvalidDataException">The compressed data is damaged.</exception>
    public static bool TryCalculateChecksum(byte[] zlibData, long maxBytes, out uint checksum)
    {
        var adler = new Adler32Calculator();
        var length = DecompressWithLimit(zlibData, maxBytes, adler.Add);
        checksum = adler.Checksum;
        return length >= 0;
    }

    /// <summary>
    /// Calculates the Adler-32 checksum of some uncompressed bytes.
    /// </summary>
    public static uint Adler32(byte[] data)
    {
        var adler = new Adler32Calculator();
        adler.Add(data);
        return adler.Checksum;
    }

    /// <summary>
    /// Checks for the 2-byte header that every zlib stream starts with.
    /// </summary>
    public static bool StartsWithHeader(byte[]? data)
    {
        if (data == null || data.Length <= 2)
            return false;

        // The low 4 bits of the first byte are the compression method, and 8 means deflate.
        // The two bytes, read as one 16-bit number, must be divisible by 31.
        var usesDeflate = (data[0] & 0x0F) == 8;
        var headerIsValid = ((data[0] << 8) | data[1]) % 31 == 0;
        return usesDeflate && headerIsValid;
    }

    /// <summary>
    /// Calculates an Adler-32 checksum from data that arrives in pieces.
    /// </summary>
    /// <remarks>
    /// Adler-32 keeps two running sums, A and B, both modulo 65521. Taking the modulo only every
    /// 5552 bytes is faster and still safe: 5552 is the most bytes that can be added before the
    /// sums could overflow 32 bits (the value comes from zlib's own implementation).
    /// </remarks>
    private sealed class Adler32Calculator
    {
        private const uint Modulus = 65521;
        private const int BytesBetweenModulo = 5552;

        private uint _sumA = 1;
        private uint _sumB;

        public uint Checksum => (_sumB << 16) | _sumA;

        public void Add(ReadOnlySpan<byte> data)
        {
            var a = _sumA;
            var b = _sumB;
            var offset = 0;

            while (offset < data.Length)
            {
                var count = Math.Min(BytesBetweenModulo, data.Length - offset);
                for (var i = 0; i < count; i++)
                {
                    a += data[offset + i];
                    b += a;
                }

                a %= Modulus;
                b %= Modulus;
                offset += count;
            }

            _sumA = a;
            _sumB = b;
        }
    }
}
