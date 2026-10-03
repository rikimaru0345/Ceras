using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Xunit;
using Ceras;
using Xunit.Abstractions;

namespace Ceras.Test.StreamApi
{
    [CerasContext("StreamApi")]
    [CerasSerializable]
    public class StreamModel
    {
        public int Id;
        public string Name;
        public List<int> Items;
    }

    // Big enough that "did it copy the buffer again" is a question about megabytes rather than about
    // measurement noise.
    [CerasContext("StreamApi")]
    [CerasSerializable]
    public class BigStreamModel
    {
        public List<int> Items;
    }

    // LoadAsync/SaveAsync are the protected stream doors on CerasSerializer, so reaching them needs a
    // derived type. CerasFastSerializer is sealed, so this derives from CerasSerializer and builds the raw
    // config the same way CerasFastSerializer's own constructor does.
    class StreamSerializer : CerasSerializer
    {
        public StreamSerializer() : base(new CerasRawConfig { AllowReflectionFallback = true }) { }

        public ValueTask<T?> LoadFromStreamAsync<T>(Stream stream) => LoadAsync<T>(stream);
    }

    public class LoadAsyncStreamTests : TestBase
    {
        readonly ITestOutputHelper _out;
        public LoadAsyncStreamTests(ITestOutputHelper o) => _out = o;

        static StreamModel Sample() => new StreamModel { Id = 7, Name = "stream", Items = new List<int> { 1, 2, 3 } };

        static byte[] Payload()
            => new StreamSerializer().Serialize(Sample());

        [Fact]
        public async Task RoundTrips_A_Value_From_A_Stream()
        {
            var loaded = await new StreamSerializer().LoadFromStreamAsync<StreamModel>(new MemoryStream(Payload()));

            Assert.NotNull(loaded);
            Assert.Equal(7, loaded!.Id);
            Assert.Equal("stream", loaded.Name);
            Assert.Equal(new[] { 1, 2, 3 }, loaded.Items);
        }

        /// <summary>
        /// A stream positioned part-way through: the read starts where the caller left it, not at zero.
        /// </summary>
        [Fact]
        public async Task Reads_From_The_Current_Position()
        {
            var payload = Payload();
            var stream = new MemoryStream();
            stream.Write(new byte[5]);
            stream.Write(payload);
            stream.Position = 5;

            var loaded = await new StreamSerializer().LoadFromStreamAsync<StreamModel>(stream);

            Assert.NotNull(loaded);
            Assert.Equal(7, loaded!.Id);
        }

        /// <summary>
        /// Trailing bytes after the value were ignored before this change and have to stay ignored. The
        /// length argument of <c>Deserialize(ref T, byte[], ref int, int)</c> is a <em>check</em>, not a
        /// bound — it compares the consumed count after the read and never limits what the reader can see —
        /// so handing it the stream's length to "bound" the read would have turned a tolerated case into an
        /// <see cref="Ceras.Exceptions.UnexpectedBytesConsumedException"/> instead.
        /// </summary>
        [Fact]
        public async Task Trailing_Bytes_After_The_Value_Are_Still_Ignored()
        {
            var payload = Payload();
            var withTrailer = new byte[payload.Length + 7];
            payload.CopyTo(withTrailer, 0);
            for (int i = payload.Length; i < withTrailer.Length; i++)
                withTrailer[i] = 0xAB;

            var loaded = await new StreamSerializer().LoadFromStreamAsync<StreamModel>(new MemoryStream(withTrailer));

            Assert.NotNull(loaded);
            Assert.Equal(7, loaded!.Id);
            Assert.Equal("stream", loaded.Name);
        }

        /// <summary>
        /// A truncated stream has to fail the same way the byte[] path does, for the same reason. This is
        /// the case an oversized buffer would have hidden: the reader would have been handed whatever
        /// followed the payload in the pooled buffer instead of running out of data.
        /// </summary>
        [Fact]
        public async Task A_Truncated_Stream_Fails_The_Same_Way_The_ByteArray_Path_Does()
        {
            var payload = Payload();
            var truncated = payload[..(payload.Length - 4)];

            var viaBytes = Record.Exception(() => new StreamSerializer().Deserialize<StreamModel>(truncated));
            var viaStream = await Record.ExceptionAsync(
                () => new StreamSerializer().LoadFromStreamAsync<StreamModel>(new MemoryStream(truncated)).AsTask());

            Assert.NotNull(viaBytes);
            Assert.NotNull(viaStream);
            Assert.Equal(viaBytes!.GetType(), viaStream!.GetType());
            Assert.Equal(viaBytes.Message, viaStream.Message);
        }

