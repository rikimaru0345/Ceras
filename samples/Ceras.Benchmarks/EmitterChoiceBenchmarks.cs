using System;
using System.Collections.Generic;
using System.Linq;
using BenchmarkDotNet.Attributes;
using Ceras.Generated; // UseGeneratedFormatters

namespace Ceras.Benchmarks
{
    /// <summary>
    /// Informational: the same type shape served by each of the two source-generator emitters.
    /// <para>
    /// <c>PlainEmitterBox</c> is written by <c>RobustCodeEmitter</c>; <c>GenericEmitterBox&lt;int&gt;</c>
    /// is written by <c>GenericFormatterEmitter</c> (one open template per definition plus a thin
    /// sealed subclass per closed type). They carry the same five members with the same types and the
    /// same values.
    /// </para>
    /// <para>
    /// <b>They do not write them in the same order, and that is a property of the generic emitter,
    /// not an accident of the fixture.</b> <c>TypeHelpers.MemberSortKey</c> leads with the member
    /// <em>type's</em> robust name, and the robust name of an open type parameter <c>T</c> is
    /// <c>'!' + ordinal</c> — <c>!0</c> — which sorts ahead of every named type. So the generic
    /// shape emits <c>Extra</c> first while the plain shape emits it third:
    /// <code>
    /// plain:   Leaf, Items, Extra, Number, Text
    /// generic: Extra, Leaf, Items, Number, Text
    /// </code>
    /// Two consequences the numbers below inherit, and which must not be mistaken for dispatch cost.
    /// First, the payloads are the same data in a different order, so they are not byte-comparable.
    /// Second, the two adjacent <c>int</c> members batch differently: in the plain shape
    /// <c>Extra</c> and <c>Number</c> are adjacent and go out as one 8-byte
    /// <c>GetSpan</c>/<c>Advance</c> pair, whereas in the generic shape <c>Extra</c> is an injected
    /// <c>T</c> and <c>Number</c> stands alone, written by <c>WriteInt32Fixed</c>. The robust
    /// emitter's batching is worth something here and the generic emitter cannot have it for this
    /// member set.
    /// </para>
    /// <para>
    /// Read these as whole-operation numbers, not as the cost of an interface call. A robust save
    /// also writes the type's schema and name table, and the two emitters do not describe themselves
    /// identically — the generic path puts its schema on the per-closed subclass and names the type
    /// through the closure. <see cref="Setup"/> prints the payload sizes and byte counts so that
    /// part can be discounted rather than assumed.
    /// </para>
    /// <para>
    /// Measured on this shape (see <see cref="Setup"/>'s output): the two payloads are the
    /// <em>same length</em> — 502 B robust, 94 B fast — so neither emitter pays an envelope the
    /// other does not. They are not identical, and the differences are the member reordering above
    /// (plus the robust header checksum, which is derived from the rest of the file) rather than a
    /// type-identity artifact.
    /// </para>
    /// <para>
    /// Those models are in their own context (<see cref="EmitterChoiceContext"/>), not
    /// <see cref="BenchContext"/>, and that is worth a number of its own: sharing the roadmap
    /// benchmark context inflated this fixture's robust payload from 502 B to <b>2704 B</b>, because
    /// the save carried schema belonging to the other benchmarks' types. Every robust row here would
    /// have been measuring a fixture 5.4x larger than the thing it is about, and every recorded
    /// before/after number would have been against a perturbed baseline. The fast rows were
    /// unaffected (94 B either way) — the fast format carries no schema — and the 22 differing bytes
    /// were the same in both placements, so the member-reordering finding above does not depend on it.
    /// </para>
    /// <para>
    /// The structural asymmetry being measured: the robust emitter names a concrete formatter per
    /// member type and calls it directly, while the generic one declares
    /// <c>IFormatter&lt;openType&gt;</c> and lets injection resolve it per closed instantiation, so
    /// its member calls are interface dispatches. In exchange, one open template is emitted for
    /// every closure of a definition instead of one class each. Whether that trade is a win depends
    /// on how many instantiations a definition actually has, which is a usage question no single
    /// pair of rows can answer.
    /// </para>
    /// <para>
    /// Absolute ns and B/op only, no Ratio column: the two sides differ in metadata as well as in
    /// dispatch, so a ratio between them would read as "this much slower per call" when it is not
    /// measuring that.
    /// </para>
    /// <para>
    /// The rows sit in the <c>EmitterChoice</c> category so <c>--anyCategories EmitterChoice</c>
    /// runs this class alone. Measure it on a quiet machine: other agents on this host build in
    /// parallel, and B/op is the only column here that survives the noise.
    /// </para>
    /// </summary>
    [MemoryDiagnoser]
    [BenchmarkCategory("EmitterChoice")]
    public class EmitterChoiceBenchmarks
    {
        const string ExpectedText = "a short string that is not interned away";
        const string ExpectedLeafName = "leaf";
        const int ExpectedNumber = 42;
        const int ExpectedExtra = 99;
        const int ExpectedLeafValue = 7;

