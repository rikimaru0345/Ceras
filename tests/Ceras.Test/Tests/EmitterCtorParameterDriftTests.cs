using System;
using Xunit;
using Ceras;
using Ceras.Generated;

// Two places where the two emitters resolve a constructor parameter to a member DIFFERENTLY, so
// the two readers disagree about the same bytes. Both are captured here rather than in
// EmitterParityTests, because until they are fixed this file fails — and a guard suite that fails
// is not a guard.
//
// Every generated formatter writes every member back after the constructor returns, so a member
// that is merely assigned from its parameter reads back correctly no matter what the constructor
// was handed. `Doubled` is computed *from* the parameter inside the constructor and is [Exclude]d,
// which is what makes the difference observable. Every test loads into a null target: reusing an
// existing instance skips the constructor entirely (`if (__ceras_fresh)`).
//
// The migration interpreter (MigrationPlan.FindMemberForParameter) is the reference: it resolves
// member names first and stable names only for what is left over. RobustCodeEmitter and
// GenericFormatterEmitter each re-implement that decision separately, and each got it differently.
[assembly: CerasKnownType<Ceras.Test.EmitterParity.GenericRenamedCtor<int>>(Ceras.Test.EmitterParity.Ctx.Name)]
[assembly: CerasKnownType<Ceras.Test.EmitterParity.GenericOrderClash<int>>(Ceras.Test.EmitterParity.Ctx.Name)]

namespace Ceras.Test.EmitterParity
{
    // ---------------------------------------------------------------------------------
    // Drift 1 — RobustCodeEmitter reaches a renamed member by its PROPERTY name.
    //
    // The member's wire name is renamed, so `NormalizeName(m.Name)` (the backing field's name,
    // "<X>k__BackingField") and `NormalizeName(m.StableName)` ("wire_x") both miss the parameter
    // `x`. RobustCodeEmitter then walks the type chain, finds the implicitly declared backing
    // field, and recovers "X" from its name — a third rule that neither the generic emitter nor
    // the migration reader has.
    //
    // The constructor is selected explicitly, because GetBestConstructor (which matches names and
    // stable names only) would otherwise reject it; and the parameter carries a declared default,
    // because ValidateCerasConstructor only reports a mismatch for a parameter without one.
    // ---------------------------------------------------------------------------------

    [CerasContext(Ctx.Name)]
    [CerasSerializable]
    public class PlainRenamedCtor
    {
        [Exclude] public int Doubled;

        [CerasStableName("wire_x")]
        public int X { get; set; }

        [CerasConstructor]
        public PlainRenamedCtor(int x = 0) => Doubled = x * 2;
    }

    [CerasContext(Ctx.Name)]
    [CerasSerializable]
    public class GenericRenamedCtor<T>
    {
        [Exclude] public int Doubled;

        [CerasStableName("wire_x")]
        public int X { get; set; }

        public T Extra;

        [CerasConstructor]
        public GenericRenamedCtor(int x = 0) => Doubled = x * 2;
    }

    // ---------------------------------------------------------------------------------
    // Drift 2 — GenericFormatterEmitter resolves in one pass, the interpreter in two.
    //
    // Two members can match the parameter `target`: `Target` by its own name, `ARenamed` by its
    // wire name ([CerasStableName("target")]). The interpreter takes the name match first and only
    // then looks for a stable name; GenericFormatterEmitter tests both in a single combined pass,
    // so whichever member happens to come first in the member list wins.
    //
    // It is reachable because MemberSortKey orders members by CLR name, not by wire name
    // (TypeHelpers.MemberSortKey), so the renamed member can sort ahead of the one that matches by
    // name. GetBestConstructor uses Any(), so it does not arbitrate between them either.
    // ---------------------------------------------------------------------------------

    [CerasContext(Ctx.Name)]
    [CerasSerializable]
    public class PlainOrderClash
    {
        [CerasStableName("target")]
        public int ARenamed;

        public int Target;

        [Exclude] public int Doubled;

        [CerasConstructor]
        public PlainOrderClash(int target = -1) => Doubled = target * 2;
    }

    [CerasContext(Ctx.Name)]
    [CerasSerializable]
    public class GenericOrderClash<T>
    {
        [CerasStableName("target")]
        public int ARenamed;

        public int Target;

        [Exclude] public int Doubled;

        public T Extra;

        [CerasConstructor]
        public GenericOrderClash(int target = -1) => Doubled = target * 2;
    }

    public class EmitterCtorParameterDriftTests : TestBase
    {
        static CerasRobustSerializer Generated() => new CerasRobustSerializer(c => c.UseGeneratedFormatters(Ctx.Name));

        [Fact]
        public void RenamedCtor_PlainMatchesGenericAndInterpreter()
        {
            // No member matches the parameter `x`: neither the backing field's name nor the wire
            // name "wire_x" does. Every reader must therefore hand the constructor its declared
            // default, and `Doubled` must come out 0 on all four paths.
            var bytes = Generated().Save(new PlainRenamedCtor { X = 21 }, 1);

            var plain = Generated().Load<PlainRenamedCtor>(bytes, 1);
            var plainInterpreted = Generated().Load<PlainRenamedCtor>(SlowPath(bytes), 1);
            Assert.Equal("21/0", Project(plainInterpreted));
            Assert.Equal(Project(plainInterpreted), Project(plain));

            var gBytes = Generated().Save(new GenericRenamedCtor<int> { X = 21, Extra = 5 }, 1);
            var generic = Generated().Load<GenericRenamedCtor<int>>(gBytes, 1);
            var genericInterpreted = Generated().Load<GenericRenamedCtor<int>>(SlowPath(gBytes), 1);
            Assert.Equal("21/0/5", Project(genericInterpreted));
            Assert.Equal(Project(genericInterpreted), Project(generic));
        }

        [Fact]
        public void NameMatch_Wins_OverStableNameMatch_OnEveryReader()
        {
            // `Target` (21) is the member whose own name matches the parameter; `ARenamed` (100) is
            // the member whose wire name matches it. Names resolve first, so the constructor is
            // handed 21 and `Doubled` is 42 on every reader — never 200.
            var bytes = Generated().Save(new PlainOrderClash { Target = 21, ARenamed = 100 }, 1);

            var plain = Generated().Load<PlainOrderClash>(bytes, 1);
            var plainInterpreted = Generated().Load<PlainOrderClash>(SlowPath(bytes), 1);
            Assert.Equal(42, plainInterpreted.Doubled);
            Assert.Equal(Project(plainInterpreted), Project(plain));

            var gBytes = Generated().Save(new GenericOrderClash<int> { Target = 21, ARenamed = 100, Extra = 1 }, 1);
            var generic = Generated().Load<GenericOrderClash<int>>(gBytes, 1);
            var genericInterpreted = Generated().Load<GenericOrderClash<int>>(SlowPath(gBytes), 1);
            Assert.Equal(42, genericInterpreted.Doubled);
            Assert.Equal(Project(genericInterpreted), Project(generic));
        }

        static string Project(object o) => o switch
        {
            PlainRenamedCtor x => $"{x.X}/{x.Doubled}",
            GenericRenamedCtor<int> x => $"{x.X}/{x.Doubled}/{x.Extra}",
            PlainOrderClash x => $"{x.Target}/{x.ARenamed}/{x.Doubled}",
            GenericOrderClash<int> x => $"{x.Target}/{x.ARenamed}/{x.Doubled}/{x.Extra}",
            _ => throw new InvalidOperationException("no projection for " + o.GetType()),
        };
    }
}