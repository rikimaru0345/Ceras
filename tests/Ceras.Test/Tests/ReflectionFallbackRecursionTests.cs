// A type the reflection fallback builds a formatter for, and that holds a
// member of its own type, used to kill the process with a stack overflow -
// not fail the save, not throw, but overflow the stack during *formatter
// construction*, which no test host (and no application) can catch.
//
// The cycle, as the stack trace showed it:
//
//     ReflectionFallbackFormatter<T>.ctor
//       -> GetReferenceFormatterRequired(T)          (the member's type is T)
//       -> ReferenceFormatter_KnownSealedType<T>.ctor  (T is sealed)
//       -> GetSpecificFormatter(T)
//       -> ReflectionFallbackResolver.GetFormatter(T)
//       -> ReflectionFallbackFormatter<T>.ctor        (again, forever)
//
// The formatter resolved its member formatters in its constructor, but the
// serializer caches a formatter only after the resolver has handed it back
// (`CerasSerializer.PrepareAndCache` writes `TypeMetaData.SpecificFormatter`
// and *then* prepares). While the constructor ran, the cache was still empty,
// so the lookup for a self-typed member re-entered construction from the top.
// Only *sealed* self- and mutually-recursive types overflowed: a sealed member
// type binds `ReferenceFormatter_KnownSealedType<T>`, whose constructor
// eagerly resolves the specific formatter, while an unsealed one binds
// `ReferenceFormatter<T>`, which resolves it lazily at the first value and so
// never re-entered construction. A `System.Text.StringBuilder` is exactly that
// shape (sealed, with the internal `_chunkPrevious` field of its own type),
// which is how the bug was found; but any user type of the same shape did it
// too, so the fix is in the fallback's construction, not in a ban list.
//
// The fix moves member-formatter resolution from the constructor into
// `Initialize()`, the hook `CerasSerializer.PrepareFormatter` invokes right
// after the cache write - the same position in which the generated formatters
// resolve their member formatters, and the same hook
// `CerasSerializer.PrepareStaticSerializationDispatchers` already invoked.
// A self-typed member now reaches the cached formatter and terminates.
//
// What is pinned here:
//   * a sealed self-referential type on the fallback round-trips, a chain and
//     a runtime cycle (a value referring to itself) alike, and the fallback
//     really is the formatter that was built;
//   * a mutually recursive sealed pair round-trips;
//   * an unsealed self-referential type still round-trips (it worked before
//     the fix - the control that keeps this file from passing by refusing
//     everything);
//   * `StringBuilder` round-trips on the raw path (see the report for why it
//     is not banned: the fallback's whole purpose is private state of types
//     Ceras cannot generate for, and the codebase already forces BCL types
//     with internal fields into it - `Version`, `Expression`, ...);
//   * a refused member leaves nothing cached - the same serializer refuses
//     the same way again and stays usable - because a refusal raised from
//     Initialize() is the one a failed preparation is, cache entry cleared;
//   * a robust context refuses an undeclared type loudly and early, before
//     any fallback formatter is constructed - the other half of the original
//     repro, documented so the two serializers' behavior is on record;
//   * the static door (SerializeStatic) round-trips a static member whose
//     type is a sealed self-referential type - the same construction cycle
//     through the other Initialize() invocation site.
using System;
using System.Text;
using Ceras;
using Ceras.Exceptions;
using Ceras.Formatters;
using Xunit;

namespace Ceras.Test.Tests.ReflectionFallbackRecursion
{
    public class ReflectionFallbackRecursionTests : TestBase
    {
        /// <summary>Raw path, fallback enabled: the only route these undeclared types have.</summary>
        static CerasFastSerializer Raw_Reflected() => new CerasFastSerializer(c => c.AllowReflectionFallback = true);

        // ── the reproducer: a sealed type with a member of its own type ─────────────────

        [Fact]
        public void A_Sealed_Self_Referential_Type_On_The_Fallback_RoundTrips()
        {
            var ceras = Raw_Reflected();

            // The fallback really is what serves this type: no generated formatter exists
            // for it (it is not [CerasSerializable]), and no resolver claims it.
            Assert.IsType<ReflectionFallbackFormatter<SelfRefNode>>(ceras.GetSpecificFormatter(typeof(SelfRefNode)));

            var graph = new SelfRefNode { V = 42, Next = new SelfRefNode { V = 7, Next = null } };
            var back = ceras.Deserialize<SelfRefNode>(ceras.Serialize(graph));

            Assert.Equal(42, back.V);
            Assert.Equal(7, back.Next.V);
            Assert.Null(back.Next.Next);
        }

        [Fact]
        public void A_Sealed_Self_Referential_Type_RoundTrips_A_Runtime_Cycle()
        {
            var ceras = Raw_Reflected();

            // A graph cycle, not just a type cycle: the same value appears twice, which
            // the object cache has to turn into a back-reference on write and resolve
            // to the in-progress instance on read.
            var node = new SelfRefNode { V = 1 };
            node.Next = node;

            var back = ceras.Deserialize<SelfRefNode>(ceras.Serialize(node));

            Assert.Equal(1, back.V);
            Assert.True(ReferenceEquals(back, back.Next), "a self-cycle must come back as the same instance, not a copy");
        }

        [Fact]
        public void A_Mutually_Recursive_Pair_On_The_Fallback_RoundTrips()
        {
            var ceras = Raw_Reflected();

            // Two sealed types, each holding the other: the construction cycle runs
            // A -> B -> A, and used to overflow exactly like the self-typed member did.
            var graph = new SealedA { B = new SealedB { A = new SealedA { B = null } } };
            var back = ceras.Deserialize<SealedA>(ceras.Serialize(graph));

            Assert.NotNull(back.B);
            Assert.NotNull(back.B.A);
            Assert.Null(back.B.A.B);
        }

