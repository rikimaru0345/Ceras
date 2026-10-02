using System;
using System.IO;
using System.Threading.Tasks;
using BenchmarkDotNet.Attributes;
using Ceras.Helpers; // WriteToStream / ReadFromStream are extension methods in this namespace.

namespace Ceras.Benchmarks
{
    /// <summary>
    /// The public Stream API in <c>src/Ceras/Extensions/Extensions.cs</c> —
    /// <c>WriteToStream</c> / <c>ReadFromStream</c> — over a <see cref="MemoryStream"/>.
    /// <para>
    /// Nothing else in this project measures it, and it is the entry point a caller reaches for when the
    /// bytes are going over a socket rather than into an array, so its cost is part of the public surface
    /// even though no internal caller uses it.
    /// </para>
    /// <para>
    /// <see cref="MemoryStream"/> on purpose. It removes the socket from the measurement, which is the
    /// point: what is left is the length-prefix framing, the frame copy and the decode — the parts Ceras
    /// owns. A run against a real socket would report the socket's latency and its buffer copies too, and
    /// those move with the network rather than with a change to Ceras.
    /// </para>
    /// <para>
    /// The sizes match the gameplay loop's message shapes rather than the save graph's: this is a
    /// transport API, and the frames a game sends through it are small and frequent. A large frame is
    /// covered by the length-limit path instead, which is about refusing a frame, not about speed.
    /// </para>
    /// <para>
    /// The frame is written once in <see cref="Setup"/> and the stream is rewound in the timed body,
    /// because a stream that has been read is left just past its frame: rewinding is what a server does
    /// between frames, and it is one field write.
    /// </para>
    /// </summary>
    [MemoryDiagnoser]
    [BenchmarkCategory("Network", "StreamApi")]
    public class StreamApiBenchmarks
    {
        [Params(64, 1024)]
        public int Size { get; set; }

        CerasFastSerializer _serializer;
        object _message;
        MemoryStream _stream;

        [GlobalSetup]
        public void Setup()
        {
            _serializer = BenchData.Fast();
            _message = MakeMessage(Size);

            // Pre-framed once, so the decode row measures a decode rather than "a decode that happens to
            // find an empty stream" when the write rows were filtered out.
            var framed = new MemoryStream();
            _serializer.WriteToStream(framed, _message);
            _stream = framed;
        }

        /// <summary>
        /// One message whose payload is roughly <see cref="Size"/> bytes, so the parameter means "frame
        /// size" rather than "count of something". Built from the models this project already declares:
        /// the transient path is what <c>WriteToStream</c>/<c>ReadFromStream</c> accept.
        /// </summary>
        internal static object MakeMessage(int size)
        {
            // A list of repeated strings: the string path (interning, length-prefixed writes) is the
            // expensive half of a transient frame, so a frame of integers alone would flatter it.
            var list = new BenchStringList();
            var text = new string('x', Math.Max(1, size / 32));
            while (System.Text.Encoding.UTF8.GetByteCount(text) < size / 4)
                text += text;

            for (int i = 0; i < Math.Max(1, size / 64); i++)
                list.Values.Add(text);
            return list;
        }

        /// <summary>
        /// Frames a value and writes the length prefix plus the payload.
        /// <para>
        /// The stream is truncated first, and that truncate is inside the measured region on purpose.
        /// <c>WriteToStream</c> appends, and BenchmarkDotNet runs thousands of operations per iteration,
        /// so one stream left alone grows past <c>int.MaxValue</c> and the run fails with "Stream was too
        /// long" — it did, before this was reset per operation. The alternative, a fresh
        /// <see cref="MemoryStream"/> per operation, would put the stream object's own allocation into the
        /// row instead. Truncating is what a server does between frames anyway, so it belongs here.
        /// </para>
        /// </summary>
        [Benchmark(Baseline = true)]
        public void WriteToStream()
        {
            _stream.SetLength(0);
            _serializer.WriteToStream(_stream, _message);
        }

        /// <summary>
        /// Reads one framed value back. The stream is rewound inside the body because the previous
        /// operation consumed it, and because a reader that cannot be read twice would otherwise measure a
        /// refusal rather than a decode.
        /// </summary>
        [Benchmark]
        public Task<object?> ReadFromStream()
        {
            _stream.Position = 0;
            return _serializer.ReadFromStream(_stream);
        }

        /// <summary>Frame and decode, the whole round trip over the stream. See the note on the truncate.</summary>
        [Benchmark]
        public async Task<object?> WriteThenReadFromStream()
        {
            _stream.SetLength(0);
            _serializer.WriteToStream(_stream, _message);
            _stream.Position = 0;
            return await _serializer.ReadFromStream(_stream);
        }
    }

    /// <summary>
    /// The same rows again under the server GC, opt-in.
    /// <para>
    /// Not a job on every class. Server GC changes the allocation strategy for the whole process, and
    /// BenchmarkDotNet would run every benchmark under it, doubling the run time of the categories people
    /// actually iterate on to get one extra table. So it lives here, in one class, and is run only when
    /// asked for:
    /// </para>
    /// <code>
    /// dotnet run --project samples/Ceras.Benchmarks -c Release -- --roadmap-bench --anyCategories ServerGC
    /// </code>
    /// <para>
    /// This is the comparison worth making: <see cref="StreamApiBenchmarks"/> allocates a fresh frame per
    /// operation, and workstation GC's allocation budget is small enough that a caller sending frames in
    /// a loop can end up in gen0 collections that the server collector would not have. The rows are the
    /// frame-size ones for that reason — they are the ones a game's transport does in a loop.
    /// </para>
    /// </summary>
    [MemoryDiagnoser]
    [BenchmarkCategory("ServerGC", "StreamApi")]
    [SimpleJob]
    [GcServer(true)]
    public class ServerGcBenchmarks
    {
        [Params(64, 1024)]
        public int Size { get; set; }

        CerasFastSerializer _serializer;
        object _message;
        MemoryStream _stream;

        [GlobalSetup]
        public void Setup()
        {
            _serializer = BenchData.Fast();
            _message = StreamApiBenchmarks.MakeMessage(Size);

            // Pre-framed once, so the read rows do not depend on the write rows having run first and so
            // a benchmark filter that selects only these still measures something real.
            var framed = new MemoryStream();
            _serializer.WriteToStream(framed, _message);
            _stream = framed;
        }

        /// <summary>See <see cref="StreamApiBenchmarks.WriteToStream"/> for why the truncate is timed.</summary>
        [Benchmark(Baseline = true)]
        public void WriteToStream_ServerGC()
        {
            _stream.SetLength(0);
            _serializer.WriteToStream(_stream, _message);
        }

        [Benchmark]
        public async Task<object?> ReadFromStream_ServerGC()
        {
            _stream.Position = 0;
            return await _serializer.ReadFromStream(_stream);
        }
    }
}