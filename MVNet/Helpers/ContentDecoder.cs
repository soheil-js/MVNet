using System.IO.Compression;

namespace MVNet
{
    /// <summary>
    /// Decompresses response bodies according to their Content-Encoding.
    /// Shared by every protocol implementation (HTTP/1.1, HTTP/2, ...).
    /// </summary>
    internal static class ContentDecoder
    {
        /// <summary>
        /// Wraps <paramref name="stream"/> in the decompression stream matching <paramref name="contentEncoding"/>.
        /// The stream is rewound first. For encodings that need no decoding the same stream is returned.
        /// </summary>
        public static Stream Decompress(Stream stream, string contentEncoding)
        {
            stream.Seek(0, SeekOrigin.Begin);
            return contentEncoding.ToLowerInvariant() switch
            {
                "gzip" => new GZipStream(stream, CompressionMode.Decompress, false),
                "deflate" => new DeflateStream(stream, CompressionMode.Decompress, false),
                "br" => new BrotliStream(stream, CompressionMode.Decompress, false),
                "utf-8" or "identity" or "" => stream,
                _ => throw new InvalidOperationException($"'{contentEncoding}' not supported encoding format"),
            };
        }
    }
}
