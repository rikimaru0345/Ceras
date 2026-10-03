using System;
using System.Buffers;
using System.Linq;
using Xunit;
using Ceras;
using Ceras.Formatters;

// MultiDimensionalArrayFormatter used to walk the array with `foreach (var item in baseAr)`, which boxes
// every element of a value-type array on the way out, and to write each element back with
// Array.SetValue, which boxes again on the way in. Both are gone, but the element order is not something
// that can change quietly: the wire format is a rank, the dimension lengths, then the elements in
// row-major order, and that is what these tests pin.
//
// The bytes are taken from the formatter directly rather than from Save/Serialize, so what is pinned is
// this formatter's output and not the reference marker a whole-file round trip puts in front of it. Each
// expectation is spelled out element by element rather than recorded, so a reordering cannot re-record
// itself as the new answer.
namespace Ceras.Test.MultiDimensionalArrayBytes
{
    [CerasSerializable]
    public class MdPoint
    {
        public int X;
        public string Label;
    }

    public class MultiDimensionalArrayByteTests : TestBase
    {
        static CerasFastSerializer Serializer() => new CerasFastSerializer(c => c.AllowReflectionFallback = true);

        static MultiDimensionalArrayFormatter<T> Formatter<T>()
        {
            var serializer = Serializer();
            return new MultiDimensionalArrayFormatter<T>(serializer, serializer.Config.SizeLimits.MaxArraySize);
        }

        /// <summary>
        /// The rank and the dimension lengths, encoded the way <see cref="SerializerBinary.WriteUInt32"/>
        /// encodes them: an LEB128 varint, seven bits per byte, low group first. Every value these tests
        /// use is under 128, so each is a single byte — which is what makes the header readable as a
        /// literal in the assertions below. The zero case is the one that shows it is not fixed-width: a
        /// fixed 4-byte write would have produced <c>00000000</c>.
        /// </summary>
        static string Header(int rank, params int[] lengths)
            => Varint(rank) + string.Concat(lengths.Select(Varint));

        static string Varint(int value)
        {
            Assert.InRange(value, 0, 127); // one byte; these tests stay inside that on purpose
            return value.ToString("X2");
        }

        /// <summary>
        /// The same, with <paramref name="elements"/> appended as fixed-width little-endian ints. Each
        /// element goes through <see cref="BitConverter"/> rather than a hex format, because the wire
        /// order is the byte order and <c>ToString("X8")</c> would print the digits the other way round.
        /// </summary>
        static string Payload(int rank, int[] lengths, int[] elements)
            => Header(rank, lengths)
             + string.Concat(elements.Select(e => Convert.ToHexString(BitConverter.GetBytes(e))));

        /// <typeparamref name="TItem"/> is the *element* type, which is what the formatter is closed over; the
        /// array arrives as a plain <see cref="Array"/> because its rank is not part of the formatter's
        /// generic signature (one closed formatter serves every rank).
        static byte[] Save<TItem>(Array ar)
        {
            var writer = new ArrayBufferWriter<byte>();
            Formatter<TItem>().Serialize(writer, ar);
            return writer.WrittenSpan.ToArray();
        }

        static Array Load<TItem>(byte[] bytes)
        {
            var reader = new SequenceReader<byte>(new ReadOnlySequence<byte>(bytes));
            Array ar = null!;
            Formatter<TItem>().Deserialize(ref reader, ref ar);
            return ar;
        }

        [Fact]
        public void Rank2_Int_Array_Pins_Row_Major_Order()
        {
            var ar = new int[2, 3] { { 1, 2, 3 }, { 4, 5, 6 } };

            Assert.Equal(Payload(2, new[] { 2, 3 }, new[] { 1, 2, 3, 4, 5, 6 }), Convert.ToHexString(Save<int>(ar)));

            var clone = (int[,])Load<int>(Save<int>(ar));
            Assert.Equal(2, clone.GetLength(0));
            Assert.Equal(3, clone.GetLength(1));
            for (int i = 0; i < 2; i++)
                for (int j = 0; j < 3; j++)
                    Assert.Equal(ar[i, j], clone[i, j]);
        }

        [Fact]
        public void Rank3_Int_Array_Pins_Row_Major_Order()
        {
            // A 2x2x3 array, filled so every element says where it sits. The last dimension varies
            // fastest, which is what makes this fail if the walk ever becomes column-major.
            var ar = new int[2, 2, 3];
            for (int i = 0; i < 2; i++)
                for (int j = 0; j < 2; j++)
                    for (int k = 0; k < 3; k++)
                        ar[i, j, k] = 100 * i + 10 * j + k;

            Assert.Equal(Payload(3, new[] { 2, 2, 3 }, new[] { 0, 1, 2, 10, 11, 12, 100, 101, 102, 110, 111, 112 }),
                Convert.ToHexString(Save<int>(ar)));

            var clone = (int[,,])Load<int>(Save<int>(ar));
            Assert.Equal(new[] { 2, 2, 3 }, new[] { clone.GetLength(0), clone.GetLength(1), clone.GetLength(2) });
            for (int i = 0; i < 2; i++)
                for (int j = 0; j < 2; j++)
                    for (int k = 0; k < 3; k++)
                        Assert.Equal(ar[i, j, k], clone[i, j, k]);
        }

