// A formatter is cached *before* it is prepared, because that is the only order in which a type
// cycle resolves: a self-typed member of a sealed type has to reach the formatter of the type
// being prepared, and there is no other instance of it (see PrepareAndCache and
// ReflectionFallbackRecursionTests, which is where that ordering was established).
//
// The cost of that order is that a preparation which throws leaves a half-prepared formatter
// published, and PrepareAndCache used to take back exactly one cache entry - the specific
// formatter of the type whose preparation failed. That is not the set of things the refusal
// published. While the preparation is in flight, its dependents bind to it and are cached too:
//
//   * ReferenceFormatter_KnownSealedType<T> (every sealed reference type) takes the specific
//     formatter in its *constructor*, so a self-typed member publishes a reference formatter that
//     holds the formatter that was still being prepared;
//   * every member type that resolves to completion publishes formatters of its own before the
//     enclosing type has finished;
//   * the per-closed-type slot in GetFormatter<T>'s table, the injected fields of a formatter the
//     caller handed to Ceras, the resolver's own instance cache and the static dispatcher pair.
//
// So the second save of such a type did not reach the decision that refused it. It took the
// cached reference formatter, which pointed at the abandoned formatter, and died with a
// NullReferenceException from inside it - a member array entry that was never filled in, or a
// generated formatter's uninjected field. A NullReferenceException is not a refusal: it names
// nothing about the member, the type or the configuration that caused it.
//
// What is pinned here:
//
//   * a refusal raised inside a recursive preparation is raised again, identically, on every
//     attempt, and as the same typed exception - the shape that used to degrade to an NRE;
//   * a dependent formatter that *completed* during the failed preparation (its own formatter was
//     whole, only the one it captured was not) does not survive it. This is the case clearing the
//     root alone does not reach: nothing about the dependent's own entry is wrong, so nothing
//     about it looks wrong;
//   * a mutually recursive pair behaves like the self-referential one;
//   * the serializer is not wedged: the bytes of a healthy graph are identical before and after a
//     refusal, and a type whose formatter completed during the failed preparation round-trips and
//     produces the same bytes as it does on a serializer that never refused anything;
//   * the same, for a source-generated formatter and for a custom formatter the caller handed to
//     Ceras - the latter is the same instance on every attempt, so the retry injects into an
//     object the failed attempt already touched;
//   * the static door (SerializeStatic) publishes the same way and has to unwind the same way.
using System;
using System.Buffers;
using Ceras;
using Ceras.Exceptions;
using Ceras.Generated;
using Ceras.Formatters;
using Xunit;

namespace Ceras.Test.Tests.FailedPreparationRollback
{
    public class FailedPreparationRollbackTests : TestBase
    {
        /// <summary>Raw path, fallback enabled: the only route these undeclared types have.</summary>
        static CerasFastSerializer Raw_Reflected() => new CerasFastSerializer(c => c.AllowReflectionFallback = true);

        // ── the shape the probe proved: the refusal, then an NRE from the abandoned formatter ────

        [Fact]
        public void A_Refused_Recursive_Preparation_Refuses_On_Every_Attempt()
        {
            // Sealed and self-referential on purpose. A sealed member type binds
            // ReferenceFormatter_KnownSealedType<T>, which resolves T's specific formatter in its
            // constructor - that is the one shape that publishes a reference formatter pointing at a
            // formatter that has not finished being prepared. An unsealed one binds
            // ReferenceFormatter<T>, which resolves lazily at the first value and therefore never
            // cached the half-built instance; that is why the existing regression test (whose outer
            // type has no member of its own type) passed while this one did not.
            var ceras = Raw_Reflected();

            for (int attempt = 1; attempt <= 2; attempt++)
            {
                var refusal = Assert.Throws<BannedTypeException>(() => ceras.Serialize(new RecursiveRefused()));
                Assert.Contains("'D'", refusal.Message, StringComparison.Ordinal);
            }

            // Not a stale entry left behind by the second refusal either - a third attempt is still
            // the same refusal.
            Assert.Throws<BannedTypeException>(() => ceras.Serialize(new RecursiveRefused()));
        }

        // ── the case clearing the root alone does not reach ──────────────────────────────────

