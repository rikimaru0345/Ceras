// A generated formatter's array member, and the formatter the runtime selects for it.
//
// `RobustCodeEmitter.GetConcreteFormatterType` used to name `ArrayFormatter<T>` as the
// field type of every array member. Which array formatter the runtime actually installs
// is a *configuration* decision (`CollectionFormatterResolver`: a raw config with
// `UseReinterpretFormatter` on and a blittable element type gets
// `ReinterpretArrayFormatter<T>` — a sibling of `ArrayFormatter<T>`, not a subclass),
// which a compile-time generator cannot know. The result on the default Fast config was
// an injection failure before a single byte was written:
//   "Injection mismatch for Int32[]: expected ArrayFormatter`1 but got ReinterpretArrayFormatter`1"
//
// The field is now emitted as `IFormatter<T[]>` with `[CerasNoReference]`, so injection
// installs the *specific* formatter the current config selects — `ReinterpretArrayFormatter<T>`
// on the default Fast config (the blit path), `ArrayFormatter<T>` everywhere else — and the
// generated code calls it through the interface. What is pinned here:
//   * the default Fast config round-trips every blittable array member (the reproducer);
//   * the member formatter really is the reinterpret one there, and the bytes really are
//     what `ReinterpretArrayFormatter` writes for the same array;
//   * `UseReinterpretFormatter = false` and a robust context keep `ArrayFormatter<T>`
//     (their bytes are unchanged by the fix);
//   * the generic emitter path, which already emits `IFormatter<T[]>`, round-trips too.
using System;
using System.Buffers;
using System.Reflection;
using System.Runtime.InteropServices;
using Ceras;
using Ceras.Format;
using Ceras.Formatters;
using Ceras.Generated;
using Xunit;

namespace Ceras.Test.Tests.ReinterpretInjection
{
    /// <summary>A self-contained context, so these types cannot renumber another context's type ids.</summary>
    public static class ContextName
    {
        public const string Name = "ReinterpretInjection";
    }

    /// <summary>Blittable: two same-typed members that sort into declaration (and layout) order.</summary>
    [CerasContext(ContextName.Name)]
    [CerasSerializable]
    public struct BlittablePoint
    {
        public int X;
        public int Y;
    }

    [CerasContext(ContextName.Name)]
    [CerasSerializable]
    public class ArrayModel
    {
        public int[] Ints;
        public float[] Floats;
        public byte[] Bytes;
        public BlittablePoint[] Points;
    }

    // One member per model, so a serialized model's payload is exactly one array's
    // encoding and can be compared byte for byte against what the formatter itself writes.
    [CerasContext(ContextName.Name)]
    [CerasSerializable]
    public class IntsOnly { public int[] Ints; }

    [CerasContext(ContextName.Name)]
    [CerasSerializable]
    public class FloatsOnly { public float[] Floats; }

    [CerasContext(ContextName.Name)]
    [CerasSerializable]
    public class BytesOnly { public byte[] Bytes; }

    [CerasContext(ContextName.Name)]
    [CerasSerializable]
    public class PointsOnly { public BlittablePoint[] Points; }

    /// <summary>The generic emitter path: its member fields are already <c>IFormatter&lt;T[]&gt;</c>.</summary>
    [CerasContext(ContextName.Name)]
    [CerasSerializable]
    public class Holder<T>
    {
        public T[] Items;
    }

    [CerasContext(ContextName.Name)]
    [CerasSerializable]
    public class GenericUser
    {
        public Holder<int> Ints;
    }

    public class ReinterpretArrayInjectionTests : TestBase
    {
        /// <summary>The configuration the bug reports: generated formatters, default <c>UseReinterpretFormatter</c>.</summary>
        static CerasFastSerializer Fast() => new CerasFastSerializer(c => c.UseGeneratedFormatters(ContextName.Name));

        static CerasFastSerializer FastNoReinterpret() => new CerasFastSerializer(c =>
        {
            c.UseGeneratedFormatters(ContextName.Name);
            c.UseReinterpretFormatter = false;
        });

        static CerasRobustSerializer Robust() => new CerasRobustSerializer(c => c.UseGeneratedFormatters(ContextName.Name));

        static ArrayModel Model() => new ArrayModel
        {
            Ints = new[] { 5, 6, 7 },
            Floats = new[] { 1.5f, 2.5f },
            Bytes = new byte[] { 0x10, 0x20, 0x30, 0x40 },
            Points = new[] { new BlittablePoint { X = 1, Y = 2 }, new BlittablePoint { X = 3, Y = 4 } },
        };

