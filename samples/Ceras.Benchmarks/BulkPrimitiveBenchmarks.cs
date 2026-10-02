using System;
using System.Collections.Generic;
using System.Linq;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Running;
using Ceras.Generated;

namespace Ceras.Benchmarks
{
    /// <summary>
    /// The serialization context every type in this file belongs to. It is its own
    /// context rather than <see cref="BenchContext.Name"/> so this file stays the only
    /// place these holders are declared, and a context name in a result always identifies
    /// which compilation produced the manifest.
    /// </summary>
    public static class BulkBenchContext
    {
        public const string Name = "CerasBenchmarksBulk";
    }

    [CerasContext(BulkBenchContext.Name)]
    [CerasSerializable]
    public class BulkIntListMember { public List<int> Values; }

    [CerasContext(BulkBenchContext.Name)]
    [CerasSerializable]
    public class BulkIntArrayMember { public int[] Values; }

    /// <summary>
    /// The cost of saving one collection member of fixed-width primitives, before and
    /// after <c>FixedWidthBulkWriter</c> is enabled: a <c>List&lt;int&gt;</c> member goes
    /// through <c>CollectionFormatter</c>'s in-place fast path and an <c>int[]</c> member
    /// through <c>ArrayFormatter</c>, and the bulk writer replaces the per-element
    /// <c>IFormatter&lt;int&gt;</c> call in both. Both shapes are measured at three sizes -
    /// a sub-block size, a size near one 64 KB block, and a size several blocks wide -
    /// because the win is per element while the cost it removes is per span request.
    /// <para>
    /// The holder is looked up by the current <see cref="Size"/> rather than built inside
    /// the measured body, so the rows time the save alone. The lookup is the same work in
    /// both the before and the after measurement, so it cancels in the comparison.
    /// </para>
    /// </summary>
    [MemoryDiagnoser]
    public class BulkPrimitiveSaveBenchmarks
    {
        static readonly int[] Sizes = { 16, 1024, 262_144 };

        CerasRobustSerializer _serializer = null!;
        Dictionary<int, BulkIntListMember> _listHolders = null!;
        Dictionary<int, BulkIntArrayMember> _arrayHolders = null!;

        [Params(16, 1024, 262_144)]
        public int Size { get; set; }

        [GlobalSetup]
        public void Setup()
        {
            _serializer = new CerasRobustSerializer(c => c.UseGeneratedFormatters(BulkBenchContext.Name));

            _listHolders = new Dictionary<int, BulkIntListMember>();
            _arrayHolders = new Dictionary<int, BulkIntArrayMember>();
            foreach (var size in Sizes)
            {
                var values = Enumerable.Range(0, size).ToArray();
                _listHolders[size] = new BulkIntListMember { Values = values.ToList() };
                _arrayHolders[size] = new BulkIntArrayMember { Values = values };
            }
        }

        [Benchmark]
        public byte[] Save_ListInt_Member() => _serializer.Save(_listHolders[Size], 1);

        [Benchmark]
        public byte[] Save_IntArray_Member() => _serializer.Save(_arrayHolders[Size], 1);
    }

    public static class BulkPrimitiveBenchmarks
    {
        /// <summary>
        /// Runs this file's BenchmarkDotNet harness.
        /// <c>dotnet run --project samples/Ceras.Benchmarks -c Release -- --roadmap-bench --filter *BulkPrimitive*</c>
        /// </summary>
        public static void RunBenchmarkDotNet(string[] args = null)
            => BenchmarkSwitcher.FromTypes(new[] { typeof(BulkPrimitiveSaveBenchmarks) }).Run(args);
    }
}
