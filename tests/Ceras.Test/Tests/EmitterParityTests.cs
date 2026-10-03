using System;
using System.Collections.Generic;
using Xunit;
using Ceras;
using Ceras.Generated;

// Parity between the two source-generator emitters, for the concerns they do NOT currently
// disagree on. These are the guards: the shared-core extraction must leave every one of them
// exactly as it is.
//
// RobustCodeEmitter.WriteFormatterClass (non-generic / open types) and
// GenericFormatterEmitter.WriteGenericBase (closed generics) each write their own Serialize and
// Deserialize. Every concern they share — callback bracketing, the read-members-into-locals loop,
// constructor-parameter mapping, the deferred after-deserialize callback — is written twice, and
// duplication has already produced one silent drift (struct-member seeding, a25f64e).
//
// Each type below therefore exists twice: once plain (served by the robust emitter) and once as a
// generic definition closed over an extra member (served by the generic emitter), with the shape
// under test written identically in both. Every test runs the plain and the generic type through
// the generated reader and the migration interpreter, and asserts all of them agree.
//
// `Doubled` is how a constructor-parameter mapping becomes observable. The generated code writes
// every member back after the constructor returns, so a member merely assigned from its parameter
// looks right on every path regardless of what the constructor was handed. `Doubled` is derived
// *from* the parameter inside the constructor and is [Exclude]d, so it records what the
// constructor actually received and is not overwritten afterwards.
//
// Every test loads into a *null* target on purpose: reusing an existing instance deliberately skips
// the constructor (`if (__ceres_fresh)`), so a load into a populated object cannot observe a
// constructor-parameter mapping at all.
//
// The constructor-parameter shapes that currently DISAGREE live in EmitterCtorParameterDriftTests,
// because a guard suite that fails is not a guard. The context is dedicated so these types cannot
// renumber another context's type ids (and so no pinned-bytes test can see them).
[assembly: CerasKnownType<Ceras.Test.EmitterParity.GenericAutoPropCtor<int>>(Ceras.Test.EmitterParity.Ctx.Name)]
[assembly: CerasKnownType<Ceras.Test.EmitterParity.GenericInheritedCtor<int>>(Ceras.Test.EmitterParity.Ctx.Name)]
[assembly: CerasKnownType<Ceras.Test.EmitterParity.GenericCallbackOrder<int>>(Ceras.Test.EmitterParity.Ctx.Name)]
[assembly: CerasKnownType<Ceras.Test.EmitterParity.GenericReuse<int>>(Ceras.Test.EmitterParity.Ctx.Name)]
[assembly: CerasKnownType<Ceras.Test.EmitterParity.GenericReadonly<int>>(Ceras.Test.EmitterParity.Ctx.Name)]

namespace Ceras.Test.EmitterParity
{
    public static class Ctx
    {
        public const string Name = "EmitterParity";
    }

    // ---------------------------------------------------------------------------------
    // 1. Constructor-parameter mapping, ordinary auto-property (no wire rename).
    // ---------------------------------------------------------------------------------

    /// <summary>Non-generic: RobustCodeEmitter.</summary>
    [CerasContext(Ctx.Name)]
    [CerasSerializable]
    public class PlainAutoPropCtor
    {
        [Exclude] public int Doubled;

        public int X { get; set; }

        [CerasConstructor]
        public PlainAutoPropCtor(int x = 0) => Doubled = x * 2;
    }

    /// <summary>Generic: GenericFormatterEmitter (same shape, one extra member).</summary>
    [CerasContext(Ctx.Name)]
    [CerasSerializable]
    public class GenericAutoPropCtor<T>
    {
        [Exclude] public int Doubled;

        public int X { get; set; }

        public T Extra;

        [CerasConstructor]
        public GenericAutoPropCtor(int x = 0) => Doubled = x * 2;
    }