        /// <summary>The list contents, checked in order — a count alone would not catch a reorder.</summary>
        static readonly int[] ExpectedItems = { 1, 2, 3, 4, 5, 6, 7, 8 };

        PlainEmitterBox _plain;
        GenericEmitterBox<int> _generic;

        CerasRobustSerializer _plainRobust;
        CerasRobustSerializer _genericRobust;
        CerasFastSerializer _plainFast;
        CerasFastSerializer _genericFast;

        // Every timed op reads bytes built here. A timed body that has to construct its own input
        // measures the construction too, which is how Robust_Load_Interpreter came to report a
        // ~25 KB clone plus a CRC32 per iteration.
        byte[] _plainRobustBytes;
        byte[] _genericRobustBytes;
        byte[] _plainFastBytes;
        byte[] _genericFastBytes;

        [GlobalSetup]
        public void Setup()
        {
            var leaf = new EmitterBenchLeaf { Value = ExpectedLeafValue, Name = ExpectedLeafName };
            _plain = new PlainEmitterBox
            {
                Number = ExpectedNumber,
                Text = ExpectedText,
                Items = new List<int>(ExpectedItems),
                Leaf = leaf,
                Extra = 99,
            };
            _generic = new GenericEmitterBox<int>
            {
                Number = ExpectedNumber,
                Text = ExpectedText,
                Items = new List<int>(ExpectedItems),
                Leaf = leaf,
                Extra = 99,
            };

            _plainRobust = new CerasRobustSerializer(c => c.UseGeneratedFormatters(EmitterChoiceContext.Name));
            _genericRobust = new CerasRobustSerializer(c => c.UseGeneratedFormatters(EmitterChoiceContext.Name));
            _plainFast = Fast();
            _genericFast = Fast();

            _plainRobustBytes = _plainRobust.Save(_plain, 1);
            _genericRobustBytes = _genericRobust.Save(_generic, 1);
            _plainFastBytes = _plainFast.Serialize(_plain);
            _genericFastBytes = _genericFast.Serialize(_generic);

            // A benchmark over a fixture that silently does not round-trip measures a decoder
            // returning defaults, which is fast and meaningless. Check all four paths here, where
            // the failure is loud, instead of trusting the numbers.
            AssertRoundTrips("robust / PlainEmitterBox (robust emitter)",
                _plainRobust.Load<PlainEmitterBox>(_plainRobustBytes, 1));
            AssertRoundTrips("robust / GenericEmitterBox<int> (generic emitter)",
                _genericRobust.Load<GenericEmitterBox<int>>(_genericRobustBytes, 1));
            AssertRoundTrips("fast / PlainEmitterBox (robust emitter)",
                _plainFast.Deserialize<PlainEmitterBox>(_plainFastBytes));
            AssertRoundTrips("fast / GenericEmitterBox<int> (generic emitter)",
                _genericFast.Deserialize<GenericEmitterBox<int>>(_genericFastBytes));

            Console.WriteLine(
                $"  payload bytes: robust plain={_plainRobustBytes.Length} generic={_genericRobustBytes.Length}"
                + $"  fast plain={_plainFastBytes.Length} generic={_genericFastBytes.Length}");
            Console.WriteLine(
                $"  payload: robust {Describe(_plainRobustBytes, _genericRobustBytes)}"
                + $"  fast {Describe(_plainFastBytes, _genericFastBytes)}");
        }

        /// <summary>
        /// How the two emitters' payloads for the same data compare, reported rather than asserted:
        /// comparable payloads are what make the timing rows meaningful, and if that stops being true
        /// the numbers should change rather than fail the run. They are not identical because the two
        /// shapes write their members in a different order — see the class summary — and the robust
        /// payload additionally carries a checksum derived from the rest of the file.
        /// </summary>
        static string Describe(byte[] plain, byte[] generic)
        {
            if (plain.Length != generic.Length)
                return $"different lengths ({plain.Length} vs {generic.Length})";

            int differing = 0, first = -1;
            for (int i = 0; i < plain.Length; i++)
                if (plain[i] != generic[i])
                {
                    differing++;
                    if (first < 0) first = i;
                }

            return differing == 0
                ? $"identical ({plain.Length} B)"
                : $"{plain.Length} B, {differing} differ (first at offset {first})";
        }