        [Fact]
        public void An_Unsealed_Self_Referential_Type_Still_RoundTrips()
        {
            // The control: an unsealed self-typed member never overflowed (it binds
            // ReferenceFormatter<T>, which resolves its specific formatter lazily), and
            // the fix must not have changed that.
            var ceras = Raw_Reflected();

            var graph = new OpenNode { V = 42, Next = new OpenNode { V = 7, Next = null } };
            var back = ceras.Deserialize<OpenNode>(ceras.Serialize(graph));

            Assert.Equal(42, back.V);
            Assert.Equal(7, back.Next.V);
            Assert.Null(back.Next.Next);
        }

        // ── the type the bug was found through ──────────────────────────────────────────

        [Fact]
        public void StringBuilder_On_The_Fallback_RoundTrips()
        {
            // The BCL type the overflow was found with: sealed, and its internal
            // _chunkPrevious field is of its own type. See the report for the decision
            // not to ban it: the fallback exists for the private state of types Ceras
            // cannot generate a formatter for, and StringBuilder's whole state is
            // fields, which the fallback writes and reads back.
            var ceras = Raw_Reflected();

            var holder = new AnyHolder { Value = new StringBuilder("abc") };
            var back = ceras.Deserialize<AnyHolder>(ceras.Serialize(holder));

            var sb = Assert.IsType<StringBuilder>(back.Value);
            Assert.Equal("abc", sb.ToString());
        }

        [Fact]
        public void The_Robust_Context_Refuses_An_Undeclared_Type_Before_The_Fallback_Is_Built()
        {
            // The other half of the original repro. A robust save has to describe every
            // type it writes, so a type no context declares is refused at the bake,
            // before any formatter - fallback included - is constructed. That is why the
            // robust serializer never reached the overflow the raw one did: it fails
            // loudly and early, with a typed, catchable exception.
            var ceras = new CerasRobustSerializer(c => c.AllowReflectionFallback = true);

            var refusal = Assert.Throws<CerasSchemaException>(
                () => ceras.Save(new AnyHolder { Value = new StringBuilder("abc") }, 1));

            Assert.Contains("not declared in the selected serialization context", refusal.Message, StringComparison.Ordinal);
        }

        // ── the guarantee the fix keeps: a failed build publishes nothing ─────────

        [Fact]
        public void A_Refused_Member_Leaves_Nothing_Cached_And_The_Serializer_Usable()
        {
            // A member's own construction can refuse (here: a sealed member type
            // whose member is a banned shape). That refusal is raised from
            // Initialize() - after this type's formatter was already cached - so
            // PrepareAndCache has to clear the entry on the way out. What that
            // buys is pinned here: the same serializer refuses the same way on the
            // next attempt (it does not hand back the half-built formatter), and
            // the refusal arrives as itself, not inside the reflection wrapper the
            // Initialize invocation produces.
            var ceras = Raw_Reflected();

            for (int attempt = 1; attempt <= 2; attempt++)
            {
                var refusal = Assert.Throws<BannedTypeException>(
                    () => ceras.Serialize(new OuterWithBannedMember()));
                Assert.Contains("'D'", refusal.Message, StringComparison.Ordinal);
            }

            // And the serializer is not wedged by the two refusals.
            var back = ceras.Deserialize<SelfRefNode>(ceras.Serialize(new SelfRefNode { V = 5 }));
            Assert.Equal(5, back.V);
        }

        // ── the static door: the other Initialize invocation site ───────────────

        [Fact]
        public void A_Static_Member_Of_A_Self_Referential_Type_RoundTrips()
        {
            // PrepareStaticSerializationDispatchers is the second place a
            // ReflectionFallbackFormatter is constructed and Initialize() invoked,
            // and it recursed exactly like the instance door did: a static member
            // whose type is a sealed self-referential type built that type's
            // formatter while the static one was still being constructed. Static
            // members are a second schema the save/load format does not carry, so
            // this goes through SerializeStatic/DeserializeStatic directly.
            var ceras = Raw_Reflected();

            var dataDefault = ceras.SerializeStatic(typeof(StaticHolder));

            StaticHolder.Node = new SelfRefNode { V = 42, Next = new SelfRefNode { V = 7 } };
            StaticHolder.V = 9;
            var dataChanged = ceras.SerializeStatic(typeof(StaticHolder));

            ceras.DeserializeStatic(typeof(StaticHolder), dataDefault);
            Assert.Null(StaticHolder.Node);
            Assert.Equal(0, StaticHolder.V);

            ceras.DeserializeStatic(typeof(StaticHolder), dataChanged);
            Assert.Equal(42, StaticHolder.Node.V);
            Assert.Equal(7, StaticHolder.Node.Next.V);
            Assert.Equal(9, StaticHolder.V);
        }

        // ── the types under test: undeclared, so nothing generates for them ─────────────

        sealed class SelfRefNode
        {
            public SelfRefNode Next;
            public int V;
        }

        class OpenNode
        {
            public OpenNode Next;
            public int V;
        }

        sealed class SealedA
        {
            public SealedB B;
        }

        sealed class SealedB
        {
            public SealedA A;
        }

        class AnyHolder
        {
            public object Value;
        }

        class OuterWithBannedMember
        {
            public MiddleWithBannedMember M;
        }

        sealed class MiddleWithBannedMember
        {
            // A banned shape, so this type's own fallback formatter cannot be
            // built - which is what the outer type's member resolution runs into.
            public Action D;
        }

        sealed class StaticHolder
        {
            public static SelfRefNode Node;
            public static int V;
        }
    }
}