        [Fact]
        public void A_Dependent_Formatter_That_Captured_The_Abandoned_Root_Does_Not_Survive_The_Refusal()
        {
            // Mid completes its own preparation while the root's is still running - its member is a
            // reference back to the root, which resolves to the formatter being prepared and is
            // accepted as the cycle-breaker - and it is cached. Only afterwards does the root's
            // second member refuse. So after the refusal there are two cached formatters: the
            // root's, whose reference formatter holds the abandoned formatter, and Mid's, which is
            // perfectly whole on its own terms and holds the same abandoned formatter one level
            // down.
            //
            // Nothing about Mid's entry looks wrong, which is why clearing the root alone did not
            // help: serializing a Mid afterwards walks straight into the abandoned formatter.
            var ceras = Raw_Reflected();

            Assert.Throws<BannedTypeException>(() => ceras.Serialize(new RootWithDependent()));

            var second = Assert.Throws<BannedTypeException>(() => ceras.Serialize(new RootWithDependent()));

            // A save that starts at the dependent is a *different* operation from the one that
            // refused, and it has to reach the same decision rather than a formatter that was
            // abandoned by it.
            Assert.Throws<BannedTypeException>(() => ceras.Serialize(new MidWithBackRef()));
            Assert.Contains("'D'", second.Message, StringComparison.Ordinal);
        }

        // ── mutually recursive, which is the same shape with two types in the cycle ─────────────

        [Fact]
        public void A_Mutually_Recursive_Pair_Whose_Resolution_Refuses_Refuses_On_Every_Attempt()
        {
            // Two sealed types, each holding the other, and the refusal at the far end of the cycle
            // rather than at the root. Every attempt builds two formatters and one reference
            // formatter for each; nothing that is published on the way can be left behind.
            var ceras = Raw_Reflected();

            for (int attempt = 1; attempt <= 2; attempt++)
            {
                var refusal = Assert.Throws<BannedTypeException>(() => ceras.Serialize(new MutA { B = new MutB() }));
                Assert.Contains("'D'", refusal.Message, StringComparison.Ordinal);
            }
        }

        // ── the serializer is still usable afterwards, and still byte-identical ────────────────

        [Fact]
        public void A_Refusal_Leaves_The_Serializer_Usable_And_The_Bytes_Unchanged()
        {
            var ceras = Raw_Reflected();

            var healthy = new SelfRefNode { V = 42, Next = new SelfRefNode { V = 7 } };
            var before = ceras.Serialize(healthy);

            Assert.Throws<BannedTypeException>(() => ceras.Serialize(new RootWithSurvivor()));

            // Unchanged, byte for byte: the refusal ran no write, so it can have left no state that
            // a later write would read.
            Assert.Equal(before, ceras.Serialize(healthy));

            // Survivor is the type whose preparation *completed* during the failed one, so its
            // formatter was published and has to be taken back - it could have captured the
            // formatter that was abandoned, and nothing about Survivor's own entry says whether it
            // did. The next use therefore builds it again, and has to produce what a serializer
            // which never refused anything produces.
            var ceras2 = Raw_Reflected();
            var survivor = new Survivor { V = 5 };
            var back = ceras.Deserialize<Survivor>(ceras.Serialize(survivor));
            Assert.Equal(5, back.V);
            Assert.Equal(ceras2.Serialize(survivor), ceras.Serialize(survivor));

            // And the whole healthy graph still round-trips.
            var roundTripped = ceras.Deserialize<SelfRefNode>(before);
            Assert.Equal(42, roundTripped.V);
            Assert.Equal(7, roundTripped.Next!.V);
        }

        // ── an array member: the resolver's own instance cache ────────────────────────────────

