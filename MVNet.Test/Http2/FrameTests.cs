using System.Buffers.Binary;
using MVNet.Protocols.Http2;
using MVNet.Transport;
using Xunit;

namespace MVNet.Test.Http2
{
    /// <summary>
    /// Frame serialization and parsing (RFC 9113 section 4): the 9 byte header, the reserved bit, the maximum
    /// payload check and the reassembly of frames that arrive in pieces.
    /// </summary>
    public sealed class FrameTests
    {
        private static async Task<(Http2FrameReader Reader, TestStream Stream, TransportConnection Transport, TransportLease Lease)>
            CreateReaderAsync(Action? onProgress = null, int maxBytesPerRead = int.MaxValue)
        {
            var stream = new TestStream { MaxBytesPerRead = maxBytesPerRead };
            var transport = new TransportConnection(stream);
            var lease = await transport.AcquireReadAsync(default);

            return (new Http2FrameReader(lease, onProgress), stream, transport, lease);
        }

        private static byte[] Frame(byte type, byte flags, uint streamId, byte[] payload)
        {
            var frame = new byte[9 + payload.Length];
            frame[0] = (byte)(payload.Length >> 16);
            frame[1] = (byte)(payload.Length >> 8);
            frame[2] = (byte)payload.Length;
            frame[3] = type;
            frame[4] = flags;
            BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(5), streamId);
            payload.CopyTo(frame, 9);

            return frame;
        }

        // ---- writer -----------------------------------------------------------------------------------------

        [Fact]
        public void Writer_SerializesTheNineByteHeaderAndThePayload()
        {
            var writer = new Http2FrameWriter();

            writer.Append(Http2FrameType.Data, Http2FrameFlags.EndStream, 5, "abc"u8);

            Assert.Equal(new byte[] { 0, 0, 3, 0x0, 0x1, 0, 0, 0, 5, (byte)'a', (byte)'b', (byte)'c' },
                writer.TakePending());
        }

        [Fact]
        public void Writer_EncodesA24BitLength()
        {
            var writer = new Http2FrameWriter();

            writer.Append(Http2FrameType.Data, Http2FrameFlags.None, 1, new byte[0x012345]);

            var bytes = writer.TakePending();

            Assert.Equal(new byte[] { 0x01, 0x23, 0x45 }, bytes.Take(3).ToArray());
            Assert.Equal(9 + 0x012345, bytes.Length);
        }

        [Fact]
        public void Writer_ClearsTheReservedStreamIdBit()
        {
            var writer = new Http2FrameWriter();

            writer.Append(Http2FrameType.Data, Http2FrameFlags.None, int.MinValue | 7, ReadOnlySpan<byte>.Empty);

            var bytes = writer.TakePending();

            Assert.Equal(new byte[] { 0, 0, 0, 7 }, bytes.Skip(5).ToArray());
        }

        [Fact]
        public void Writer_WindowUpdate_RstStream_AndGoAway_HaveTheRfcPayloads()
        {
            var writer = new Http2FrameWriter();

            writer.AppendWindowUpdate(3, 0x01020304);
            writer.AppendRstStream(5, Http2ErrorCode.Cancel);
            writer.AppendGoAway(9, Http2ErrorCode.EnhanceYourCalm);

            var bytes = writer.TakePending();

            Assert.Equal(new byte[] { 0, 0, 4, 0x8, 0, 0, 0, 0, 3, 1, 2, 3, 4 }, bytes.Take(13).ToArray());
            Assert.Equal(new byte[] { 0, 0, 4, 0x3, 0, 0, 0, 0, 5, 0, 0, 0, 8 }, bytes.Skip(13).Take(13).ToArray());
            Assert.Equal(new byte[] { 0, 0, 8, 0x7, 0, 0, 0, 0, 0, 0, 0, 0, 9, 0, 0, 0, 11 },
                bytes.Skip(26).ToArray());
        }