        // ── The reproducer ────────────────────────────────────────────────────────────────

        [Fact]
        public void Fast_Default_Config_RoundTrips_Every_Blittable_Array_Member()
        {
            var ser = Fast();
            var model = Model();

            var clone = ser.Deserialize<ArrayModel>(ser.Serialize(model));

            Assert.Equal(model.Ints, clone.Ints);
            Assert.Equal(model.Floats, clone.Floats);
            Assert.Equal(model.Bytes, clone.Bytes);
            Assert.Equal(model.Points, clone.Points);
        }

        [Fact]
        public void Fast_Default_Config_RoundTrips_A_Null_Array_Member()
        {
            var ser = Fast();
            var clone = ser.Deserialize<ArrayModel>(ser.Serialize(new ArrayModel()));

            Assert.Null(clone.Ints);
            Assert.Null(clone.Floats);
            Assert.Null(clone.Bytes);
            Assert.Null(clone.Points);
        }

        /// <summary>
        /// The Fast path with generated formatters now takes the blit path for these arrays:
        /// the member payload is exactly what <see cref="ReinterpretArrayFormatter{T}"/>
        /// writes for the same value — a biased length prefix, then the array's memory
        /// image. The root of a Fast serialization carries a reference marker in front
        /// of the model's own payload, which is stripped first.
        /// </summary>
        [Fact]
        public void Fast_Default_Bytes_Are_What_ReinterpretArrayFormatter_Writes()
        {
            var ser = Fast();

            Assert.Equal(ReinterpretBytes(new[] { 5, 6, 7 }), MemberPayload(ser, new IntsOnly { Ints = new[] { 5, 6, 7 } }));
            Assert.Equal(ReinterpretBytes(new[] { 1.5f, 2.5f }), MemberPayload(ser, new FloatsOnly { Floats = new[] { 1.5f, 2.5f } }));
            Assert.Equal(ReinterpretBytes(new byte[] { 0x10, 0x20, 0x30, 0x40 }), MemberPayload(ser, new BytesOnly { Bytes = new byte[] { 0x10, 0x20, 0x30, 0x40 } }));
            Assert.Equal(
                ReinterpretBytes(new[] { new BlittablePoint { X = 1, Y = 2 }, new BlittablePoint { X = 3, Y = 4 } }),
                MemberPayload(ser, new PointsOnly { Points = new[] { new BlittablePoint { X = 1, Y = 2 }, new BlittablePoint { X = 3, Y = 4 } } }));

            // And the same value without the blit writes the same bytes — the image already
            // is the member encoding, which is what makes the two paths agree here.
            var noReinterpret = FastNoReinterpret();
            Assert.Equal(noReinterpret.Serialize(new IntsOnly { Ints = new[] { 5, 6, 7 } }), ser.Serialize(new IntsOnly { Ints = new[] { 5, 6, 7 } }));
        }

        /// <summary>
        /// Names the formatter injection installed into the generated formatter's member
        /// field, which is the direct proof of which path a member takes: the field's
        /// runtime type is the config's selection, not the generator's guess.
        /// </summary>
        [Fact]
        public void Fast_Default_Injects_ReinterpretArrayFormatter_Into_The_Generated_Formatter()
        {
            var formatter = Fast().GetSpecificFormatter(typeof(ArrayModel));

            Assert.IsType<ReinterpretArrayFormatter<int>>(InjectedMemberFormatter(formatter, typeof(int[])));
            Assert.IsType<ReinterpretArrayFormatter<float>>(InjectedMemberFormatter(formatter, typeof(float[])));
            Assert.IsType<ReinterpretArrayFormatter<byte>>(InjectedMemberFormatter(formatter, typeof(byte[])));
            Assert.IsType<ReinterpretArrayFormatter<BlittablePoint>>(InjectedMemberFormatter(formatter, typeof(BlittablePoint[])));
        }

        // ── The two configs that always worked, and must keep working unchanged ──────────