        [Fact]
        public void A_Collection_Formatter_Published_During_A_Refused_Preparation_Does_Not_Survive_It()
        {
            // The array path, where the reference formatter of the array type takes the element's
            // reference formatter in its constructor - so the array's formatter, and the element's,
            // are published while the root's preparation is still running, and both are one step
            // further from the refusal than the root itself is.
            //
            // ArrayElement is what makes it reachable: its one member leads back to *this* root, so
            // the element and the array both resolve to completion *before* the root's second member
            // refuses, and their formatters are in the caches when the refusal unwinds. An element
            // whose member led somewhere else would have failed inside the array formatter's
            // constructor instead, before the instance was ever cached.
            var ceras = Raw_Reflected();

            Assert.Throws<BannedTypeException>(() => ceras.Serialize(new RootWithArray()));

            // A value, not a null: with Back empty the write would stop at the null marker and never
            // reach the formatter that was abandoned. Reaching it is the point - it has to end in the
            // refusal that started all this, not in the abandoned root's null member entry.
            Assert.Throws<BannedTypeException>(() => ceras.Serialize(new[] { new ArrayElement { Back = new RootWithArray() } }));

            // And an array that has nothing to do with the refused graph is unaffected.
            Assert.Equal(new[] { 1, 2, 3 }, ceras.Deserialize<int[]>(ceras.Serialize(new[] { 1, 2, 3 })));

            // What this does *not* isolate is the resolver's own instance cache: with that one
            // rollback disabled this test still passes, because PrepareFormatter resolves the array
            // formatter's injected element field again on every preparation, so the refusal is
            // re-raised before the retained instance can be used to write. That is a property of
            // today's array formatter, not of the cache - which is why the entry is taken back
            // anyway, so the rule this whole change is about (nothing published during a failed
            // preparation survives it) does not depend on it. See
            // CerasSerializer.FormatterCacheWrite for what is and is not covered.
        }

        // ── the generated door: the same publication, from source-generated code ──────────────

        [Fact]
        public void A_Generated_Formatter_Whose_Preparation_Refuses_Refuses_On_Every_Attempt()
        {
            // The fallback is where the bug was found, but the ordering that makes it possible is not
            // the fallback's: PrepareFormatter resolves the member formatters of a *generated*
            // formatter at exactly the same point (after the cache write, before anything uses the
            // formatter), and a generated member of the type's own type binds the same eager
            // ReferenceFormatter_KnownSealedType. So the same rollback has to cover it.
            //
            // The refused member carries a custom formatter whose *injection* refuses, not a banned
            // shape: the generator rejects a banned shape as a compile error (CERAS031) rather than
            // letting the refusal happen at run time, so this is the shape that can actually reach a
            // generated formatter's preparation.
            var ceras = new CerasFastSerializer(c =>
            {
                c.AllowReflectionFallback = true;
                // What puts the *generated* formatters of this assembly in play; without it a
                // declared type is served by the fallback like any other.
                c.UseGeneratedFormatters(FailedPreparationRollbackGenerated.GeneratedContext);
                c.ConfigType<GenRefused>().CustomFormatter = new GenRefusedFormatter();
            });

            for (int attempt = 1; attempt <= 2; attempt++)
                Assert.Throws<BannedTypeException>(() => ceras.Serialize(new GenRoot()));

            // Not the fallback this time: the point is that this type's formatter is generated.
            // Asked of a healthy declared type, because asking *here* is the refusal - resolving
            // GenRoot's formatter is exactly what walks into the member that refuses.
            Assert.StartsWith("Ceras.Generated", ceras.GetSpecificFormatter(typeof(GenHealthy))!.GetType().FullName!, StringComparison.Ordinal);
        }

        // ── a formatter the caller owns: same instance, so the retry re-injects into it ────────

        [Fact]
        public void A_Custom_Formatter_That_Refused_Is_Prepared_Again_On_The_Same_Instance()
        {
            // TypeConfig.CustomFormatter hands back the same formatter instance on every attempt,
            // and PrepareFormatter injects into it: the healthy member's formatter first, the
            // refused one second (fields are injected in metadata order). So the first attempt
            // leaves that instance holding the formatter Ceras resolved for the healthy member - and
            // a retry that put the taken-back cache entries back without putting the injected field
            // back would find a *new* formatter to inject there and report an injection conflict,
            // which says nothing at all about the member that was actually refused.
            var ceras = new CerasFastSerializer(Config_RefusingCustomFormatter(out var custom));

            for (int attempt = 1; attempt <= 2; attempt++)
            {
                var refusal = Assert.Throws<BannedTypeException>(() => ceras.Serialize(new CustomFormatted()));
                Assert.Contains("'D'", refusal.Message, StringComparison.Ordinal);
            }

            // Both attempts prepared the same instance, and the field the first one filled is empty
            // again - which is what let the second one fill it, rather than reject it as a conflict.
            Assert.Equal(2, custom.PrepareAttempts);
            Assert.Null(custom.Healthy);

            // The same kind of formatter, in a serializer where nothing refuses: it prepares once,
            // both fields are filled, and it writes.
            var ceras2 = new CerasFastSerializer(Config_AcceptingCustomFormatter(out var accepting));
            var back = ceras2.Deserialize<CustomFormatted>(ceras2.Serialize(new CustomFormatted { V = 3 }));
            Assert.Equal(3, back.V);
            Assert.Equal(1, accepting.PrepareAttempts);
            Assert.NotNull(accepting.Healthy);
        }