        [Fact]
        public void Writer_TakePendingEmptiesTheBuffer_PeekDoesNot()
        {
            var writer = new Http2FrameWriter();

            Assert.True(!writer.HasPending);

            writer.AppendRaw(new byte[] { 1, 2, 3 });

            Assert.True(writer.HasPending);
            Assert.Equal(3, writer.Length);
            Assert.Equal(new byte[] { 1, 2, 3 }, writer.PeekPending());
            Assert.True(writer.HasPending);

            Assert.Equal(new byte[] { 1, 2, 3 }, writer.TakePending());
            Assert.True(!writer.HasPending);
            Assert.Equal(0, writer.Length);
        }

        [Fact]
        public void Writer_FramesAreAppendedInOrder_SoAHeaderBlockIsNeverInterleaved()
        {
            var writer = new Http2FrameWriter();

            writer.Append(Http2FrameType.Headers, Http2FrameFlags.None, 1, new byte[] { 0xAA });
            writer.Append(Http2FrameType.Continuation, Http2FrameFlags.EndHeaders, 1, new byte[] { 0xBB });

            var bytes = writer.TakePending();

            Assert.Equal((byte)Http2FrameType.Headers, bytes[3]);
            Assert.Equal((byte)Http2FrameType.Continuation, bytes[9 + 1 + 3]);
        }

        // ---- reader -----------------------------------------------------------------------------------------

        [Fact]
        public async Task Reader_ParsesTypeFlagsStreamAndPayload()
        {
            var (reader, stream, transport, lease) = await CreateReaderAsync();
            using (transport) using (lease)
            {
                stream.Feed(Frame(0x1, 0x5, 7, new byte[] { 9, 8, 7 }));

                var frame = await reader.ReadAsync(16384, default);

                Assert.Equal(Http2FrameType.Headers, frame.Type);
                Assert.True(frame.Has(Http2FrameFlags.EndStream));
                Assert.True(frame.Has(Http2FrameFlags.EndHeaders));
                Assert.True(!frame.Has(Http2FrameFlags.Padded));
                Assert.Equal(7, frame.StreamId);
                Assert.Equal(new byte[] { 9, 8, 7 }, frame.Payload);
            }
        }

        [Fact]
        public async Task Reader_MasksTheReservedStreamIdBit()
        {
            var (reader, stream, transport, lease) = await CreateReaderAsync();
            using (transport) using (lease)
            {
                stream.Feed(Frame(0x0, 0, 0x80000003, new byte[] { 1 }));

                var frame = await reader.ReadAsync(16384, default);

                Assert.Equal(3, frame.StreamId);
            }
        }

        [Fact]
        public async Task Reader_ReadsBackToBackFrames_InOrder()
        {
            var (reader, stream, transport, lease) = await CreateReaderAsync();
            using (transport) using (lease)
            {
                stream.Feed(Frame(0x4, 0, 0, Array.Empty<byte>())
                    .Concat(Frame(0x6, 0x1, 0, new byte[8]))
                    .Concat(Frame(0x0, 0x1, 1, new byte[] { 42 }))
                    .ToArray());

                var settings = await reader.ReadAsync(16384, default);
                var ping = await reader.ReadAsync(16384, default);
                var data = await reader.ReadAsync(16384, default);

                Assert.Equal(Http2FrameType.Settings, settings.Type);
                Assert.Equal(0, settings.Payload.Length);
                Assert.Equal(Http2FrameType.Ping, ping.Type);
                Assert.True(ping.Has(Http2FrameFlags.Ack));
                Assert.Equal(new byte[] { 42 }, data.Payload);
            }
        }

        [Fact]
        public async Task Reader_ReassemblesAFrameDeliveredOneByteAtATime()
        {
            var (reader, stream, transport, lease) = await CreateReaderAsync(maxBytesPerRead: 1);
            using (transport) using (lease)
            {
                var payload = Enumerable.Range(0, 200).Select(i => (byte)i).ToArray();
                stream.Feed(Frame(0x0, 0, 1, payload));

                var frame = await reader.ReadAsync(16384, default).AsTask().WithinAsync("reader hung on a split frame");

                Assert.Equal(payload, frame.Payload);
            }
        }