        [Fact]
        public void Fast_Without_Reinterpret_RoundTrips_And_Keeps_ArrayFormatter()
        {
            var ser = FastNoReinterpret();
            var clone = ser.Deserialize<ArrayModel>(ser.Serialize(Model()));

            Assert.Equal(Model().Ints, clone.Ints);
            Assert.Equal(Model().Floats, clone.Floats);
            Assert.Equal(Model().Bytes, clone.Bytes);
            Assert.Equal(Model().Points, clone.Points);

            var formatter = ser.GetSpecificFormatter(typeof(ArrayModel));
            Assert.IsType<ArrayFormatter<int>>(InjectedMemberFormatter(formatter, typeof(int[])));
            Assert.IsType<ArrayFormatter<float>>(InjectedMemberFormatter(formatter, typeof(float[])));
            Assert.IsType<ArrayFormatter<byte>>(InjectedMemberFormatter(formatter, typeof(byte[])));
            Assert.IsType<ArrayFormatter<BlittablePoint>>(InjectedMemberFormatter(formatter, typeof(BlittablePoint[])));
        }

        [Fact]
        public void Robust_RoundTrips_And_Keeps_ArrayFormatter()
        {
            var ser = Robust();
            var bytes = ser.Save(Model(), 1);
            var clone = ser.Load<ArrayModel>(bytes, 1);

            Assert.Equal(Model().Ints, clone.Ints);
            Assert.Equal(Model().Floats, clone.Floats);
            Assert.Equal(Model().Bytes, clone.Bytes);
            Assert.Equal(Model().Points, clone.Points);

            // A robust context never selects the reinterpret formatter, so the member
            // formatters — and therefore the robust bytes — are unchanged by the fix.
            var formatter = ser.GetSpecificFormatter(typeof(ArrayModel));
            Assert.IsType<ArrayFormatter<int>>(InjectedMemberFormatter(formatter, typeof(int[])));
            Assert.IsType<ArrayFormatter<float>>(InjectedMemberFormatter(formatter, typeof(float[])));
            Assert.IsType<ArrayFormatter<byte>>(InjectedMemberFormatter(formatter, typeof(byte[])));
            Assert.IsType<ArrayFormatter<BlittablePoint>>(InjectedMemberFormatter(formatter, typeof(BlittablePoint[])));
        }

        // ── The generic emitter path ───────────────────────────────────────────────────────

        [Fact]
        public void Generic_Holder_Closed_Over_Int_RoundTrips()
        {
            var ser = Fast();
            var user = new GenericUser { Ints = new Holder<int> { Items = new[] { 1, 2, 3 } } };

            var clone = ser.Deserialize<GenericUser>(ser.Serialize(user));

            Assert.Equal(user.Ints.Items, clone.Ints.Items);
        }

        // ── helpers ────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// The model's own payload: everything the serialization wrote after the
        /// root's reference marker, which is the first (and only) thing in front
        /// of it.
        /// </summary>
        static byte[] MemberPayload<T>(CerasFastSerializer ser, T model)
        {
            byte[] bytes = ser.Serialize(model);
            var reader = new SequenceReader<byte>(new ReadOnlySequence<byte>(bytes));
            int marker = SerializerBinary.ReadUInt32Bias(ref reader, Protocol.RefBias);
            Assert.Equal(Protocol.RefNewValueSameType, marker);
            return reader.UnreadSpan.ToArray();
        }

        /// <summary>What <see cref="ReinterpretArrayFormatter{T}"/> writes for <paramref name="array"/>.</summary>
        static byte[] ReinterpretBytes<T>(T[] array) where T : struct
        {
            var formatter = new ReinterpretArrayFormatter<T>(uint.MaxValue);
            var writer = new ArrayBufferWriter<byte>();
            formatter.Serialize(writer, array);
            return writer.WrittenSpan.ToArray();
        }

        /// <summary>
        /// The formatter the generated formatter holds for a member of <paramref name="memberType"/>.
        /// The field is typed <c>ArrayFormatter&lt;T&gt;</c> (the element type) on the concrete
        /// path and <c>IFormatter&lt;T[]&gt;</c> (the array type) on the interface path, so both
        /// spellings are looked for.
        /// </summary>
        static IFormatter InjectedMemberFormatter(IFormatter formatter, Type memberType)
        {
            var concrete = typeof(ArrayFormatter<>).MakeGenericType(memberType.GetElementType());
            var iface = typeof(IFormatter<>).MakeGenericType(memberType);
            foreach (var f in formatter.GetType().GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
            {
                if (f.FieldType != concrete && f.FieldType != iface) continue;
                var value = f.GetValue(formatter);
                if (value != null) return (IFormatter)value;
            }
            throw new InvalidOperationException(
                $"no injected member formatter field for {memberType} on {formatter.GetType()}");
        }
    }
}