        /// <summary>
        /// Non-square on both axes, because a square array cannot tell a row-major walk from a
        /// column-major one.
        /// </summary>
        [Fact]
        public void NonSquare_Rank2_Pins_Row_Major_Order()
        {
            var ar = new int[3, 2] { { 1, 2 }, { 3, 4 }, { 5, 6 } };

            Assert.Equal(Payload(2, new[] { 3, 2 }, new[] { 1, 2, 3, 4, 5, 6 }), Convert.ToHexString(Save<int>(ar)));

            var clone = (int[,])Load<int>(Save<int>(ar));
            Assert.Equal(new[] { 3, 2 }, new[] { clone.GetLength(0), clone.GetLength(1) });
            Assert.Equal(new[] { 1, 2, 3, 4, 5, 6 },
                Enumerable.Range(0, 3).SelectMany(i => Enumerable.Range(0, 2).Select(j => clone[i, j])));
        }

        /// <summary>
        /// Reference-type elements go through ReferenceFormatter, so each one is written as its own payload
        /// behind a marker — never as a raw memory copy of the references. This is what a "the elements are
        /// contiguous, so blit them" fix would silently corrupt, so the bytes are pinned here too.
        /// <para>
        /// The whole file is spelled out: <c>02 02 02</c> is the header, then each element is
        /// <c>02</c> (the reference marker), its <c>X</c> as a fixed-width int, and its <c>Label</c> as a
        /// length-prefixed string. Four separate payloads, never a copy of four reference slots.
        /// </para>
        /// </summary>
        [Fact]
        public void Rank2_Reference_Type_Array_Pins_Elements_Not_A_Memory_Copy()
        {
            var ar = new MdPoint[2, 2];
            for (int i = 0; i < 2; i++)
                for (int j = 0; j < 2; j++)
                    ar[i, j] = new MdPoint { X = 10 * i + j, Label = $"p{i}{j}" };

            var bytes = Save<MdPoint>(ar);
            Assert.Equal(
                "020202"          // rank 2, lengths 2 and 2
                + "020000000004703030"   // marker, X = 0,  "p00"
                + "020100000004703031"   // marker, X = 1,  "p01"
                + "020A00000004703130"   // marker, X = 10, "p10"
                + "020B00000004703131",  // marker, X = 11, "p11"
                Convert.ToHexString(bytes));

            var clone = (MdPoint[,])Load<MdPoint>(bytes);
            Assert.Equal(2, clone.GetLength(0));
            Assert.Equal(2, clone.GetLength(1));
            for (int i = 0; i < 2; i++)
                for (int j = 0; j < 2; j++)
                {
                    Assert.Equal(ar[i, j].X, clone[i, j].X);
                    Assert.Equal($"p{i}{j}", clone[i, j].Label);
                }
        }

        [Fact]
        public void Rank2_Reference_Array_Preserves_Shared_Instances_And_Null_Slots()
        {
            // Distinct values alone cannot detect a reader which assigns a new object
            // for every slot. Span-based element assignment must keep the instance
            // returned by ReferenceFormatter, including aliases and nulls, just as
            // the old Array.SetValue loop did. Exercise the public operation boundary
            // as well as the formatter directly: the array root consumes a reference
            // id only in the former, so the shared element's back-reference differs.
            var shared = new MdPoint { X = 42, Label = "shared" };
            var distinct = new MdPoint { X = 42, Label = "shared" };
            var source = new MdPoint[2, 2] { { shared, null }, { distinct, shared } };

            var direct = (MdPoint[,])Load<MdPoint>(Save<MdPoint>(source));
            var throughApi = Serializer().Deserialize<MdPoint[,]>(Serializer().Serialize(source));
            foreach (var clone in new[] { direct, throughApi })
            {
                Assert.Same(clone[0, 0], clone[1, 1]);
                Assert.NotSame(clone[0, 0], clone[1, 0]);
                Assert.NotSame(shared, clone[0, 0]);
                Assert.Null(clone[0, 1]);
                Assert.Equal(42, clone[0, 0].X);
                Assert.Equal("shared", clone[0, 0].Label);
                Assert.Equal(42, clone[1, 0].X);
                Assert.Equal("shared", clone[1, 0].Label);
            }
        }

        /// <summary>
        /// A zero-length dimension is where "the elements are contiguous" and "there are no elements" have
        /// to agree: the walk must not read or write anything past the header, which is exactly what a
        /// length computed as a product would get wrong.
        /// </summary>
        [Fact]
        public void Empty_Rank2_Array_Writes_Only_The_Header()
        {
            var bytes = Save<int>(new int[3, 0]);
            Assert.Equal(Header(2, 3, 0), Convert.ToHexString(bytes));

            var clone = (int[,])Load<int>(bytes);
            Assert.Equal(3, clone.GetLength(0));
            Assert.Equal(0, clone.GetLength(1));
        }

        /// <summary>
        /// The same bytes through the public API, where the array arrives as a whole-file root behind a
        /// reference marker. Round-tripped rather than byte-pinned: what this pins is that the formatter
        /// reached through resolution is the one the bytes above were taken from.
        /// </summary>
        [Fact]
        public void Rank2_RoundTrips_Through_The_Public_Serializer()
        {
            var ar = new int[2, 2] { { 7, 8 }, { 9, 10 } };

            var bytes = Serializer().Serialize(ar);
            var clone = Serializer().Deserialize<int[,]>(bytes);

            Assert.Equal(2, clone.GetLength(0));
            Assert.Equal(2, clone.GetLength(1));
            Assert.Equal(ar.Cast<int>().ToArray(), clone.Cast<int>().ToArray());
        }
    }
}