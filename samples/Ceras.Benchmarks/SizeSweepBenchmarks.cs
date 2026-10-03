using System.Collections.Generic;
using System.Linq;
using BenchmarkDotNet.Attributes;
using Ceras.Generated; // UseGeneratedFormatters

namespace Ceras.Benchmarks
{
    /// <summary>
    /// How the two serializers scale with the size of what they are handed.
    /// <para>
    /// The fixed-size rows in <see cref="RobustSaveLoadBenchmarks"/> answer "how fast", which is the
    /// number that gets quoted. This class answers the question that number hides: what happens as the
    /// payload grows. Both formats are per-member and per-element rather than a bulk blit, so cost is
    /// expected to be close to linear in the element count and the interesting part is *what the constant
    /// is* and whether either serializer has a size at which it stops being roughly linear - a repeated
    /// reallocation, a superlinear length check, an interning table that stops deduplicating.
    /// </para>
    /// <para>
    /// The sizes span four orders of magnitude and are deliberately not evenly spaced: the ratio between
    /// consecutive rows is what makes a superlinear cost visible, and equal ratios (16 / 1024 / 65536)
    /// would hide a cost that grows faster than the data.
    /// </para>
    /// <para>
    /// In the <c>SizeSweep</c> category, so <c>--anyCategories SizeSweep</c> runs this class alone.
    /// Each parameter value is a separate BenchmarkDotNet case, so this is a multiplication of run time
    /// rather than a single run - it is meant for when the scaling is the question, not for a smoke test.
    /// </para>
    /// </summary>
    [MemoryDiagnoser]
    [BenchmarkCategory("SizeSweep", "Robust")]
    public class SizeSweepBenchmarks
    {
        /// <summary>
        /// Elements in the swept collection and in the graph's node count. Also the array's length.
        /// </summary>
        [Params(16, 256, 4096, 65536)]
        public int Size { get; set; }

        CerasRobustSerializer _robust;
        CerasFastSerializer _fast;

        BenchIntList _list;
        byte[] _robustListBytes;
        byte[] _fastListBytes;

        BenchWorld _world;
        byte[] _robustWorldBytes;
        byte[] _fastWorldBytes;

        /// A transient serializer with the reinterpret array formatter switched off.
        ///
        /// Two reasons, both about what this table is for. The robust format has no reinterpret path at
        /// all, so leaving it on would put a whole-array blit in the "Fast" rows next to an
        /// element-at-a-time write in the "Robust" rows and the sweep would be measuring two different
        /// algorithms. And with it on, a generated formatter whose member is <c>int[]</c> declares an
        /// <c>ArrayFormatter&lt;int&gt;</c> field while the runtime resolver hands it a
        /// <c>ReinterpretArrayFormatter&lt;int&gt;</c>, which the two disagree about loudly
        /// ("Injection mismatch for Int32[]"). Off, both sides agree and the rows are comparable.
        static CerasFastSerializer Fast()
            => new CerasFastSerializer(c =>
            {
                c.UseGeneratedFormatters(BenchContext.Name);
                c.UseReinterpretFormatter = false;
            });

        [GlobalSetup]
        public void Setup()
        {
            _robust = BenchData.Robust();
            _fast = Fast();

            // The isolated collection: one member, so the sweep is of the collection formatter itself
            // rather than of anything around it.
            _list = new BenchIntList { Values = BenchData.MakeIntList(Size) };
            _robustListBytes = _robust.Save(_list, 1);
            _fastListBytes = _fast.Serialize(_list);

            // The graph, at the same element count: MakeWorld takes a node count, so the graph grows with
            // the sweep and brings its per-node overhead along.
            _world = BenchData.MakeWorld(Size);
            _robustWorldBytes = _robust.Save(_world, 1);
            _fastWorldBytes = _fast.Serialize(_world);
        }

        [Benchmark(Baseline = true)]
        public byte[] Robust_Save_Collection() => _robust.Save(_list, 1);

        [Benchmark]
        public BenchIntList Robust_Load_Collection() => _robust.Load<BenchIntList>(_robustListBytes, 1);

        [Benchmark]
        public byte[] Fast_Serialize_Collection() => _fast.Serialize(_list);

        [Benchmark]
        public BenchIntList Fast_Deserialize_Collection() => _fast.Deserialize<BenchIntList>(_fastListBytes);

        [Benchmark]
        public byte[] Robust_Save_Graph() => _robust.Save(_world, 1);

        [Benchmark]
        public BenchWorld Robust_Load_Graph() => _robust.Load<BenchWorld>(_robustWorldBytes, 1);

        [Benchmark]
        public byte[] Fast_Serialize_Graph() => _fast.Serialize(_world);

        [Benchmark]
        public BenchWorld Fast_Deserialize_Graph() => _fast.Deserialize<BenchWorld>(_fastWorldBytes);
    }

    /// <summary>
    /// The same two shapes on the array path rather than the <c>List</c> path, at the same sizes.
    /// <para>
    /// Separate from <see cref="SizeSweepBenchmarks"/> because the array formatter and the collection
    /// formatter are different code with different per-element work: the array writes a length once and
    /// then an element at a time, while the collection writes a count and does the same. Keeping them in
    /// one class would put two unrelated per-element costs in one table and make a regression in either
    /// hard to attribute. In the <c>SizeSweep</c> category as well, so both are selected together.
    /// </para>
    /// </summary>
    [MemoryDiagnoser]
    [BenchmarkCategory("SizeSweep", "Network")]
    public class ArraySizeSweepBenchmarks
    {
        [Params(16, 256, 4096, 65536)]
        public int Size { get; set; }

        CerasRobustSerializer _robust;
        BenchIntArray _array;
        byte[] _bytes;

        [GlobalSetup]
        public void Setup()
        {
            _robust = BenchData.Robust();
            _array = new BenchIntArray { Values = BenchData.MakeInts(Size) };
            _bytes = _robust.Save(_array, 1);
        }

        [Benchmark(Baseline = true)]
        public byte[] Robust_Save_Array() => _robust.Save(_array, 1);

        [Benchmark]
        public BenchIntArray Robust_Load_Array() => _robust.Load<BenchIntArray>(_bytes, 1);
    }
}