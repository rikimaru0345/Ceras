using System;
using System.Buffers;
using System.Linq;
using Xunit;
using Ceras;
using Ceras.Formatters;

// An enum is written as its underlying type's own fixed-width value, so the eight underlying types
// have to keep producing exactly the bytes they always produced. EnumFormatter<T> is reached by
// runtime resolution (the reflection fallback, a custom resolver, a collection element), not by a
// generated formatter, which is why pinning its bytes directly is the only way to see a change here;
// these are the same SerializerBinary calls the generated path makes.
//
// The expected values are hand-written per type, not recorded from the implementation, so a change to
// the encoding cannot quietly re-record itself as the new expectation. EnumFormatter also used to
// re-discover the underlying type on every value (Enum.GetUnderlyingType, a reflection call) and box
// the value twice per value through `(int)(object)value`. That is invisible here — which is the point:
// this file is the byte contract, and the optimization must leave it untouched.
namespace Ceras.Test.EnumUnderlyingBytes
{
    public enum ByteEnum : byte { Zero = 0, High = 255, Other = 200 }
    public enum SByteEnum : sbyte { Neg = -128, Pos = 127, Other = -100 }
    public enum ShortEnum : short { Min = short.MinValue, Max = short.MaxValue, Other = -30000 }
    public enum UShortEnum : ushort { Max = ushort.MaxValue, Other = 40000 }
    public enum IntEnum : int { Min = int.MinValue, Max = int.MaxValue, Other = -2000000000 }
    public enum UIntEnum : uint { Max = uint.MaxValue, Other = 4000000000 }
    public enum LongEnum : long { Min = long.MinValue, Max = long.MaxValue, Other = -1 }
    public enum ULongEnum : ulong { Max = ulong.MaxValue, Other = 1UL << 63 }

    public class EnumUnderlyingByteTests : TestBase
    {
        static CerasRobustSerializer Serializer() => new CerasRobustSerializer();

        /// <summary>
        /// The formatter Ceras resolves for an enum in robust mode. Reached through the resolver rather
        /// than through <c>Save</c>/<c>Load</c> because a generated formatter writes an enum member inline
        /// and never asks for one.
        /// </summary>
        static IFormatter<T> Formatter<T>() where T : struct, Enum
        {
            var serializer = Serializer();
            return (IFormatter<T>)serializer.GetReferenceFormatter(typeof(T));
        }

        static byte[] SerializeOne<T>(T value) where T : struct, Enum
        {
            var writer = new ArrayBufferWriter<byte>();
            Formatter<T>().Serialize(writer, value);
            return writer.WrittenSpan.ToArray();
        }

        static T DeserializeOne<T>(byte[] bytes) where T : struct, Enum
        {
            var reader = new SequenceReader<byte>(new ReadOnlySequence<byte>(bytes));
            T value = default;
            Formatter<T>().Deserialize(ref reader, ref value);
            return value;
        }

        static void AssertRoundTripsAndPinsBytes<T>(T[] values, string[] expectedHexPerValue) where T : struct, Enum
        {
            Assert.Equal(values.Length, expectedHexPerValue.Length);

            for (int i = 0; i < values.Length; i++)
            {
                var bytes = SerializeOne(values[i]);

                // The encoding: little-endian, at the underlying type's width, with no marker and no
                // padding. Written out per value because the widths and the sign handling differ.
                Assert.Equal(expectedHexPerValue[i], Convert.ToHexString(bytes));

                // And back.
                Assert.Equal(values[i], DeserializeOne<T>(bytes));
            }
        }

        [Fact]
        public void Byte_Underlying_Writes_One_Byte_LittleEndian()
            => AssertRoundTripsAndPinsBytes(
                new[] { ByteEnum.Zero, ByteEnum.High, ByteEnum.Other },
                new[] { "00", "FF", "C8" });

        /// <summary>
        /// A signed underlying type is written as the same bits, not as the two's complement of a
        /// different width: <c>sbyte -100</c> is one byte <c>9C</c>, and <see cref="SerializeOne{T}"/>
        /// going through the same <c>WriteByte</c> as the unsigned case is what makes that so.
        /// </summary>
        [Fact]
        public void SByte_Underlying_Writes_One_Byte_Same_Bits_As_Byte()
            => AssertRoundTripsAndPinsBytes(
                new[] { SByteEnum.Neg, SByteEnum.Pos, SByteEnum.Other },
                new[] { "80", "7F", "9C" });

