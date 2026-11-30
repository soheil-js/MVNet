using System.Buffers.Binary;
using MVNet.Transport;

namespace MVNet.Protocols.Http2
{
    internal enum Http2FrameType : byte
    {
        Data = 0x0,
        Headers = 0x1,
        Priority = 0x2,
        RstStream = 0x3,
        Settings = 0x4,
        PushPromise = 0x5,
        Ping = 0x6,
        GoAway = 0x7,
        WindowUpdate = 0x8,
        Continuation = 0x9
    }

    [Flags]
    internal enum Http2FrameFlags : byte
    {
        None = 0x0,
        Ack = 0x1,          // SETTINGS, PING
        EndStream = 0x1,    // DATA, HEADERS
        EndHeaders = 0x4,   // HEADERS, CONTINUATION
        Padded = 0x8,       // DATA, HEADERS
        Priority = 0x20     // HEADERS
    }

    internal enum Http2SettingId : ushort
    {
        HeaderTableSize = 0x1,
        EnablePush = 0x2,
        MaxConcurrentStreams = 0x3,
        InitialWindowSize = 0x4,
        MaxFrameSize = 0x5,
        MaxHeaderListSize = 0x6
    }

    internal readonly struct Http2Frame
    {
        public Http2FrameType Type { get; }
        public Http2FrameFlags Flags { get; }
        public int StreamId { get; }
        public byte[] Payload { get; }

        public Http2Frame(Http2FrameType type, Http2FrameFlags flags, int streamId, byte[] payload)
        {
            Type = type;
            Flags = flags;
            StreamId = streamId;
            Payload = payload;
        }

        public bool Has(Http2FrameFlags flag) => (Flags & flag) == flag;
    }

    /// <summary>
    /// Reads frames from the connection (RFC 9113, section 4.1).
    /// It reads through a <see cref="TransportLease"/> that the connection-level reader loop holds for its whole
    /// lifetime, so no other component can consume bytes in the middle of a frame.
    /// </summary>
    internal sealed class Http2FrameReader
    {
        public const int HeaderLength = 9;

        private readonly TransportLease lease;
        private readonly Action? onProgress;
        private readonly byte[] header = new byte[HeaderLength];

        /// <param name="lease">The read lease the connection-level reader holds for its whole lifetime.</param>
        /// <param name="onProgress">
        /// Called after every successful read, i.e. whenever the server made progress on the connection. It is what
        /// lets the requests on a stalled connection notice that no bytes arrived, without turning their inactivity
        /// timeout into a deadline for the whole response.
        /// </param>
        public Http2FrameReader(TransportLease lease, Action? onProgress = null)
        {
            this.lease = lease;
            this.onProgress = onProgress;
        }

        /// <summary>
        /// Fills <paramref name="buffer"/> and reports progress after <b>every</b> read that returned bytes, not only
        /// when the whole piece arrived. The inactivity timeout of the requests is driven by this callback, so a large
        /// frame that arrives slowly but steadily (a throttled link) must keep it alive instead of being mistaken for
        /// a peer that stopped talking.
        /// </summary>
        private async ValueTask ReadFullyAsync(Memory<byte> buffer, CancellationToken cancellationToken)
        {
            while (buffer.Length > 0)
            {
                int read = await lease.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);

                if (read == 0)
                {
                    throw new EndOfStreamException("The connection was closed in the middle of an operation.");
                }

                onProgress?.Invoke();
                buffer = buffer.Slice(read);
            }
        }

        public async ValueTask<Http2Frame> ReadAsync(int maxPayloadLength, CancellationToken cancellationToken)
        {
            await ReadFullyAsync(header.AsMemory(), cancellationToken).ConfigureAwait(false);

            int length = (header[0] << 16) | (header[1] << 8) | header[2];
            var type = (Http2FrameType)header[3];
            var flags = (Http2FrameFlags)header[4];
            int streamId = (int)(BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(5)) & 0x7FFFFFFF);

            if (length > maxPayloadLength)
            {
                throw new Http2Exception(Http2ErrorCode.FrameSizeError,
                    $"The server sent a {length} byte frame but the maximum is {maxPayloadLength}.");
            }

            var payload = length == 0 ? Array.Empty<byte>() : new byte[length];
            if (length > 0)
            {
                await ReadFullyAsync(payload.AsMemory(), cancellationToken).ConfigureAwait(false);
            }

            return new Http2Frame(type, flags, streamId, payload);
        }
    }

    /// <summary>
    /// Serializes frames into a buffer so that several of them can be sent with a single write.
    /// <para>
    /// Every member must be called while holding the lock of the owning <see cref="Http2Connection"/>. The buffer
    /// is the single source of the wire order: frames are appended atomically, which guarantees that a HEADERS
    /// frame is never separated from its CONTINUATION frames by frames of another stream, and that the HPACK
    /// encoder state matches the order in which header blocks are written.
    /// </para>
    /// </summary>
    internal sealed class Http2FrameWriter
    {
        private readonly MemoryStream buffer = new();

        public bool HasPending => buffer.Length > 0;

        public int Length => (int)buffer.Length;

        /// <summary>
        /// The bytes that will be sent by the next flush.
        /// </summary>
        public byte[] PeekPending() => buffer.ToArray();

        /// <summary>
        /// A copy of <paramref name="count"/> bytes that were appended starting at <paramref name="start"/>.
        /// </summary>
        public byte[] Snapshot(int start, int count)
        {
            if (count <= 0)
            {
                return Array.Empty<byte>();
            }

            return buffer.GetBuffer().AsSpan(start, count).ToArray();
        }

        /// <summary>
        /// Removes and returns everything that is buffered, so it can be written outside the lock.
        /// </summary>
        public byte[] TakePending()
        {
            if (buffer.Length == 0)
            {
                return Array.Empty<byte>();
            }

            var data = buffer.ToArray();
            buffer.SetLength(0);
            return data;
        }

        public void AppendRaw(ReadOnlySpan<byte> data) => buffer.Write(data);

        public void Append(Http2FrameType type, Http2FrameFlags flags, int streamId, ReadOnlySpan<byte> payload)
        {
            Span<byte> header = stackalloc byte[Http2FrameReader.HeaderLength];
            header[0] = (byte)(payload.Length >> 16);
            header[1] = (byte)(payload.Length >> 8);
            header[2] = (byte)payload.Length;
            header[3] = (byte)type;
            header[4] = (byte)flags;
            BinaryPrimitives.WriteUInt32BigEndian(header.Slice(5), (uint)streamId & 0x7FFFFFFF);

            buffer.Write(header);
            buffer.Write(payload);
        }

        public void AppendWindowUpdate(int streamId, long increment)
        {
            Span<byte> payload = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(payload, (uint)increment);
            Append(Http2FrameType.WindowUpdate, Http2FrameFlags.None, streamId, payload);
        }

        public void AppendRstStream(int streamId, Http2ErrorCode error)
        {
            Span<byte> payload = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(payload, (uint)error);
            Append(Http2FrameType.RstStream, Http2FrameFlags.None, streamId, payload);
        }

        public void AppendGoAway(int lastStreamId, Http2ErrorCode error)
        {
            Span<byte> payload = stackalloc byte[8];
            BinaryPrimitives.WriteUInt32BigEndian(payload, (uint)lastStreamId & 0x7FFFFFFF);
            BinaryPrimitives.WriteUInt32BigEndian(payload.Slice(4), (uint)error);
            Append(Http2FrameType.GoAway, Http2FrameFlags.None, 0, payload);
        }
    }
}
