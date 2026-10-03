using System.Collections.Generic;
using BenchmarkDotNet.Attributes;
using Ceras.Generated; // UseGeneratedFormatters

namespace Ceras.Benchmarks
{
    /// <summary>
    /// Informational: the same type shape served by each of the two source-generator emitters.
    /// <para>
    /// <c>PlainEmitterBox</c> is written by <c>RobustCodeEmitter</c>; <c>GenericEmitterBox&lt;int&gt;</c>
    /// is written by <c>GenericFormatterEmitter</c> (one open template per definition plus a thin
    /// sealed subclass per closed type). They are deliberately the same shape — the same five
    /// members, with the same types and the same declaration order — so that every difference in
    /// the result is attributable to the emitter and not to the data.
    /// </para>
    /// <para>
    /// This answers a question about the emitters' *cost*, not about which should serve what: the
    /// selection in <c>CerasFormatterGenerator</c> (<c>isClosedGeneric</c>) is unchanged either way.
    /// The interesting asymmetry is structural. The robust emitter names a concrete formatter per
    /// member type and calls it directly, while the generic one declares <c>IFormatter&lt;openType&gt;</c>
    /// and lets injection resolve it per closed instantiation, so its member calls are interface
    /// dispatches; in exchange, one open template is emitted for every closure of a definition
    /// instead of one class each. Whether that trade is a win depends entirely on how many
    /// instantiations a definition actually has, which is a usage question no single pair of rows
    /// can answer.
    /// </para>
    /// <para>
    /// The rows sit in the <c>EmitterChoice</c> category so <c>--anyCategories EmitterChoice</c>
    /// runs this class alone. Measure it on a quiet machine: the other agents on this host build in
    /// parallel, and B/op is the only column here that survives the noise.
    /// </para>
    /// </summary>
    [MemoryDiagnoser]
    [BenchmarkCategory("EmitterChoice")]
    public class EmitterChoiceBenchmarks
    {
        PlainEmitterBox _plain;
        GenericEmitterBox<int> _generic;

        CerasRobustSerializer _plainRobust;
        CerasRobustSerializer _genericRobust;
        CerasFastSerializer _plainFast;
        CerasFastSerializer _genericFast;

        byte[] _plainBytes;
        byte[] _genericBytes;

        [GlobalSetup]
        public void Setup()
        {
            var leaf = new EmitterBenchLeaf { Value = 7, Name = "leaf" };
            _plain = new PlainEmitterBox
            {
                Number = 42,
                Text = "a short string that is not interned away",
                Items = new List<int> { 1, 2, 3, 4, 5, 6, 7, 8 },
                Leaf = leaf,
                Extra = 99,
            };
            _generic = new GenericEmitterBox<int>
            {
                Number = 42,
                Text = "a short string that is not interned away",
                Items = new List<int> { 1, 2, 3, 4, 5, 6, 7, 8 },
                Leaf = leaf,
                Extra = 99,
            };

            _plainRobust = new CerasRobustSerializer(c => c.UseGeneratedFormatters(BenchContext.Name));
            _genericRobust = new CerasRobustSerializer(c => c.UseGeneratedFormatters(BenchContext.Name));
            _plainFast = Fast();
            _genericFast = Fast();

            // Saved in the setup so no timed op pays for building the payload it reads back.
            _plainBytes = _plainRobust.Save(_plain, 1);
            _genericBytes = _genericRobust.Save(_generic, 1);
        }

        /// <summary>
        /// <c>UseReinterpretFormatter = false</c>, matching <see cref="SizeSweepBenchmarks"/>: with
        /// it on, an <c>int[]</c> member resolves to <c>ReinterpretArrayFormatter&lt;int&gt;</c>
        /// and the two sides would not be comparing the same formatters.
        /// </summary>
        static CerasFastSerializer Fast()
            => new CerasFastSerializer(c =>
            {
                c.UseGeneratedFormatters(BenchContext.Name);
                c.UseReinterpretFormatter = false;
            });

        // --- robust ---------------------------------------------------------------

        [Benchmark(Baseline = true)]
        public byte[] RobustSave_Plain_RobustEmitter() => _plainRobust.Save(_plain, 1);

        [Benchmark]
        public byte[] RobustSave_Generic_GenericEmitter() => _genericRobust.Save(_generic, 1);

        [Benchmark]
        public PlainEmitterBox RobustLoad_Plain_RobustEmitter() => _plainRobust.Load<PlainEmitterBox>(_plainBytes, 1);

        [Benchmark]
        public GenericEmitterBox<int> RobustLoad_Generic_GenericEmitter() => _genericRobust.Load<GenericEmitterBox<int>>(_genericBytes, 1);

        // --- fast -----------------------------------------------------------------

        [Benchmark]
        public byte[] FastSerialize_Plain_RobustEmitter() => _plainFast.Serialize(_plain);

        [Benchmark]
        public byte[] FastSerialize_Generic_GenericEmitter() => _genericFast.Serialize(_generic);

        [Benchmark]
        public PlainEmitterBox FastDeserialize_Plain_RobustEmitter() => _plainFast.Deserialize<PlainEmitterBox>(_plainFast.Serialize(_plain));

        [Benchmark]
        public GenericEmitterBox<int> FastDeserialize_Generic_GenericEmitter() => _genericFast.Deserialize<GenericEmitterBox<int>>(_genericFast.Serialize(_generic));
    }
}