        /// <summary>
        /// No bytes at all is not a null value, and it must not be turned into one by a length check that
        /// compares zero against zero.
        /// </summary>
        [Fact]
        public async Task An_Empty_Stream_Fails_Like_An_Empty_ByteArray()
        {
            var viaBytes = Record.Exception(() => new StreamSerializer().Deserialize<StreamModel>(Array.Empty<byte>()));
            var viaStream = await Record.ExceptionAsync(
                () => new StreamSerializer().LoadFromStreamAsync<StreamModel>(new MemoryStream()).AsTask());

            Assert.NotNull(viaBytes);
            Assert.NotNull(viaStream);
            Assert.Equal(viaBytes!.GetType(), viaStream!.GetType());
        }

        /// <summary>
        /// A stream that really does hold a null marker still loads as null, so the empty-stream refusal
        /// above is about "no data" and not about a length of zero.
        /// </summary>
        [Fact]
        public async Task A_Null_Value_Still_RoundTrips()
        {
            var serializer = new StreamSerializer();
            var loaded = await serializer.LoadFromStreamAsync<StreamModel>(new MemoryStream(serializer.Serialize<StreamModel>(null!)));
            Assert.Null(loaded);
        }

        /// <summary>
        /// The point of the change: the stream's bytes are read into one buffer and handed to the reader in
        /// place, instead of being copied into a second array sized to the payload. Measured, because a
        /// round trip cannot demonstrate an allocation that is no longer made.
        /// <para>
        /// The comparison is against <c>Deserialize(byte[])</c> on the same payload, so what is measured is
        /// what the stream path costs <em>on top of</em> the deserialization itself. One buffer's worth is
        /// the floor for that (the stream still has to be buffered somewhere); two is the bug.
        /// </para>
        /// </summary>
        [Fact]
        public async Task Buffers_The_Stream_Once()
        {
            const int elementCount = 200_000;
            var serializer = new StreamSerializer();
            var payload = serializer.Serialize(new BigStreamModel
            {
                Items = Enumerable.Range(0, elementCount).ToList(),
            });

            const int runs = 20;
            var readerOnly = await MeasureReaderOnlyAsync(serializer, payload, runs);
            var viaStream = await MeasureStreamAsync(serializer, payload, runs);

            // What the stream path costs beyond the deserialize. One copy of the payload is the floor.
            var overhead = viaStream - readerOnly;
            _out.WriteLine($"payload {payload.Length} B | Deserialize(byte[]) {readerOnly:F0} B/op | " +
                           $"LoadAsync {viaStream:F0} B/op | overhead {overhead:F0} B/op");

            Assert.True(overhead < payload.Length * 1.5,
                $"LoadAsync costs {overhead:F0} B/op beyond the deserialize, which is more than one and a half copies " +
                $"of a {payload.Length} byte payload — the stream is being buffered twice.");
        }

        static async Task<double> MeasureReaderOnlyAsync(StreamSerializer serializer, byte[] payload, int runs)
        {
            for (int i = 0; i < 3; i++) serializer.Deserialize<BigStreamModel>(payload);

            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < runs; i++) serializer.Deserialize<BigStreamModel>(payload);
            return (GC.GetAllocatedBytesForCurrentThread() - before) / (double)runs;
        }

        static async Task<double> MeasureStreamAsync(StreamSerializer serializer, byte[] payload, int runs)
        {
            // Warm up on a stream of its own: a stream is consumed by the load that reads it, so reusing
            // one would measure an empty read rather than the buffering.
            await serializer.LoadFromStreamAsync<BigStreamModel>(new MemoryStream(payload));

            var streams = new MemoryStream[runs];
            for (int i = 0; i < runs; i++) streams[i] = new MemoryStream(payload);

            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < runs; i++)
                await serializer.LoadFromStreamAsync<BigStreamModel>(streams[i]);
            return (GC.GetAllocatedBytesForCurrentThread() - before) / (double)runs;
        }
    }
}