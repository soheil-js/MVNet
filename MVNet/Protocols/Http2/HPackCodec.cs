using System.Text;

namespace MVNet.Protocols.Http2
{
    internal readonly record struct Http2HeaderField(string Name, string Value, bool Sensitive = false);

    /// <summary>
    /// HPACK (RFC 7541) header compression. This is the only place that talks to the hpack library,
    /// the rest of the HTTP/2 implementation works with plain strings. (HTTP/3 uses QPACK instead,
    /// so a future HTTP/3 handler brings its own codec.)
    /// </summary>
    internal sealed class HPackCodec
    {
        private readonly hpack.Encoder encoder;
        private readonly hpack.Decoder decoder;

        public HPackCodec(int decoderTableSize, int maxHeaderListSize)
        {
            // A dynamic table capacity of 0 makes the encoder use only the HPACK static table.
            // MVNet opens one connection per request, so a dynamic table would never pay off, and this way
            // the request does not depend on the server's SETTINGS_HEADER_TABLE_SIZE (which we may not have
            // received yet when the request is sent).
            encoder = new hpack.Encoder(0);
            decoder = new hpack.Decoder(maxHeaderListSize, decoderTableSize);
        }

        /// <summary>
        /// Encodes a complete header block.
        /// </summary>
        public byte[] Encode(IEnumerable<Http2HeaderField> headers)
        {
            using var memory = new MemoryStream();
            using (var writer = new BinaryWriter(memory, Encoding.UTF8, leaveOpen: true))
            {
                foreach (var header in headers)
                {
                    encoder.EncodeHeader(writer,
                        Encoding.UTF8.GetBytes(header.Name),
                        Encoding.UTF8.GetBytes(header.Value),
                        header.Sensitive);
                }
            }

            return memory.ToArray();
        }

        /// <summary>
        /// Decodes a complete header block (HEADERS + CONTINUATION fragments already joined).
        /// Every block must be decoded, in order, even if it is not used, to keep the dynamic table in sync.
        /// </summary>
        public List<KeyValuePair<string, string>> Decode(byte[] headerBlock)
        {
            var listener = new Listener();

            try
            {
                using var reader = new BinaryReader(new MemoryStream(headerBlock));
                decoder.Decode(reader, listener);

                if (decoder.EndHeaderBlock())
                {
                    throw new Http2Exception(Http2ErrorCode.InternalError,
                        "The response headers are larger than Http2Options.MaxHeaderListSize.");
                }
            }
            catch (Http2Exception)
            {
                throw;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw new Http2Exception(Http2ErrorCode.CompressionError, "Failed to decode the response headers.", ex);
            }

            return listener.Fields;
        }

        private sealed class Listener : hpack.IHeaderListener
        {
            public List<KeyValuePair<string, string>> Fields { get; } = new();

            public void AddHeader(byte[] name, byte[] value, bool sensitive)
                => Fields.Add(new KeyValuePair<string, string>(Encoding.UTF8.GetString(name), Encoding.UTF8.GetString(value)));
        }
    }
}
