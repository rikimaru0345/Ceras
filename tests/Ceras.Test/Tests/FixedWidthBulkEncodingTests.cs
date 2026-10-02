namespace Ceras.Test
{
    using System;
    using System.Buffers;
    using System.Collections.Generic;
    using System.Linq;
    using Ceras.Format;
    using Ceras.Generated;
    using Ceras.Helpers;
    using Xunit;

    /// <summary>
    /// Differential tests for <c>FixedWidthBulkWriter</c>, which replaces the
    /// element-at-a-time path for runs of fixed-width primitives.
    /// <para>
    /// The bulk path is only legitimate if it emits exactly the bytes the per-element
    /// formatters would. Every comparison here is therefore differential: the expected run
    /// is built by writing each element on its own through the single-value formatter, so
    /// the test fails if the two ever disagree - whatever the cause, including endianness.
    /// The reference is a plain object member and not a one-element collection, because
    /// arrays resolve to a collection formatter and a one-element collection takes the
    /// bulk path itself: a reference that shared code with the subject would compare the
    /// bulk path against itself and pass while the bytes were wrong.
    /// </para>
    /// <para>
    /// The bulk writer sits behind three runtime positions, and each is covered here
    /// through the serializer configuration that reaches it:
    /// </para>
    /// <list type="bullet">
    /// <item><description>
    /// <c>ArrayFormatter&lt;TItem&gt;</c>: a <c>T[]</c> under the transient
    /// (<c>CerasFastSerializer</c>) config with <c>UseReinterpretFormatter = false</c> -
    /// with the default <c>true</c> a primitive array resolves to
    /// <c>ReinterpretArrayFormatter</c>, a different, pre-existing bulk path - and a
    /// <c>T[]</c> member under <c>CerasRobustSerializer</c> with generated formatters,
    /// where the member's formatter is the runtime <c>ArrayFormatter</c>.
    /// </description></item>
    /// <item><description>
    /// <c>CollectionFormatter</c>'s <c>List&lt;TItem&gt;</c> fast path: a <c>List&lt;T&gt;</c>
    /// root or member, under both serializers.
    /// </description></item>
    /// <item><description>
    /// The same fast path reached through an interface-typed member: a
    /// <c>List&lt;T&gt;</c> behind <c>IList&lt;T&gt;</c>/<c>ICollection&lt;T&gt;</c>/
    /// <c>IEnumerable&lt;T&gt;</c>. The formatter is chosen from the member's declared
    /// type, so the interface-typed member is what actually exercises the
    /// match-by-runtime-type branch.
    /// </description></item>
    /// </list>
    /// <para>
    /// Values a naive reinterpretation would get wrong are included on purpose:
    /// <see cref="float"/> and <see cref="double"/> bit patterns including NaN payloads and signed
    /// zero, negative numbers, characters above <see cref="short.MaxValue"/>, and every value of
    /// <see cref="byte"/>. <see cref="ByteArrayLayout_IsTheDocumentedLittleEndianRun"/> then pins
    /// the layout literally, so a swap of two bytes cannot hide behind a self-consistent pair.
    /// </para>
    /// <para>
    /// Spans are requested in blocks bounded at 64 KB, so the large cases deliberately cross the
    /// boundary rather than only exercising the single-span case.
    /// </para>
    /// <para>
    /// What this does <em>not</em> cover: the <c>TItem[]</c> fast path inside
    /// <c>CollectionFormatter</c>. A <c>T[]</c> behind an interface-typed member is written by
    /// the reference wrapper dispatching on the runtime type, which hands it to the array's own
    /// formatter (<c>ArrayFormatter</c>, covered above) rather than to the collection formatter
    /// the member was resolved to, so that branch is not reachable from any public position
    /// today. It is enabled together with the <c>List&lt;TItem&gt;</c> branch because it is the
    /// same <see cref="FixedWidthBulkWriter.TryWrite{T}"/> call, and it is covered by
    /// construction: the bytes are the same little-endian fields either way.
    /// </para>
    /// </summary>
    public class FixedWidthBulkEncodingTests
    {
        /// <summary>
        /// A dedicated context for the robust-config holders below, rather than the "Tests"
        /// context other tests use: a context is one finite manifest, and putting these
        /// holders in "Tests" would grow every "Tests"-context save's schema section, which
        /// is not this test's business.
        /// </summary>
        static class BulkContext
        {
            public const string Name = "BulkEncoding";
        }

        /// <summary>
        /// The array-member holder. Under generated formatters the member's field is the
        /// runtime <c>ArrayFormatter&lt;T&gt;</c>, so a save of this holder writes its
        /// element run through the bulk writer.
        /// </summary>
        [CerasContext(BulkContext.Name)]
        [CerasSerializable]
        public class BulkArrayMember<T>
        {
            public T[] Values;
        }

        /// <summary>
        /// The interface-typed collection member. A <c>List&lt;T&gt;</c> in it is written by
        /// <c>CollectionFormatter&lt;List&lt;T&gt;, T&gt;</c> (the reference wrapper for the
        /// declared <c>IList&lt;T&gt;</c> dispatches on the runtime type), whose
        /// <c>List&lt;TItem&gt;</c> fast path is the bulk writer.
        /// </summary>
        [CerasContext(BulkContext.Name)]
        [CerasSerializable]
        public class BulkListMember<T>
        {
            public IList<T> Values;
        }

        /// <summary>
        /// One root whose members are every closed holder the differential below saves on its
        /// own. Discovery walks a root's member graph, so listing the closed holders here is
        /// what puts each of them in this context's manifest - and a type the manifest
        /// describes can be saved as a root itself, which is how each holder is exercised
        /// individually instead of parsing one combined save.
        /// </summary>
        [CerasContext(BulkContext.Name)]
        [CerasSerializable]
        public class BulkRoot
        {
            public BulkArrayMember<byte> ByteArray;
            public BulkArrayMember<sbyte> SByteArray;
            public BulkArrayMember<bool> BoolArray;
            public BulkArrayMember<short> ShortArray;
            public BulkArrayMember<ushort> UShortArray;
            public BulkArrayMember<char> CharArray;
            public BulkArrayMember<int> IntArray;
            public BulkArrayMember<uint> UIntArray;
            public BulkArrayMember<float> FloatArray;
            public BulkArrayMember<long> LongArray;
            public BulkArrayMember<ulong> ULongArray;
            public BulkArrayMember<double> DoubleArray;

            public BulkListMember<byte> ByteList;
            public BulkListMember<sbyte> SByteList;
            public BulkListMember<bool> BoolList;
            public BulkListMember<short> ShortList;
            public BulkListMember<ushort> UShortList;
            public BulkListMember<char> CharList;
            public BulkListMember<int> IntList;
            public BulkListMember<uint> UIntList;
            public BulkListMember<float> FloatList;
            public BulkListMember<long> LongList;
            public BulkListMember<ulong> ULongList;
            public BulkListMember<double> DoubleList;
        }

        /// <summary>
        /// Interface-typed collection members under the transient config, which resolves any
        /// type through the reflection fallback and so needs no context. The runtime value is
        /// always a <c>List&lt;T&gt;</c>, so all three declared shapes reach the same
        /// <c>CollectionFormatter&lt;List&lt;T&gt;, T&gt;</c> fast path.
        /// </summary>
        [CerasSerializable]
        public class IListMember<T> { public IList<T> Values; }

        [CerasSerializable]
        public class ICollectionMember<T> { public ICollection<T> Values; }

        [CerasSerializable]
        public class IEnumerableMember<T> { public IEnumerable<T> Values; }

        /// <summary>
        /// One element per object so the element is written by the single-value formatter. A
        /// value-typed member is stored inline, with no per-member reference marker of its own.
        /// </summary>
        [CerasSerializable]
        public class One<T>
        {
            public T Value;
        }

        // One transient serializer for the whole class: the reference bytes do not depend on
        // which config produced them (every primitive formatter writes the same fixed-width
        // little-endian field in both configs), and the per-operation caches a serializer
        // owns are cleared in Serialize's own finally, so one instance serves every call.
        static readonly CerasFastSerializer Reference = new CerasFastSerializer();

        static readonly CerasFastSerializer NoReinterpret = new CerasFastSerializer(c => c.UseReinterpretFormatter = false);

        static CerasRobustSerializer Robust() => new CerasRobustSerializer(c => c.UseGeneratedFormatters(BulkContext.Name));

        /// <summary>
        /// A robust serializer that may also save a bare primitive array as the root. Such a
        /// shape is not in any manifest, so it has to be declared up front; the declaration
        /// is per-config, so all twelve are made before the first save.
        /// </summary>
        static readonly CerasRobustSerializer RobustRootArrays = new CerasRobustSerializer(c =>
        {
            c.UseGeneratedFormatters(BulkContext.Name);
            c.DeclareRoot(typeof(byte[]));
            c.DeclareRoot(typeof(sbyte[]));
            c.DeclareRoot(typeof(bool[]));
            c.DeclareRoot(typeof(short[]));
            c.DeclareRoot(typeof(ushort[]));
            c.DeclareRoot(typeof(char[]));
            c.DeclareRoot(typeof(int[]));
            c.DeclareRoot(typeof(uint[]));
            c.DeclareRoot(typeof(float[]));
            c.DeclareRoot(typeof(long[]));
            c.DeclareRoot(typeof(ulong[]));
            c.DeclareRoot(typeof(double[]));
        });

        /// <summary>
        /// The bytes the single-value formatter writes for one element, with the reference
        /// marker of the containing object stripped: the independent reference every bulk
        /// run is compared against.
        /// </summary>
        static byte[] ElementBytes<T>(T value)
        {
            var bytes = Reference.Serialize(new One<T> { Value = value });

            var reader = new SequenceReader<byte>(new ReadOnlySequence<byte>(bytes));
            int marker = SerializerBinary.ReadUInt32Bias(ref reader, Protocol.RefBias);
            Assert.Equal(Protocol.RefNewValueSameType, marker);

            return bytes[(int)reader.Consumed..];
        }

        /// <summary>
        /// Bytes per element on the wire, for the types the bulk path handles. Independent of the
        /// code under test, so it can be asserted directly.
        /// </summary>
        static int ElementWidth<T>()
        {
            var t = typeof(T);
            if (t == typeof(byte) || t == typeof(sbyte) || t == typeof(bool)) return 1;
            if (t == typeof(short) || t == typeof(ushort) || t == typeof(char)) return 2;
            if (t == typeof(int) || t == typeof(uint) || t == typeof(float)) return 4;
            if (t == typeof(long) || t == typeof(ulong) || t == typeof(double)) return 8;
            throw new InvalidOperationException($"{t} is not a fixed-width primitive.");
        }

        /// <summary>
        /// The element run of a transient root serialization: the payload after the reference
        /// marker and the element count, both read with the library's own readers so their
        /// width is not assumed. The marker is asserted to be the "new value of exactly this
        /// type" one a fresh root produces, so a run that starts at the wrong offset cannot
        /// pass by sliding.
        /// </summary>
        static byte[] RootRun(byte[] bytes, int expectedCount)
        {
            var reader = new SequenceReader<byte>(new ReadOnlySequence<byte>(bytes));
            int marker = SerializerBinary.ReadUInt32Bias(ref reader, Protocol.RefBias);
            Assert.Equal(Protocol.RefNewValueSameType, marker);

            int count = SerializerBinary.ReadUInt32Bias(ref reader, Protocol.CollectionBias);
            Assert.Equal(expectedCount, count);
            Assert.NotEqual(-1, count);

            return bytes[(int)reader.Consumed..];
        }

        /// <summary>
        /// The last <paramref name="runLength"/> bytes of a serialization. This is how the run
        /// is extracted from a <em>member</em> serialization: a collection member is framed by
        /// the holder's own reference marker, the member's marker and - when the member is
        /// declared as an interface the runtime type does not equal - a type value of variable
        /// width, none of which can be parsed past without the type formatter. Nothing is
        /// written after a collection's elements, so the run is the tail of the payload
        /// however long the framing in front of it is.
        /// </summary>
        static byte[] TrailingRun(byte[] bytes, int runLength)
        {
            Assert.True(bytes.Length >= runLength, $"payload is {bytes.Length} bytes, shorter than the {runLength}-byte run it must end with");
            return bytes[^runLength..];
        }

        /// <summary>
        /// The element run of a robust save: the data section, located through the header's
        /// own section offsets, trimmed to its trailing run. See <see cref="TrailingRun"/> for
        /// why the tail and not a parse.
        /// </summary>
        static byte[] RobustRun(byte[] save, int runLength)
        {
            RobustHeader.Read(save, out _, out _, out _, out long dataSectionOffset, out long stringTableOffset, out _);
            var dataSection = save.AsSpan((int)dataSectionOffset, (int)(stringTableOffset - dataSectionOffset));
            Assert.True(dataSection.Length >= runLength,
                $"data section is {dataSection.Length} bytes, shorter than the {runLength}-byte run it must end with");
            return dataSection.Slice(dataSection.Length - runLength).ToArray();
        }

        /// <summary>
        /// Compares a bulk-written run against the same elements written one at a time. The
        /// expected run is the concatenation of <see cref="ElementBytes"/> over every value,
        /// so this fails if the two ever disagree - whatever the cause, including endianness.
        /// </summary>
        static void AssertRunMatchesElements<T>(T[] values, byte[] run)
        {
            var expected = new List<byte>(values.Length * ElementWidth<T>());
            foreach (var v in values)
                expected.AddRange(ElementBytes(v));

            Assert.Equal(expected, run);
        }

        // ----------------------------------------------------------------------------------
        // (c) T[] under the transient config with UseReinterpretFormatter = false: the
        // ArrayFormatter path. With the default UseReinterpretFormatter = true a primitive
        // array resolves to ReinterpretArrayFormatter instead, which is a different,
        // pre-existing bulk path and not the code under test.
        // ----------------------------------------------------------------------------------

        [Fact]
        public void Int_Array_MatchesTheElementPath()
        {
            // Large enough to cross the internal 64 KB block boundary.
            var values = new int[20_000];
            for (int i = 0; i < values.Length; i++)
                values[i] = i * 7919 - 100_000;
            AssertRunMatchesElements(values, RootRun(NoReinterpret.Serialize(values), values.Length));
        }

        [Fact]
        public void Int_SmallAndEdgeValues_MatchTheElementPath()
        {
            AssertRunMatchesElements(new[] { 0, 1, -1, int.MinValue, int.MaxValue }, RootRun(NoReinterpret.Serialize(new[] { 0, 1, -1, int.MinValue, int.MaxValue }), 5));
            AssertRunMatchesElements(Array.Empty<int>(), RootRun(NoReinterpret.Serialize(Array.Empty<int>()), 0));
            AssertRunMatchesElements(new[] { 42 }, RootRun(NoReinterpret.Serialize(new[] { 42 }), 1));
        }

        [Fact]
        public void EveryByteValue_MatchesTheElementPath()
        {
            var values = new byte[256];
            for (int i = 0; i < 256; i++) values[i] = (byte)i;
            AssertRunMatchesElements(values, RootRun(NoReinterpret.Serialize(values), values.Length));
        }

        [Fact]
        public void SByte_MatchesTheElementPath()
        {
            var values = new sbyte[256];
            for (int i = 0; i < 256; i++) values[i] = (sbyte)(i - 128);
            AssertRunMatchesElements(values, RootRun(NoReinterpret.Serialize(values), values.Length));
        }

        [Fact]
        public void Bool_MatchesTheElementPath()
        {
            // A managed bool's in-memory representation is not something the format may assume, so
            // this is the case a raw byte copy would get wrong.
            var values = new bool[300];
            for (int i = 0; i < values.Length; i++) values[i] = i % 3 == 0;
            AssertRunMatchesElements(values, RootRun(NoReinterpret.Serialize(values), values.Length));
            AssertRunMatchesElements(new[] { true, false, true, true }, RootRun(NoReinterpret.Serialize(new[] { true, false, true, true }), 4));
            AssertRunMatchesElements(Array.Empty<bool>(), RootRun(NoReinterpret.Serialize(Array.Empty<bool>()), 0));
        }

        [Fact]
        public void ShortAndUshort_MatchTheElementPath()
        {
            var shorts = new short[300];
            var ushorts = new ushort[300];
            for (int i = 0; i < 300; i++)
            {
                shorts[i] = (short)(i * 273 - 32768);
                ushorts[i] = (ushort)(i * 547);
            }
            AssertRunMatchesElements(shorts, RootRun(NoReinterpret.Serialize(shorts), shorts.Length));
            AssertRunMatchesElements(ushorts, RootRun(NoReinterpret.Serialize(ushorts), ushorts.Length));
            AssertRunMatchesElements(new short[] { short.MinValue, short.MaxValue, 0 }, RootRun(NoReinterpret.Serialize(new short[] { short.MinValue, short.MaxValue, 0 }), 3));
        }

        [Fact]
        public void Char_MatchesTheElementPath()
        {
            // Includes code units above short.MaxValue, where a signed and an unsigned write of the
            // same bits could disagree if the pair were mismatched.
            var chars = new char[300];
            for (int i = 0; i < 300; i++) chars[i] = (char)(i * 357 + 300);
            AssertRunMatchesElements(chars, RootRun(NoReinterpret.Serialize(chars), chars.Length));
            AssertRunMatchesElements(new[] { 'a', '\0', (char)0xFFFF, (char)0x8000 }, RootRun(NoReinterpret.Serialize(new[] { 'a', '\0', (char)0xFFFF, (char)0x8000 }), 4));
        }

        [Fact]
        public void LongAndUlong_MatchTheElementPath()
        {
            var longs = new long[9_000];
            var ulongs = new ulong[9_000];
            for (int i = 0; i < longs.Length; i++)
            {
                longs[i] = (long)i * 0x0123456789ABCDEFL;
                ulongs[i] = (ulong)i * 0xFEDCBA9876543210UL;
            }
            AssertRunMatchesElements(longs, RootRun(NoReinterpret.Serialize(longs), longs.Length));
            AssertRunMatchesElements(ulongs, RootRun(NoReinterpret.Serialize(ulongs), ulongs.Length));
            AssertRunMatchesElements(new long[] { long.MinValue, long.MaxValue, 0, -1 }, RootRun(NoReinterpret.Serialize(new long[] { long.MinValue, long.MaxValue, 0, -1 }), 4));
        }

        [Fact]
        public void Uint_MatchesTheElementPath()
        {
            var values = new uint[20_000];
            for (int i = 0; i < values.Length; i++) values[i] = (uint)(i * 2654435761u);
            AssertRunMatchesElements(values, RootRun(NoReinterpret.Serialize(values), values.Length));
            AssertRunMatchesElements(new uint[] { 0, uint.MaxValue, 1 }, RootRun(NoReinterpret.Serialize(new uint[] { 0, uint.MaxValue, 1 }), 3));
        }

        [Fact]
        public void Float_MatchesTheElementPath()
        {
            // Bit patterns chosen to include NaN payloads, infinities, subnormals, -0.0 and the sign
            // bit on its own, so nothing is normalised on the way through.
            var values = new float[]
            {
                0f, -0f, 1f, -1f, float.MinValue, float.MaxValue, float.Epsilon,
                float.PositiveInfinity, float.NegativeInfinity, float.NaN, -float.NaN,
                1.401298E-45f, 1.17549435E-38f, 3.40282347E+38f, -3.40282347E+38f,
                0.1f, -0.1f, 12345.6789f, -12345.6789f,
            };
            AssertRunMatchesElements(values, RootRun(NoReinterpret.Serialize(values), values.Length));

            var many = new float[20_000];
            for (int i = 0; i < many.Length; i++)
                many[i] = BitConverter.Int32BitsToSingle(unchecked((int)(unchecked((uint)i * 2654435761u) ^ 0x80000000u)));
            AssertRunMatchesElements(many, RootRun(NoReinterpret.Serialize(many), many.Length));
        }

        [Fact]
        public void Double_MatchesTheElementPath()
        {
            var values = new double[]
            {
                0d, -0d, 1d, -1d, double.MinValue, double.MaxValue, double.Epsilon,
                double.PositiveInfinity, double.NegativeInfinity, double.NaN, -double.NaN,
                4.9406564584124654E-324, 2.2250738585072014E-308, 1.7976931348623157E+308,
                0.1d, -0.1d, 12345.678901234d, -12345.678901234d,
            };
            AssertRunMatchesElements(values, RootRun(NoReinterpret.Serialize(values), values.Length));

            var many = new double[9_000];
            for (int i = 0; i < many.Length; i++)
                many[i] = BitConverter.Int64BitsToDouble(unchecked((long)0x9E3779B97F4A7C15UL * i) ^ long.MinValue);
            AssertRunMatchesElements(many, RootRun(NoReinterpret.Serialize(many), many.Length));
        }

        // ----------------------------------------------------------------------------------
        // (a) List<T> under the transient config: the CollectionFormatter List fast path.
        // ----------------------------------------------------------------------------------

        [Fact]
        public void List_OfEveryHandledType_MatchesTheElementPath()
        {
            AssertListMatches(new List<int> { 0, -1, int.MaxValue, int.MinValue, 7 });
            AssertListMatches(new List<byte> { 0, 1, 255, 128 });
            AssertListMatches(new List<bool> { true, false, true });
            AssertListMatches(new List<long> { long.MinValue, 0, long.MaxValue });
            AssertListMatches(new List<double> { 0d, -0d, double.NaN, 1.5d });
            AssertListMatches(new List<float> { 0f, -0f, float.NaN, 1.5f });
            AssertListMatches(new List<char> { 'a', (char)0xFFFF });
            AssertListMatches(new List<short> { -1, 0, short.MaxValue });
            AssertListMatches(new List<uint> { 0, uint.MaxValue });
            AssertListMatches(new List<sbyte> { -1, 0, 127 });
            AssertListMatches(new List<ulong> { 0, ulong.MaxValue });
            AssertListMatches(new List<ushort> { 0, ushort.MaxValue });
            AssertListMatches(new List<int>());
        }

        /// <summary>A root List&lt;T&gt; is framed exactly like a root array: marker, count, run.</summary>
        static void AssertListMatches<T>(List<T> values)
        {
            var run = RootRun(Reference.Serialize(values), values.Count);
            AssertRunMatchesElements(values.ToArray(), run);
        }

        [Fact]
        public void List_LargeIntRun_MatchesTheElementPath()
        {
            var values = new List<int>(20_000);
            for (int i = 0; i < 20_000; i++) values.Add(i * 7919 - 100_000);
            AssertRunMatchesElements(values.ToArray(), RootRun(Reference.Serialize(values), values.Count));
        }

        // ----------------------------------------------------------------------------------
        // (b) T[] members under the robust config with generated formatters, and bare
        // primitive arrays as robust roots (declared up front, see RobustRootArrays).
        // ----------------------------------------------------------------------------------

        [Fact]
        public void ArrayMember_Robust_MatchesTheElementPath()
        {
            AssertRobustArrayMember(new byte[] { 0, 1, 255, 128 });
            AssertRobustArrayMember(new sbyte[] { -1, 0, 127, sbyte.MinValue });
            AssertRobustArrayMember(new bool[] { true, false, true, true });
            AssertRobustArrayMember(new short[] { -1, 0, short.MaxValue, short.MinValue });
            AssertRobustArrayMember(new ushort[] { 0, ushort.MaxValue, 547 });
            AssertRobustArrayMember(new char[] { 'a', '\0', (char)0xFFFF, (char)0x8000 });
            AssertRobustArrayMember(new int[] { 0, -1, int.MaxValue, int.MinValue, 42 });
            AssertRobustArrayMember(new uint[] { 0, uint.MaxValue, 1 });
            AssertRobustArrayMember(new float[] { 0f, -0f, float.NaN, 1.5f, float.MaxValue });
            AssertRobustArrayMember(new long[] { long.MinValue, 0, long.MaxValue, -1 });
            AssertRobustArrayMember(new ulong[] { 0, ulong.MaxValue, 1 });
            AssertRobustArrayMember(new double[] { 0d, -0d, double.NaN, 1.5d, double.MaxValue });
        }

        static void AssertRobustArrayMember<T>(T[] values)
        {
            var save = Robust().Save(new BulkArrayMember<T> { Values = values }, 1);
            AssertRunMatchesElements(values, RobustRun(save, values.Length * ElementWidth<T>()));
        }

        [Fact]
        public void ArrayMember_Robust_LargeIntRun_MatchesTheElementPath()
        {
            var values = new int[20_000];
            for (int i = 0; i < values.Length; i++) values[i] = i * 7919 - 100_000;
            var save = Robust().Save(new BulkArrayMember<int> { Values = values }, 1);
            AssertRunMatchesElements(values, RobustRun(save, values.Length * ElementWidth<int>()));
        }

        [Fact]
        public void RobustRootArray_MatchesTheElementPath()
        {
            var ints = new int[20_000];
            for (int i = 0; i < ints.Length; i++) ints[i] = i * 7919 - 100_000;
            AssertRunMatchesElements(ints, RobustRun(RobustRootArrays.Save(ints, 1), ints.Length * ElementWidth<int>()));

            var bools = new bool[70_000];
            for (int i = 0; i < bools.Length; i++) bools[i] = (i % 7) < 3;
            AssertRunMatchesElements(bools, RobustRun(RobustRootArrays.Save(bools, 1), bools.Length));
        }

        // ----------------------------------------------------------------------------------
        // (d) a List<T> reached through an interface-typed member. Under the transient
        // config the member is framed by the holder's marker, the member's marker and a
        // type value (the declared type differs from the runtime List<T>), so the run is
        // the payload's tail; under the robust config the same framing is written by the
        // generated formatter's injected reference wrapper.
        // ----------------------------------------------------------------------------------

        [Fact]
        public void ListBehindInterfaceMember_MatchesTheElementPath()
        {
            AssertInterfaceMember(new List<int> { 0, -1, int.MaxValue, int.MinValue, 7 });
            AssertInterfaceMember(new List<byte> { 0, 1, 255, 128 });
            AssertInterfaceMember(new List<bool> { true, false, true });
            AssertInterfaceMember(new List<long> { long.MinValue, 0, long.MaxValue });
            AssertInterfaceMember(new List<double> { 0d, -0d, double.NaN, 1.5d });
            AssertInterfaceMember(new List<float> { 0f, -0f, float.NaN, 1.5f });
            AssertInterfaceMember(new List<char> { 'a', (char)0xFFFF });
            AssertInterfaceMember(new List<short> { -1, 0, short.MaxValue });
            AssertInterfaceMember(new List<uint> { 0, uint.MaxValue });
            AssertInterfaceMember(new List<sbyte> { -1, 0, 127 });
            AssertInterfaceMember(new List<ulong> { 0, ulong.MaxValue });
            AssertInterfaceMember(new List<ushort> { 0, ushort.MaxValue });
        }

        /// <summary>
        /// The same List&lt;T&gt; behind every interface shape the transient config accepts for
        /// a member, including <c>IEnumerable&lt;T&gt;</c> - the declared type with the least
        /// in common with the runtime type.
        /// </summary>
        static void AssertInterfaceMember<T>(List<T> values)
        {
            var expected = values.ToArray();
            AssertRunMatchesElements(expected, TrailingRun(Reference.Serialize(new IListMember<T> { Values = values }), expected.Length * ElementWidth<T>()));
            AssertRunMatchesElements(expected, TrailingRun(Reference.Serialize(new ICollectionMember<T> { Values = values }), expected.Length * ElementWidth<T>()));
            AssertRunMatchesElements(expected, TrailingRun(Reference.Serialize(new IEnumerableMember<T> { Values = values }), expected.Length * ElementWidth<T>()));
        }

        [Fact]
        public void ListBehindInterfaceMember_LargeIntRun_MatchesTheElementPath()
        {
            var values = new List<int>(20_000);
            for (int i = 0; i < values.Count; i++) values[i] = i * 7919 - 100_000;
            var save = Reference.Serialize(new IListMember<int> { Values = values });
            AssertRunMatchesElements(values.ToArray(), TrailingRun(save, values.Count * ElementWidth<int>()));
        }

        [Fact]
        public void ListBehindInterfaceMember_Robust_MatchesTheElementPath()
        {
            AssertRobustListMember(new List<int> { 0, -1, int.MaxValue, int.MinValue, 7 });
            AssertRobustListMember(new List<byte> { 0, 1, 255, 128 });
            AssertRobustListMember(new List<bool> { true, false, true });
            AssertRobustListMember(new List<long> { long.MinValue, 0, long.MaxValue });
            AssertRobustListMember(new List<double> { 0d, -0d, double.NaN, 1.5d });
            AssertRobustListMember(new List<float> { 0f, -0f, float.NaN, 1.5f });
            AssertRobustListMember(new List<char> { 'a', (char)0xFFFF });
            AssertRobustListMember(new List<short> { -1, 0, short.MaxValue });
            AssertRobustListMember(new List<uint> { 0, uint.MaxValue });
            AssertRobustListMember(new List<sbyte> { -1, 0, 127 });
            AssertRobustListMember(new List<ulong> { 0, ulong.MaxValue });
            AssertRobustListMember(new List<ushort> { 0, ushort.MaxValue });
        }

        static void AssertRobustListMember<T>(List<T> values)
        {
            var save = Robust().Save(new BulkListMember<T> { Values = values }, 1);
            AssertRunMatchesElements(values.ToArray(), RobustRun(save, values.Count * ElementWidth<T>()));
        }

        [Fact]
        public void ListBehindInterfaceMember_Robust_LargeIntRun_MatchesTheElementPath()
        {
            var values = new List<int>(20_000);
            for (int i = 0; i < values.Count; i++) values[i] = i * 7919 - 100_000;
            var save = Robust().Save(new BulkListMember<int> { Values = values }, 1);
            AssertRunMatchesElements(values.ToArray(), RobustRun(save, values.Count * ElementWidth<int>()));
        }

        /// <summary>
        /// The encoding itself, spelled out. This is the assertion that actually pins the wire
        /// format: length is the element count, and every element is a fixed-width little-endian
        /// field, so the whole run is independent of how many spans the writer asked for. Both
        /// shapes that reach the bulk writer are pinned: a transient root array (the
        /// <c>ArrayFormatter</c> path) and a transient root list (the collection fast path).
        /// </summary>
        [Fact]
        public void ByteArrayLayout_IsTheDocumentedLittleEndianRun()
        {
            Assert.Equal(
                new byte[] { 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08 },
                RootRun(NoReinterpret.Serialize(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 }), 8));

            // 1 as int is 01 00 00 00 little-endian, not 00 00 00 01.
            Assert.Equal(
                new byte[] { 0x01, 0x00, 0x00, 0x00, 0xFF, 0xFF, 0xFF, 0xFF },
                RootRun(NoReinterpret.Serialize(new[] { 1, -1 }), 2));
            Assert.Equal(
                new byte[] { 0x01, 0x00, 0x00, 0x00, 0xFF, 0xFF, 0xFF, 0xFF },
                RootRun(Reference.Serialize(new List<int> { 1, -1 }), 2));

            Assert.Equal(
                new byte[] { 0xFF, 0xFF, 0xFF, 0xFF, 0x00, 0x00, 0x00, 0x80 },
                RootRun(NoReinterpret.Serialize(new[] { -1, int.MinValue }), 2));
            Assert.Equal(
                new byte[] { 0xFF, 0xFF, 0xFF, 0xFF, 0x00, 0x00, 0x00, 0x80 },
                RootRun(Reference.Serialize(new List<int> { -1, int.MinValue }), 2));

            // Two bytes per short, little-endian.
            Assert.Equal(
                new byte[] { 0x01, 0x00, 0xFF, 0x7F },
                RootRun(NoReinterpret.Serialize(new short[] { 1, short.MaxValue }), 2));

            // Eight per long.
            Assert.Equal(
                new byte[] { 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00 },
                RootRun(NoReinterpret.Serialize(new long[] { 1 }), 1));
            Assert.Equal(
                new byte[] { 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00 },
                RootRun(Reference.Serialize(new List<long> { 1 }), 1));

            // 1.0f is 0x3F800000, little-endian 00 00 80 3F.
            Assert.Equal(
                new byte[] { 0x00, 0x00, 0x80, 0x3F },
                RootRun(NoReinterpret.Serialize(new[] { 1.0f }), 1));

            // 1.0d is 0x3FF0000000000000, little-endian 00 00 00 00 00 00 F0 3F.
            Assert.Equal(
                new byte[] { 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0xF0, 0x3F },
                RootRun(NoReinterpret.Serialize(new[] { 1.0d }), 1));
            Assert.Equal(
                new byte[] { 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0xF0, 0x3F },
                RootRun(Reference.Serialize(new List<double> { 1.0d }), 1));

            // true is 01, false is 00 - stated, not copied.
            Assert.Equal(new byte[] { 0x01, 0x00, 0x01 }, RootRun(NoReinterpret.Serialize(new[] { true, false, true }), 3));
            Assert.Equal(new byte[] { 0x01, 0x00, 0x01 }, RootRun(Reference.Serialize(new List<bool> { true, false, true }), 3));
        }

        /// <summary>
        /// Every handled type has to survive a round trip at a size that crosses the internal 64 KB
        /// block boundary, because a bug that only appears on the second block would otherwise pass.
        /// The transient root shapes, the robust member shapes and the interface-typed members are
        /// all round-tripped, so the read side of every enabled path is covered too.
        /// </summary>
        [Fact]
        public void EveryHandledType_RoundTripsAcrossBlockBoundaries()
        {
            const int N = 40_000;   // 40k * 8 bytes = 320 KB, five blocks

            var ints = Enumerable.Range(0, N).Select(i => i * 3 - 60_000).ToArray();
            Assert.Equal(ints, NoReinterpret.Deserialize<int[]>(NoReinterpret.Serialize(ints)));
            Assert.Equal(new List<int>(ints), Reference.Deserialize<List<int>>(Reference.Serialize(new List<int>(ints))));

            var longs = Enumerable.Range(0, N).Select(i => (long)i * 0x0123456789ABCDEFL).ToArray();
            Assert.Equal(longs, NoReinterpret.Deserialize<long[]>(NoReinterpret.Serialize(longs)));
            Assert.Equal(new List<long>(longs), Reference.Deserialize<List<long>>(Reference.Serialize(new List<long>(longs))));

            var doubles = Enumerable.Range(0, N).Select(i => i * 1.5d).ToArray();
            Assert.Equal(doubles, NoReinterpret.Deserialize<double[]>(NoReinterpret.Serialize(doubles)));
            Assert.Equal(new List<double>(doubles), Reference.Deserialize<List<double>>(Reference.Serialize(new List<double>(doubles))));

            var floats = Enumerable.Range(0, N).Select(i => (float)(i * 0.25d)).ToArray();
            Assert.Equal(floats, NoReinterpret.Deserialize<float[]>(NoReinterpret.Serialize(floats)));
            Assert.Equal(new List<float>(floats), Reference.Deserialize<List<float>>(Reference.Serialize(new List<float>(floats))));

            var bytes = Enumerable.Range(0, N).Select(i => (byte)(i * 31)).ToArray();
            Assert.Equal(bytes, NoReinterpret.Deserialize<byte[]>(NoReinterpret.Serialize(bytes)));
            Assert.Equal(new List<byte>(bytes), Reference.Deserialize<List<byte>>(Reference.Serialize(new List<byte>(bytes))));

            var bools = Enumerable.Range(0, N).Select(i => i % 5 < 2).ToArray();
            Assert.Equal(bools, NoReinterpret.Deserialize<bool[]>(NoReinterpret.Serialize(bools)));
            Assert.Equal(new List<bool>(bools), Reference.Deserialize<List<bool>>(Reference.Serialize(new List<bool>(bools))));

            var shorts = Enumerable.Range(0, N).Select(i => (short)(i * 271)).ToList();
            Assert.Equal(shorts, Reference.Deserialize<List<short>>(Reference.Serialize(shorts)));
            Assert.Equal(shorts, Reference.Deserialize<IListMember<short>>(Reference.Serialize(new IListMember<short> { Values = shorts })).Values);
            Assert.Equal(shorts, Reference.Deserialize<IEnumerableMember<short>>(Reference.Serialize(new IEnumerableMember<short> { Values = shorts })).Values);

            // The robust member shapes: the same elements through the generated formatters.
            var robust = Robust();
            Assert.Equal(ints, robust.Load<BulkArrayMember<int>>(robust.Save(new BulkArrayMember<int> { Values = ints }, 1), 1).Values);
            Assert.Equal(new List<int>(ints), robust.Load<BulkListMember<int>>(robust.Save(new BulkListMember<int> { Values = new List<int>(ints) }, 1), 1).Values);
            Assert.Equal(longs, robust.Load<BulkArrayMember<long>>(robust.Save(new BulkArrayMember<long> { Values = longs }, 1), 1).Values);
            Assert.Equal(new List<double>(doubles), robust.Load<BulkListMember<double>>(robust.Save(new BulkListMember<double> { Values = new List<double>(doubles) }, 1), 1).Values);
            Assert.Equal(bools, robust.Load<BulkArrayMember<bool>>(robust.Save(new BulkArrayMember<bool> { Values = bools }, 1), 1).Values);
            Assert.Equal(bytes, RobustRootArrays.Load<byte[]>(RobustRootArrays.Save(bytes, 1), 1));
        }

        /// <summary>
        /// A large bool array is the case called out in the roadmap: it crosses several blocks and is
        /// the type most likely to be mishandled by a byte copy.
        /// </summary>
        [Fact]
        public void LargeBoolArray_RoundTrips()
        {
            var values = new bool[70_000];
            for (int i = 0; i < values.Length; i++) values[i] = (i % 7) < 3;

            Assert.Equal(values, NoReinterpret.Deserialize<bool[]>(NoReinterpret.Serialize(values)));
            Assert.Equal(new List<bool>(values), Reference.Deserialize<List<bool>>(Reference.Serialize(new List<bool>(values))));

            var robust = Robust();
            Assert.Equal(values, robust.Load<BulkArrayMember<bool>>(robust.Save(new BulkArrayMember<bool> { Values = values }, 1), 1).Values);
        }

        [Fact]
        public void UnsupportedElementTypes_StillRoundTrip()
        {
            var ceras = new CerasFastSerializer();

            var decimals = new[] { decimal.MaxValue, decimal.MinValue, 0m, 1.5m, -2.25m };
            Assert.Equal(decimals, ceras.Deserialize<decimal[]>(ceras.Serialize(decimals)));

            var strings = new[] { "a", "bb", "", "cccc" };
            Assert.Equal(strings, ceras.Deserialize<string[]>(ceras.Serialize(strings)));

            var objects = new object[] { 1, "two", 3.0, null };
            var clone = ceras.Deserialize<object[]>(ceras.Serialize(objects));
            Assert.Equal(4, clone.Length);

            // A reference type element must not be mistaken for a fixed-width one.
            var mixed = new List<object> { 1, 2, 3 };
            Assert.Equal(3, ceras.Deserialize<List<object>>(ceras.Serialize(mixed)).Count);
        }
    }
}