        static CerasRawConfig Config_RefusingCustomFormatter(out RefusingMemberFormatter formatter)
            => Config_CustomFormatter(out formatter);

        static CerasRawConfig Config_AcceptingCustomFormatter(out RefusingMemberFormatter formatter)
        {
            var config = Config_CustomFormatter(out formatter);
            // The refusal itself is what varies: give the member a formatter and the same custom
            // formatter prepares cleanly, which is what says the refusal was about that member and
            // not about this formatter.
            config.ConfigType<RefusedLeaf>().CustomFormatter = new RefusedLeafFormatter();
            return config;
        }

        static CerasRawConfig Config_CustomFormatter(out RefusingMemberFormatter formatter)
        {
            var config = new CerasRawConfig();
            config.AllowReflectionFallback = true;
            formatter = new RefusingMemberFormatter();
            config.ConfigType<CustomFormatted>().CustomFormatter = formatter;
            return config;
        }

        /// <summary>
        /// Two injected formatter fields, the second of which Ceras cannot resolve. The healthy one
        /// is the point of the test: it is what a retry finds already filled, by the attempt that
        /// failed - the same instance, because a configured CustomFormatter is built once.
        /// </summary>
        sealed class RefusingMemberFormatter : FormatterBase<CustomFormatted>
        {
            public IFormatter<Survivor>? Healthy;
            public IFormatter<RefusedLeaf>? Refused;
            public int PrepareAttempts;

            // Counts preparations without touching an injected field: PrepareFormatter invokes
            // Initialize *before* it injects, so an Initialize that used one would run against
            // null - which is also why the rollback leaves the serializer, config, limits and
            // registry injected and takes back only resolved formatters.
            protected override void Initialize() => PrepareAttempts++;

            public override void Serialize(IBufferWriter<byte> writer, CustomFormatted value) => SerializerBinary.WriteInt32Fixed(writer, value.V);
            public override void Deserialize(ref SequenceReader<byte> reader, ref CustomFormatted value) => value = new CustomFormatted { V = SerializerBinary.ReadInt32Fixed(ref reader) };
        }

        // Makes the member resolvable, so the custom formatter above can be prepared.
        sealed class RefusedLeafFormatter : FormatterBase<RefusedLeaf>
        {
            public override void Serialize(IBufferWriter<byte> writer, RefusedLeaf value) => SerializerBinary.WriteByte(writer, 1);
            public override void Deserialize(ref SequenceReader<byte> reader, ref RefusedLeaf value) => value = new RefusedLeaf();
        }

        // ── the static door: the other publication site ────────────────────────────────────────

        [Fact]
        public void The_Static_Door_Rolls_Back_The_Same_Way()
        {
            // PrepareStaticSerializationDispatchers constructs its own fallback formatter and invokes
            // Initialize on it directly - it never went through PrepareAndCache, and nothing it
            // published on the way was unwindable. A static member whose type is the recursive
            // refused shape is the same cycle through that door.
            var ceras = Raw_Reflected();

            Assert.Throws<BannedTypeException>(() => ceras.SerializeStatic(typeof(StaticDoorRoot)));

            // With a value in it this time, so the second attempt really walks the formatter the
            // first one abandoned rather than writing a null marker in front of it.
            StaticDoorRoot.Me = new RecursiveRefused();
            Assert.Throws<BannedTypeException>(() => ceras.SerializeStatic(typeof(StaticDoorRoot)));

            // The refusal came through the static door, but what it published was the *instance*
            // graph of the type the static member is of - the static formatter resolves that member
            // exactly as the instance one does. So the same type, saved as an instance, has to reach
            // the same refusal rather than a formatter that door abandoned.
            Assert.Throws<BannedTypeException>(() => ceras.Serialize(new RecursiveRefused()));

            // And an unrelated static type still builds its dispatchers and writes.
            StaticHealthyRoot.Node = new SelfRefNode { V = 3, Next = new SelfRefNode { V = 7 } };
            var bytes = ceras.SerializeStatic(typeof(StaticHealthyRoot));
            StaticHealthyRoot.Node = null;
            ceras.DeserializeStatic(typeof(StaticHealthyRoot), bytes);
            Assert.Equal(3, StaticHealthyRoot.Node!.V);
            Assert.Equal(7, StaticHealthyRoot.Node.Next!.V);
        }