    // ---------------------------------------------------------------------------------
    // 2. Inherited members: the parameter matches a member the base class declares.
    // ---------------------------------------------------------------------------------

    [CerasContext(Ctx.Name)]
    [CerasSerializable]
    public class PlainInheritedCtorBase
    {
        public int Health { get; set; }
    }

    [CerasContext(Ctx.Name)]
    [CerasSerializable]
    public class PlainInheritedCtor : PlainInheritedCtorBase
    {
        [Exclude] public int Doubled;

        [CerasConstructor]
        public PlainInheritedCtor(int health = 0) => Doubled = health * 2;
    }

    [CerasContext(Ctx.Name)]
    [CerasSerializable]
    public class GenericInheritedCtorBase<T>
    {
        public int Health { get; set; }
    }

    [CerasContext(Ctx.Name)]
    [CerasSerializable]
    public class GenericInheritedCtor<T> : GenericInheritedCtorBase<T>
    {
        [Exclude] public int Doubled;

        public T Extra;

        [CerasConstructor]
        public GenericInheritedCtor(int health = 0) => Doubled = health * 2;
    }

    // ---------------------------------------------------------------------------------
    // 3. Callbacks: all four kinds, on both emitters, in the same order.
    // ---------------------------------------------------------------------------------

    /// <summary>Records the callback order. Static state is never a serialized member.</summary>
    public static class CallbackLog
    {
        public static readonly List<string> Entries = new List<string>();

        public static void Record(string entry) => Entries.Add(entry);

        public static void Reset() => Entries.Clear();
    }

    [CerasContext(Ctx.Name)]
    [CerasSerializable]
    public class PlainCallbackOrder
    {
        public int Value;

        [OnBeforeSerialize] void BeforeSerialize() => CallbackLog.Record("plain:beforeSerialize");
        [OnAfterSerialize] void AfterSerialize() => CallbackLog.Record("plain:afterSerialize");
        [OnBeforeDeserialize] void BeforeDeserialize() => CallbackLog.Record("plain:beforeDeserialize");
        [OnAfterDeserialize] void AfterDeserialize() => CallbackLog.Record("plain:afterDeserialize");
    }

    [CerasContext(Ctx.Name)]
    [CerasSerializable]
    public class GenericCallbackOrder<T>
    {
        public int Value;
        public T Extra;

        [OnBeforeSerialize] void BeforeSerialize() => CallbackLog.Record("generic:beforeSerialize");
        [OnAfterSerialize] void AfterSerialize() => CallbackLog.Record("generic:afterSerialize");
        [OnBeforeDeserialize] void BeforeDeserialize() => CallbackLog.Record("generic:beforeDeserialize");
        [OnAfterDeserialize] void AfterDeserialize() => CallbackLog.Record("generic:afterDeserialize");
    }

    // ---------------------------------------------------------------------------------
    // 4. Reuse: a reference member already held by the target instance is reused in place.
    // ---------------------------------------------------------------------------------

    [CerasContext(Ctx.Name)]
    [CerasSerializable]
    public class PlainReuse
    {
        public List<int> Items;
        public string Name;
    }

    [CerasContext(Ctx.Name)]
    [CerasSerializable]
    public class GenericReuse<T>
    {
        public List<int> Items;
        public string Name;
        public T Extra;
    }

    // ---------------------------------------------------------------------------------
    // 5. Read-only members (get-only auto-properties).
    // ---------------------------------------------------------------------------------

    [CerasContext(Ctx.Name)]
    [CerasSerializable]
    public class PlainReadonly
    {
        [Exclude] public int Doubled;

        public int X { get; }

        [CerasConstructor]
        public PlainReadonly(int x = 0)
        {
            X = x;
            Doubled = x * 2;
        }
    }

    [CerasContext(Ctx.Name)]
    [CerasSerializable]
    public class GenericReadonly<T>
    {
        [Exclude] public int Doubled;

        public int X { get; }

        public T Extra;