        [Fact]
        public async Task Reader_RejectsAFrameLargerThanTheAdvertisedMaximum_AsAFrameSizeError()
        {
            var (reader, stream, transport, lease) = await CreateReaderAsync();
            using (transport) using (lease)
            {
                stream.Feed(Frame(0x0, 0, 1, new byte[100]));

                var error = await Assert.ThrowsAsync<Http2Exception>(async () => await reader.ReadAsync(50, default));

                Assert.Equal(Http2ErrorCode.FrameSizeError, error.ErrorCode);
                Assert.True(error.IsConnectionError, "an oversized frame breaks the framing of the whole connection");
            }
        }

        [Fact]
        public async Task Reader_ReportsProgressForEveryPartOfAFrame()
        {
            int progress = 0;
            var (reader, stream, transport, lease) = await CreateReaderAsync(() => progress++);
            using (transport) using (lease)
            {
                stream.Feed(Frame(0x0, 0, 1, new byte[10]));

                await reader.ReadAsync(16384, default);

                Assert.True(progress >= 2, "both the header and the payload read have to count as activity");
            }
        }

        [Fact]
        public async Task Reader_WhenThePeerClosesInTheMiddleOfAFrame_ThrowsEndOfStream()
        {
            var (reader, stream, transport, lease) = await CreateReaderAsync();
            using (transport) using (lease)
            {
                stream.Feed(Frame(0x0, 0, 1, new byte[100]).Take(50).ToArray());
                stream.CompleteInbound();

                await Assert.ThrowsAsync<EndOfStreamException>(async () => await reader.ReadAsync(16384, default));
            }
        }

        // ---- error codes and exception ----------------------------------------------------------------------

        [Theory]
        [InlineData(Http2ErrorCode.NoError, 0)]
        [InlineData(Http2ErrorCode.ProtocolError, 1)]
        [InlineData(Http2ErrorCode.InternalError, 2)]
        [InlineData(Http2ErrorCode.FlowControlError, 3)]
        [InlineData(Http2ErrorCode.SettingsTimeout, 4)]
        [InlineData(Http2ErrorCode.StreamClosed, 5)]
        [InlineData(Http2ErrorCode.FrameSizeError, 6)]
        [InlineData(Http2ErrorCode.RefusedStream, 7)]
        [InlineData(Http2ErrorCode.Cancel, 8)]
        [InlineData(Http2ErrorCode.CompressionError, 9)]
        [InlineData(Http2ErrorCode.ConnectError, 10)]
        [InlineData(Http2ErrorCode.EnhanceYourCalm, 11)]
        [InlineData(Http2ErrorCode.InadequateSecurity, 12)]
        [InlineData(Http2ErrorCode.Http11Required, 13)]
        public void ErrorCodes_MatchTheNumbersOfRfc9113(Http2ErrorCode code, int number)
        {
            Assert.Equal(number, (int)code);
        }

        [Fact]
        public void SettingIds_MatchTheNumbersOfRfc9113()
        {
            Assert.Equal(1, (int)Http2SettingId.HeaderTableSize);
            Assert.Equal(2, (int)Http2SettingId.EnablePush);
            Assert.Equal(3, (int)Http2SettingId.MaxConcurrentStreams);
            Assert.Equal(4, (int)Http2SettingId.InitialWindowSize);
            Assert.Equal(5, (int)Http2SettingId.MaxFrameSize);
            Assert.Equal(6, (int)Http2SettingId.MaxHeaderListSize);
        }

        [Fact]
        public void Http2Exception_CarriesTheClassificationThatDecidesRetries()
        {
            var stream = new Http2Exception(Http2ErrorCode.RefusedStream, "refused", isConnectionError: false,
                streamId: 9, isRetryable: true);
            var connection = new Http2Exception(Http2ErrorCode.ProtocolError, "broken");

            Assert.True(stream.IsRetryable);
            Assert.True(!stream.IsConnectionError);
            Assert.Equal(9, stream.StreamId);
            Assert.Contains("stream error", stream.Message);
            Assert.Contains("RefusedStream", stream.Message);

            Assert.True(!connection.IsRetryable, "errors are not retryable unless explicitly marked");
            Assert.True(connection.IsConnectionError);
            Assert.Contains("connection error", connection.Message);
        }
    }
}