        // ── the types under test ──────────────────────────────────────────────────────────────

        // The probe's shape: sealed, self-referential, refusing at the far end of its own member
        // list. RefusedLeaf is separate because a banned member shape is refused in the fallback's
        // *constructor* - the root's own members are resolved in Initialize, after that point - so a
        // refused member of the root itself would never get far enough to publish anything.
        sealed class RecursiveRefused
        {
            public RecursiveRefused A;
            public RefusedLeaf Z;
        }

        sealed class RootWithDependent
        {
            public MidWithBackRef M;
            public RefusedLeaf Z;
        }

        sealed class MidWithBackRef
        {
            public RootWithDependent Back;
        }

        sealed class MutA { public MutB B; }
        sealed class MutB { public MutA A; public RefusedLeaf Z; }

        sealed class RootWithSurvivor
        {
            public Survivor S;
            public RefusedLeaf Z;
        }

        sealed class Survivor { public int V; }

        sealed class RootWithArray
        {
            public ArrayElement[] Items;
            public RefusedLeaf Z;
        }

        sealed class ArrayElement
        {
            public RootWithArray Back;
        }

        sealed class RefusedLeaf
        {
            public Action D;
        }

        sealed class CustomFormatted { public int V; }

        sealed class StaticDoorRoot
        {
            public static RecursiveRefused Me;
        }

        sealed class StaticHealthyRoot
        {
            public static SelfRefNode Node;
            public static int V;
        }

        sealed class SelfRefNode
        {
            public SelfRefNode Next;
            public int V;
        }
    }

    // Generated rather than reflected: this is the point of the test, so it carries
    // [CerasSerializable] and gets a formatter from the source generator, exactly as an
    // application type would.
//
// Their own context, not the shared "Tests" one: a context is a schema registry, and putting a
// refused fixture into the shared one would add a schema to every other test that registers it.
    // The generator propagates member types into whichever context declares them, so GenRefused -
    // the type whose custom formatter refuses - comes along on its own.
    public static class FailedPreparationRollbackGenerated
    {
        public const string GeneratedContext = "FailedPreparationRollback";
    }

    [CerasContext(FailedPreparationRollbackGenerated.GeneratedContext)]
    [CerasSerializable]
    public sealed class GenRoot
    {
        // The first member is of its own type (the cycle that makes the ordering load-bearing), the
        // second is the one that refuses.
        public GenRoot A;
        public GenRefused Z;
    }

    // A healthy declared type, so the test can show that this assembly's declared types are served
    // by generated formatters rather than by the fallback, without asking for the one that refuses.
    [CerasContext(FailedPreparationRollbackGenerated.GeneratedContext)]
    [CerasSerializable]
    public sealed class GenHealthy
    {
        public int V;
    }

    // Sealed, so its reference formatter is the eager ReferenceFormatter_KnownSealedType - the one
    // that takes a specific formatter in its constructor.
    public sealed class GenRefused
    {
        public int V;
    }

    // Refuses while Ceras injects its second field - after the first has been filled, and after
    // this formatter was cached as GenRefused's specific one - so the whole chain has to be taken
    // back by the generated formatter's preparation that failed.
    public sealed class GenRefusedFormatter : FormatterBase<GenRefused>
    {
        public IFormatter<GenRoot> Healthy;
        public IFormatter<GenRefusedLeaf> Refused;

        public override void Serialize(IBufferWriter<byte> writer, GenRefused value) => SerializerBinary.WriteInt32Fixed(writer, value.V);
        public override void Deserialize(ref SequenceReader<byte> reader, ref GenRefused value) => value = new GenRefused { V = SerializerBinary.ReadInt32Fixed(ref reader) };
    }

    // Not declared, so nothing generates for it and the fallback refuses it by member shape.
    public sealed class GenRefusedLeaf
    {
        public Action D;
    }
}