        [Fact]
        public void Short_Underlying_Writes_Two_Bytes_LittleEndian()
            => AssertRoundTripsAndPinsBytes(
                new[] { ShortEnum.Min, ShortEnum.Max, ShortEnum.Other },
                // -32768 = 0x8000, 32767 = 0x7FFF, -30000 = 0x8AD0, each little-endian.
                new[] { "0080", "FF7F", "D08A" });

        /// <summary>The unsigned form of the same width: <c>ushort.MaxValue</c> is <c>FFFF</c>, not -1.</summary>
        [Fact]
        public void UShort_Underlying_Writes_Two_Bytes_LittleEndian()
            => AssertRoundTripsAndPinsBytes(
                new[] { UShortEnum.Max, UShortEnum.Other },
                // 65535 = 0xFFFF, 40000 = 0x9C40.
                new[] { "FFFF", "409C" });

        [Fact]
        public void Int_Underlying_Writes_Four_Bytes_LittleEndian()
            => AssertRoundTripsAndPinsBytes(
                new[] { IntEnum.Min, IntEnum.Max, IntEnum.Other },
                // -2147483648 = 0x80000000, 2147483647 = 0x7FFFFFFF, -2000000000 = 0x88CA6C00.
                new[] { "00000080", "FFFFFF7F", "006CCA88" });

        [Fact]
        public void UInt_Underlying_Writes_Four_Bytes_LittleEndian()
            => AssertRoundTripsAndPinsBytes(
                new[] { UIntEnum.Max, UIntEnum.Other },
                // 4294967295 = 0xFFFFFFFF, 4000000000 = 0xEE6B2800.
                new[] { "FFFFFFFF", "00286BEE" });

        [Fact]
        public void Long_Underlying_Writes_Eight_Bytes_LittleEndian()
            => AssertRoundTripsAndPinsBytes(
                new[] { LongEnum.Min, LongEnum.Max, LongEnum.Other },
                // long.MinValue = 0x8000000000000000, long.MaxValue = 0x7FFF...FF, -1 = all ones.
                new[] { "0000000000000080", "FFFFFFFFFFFFFF7F", "FFFFFFFFFFFFFFFF" });

        /// <summary>
        /// The one place the sign-extension would show: <c>1UL &lt;&lt; 63</c> has its high bit set and
        /// must not come back as a negative <c>long</c> reinterpretation of itself.
        /// </summary>
        [Fact]
        public void ULong_Underlying_Writes_Eight_Bytes_LittleEndian()
            => AssertRoundTripsAndPinsBytes(
                new[] { ULongEnum.Max, ULongEnum.Other },
                new[] { "FFFFFFFFFFFFFFFF", "0000000000000080" });

        /// <summary>
        /// Every enum Ceras is handed goes through the same eight-branch encoding, so a formatter built
        /// for one underlying type must not be reused for another. They are separate closed generic types,
        /// and this is the check that a cache introduced for the per-type state cannot straddle two of
        /// them. The runtime type name is compared rather than the type itself because
        /// <c>EnumFormatter&lt;T&gt;</c> is a private nested class of the resolver.
        /// </summary>
        [Fact]
        public void The_Eight_Underlying_Types_Produce_Distinct_Formatters()
        {
            var names = new IFormatter[]
            {
                Formatter<ByteEnum>(), Formatter<SByteEnum>(), Formatter<ShortEnum>(), Formatter<UShortEnum>(),
                Formatter<IntEnum>(), Formatter<UIntEnum>(), Formatter<LongEnum>(), Formatter<ULongEnum>(),
            }.Select(f => f.GetType().FullName).ToArray();

            Assert.Equal(8, names.Distinct().Count());
            Assert.All(names, n => Assert.StartsWith("Ceras.Resolvers.PrimitiveResolver+EnumFormatter`1[", n));
        }
    }
}