        /// <summary>
        /// Asserts every member came back with its exact value, not merely that the object is
        /// non-null. Checking <c>Items.Count</c> alone would pass on a list whose contents came back
        /// in the wrong order or truncated, and skipping <c>Leaf.Name</c> would pass on a nested
        /// reference member that resolved to the right object with the wrong string in it — both are
        /// exactly the failures a benchmark should refuse to measure over.
        /// </summary>
        static void AssertRoundTrips<T>(string what, T loaded)
        {
            int number, extra, leafValue;
            string text, leafName;
            List<int> items;

            switch (loaded)
            {
                case PlainEmitterBox p:
                    number = p.Number; extra = p.Extra; text = p.Text;
                    leafValue = p.Leaf?.Value ?? -1; leafName = p.Leaf?.Name; items = p.Items;
                    break;
                case GenericEmitterBox<int> g:
                    number = g.Number; extra = g.Extra; text = g.Text;
                    leafValue = g.Leaf?.Value ?? -1; leafName = g.Leaf?.Name; items = g.Items;
                    break;
                default:
                    throw new InvalidOperationException(
                        $"{what}: unexpected type {loaded?.GetType().ToString() ?? "null"}");
            }

            bool ok = number == ExpectedNumber
                && extra == ExpectedExtra
                && text == ExpectedText
                && leafValue == ExpectedLeafValue
                && leafName == ExpectedLeafName
                && items != null
                && items.SequenceEqual(ExpectedItems);

            if (!ok)
                throw new InvalidOperationException(
                    $"{what} did not round-trip, so this benchmark would measure nothing. Expected "
                    + $"number={ExpectedNumber} extra={ExpectedExtra} leaf=({ExpectedLeafValue},\"{ExpectedLeafName}\") "
                    + $"items=[{string.Join(",", ExpectedItems)}]. Got: {loaded}");
        }

        /// <summary>
        /// The fast config is left at its defaults. <c>UseReinterpretFormatter</c> only selects
        /// between <c>ArrayFormatter&lt;T&gt;</c> and <c>ReinterpretArrayFormatter&lt;T&gt;</c> for a
        /// <b>rank-1 array</b> member, and this shape has none — its collection member is a
        /// <c>List&lt;int&gt;</c>, which resolves to <c>CollectionFormatter&lt;List&lt;int&gt;, int&gt;</c>
        /// under either setting. So the choice cannot apply here, and setting it would only invite a
        /// reader to assume it was doing something.
        /// </summary>
        static CerasFastSerializer Fast()
            => new CerasFastSerializer(c => c.UseGeneratedFormatters(EmitterChoiceContext.Name));

        // --- robust ---------------------------------------------------------------

        [Benchmark]
        public byte[] RobustSave_Plain_RobustEmitter() => _plainRobust.Save(_plain, 1);

        [Benchmark]
        public byte[] RobustSave_Generic_GenericEmitter() => _genericRobust.Save(_generic, 1);

        [Benchmark]
        public PlainEmitterBox RobustLoad_Plain_RobustEmitter() => _plainRobust.Load<PlainEmitterBox>(_plainRobustBytes, 1);

        [Benchmark]
        public GenericEmitterBox<int> RobustLoad_Generic_GenericEmitter() => _genericRobust.Load<GenericEmitterBox<int>>(_genericRobustBytes, 1);

        // --- fast -----------------------------------------------------------------

        [Benchmark]
        public byte[] FastSerialize_Plain_RobustEmitter() => _plainFast.Serialize(_plain);

        [Benchmark]
        public byte[] FastSerialize_Generic_GenericEmitter() => _genericFast.Serialize(_generic);

        [Benchmark]
        public PlainEmitterBox FastDeserialize_Plain_RobustEmitter() => _plainFast.Deserialize<PlainEmitterBox>(_plainFastBytes);

        [Benchmark]
        public GenericEmitterBox<int> FastDeserialize_Generic_GenericEmitter() => _genericFast.Deserialize<GenericEmitterBox<int>>(_genericFastBytes);
    }
}
