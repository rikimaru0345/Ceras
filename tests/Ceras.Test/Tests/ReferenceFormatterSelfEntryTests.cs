using System;
using System.Buffers;
using System.Reflection;
using Ceras.Exceptions;
using Ceras.Format;
using Ceras.Formatters;
using Xunit;

namespace Ceras.Test
{
    /// <summary>
    /// The self-entry cache of <see cref="ReferenceFormatter{T}"/>: the dispatcher
    /// for <typeparamref name="T"/> itself is remembered, because the runtime type
    /// of a value in a slot declared as T is T in the common case.
    /// <para>
    /// A cache must not change any answer, only the cost of reaching it, so these
    /// tests pin the two properties a cache can get wrong: a value whose runtime
    /// type is not T still takes its own dispatcher (the cache must not swallow the
    /// polymorphic case), and a dispatcher build that fails must fail again on the
    /// next attempt, exactly the same way - a half-built entry in the cache would
    /// answer the second attempt with a null delegate instead of the refusal.
    /// </para>
    /// <para>
    /// The failing-build shape is the one <see cref="ResolveMethodFailureTests"/>
    /// established: an <c>IFormatter&lt;T&gt;</c> that implements the interface
    /// explicitly has no method under its own name, so the exact-type dispatch (the
    /// self case, the only case the cache serves) cannot bind a delegate to it.
    /// </para>
    /// </summary>
    public class ReferenceFormatterSelfEntryTests
    {
        /// <summary>The declared slot type. Not sealed, so its slot's formatter is the general <see cref="ReferenceFormatter{T}"/>.</summary>
        public class Target
        {
            public int Value;
        }

        /// <summary>A runtime type that only ever appears in a <see cref="Target"/>-typed slot.</summary>
        public class DerivedTarget : Target
        {
            public int Extra;
        }

        /// <summary>
        /// Implements the interface explicitly, so both methods exist and satisfy the
        /// interface while reflection names them <c>IFormatter&lt;…&gt;.Serialize</c>.
        /// That is what makes the exact-type dispatch (the self case) fail: it binds
        /// a delegate by name, and there is no method of that name to bind.
        /// </summary>
        public class ExplicitTargetFormatter : IFormatter<Target>
        {
            void IFormatter<Target>.Serialize(IBufferWriter<byte> writer, Target value) => SerializerBinary.WriteInt32(writer, value.Value);
            void IFormatter<Target>.Deserialize(ref SequenceReader<byte> reader, ref Target value)
                => value = new Target { Value = SerializerBinary.ReadInt32(ref reader) };
            public void SerializeUntyped(IBufferWriter<byte> writer, object value) { }
            public void DeserializeUntyped(ref SequenceReader<byte> reader, object container, MemberInfo member) { }
        }

        /// <summary>The same, for the derived runtime type and its extra member.</summary>
        public class ExplicitDerivedFormatter : IFormatter<DerivedTarget>
        {
            void IFormatter<DerivedTarget>.Serialize(IBufferWriter<byte> writer, DerivedTarget value)
            {
                SerializerBinary.WriteInt32(writer, value.Value);
                SerializerBinary.WriteInt32(writer, value.Extra);
            }
            void IFormatter<DerivedTarget>.Deserialize(ref SequenceReader<byte> reader, ref DerivedTarget value)
                => value = new DerivedTarget
                {
                    Value = SerializerBinary.ReadInt32(ref reader),
                    Extra = SerializerBinary.ReadInt32(ref reader),
                };
            public void SerializeUntyped(IBufferWriter<byte> writer, object value) { }
            public void DeserializeUntyped(ref SequenceReader<byte> reader, object container, MemberInfo member) { }
        }

        /// <summary>
        /// The control: the same slot with a formatter that declares its methods under
        /// their own names, so the self dispatch binds a delegate and works. This is
        /// the case the cache exists to serve, and it must keep working through it.
        /// </summary>
        public class ImplicitTargetFormatter : IFormatter<Target>
        {
            public void Serialize(IBufferWriter<byte> writer, Target value) => SerializerBinary.WriteInt32(writer, value.Value);
            public void Deserialize(ref SequenceReader<byte> reader, ref Target value)
                => value = new Target { Value = SerializerBinary.ReadInt32(ref reader) };
            public void SerializeUntyped(IBufferWriter<byte> writer, object value) => Serialize(writer, (Target)value);
            public void DeserializeUntyped(ref SequenceReader<byte> reader, object container, MemberInfo member) { }
        }

        /// <summary>
        /// The self case: the exact-type dispatch is the branch that resolves a method
        /// by name, and an explicitly-implemented formatter has none under its own
        /// name. The first save fails there; the second and third must fail the same
        /// way, which is only true if the failed build cached nothing - a half-built
        /// entry would answer the next attempt with a null delegate (a
        /// <see cref="NullReferenceException"/>), not with the refusal.
        /// </summary>
        [Fact]
        public void AFailingFirstBuild_FailsTheSameWayAgain()
        {
            var ceras = new CerasFastSerializer(c => c.ConfigType<Target>().SetFormatter(new ExplicitTargetFormatter()));

            var first = Assert.Throws<CerasException>(() => ceras.Serialize(new Target { Value = 42 }));
            var second = Assert.Throws<CerasException>(() => ceras.Serialize(new Target { Value = 42 }));
            // A different instance too: the failure is a property of the type's
            // dispatcher build, not of the value that first hit it.
            var third = Assert.Throws<CerasException>(() => ceras.Serialize(new Target { Value = 99 }));

            Assert.Equal(first.Message, second.Message);
            Assert.Equal(first.Message, third.Message);
            // And the refusal is the one the dispatch itself raises - it names the
            // formatter and the method it looked for - rather than a null dispatcher.
            Assert.Contains(nameof(ExplicitTargetFormatter), first.Message);
            Assert.Contains("Serialize(", first.Message);
        }