        [CerasConstructor]
        public GenericReadonly(int x = 0)
        {
            X = x;
            Doubled = x * 2;
        }
    }

    public class EmitterParityTests : TestBase
    {
        static CerasRobustSerializer Generated() => new CerasRobustSerializer(c => c.UseGeneratedFormatters(Ctx.Name));

        // --- 1. constructor-parameter mapping -------------------------------------------------

        [Fact]
        public void AutoPropCtor_PlainMatchesGenericAndInterpreter()
        {
            var bytes = Generated().Save(new PlainAutoPropCtor { X = 21 }, 1);

            // the parameter really reached the constructor (21 * 2) rather than its declared default
            Assert.Equal(42, Generated().Load<PlainAutoPropCtor>(bytes, 1).Doubled);
            AssertAllAgree(() => Generated().Load<PlainAutoPropCtor>(bytes, 1),
                () => Generated().Load<PlainAutoPropCtor>(SlowPath(bytes), 1));

            // generic twin: the same shape closed over int must agree with the plain one
            var gBytes = Generated().Save(new GenericAutoPropCtor<int> { X = 21, Extra = 5 }, 1);
            Assert.Equal(42, Generated().Load<GenericAutoPropCtor<int>>(gBytes, 1).Doubled);
            AssertAllAgree(() => Generated().Load<GenericAutoPropCtor<int>>(gBytes, 1),
                () => Generated().Load<GenericAutoPropCtor<int>>(SlowPath(gBytes), 1));
        }

        // --- 2. inherited members ------------------------------------------------------------

        [Fact]
        public void InheritedCtor_PlainMatchesGenericAndInterpreter()
        {
            var bytes = Generated().Save(new PlainInheritedCtor { Health = 21 }, 1);
            Assert.Equal(42, Generated().Load<PlainInheritedCtor>(bytes, 1).Doubled);
            AssertAllAgree(() => Generated().Load<PlainInheritedCtor>(bytes, 1),
                () => Generated().Load<PlainInheritedCtor>(SlowPath(bytes), 1));

            var gBytes = Generated().Save(new GenericInheritedCtor<int> { Health = 21, Extra = 3 }, 1);
            Assert.Equal(42, Generated().Load<GenericInheritedCtor<int>>(gBytes, 1).Doubled);
            AssertAllAgree(() => Generated().Load<GenericInheritedCtor<int>>(gBytes, 1),
                () => Generated().Load<GenericInheritedCtor<int>>(SlowPath(gBytes), 1));
        }

        // --- 3. callbacks --------------------------------------------------------------------

        [Fact]
        public void CallbackOrder_IsTheSameOnBothEmitters()
        {
            var plainSerialize = new List<string> { "plain:beforeSerialize", "plain:afterSerialize" };
            var plainDeserialize = new List<string> { "plain:beforeDeserialize", "plain:afterDeserialize" };
            var genericSerialize = new List<string> { "generic:beforeSerialize", "generic:afterSerialize" };
            var genericDeserialize = new List<string> { "generic:beforeDeserialize", "generic:afterDeserialize" };

            var plainBytes = Generated().Save(new PlainCallbackOrder { Value = 1 }, 1);
            var gBytes = Generated().Save(new GenericCallbackOrder<int> { Value = 1, Extra = 2 }, 1);

            CallbackLog.Reset();
            Generated().Save(new PlainCallbackOrder { Value = 1 }, 1);
            Assert.Equal(plainSerialize, CallbackLog.Entries);

            CallbackLog.Reset();
            Generated().Load<PlainCallbackOrder>(plainBytes, 1);
            Assert.Equal(plainDeserialize, CallbackLog.Entries);

            CallbackLog.Reset();
            Generated().Save(new GenericCallbackOrder<int> { Value = 1, Extra = 2 }, 1);
            Assert.Equal(genericSerialize, CallbackLog.Entries);

            CallbackLog.Reset();
            Generated().Load<GenericCallbackOrder<int>>(gBytes, 1);
            Assert.Equal(genericDeserialize, CallbackLog.Entries);
        }

