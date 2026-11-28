using System;
using System.Buffers;
using System.IO;
using MVNet.Protocols.Http1;

namespace MVNet
{
    /// <summary>
    /// Decodes a chunked transfer coded body (RFC 9112 section 7.1) incrementally.
    /// <para>
    /// The decoder is a resumable state machine: <see cref="Decode"/> consumes as much of the supplied sequence as
    /// it can and returns when it needs more bytes, so a body with any number of chunks is decoded with one stack
    /// frame (the previous implementation recursed once per chunk). Chunk sizes are parsed with explicit overflow
    /// checks, every size is validated before it is used to slice the buffer, and the trailer section is consumed
    /// up to and including its terminating empty line so the connection is left exactly at a message boundary.
    /// </para>
    /// </summary>
    internal sealed class ChunkedDecoderOptimized : IDisposable
    {
        /// <summary>
        /// The largest single chunk that is accepted. A chunk is copied into memory, and the buffer arithmetic that
        /// follows works on <see cref="int"/>, so a size that does not fit would be converted with an overflow.
        /// </summary>
        internal const int MaxChunkSize = 1 << 30;

        /// <summary>
        /// The largest chunk size line that is accepted, so a malformed stream cannot grow the read buffer forever
        /// while the decoder waits for a line terminator.
        /// </summary>
        private const int MaxLineLength = 8 * 1024;

        private enum State
        {
            Size,
            Data,
            DataCrlf,
            Trailers,
            Finished
        }

        private State state = State.Size;
        private int remaining;

        /// <inheritdoc/>
        public Stream DecodedStream { get; } = new MemoryStream(1024);

        /// <summary>
        /// True once the terminating zero sized chunk and the trailer section were consumed.
        /// </summary>
        public bool Finished => state == State.Finished;

        /// <summary>
        /// Consumes as much of <paramref name="buff"/> as possible, advancing it past the consumed bytes.
        /// </summary>
        internal void Decode(ref ReadOnlySequence<byte> buff)
        {
            while (true)
            {
                switch (state)
                {
                    case State.Size:
                    {
                        if (!TryReadLine(ref buff, out var line))
                        {
                            return;
                        }

                        remaining = ParseChunkSize(line);
                        state = remaining == 0 ? State.Trailers : State.Data;
                        break;
                    }

                    case State.Data:
                    {
                        if (buff.Length == 0)
                        {
                            return;
                        }

                        int take = (int)Math.Min(remaining, buff.Length);

                        WriteBody(buff.Slice(0, take));
                        buff = buff.Slice(take);
                        remaining -= take;

                        if (remaining == 0)
                        {
                            state = State.DataCrlf;
                        }

                        break;
                    }

                    case State.DataCrlf:
                    {
                        if (buff.Length < 2)
                        {
                            return;
                        }

                        if (!IsCrlf(buff))
                        {
                            throw new Http1ProtocolException("A chunk was not terminated by CRLF.");
                        }

                        buff = buff.Slice(2);
                        state = State.Size;
                        break;
                    }

                    case State.Trailers:
                    {
                        while (TryReadLine(ref buff, out var trailer))
                        {
                            if (trailer.Length == 0)
                            {
                                state = State.Finished;
                                return;
                            }

                            ValidateTrailerField(trailer);
                        }

                        return; // the trailer section is not complete yet
                    }

                    default:
                        return; // finished
                }
            }
        }

        /// <summary>
        /// Reads a line terminated by CRLF. Returns false when the terminator was not received yet.
        /// </summary>
        private static bool TryReadLine(ref ReadOnlySequence<byte> buff, out ReadOnlySequence<byte> line)
        {
            var reader = new SequenceReader<byte>(buff);

            if (!reader.TryReadTo(out ReadOnlySequence<byte> raw, (byte)'\n', advancePastDelimiter: true))
            {
                if (buff.Length > MaxLineLength)
                {
                    throw new Http1ProtocolException("A chunk framing line is longer than the protocol allows.");
                }

                line = default;
                return false;
            }

            if (raw.Length == 0 || GetLastByte(raw) != (byte)'\r')
            {
                throw new Http1ProtocolException("A chunk framing line is not terminated by CRLF.");
            }

            line = raw.Slice(0, raw.Length - 1);
            buff = buff.Slice(reader.Position);
            return true;
        }

        /// <summary>
        /// Parses <c>chunk-size [ chunk-ext ]</c>. The extensions are not interpreted, only skipped.
        /// </summary>
        private static int ParseChunkSize(in ReadOnlySequence<byte> line)
        {
            int size = 0;
            int digits = 0;

            foreach (var memory in line)
            {
                var span = memory.Span;

                for (int i = 0; i < span.Length; i++)
                {
                    byte current = span[i];

                    if (current == (byte)';')
                    {
                        // Everything after the semicolon is a chunk extension and does not influence framing.
                        if (digits == 0)
                        {
                            throw new Http1ProtocolException("A chunk size is missing before its extension.");
                        }

                        return size;
                    }

                    int digit = HexValue(current);

                    if (digit < 0)
                    {
                        throw new Http1ProtocolException(
                            $"A chunk size contains the invalid character 0x{current:X2}.");
                    }

                    // Reject before the multiplication can overflow, and reject sizes that the framing arithmetic
                    // below cannot represent.
                    if (size > (MaxChunkSize - digit) / 16)
                    {
                        throw new Http1ProtocolException($"A chunk size exceeds the {MaxChunkSize} byte limit.");
                    }

                    size = size * 16 + digit;
                    digits++;
                }
            }

            if (digits == 0)
            {
                throw new Http1ProtocolException("A chunk size is missing.");
            }

            return size;
        }

        private static void ValidateTrailerField(in ReadOnlySequence<byte> trailer)
        {
            var position = trailer.PositionOf((byte)':');

            // A trailer needs a name before the colon: "name: value".
            if (position is null || trailer.Slice(0, position.Value).Length == 0)
            {
                throw new Http1ProtocolException("A chunked trailer field is not of the form name: value.");
            }
        }

        private static int HexValue(byte value)
        {
            if (value >= (byte)'0' && value <= (byte)'9')
            {
                return value - '0';
            }

            if (value >= (byte)'a' && value <= (byte)'f')
            {
                return value - 'a' + 10;
            }

            if (value >= (byte)'A' && value <= (byte)'F')
            {
                return value - 'A' + 10;
            }

            return -1;
        }

        private static bool IsCrlf(in ReadOnlySequence<byte> buff)
        {
            Span<byte> pair = stackalloc byte[2];
            buff.Slice(0, 2).CopyTo(pair);

            return pair[0] == (byte)'\r' && pair[1] == (byte)'\n';
        }

        private static byte GetLastByte(in ReadOnlySequence<byte> sequence)
        {
            byte last = 0;
            var position = sequence.Start;

            while (sequence.TryGet(ref position, out var memory))
            {
                if (memory.Length > 0)
                {
                    last = memory.Span[^1];
                }
            }

            return last;
        }

        private void WriteBody(in ReadOnlySequence<byte> data)
        {
            foreach (var memory in data)
            {
                DecodedStream.Write(memory.Span);
            }
        }

        public void Dispose() => DecodedStream?.Dispose();
    }
}