        /// <summary>
        /// The same failing build on the read side. A NewValueSameType marker names T,
        /// so the reader reaches the same dispatcher build for the self case and must
        /// be refused the same way, repeatedly.
        /// </summary>
        [Fact]
        public void AFailingFirstBuild_FailsTheSameWayAgain_OnRead()
        {
            var ceras = new CerasFastSerializer(c => c.ConfigType<Target>().SetFormatter(new ExplicitTargetFormatter()));

            // A payload that is nothing but the "new value of the declared type"
            // marker: the reader takes the self branch before it reaches the member
            // bytes that were never written.
            var bytes = WriteAMarkerOnlyPayload();

            var first = Assert.Throws<CerasException>(() => ReadAMarkerOnlyPayload(ceras, bytes));
            var second = Assert.Throws<CerasException>(() => ReadAMarkerOnlyPayload(ceras, bytes));

            Assert.Equal(first.Message, second.Message);
            Assert.Contains(nameof(ExplicitTargetFormatter), first.Message);
        }

        /// <summary>A payload that is nothing but the NewValueSameType marker.</summary>
        static byte[] WriteAMarkerOnlyPayload()
        {
            var payload = new ArrayBufferWriter<byte>();
            SerializerBinary.WriteUInt32Bias(payload, Protocol.RefNewValueSameType, Protocol.RefBias);
            return payload.WrittenSpan.ToArray();
        }

        /// <summary>
        /// Reads a marker-only payload, i.e. reaches the dispatcher build for
        /// the self case without any member bytes behind the marker.
        /// </summary>
        static Target? ReadAMarkerOnlyPayload(CerasFastSerializer ceras, byte[] bytes)
        {
            var reader = new SequenceReader<byte>(new ReadOnlySequence<byte>(bytes));
            Target value = null!;
            ceras.Deserialize(ref reader, ref value);
            return value;
        }

        /// <summary>
        /// The cache must not swallow the polymorphic case: a derived runtime type in
        /// a T-declared slot is a different dispatcher, and it keeps working next to
        /// the (here failing) self dispatch, through the same formatter instance.
        /// </summary>
        [Fact]
        public void ADerivedRuntimeType_StillTakesItsOwnDispatcher()
        {
            var ceras = new CerasFastSerializer(c => c.ConfigType<DerivedTarget>().SetFormatter(new ExplicitDerivedFormatter()));

            // Target is not sealed, so the slot's formatter is ReferenceFormatter<Target>:
            // the derived value resolves GetOrCreateEntry(DerivedTarget), not the
            // cache of Target itself.
            var clone = ceras.Deserialize<Target>(ceras.Serialize<Target>(new DerivedTarget { Value = 42, Extra = 7 }));

            var derived = Assert.IsType<DerivedTarget>(clone);
            Assert.Equal(42, derived.Value);
            Assert.Equal(7, derived.Extra);
        }

        /// <summary>
        /// The self case itself, through the cache: a value of exactly T round-trips
        /// with the formatter the cache holds.
        /// </summary>
        [Fact]
        public void TheSelfCase_RoundTripsThroughTheCachedEntry()
        {
            var ceras = new CerasFastSerializer(c => c.ConfigType<Target>().SetFormatter(new ImplicitTargetFormatter()));

            var clone = ceras.Deserialize<Target>(ceras.Serialize(new Target { Value = 42 }));

            Assert.Equal(42, clone.Value);
        }

        /// <summary>
        /// The cache itself: the dispatcher for T is filled by use, not by
        /// construction, and it is filled by the first value whose runtime type is
        /// exactly T - which is the one case every later same-type value then takes
        /// without a dictionary lookup.
        /// </summary>
        [Fact]
        public void TheDispatcherForTIsCached_AfterTheFirstValueOfExactlyT()
        {
            var ceras = new CerasFastSerializer(c => c.ConfigType<Target>().SetFormatter(new ImplicitTargetFormatter()));

            // The formatter is constructed lazily; asking for it here makes the
            // assertion below about *use*, not about construction.
            var formatter = (ReferenceFormatter<Target>)ceras.GetReferenceFormatter(typeof(Target));
            Assert.Null(SelfEntryOf(formatter));

            var clone = ceras.Deserialize<Target>(ceras.Serialize(new Target { Value = 42 }));
            Assert.Equal(42, clone.Value);

            Assert.NotNull(SelfEntryOf(formatter));
        }

        static object? SelfEntryOf(ReferenceFormatter<Target> formatter)
            => typeof(ReferenceFormatter<Target>)
                .GetField("_selfEntry", BindingFlags.NonPublic | BindingFlags.Instance)!
                .GetValue(formatter);
    }
}