        // --- 4. reuse -------------------------------------------------------------------------

        [Fact]
        public void ReferenceMember_IsReusedInPlace_OnBothEmitters()
        {
            var bytes = Generated().Save(new PlainReuse { Items = new List<int> { 1, 2 }, Name = "saved" }, 1);

            var keep = new List<int> { 9 };
            var existing = new PlainReuse { Items = keep, Name = "stale" };
            Generated().Load(ref existing, bytes, 1);
            Assert.Same(keep, existing.Items);
            Assert.Equal(new[] { 1, 2 }, existing.Items);
            Assert.Equal("saved", existing.Name);

            var gBytes = Generated().Save(new GenericReuse<int> { Items = new List<int> { 1, 2 }, Name = "saved", Extra = 4 }, 1);
            var gKeep = new List<int> { 9 };
            var gExisting = new GenericReuse<int> { Items = gKeep, Name = "stale", Extra = 0 };
            Generated().Load(ref gExisting, gBytes, 1);
            Assert.Same(gKeep, gExisting.Items);
            Assert.Equal(new[] { 1, 2 }, gExisting.Items);
            Assert.Equal("saved", gExisting.Name);
            Assert.Equal(4, gExisting.Extra);
        }

        // --- 5. readonly members --------------------------------------------------------------

        [Fact]
        public void ReadonlyMember_IsRestored_OnBothEmitters()
        {
            var bytes = Generated().Save(new PlainReadonly(21), 1);
            Assert.Equal(21, Generated().Load<PlainReadonly>(bytes, 1).X);
            Assert.Equal(42, Generated().Load<PlainReadonly>(bytes, 1).Doubled);
            AssertAllAgree(() => Generated().Load<PlainReadonly>(bytes, 1),
                () => Generated().Load<PlainReadonly>(SlowPath(bytes), 1));

            var gBytes = Generated().Save(new GenericReadonly<int>(21) { Extra = 6 }, 1);
            Assert.Equal(21, Generated().Load<GenericReadonly<int>>(gBytes, 1).X);
            Assert.Equal(42, Generated().Load<GenericReadonly<int>>(gBytes, 1).Doubled);
            AssertAllAgree(() => Generated().Load<GenericReadonly<int>>(gBytes, 1),
                () => Generated().Load<GenericReadonly<int>>(SlowPath(gBytes), 1));
        }

        // --- helpers --------------------------------------------------------------------------

        /// <summary>
        /// Asserts the generated reader and the migration interpreter produce the same state from
        /// the same bytes. Each test states the expected value explicitly as well, so a change that
        /// moved *both* readers together could not pass unnoticed.
        /// </summary>
        static void AssertAllAgree<T>(Func<T> generated, Func<T> interpreted) where T : class
        {
            var g = generated();
            var i = interpreted();
            Assert.Equal(Project(i), Project(g));
        }

        /// <summary>
        /// A comparable projection of a result: the public readable state, in a stable order, so a
        /// difference in *any* member (not just the one under test) fails the test.
        /// </summary>
        internal static string Project(object o) => o switch
        {
            PlainAutoPropCtor x => $"{x.X}/{x.Doubled}",
            GenericAutoPropCtor<int> x => $"{x.X}/{x.Doubled}/{x.Extra}",
            PlainInheritedCtor x => $"{x.Health}/{x.Doubled}",
            GenericInheritedCtor<int> x => $"{x.Health}/{x.Doubled}/{x.Extra}",
            PlainReadonly x => $"{x.X}/{x.Doubled}",
            GenericReadonly<int> x => $"{x.X}/{x.Doubled}/{x.Extra}",
            _ => throw new InvalidOperationException("no projection for " + o.GetType()),
        };
    }
}