using System;
using System.Linq;
using Xunit;
using Ceras;
using Ceras.Exceptions;
using Ceras.Generated;
using Ceras.Test.Generator;

// The declaration door for a type this compilation cannot discover on its own:
// declared as a root of the "CrossAssemblySubtypesDeclared" context only.
[assembly: CerasKnownType(typeof(Ceras.Test.CrossAssemblySubtypes.UndeclaredPayload), "CrossAssemblySubtypesDeclared")]

namespace Ceras.Test.CrossAssemblySubtypes
{
    // ----------------------------------------------------------------------------------------
    // Subtype discovery is scoped to the compilation's own source assembly (the generator's
    // subtype index only registers this assembly's types), so a subtype declared in a
    // referenced assembly - the BCL, an engine assembly, another project - is no longer
    // discovered automatically. These tests pin what that decision changes:
    //
    //   * a value whose type has no generated formatter in the selected context must fail
    //     loudly when it is written through a polymorphic slot, naming the type and the
    //     declaration that fixes it (Save side), and the load side's undeclared-root
    //     refusal names the same fix;
    //   * a save that names such a type through a slot still loads (the name resolves to
    //     the type in the process and the interpreter reads it) - that is the old-save
    //     compatibility path the discovery change relies on;
    //   * subtypes declared in this compilation's own assembly are discovered exactly as
    //     before, and a declaration door ([assembly: CerasKnownType<...>] scoped to the
    //     context) still pulls a type into a context.
    //
    // The pair at the bottom (IReferencedBase / ReferencedImpl) lives in this assembly on
    // purpose: the generator-test harness compilations reference this assembly, so there
    // the pair is a *referenced*-assembly polymorphic base and implementation - the shape
    // a Godot/Object-and-script pair has in a project that references an engine assembly.
    // ----------------------------------------------------------------------------------------

    /// <summary>
    /// A polymorphic slot declared in this assembly: implementations in this compilation's
    /// own source assembly are still discovered (through the subtype index) and round-trip.
    /// </summary>
    public interface ILocalSlot
    {
    }

    [CerasContext("CrossAssemblySubtypes")]
    [CerasContext("CrossAssemblySubtypesDeclared")]
    [CerasSerializable]
    public class SlotRoot
    {
        /// <summary>Same-assembly implementations of this are discovered, as always.</summary>
        public ILocalSlot Local;

        /// <summary>
        /// The loosest polymorphic slot: any reference type can be written through it, so a
        /// value of any type this context does not declare is written through it too.
        /// </summary>
        public object Slot;
    }

    public class LocalPayload : ILocalSlot
    {
        public int X;

        public override bool Equals(object? obj) => obj is LocalPayload other && X == other.X;
        public override int GetHashCode() => X;
    }

    /// <summary>
    /// Reachable from no root of the "CrossAssemblySubtypes" context: that context's
    /// manifest has neither a generated formatter nor a schema for it. Declared as a root
    /// of the "CrossAssemblySubtypesDeclared" context - the supported door for a type this
    /// compilation cannot discover on its own, which is exactly what a referenced-assembly
    /// subtype needs.
    /// </summary>
    public class UndeclaredPayload
    {
        public int X;

        public override bool Equals(object? obj) => obj is UndeclaredPayload other && X == other.X;
        public override int GetHashCode() => X;
    }

    public class CrossAssemblySubtypeTests : TestBase
    {
        static CerasRobustSerializer New(string context)
        {
            var config = new CerasRobustConfig();
            RobustFormatters.UseRobustFormatters(config, context);
            return new CerasRobustSerializer(config);
        }

        [Fact]
        public void SameAssemblySubtype_IsStillDiscovered_AndRoundTrips()
        {
            var ceras = New("CrossAssemblySubtypes");

            // LocalPayload is an implementation of ILocalSlot in this compilation's own
            // source assembly, so the subtype index finds it and the context registers it.
            Assert.NotNull(ceras.Config.ConfigType<LocalPayload>().CustomFormatter);

            var original = new SlotRoot { Local = new LocalPayload { X = 7 } };
            var clone = ceras.Load<SlotRoot>(ceras.Save(original, 1), 1);

            Assert.IsType<LocalPayload>(clone.Local);
            Assert.Equal(7, ((LocalPayload)clone.Local).X);
        }

        [Fact]
        public void UndeclaredType_ThroughPolymorphicSlot_Save_FailsLoudly()
        {
            var ceras = New("CrossAssemblySubtypes");

            // UndeclaredPayload is in this assembly but in no root's closure of the
            // "CrossAssemblySubtypes" context: writing it through the slot is the
            // "value whose type has no generated formatter in the selected context" case.
            var ex = Assert.Throws<CerasSchemaException>(
                () => ceras.Save(new SlotRoot { Slot = new UndeclaredPayload { X = 42 } }, 1));

            Assert.Contains("UndeclaredPayload", ex.Message, StringComparison.Ordinal);
            Assert.Contains("not declared in the selected serialization context", ex.Message, StringComparison.Ordinal);
            Assert.Contains("CerasKnownType", ex.Message, StringComparison.Ordinal);
            // The advice the old message lacked: what changed, and the door that fixes it.
            Assert.Contains("not discovered automatically", ex.Message, StringComparison.Ordinal);
            Assert.Contains("UseGeneratedFormatters", ex.Message, StringComparison.Ordinal);
        }

        [Fact]
        public void ReferencedAssemblyType_ThroughPolymorphicSlot_Save_FailsLoudly()
        {
            var ceras = New("CrossAssemblySubtypes");

            // Ceras.SizeLimits is a subtype of the declared slot type (object) that
            // lives in a *referenced* assembly - the exact shape the discovery
            // change no longer finds: no generated formatter and no schema for it
            // in this context. (A System.* type would not exercise the discovery
            // side: those are well-knowns, excluded from discovery on both sides
            // of the change. System.Text.StringBuilder specifically also cannot be
            // used here: its internal self-typed field sends the reflection
            // fallback into infinite recursion - a pre-existing runtime issue,
            // reproduced on the unchanged baseline - so it never reaches this
            // refusal.)
            var ex = Assert.Throws<CerasSchemaException>(
                () => ceras.Save(new SlotRoot { Slot = new Ceras.SizeLimits() }, 1));

            Assert.Contains("Ceras.SizeLimits", ex.Message, StringComparison.Ordinal);
            Assert.Contains("not declared in the selected serialization context", ex.Message, StringComparison.Ordinal);
            Assert.Contains("CerasKnownType", ex.Message, StringComparison.Ordinal);
            Assert.Contains("not discovered automatically", ex.Message, StringComparison.Ordinal);
        }

        [Fact]
        public void DeclaredViaKnownType_RoundTrips()
        {
            // The fix door the failure messages point at: declaring the type in the context
            // (assembly-level, scoped to one context) puts it in that context's manifest.
            var ceras = New("CrossAssemblySubtypesDeclared");

            Assert.NotNull(ceras.Config.ConfigType<UndeclaredPayload>().CustomFormatter);

            var original = new SlotRoot
            {
                Local = new LocalPayload { X = 7 },
                Slot = new UndeclaredPayload { X = 42 },
            };
            var clone = ceras.Load<SlotRoot>(ceras.Save(original, 1), 1);

            Assert.IsType<LocalPayload>(clone.Local);
            Assert.Equal(7, ((LocalPayload)clone.Local).X);
            Assert.IsType<UndeclaredPayload>(clone.Slot);
            Assert.Equal(42, ((UndeclaredPayload)clone.Slot).X);
        }

        [Fact]
        public void Load_UndeclaredRootType_FailsLoudly()
        {
            // A save written by the context that declares the payload, loaded through the
            // context that does not: the load-side undeclared-type refusal, with the same
            // fix advice as the save side.
            var writer = New("CrossAssemblySubtypesDeclared");
            var bytes = writer.Save(new UndeclaredPayload { X = 42 }, 1);

            var reader = New("CrossAssemblySubtypes");
            var ex = Assert.Throws<CerasSchemaException>(
                () => reader.Load<UndeclaredPayload>(bytes, 1));

            Assert.Contains("UndeclaredPayload", ex.Message, StringComparison.Ordinal);
            Assert.Contains("not declared in the selected serialization context", ex.Message, StringComparison.Ordinal);
            Assert.Contains("CerasKnownType", ex.Message, StringComparison.Ordinal);
            Assert.Contains("not discovered automatically", ex.Message, StringComparison.Ordinal);
        }

        [Fact]
        public void Load_SaveNamingAnUndeclaredType_StillLoads()
        {
            // The old-save compatibility path: a save that names a type the selected context
            // does not declare still loads, because the name resolves to the type in this
            // process (Type.GetType) and the interpreter reads the payload the save's own
            // schema describes. That is what makes "subtypes in referenced assemblies are no
            // longer discovered" a change a build can ship: saves already written keep loading.
            var writer = New("CrossAssemblySubtypesDeclared");
            var bytes = writer.Save(new SlotRoot { Slot = new UndeclaredPayload { X = 42 } }, 1);

            var reader = New("CrossAssemblySubtypes");
            var clone = reader.Load<SlotRoot>(bytes, 1);

            Assert.IsType<UndeclaredPayload>(clone.Slot);
            Assert.Equal(42, ((UndeclaredPayload)clone.Slot).X);
        }
    }

    /// <summary>
    /// The compile-time half of the discovery change: a polymorphic slot declared as an
    /// interface of a <em>referenced</em> assembly (here: this assembly, which the harness
    /// compilation references) no longer pulls the referenced assembly's implementations of
    /// it into the context, while this compilation's own implementations still are.
    /// </summary>
    public interface IReferencedBase
    {
    }

    public class ReferencedImpl : IReferencedBase
    {
        public int X;
    }

    public class ReferencedSubtypeDiscoveryTests
    {
        const string Source = @"
using Ceras;
namespace T
{
    [CerasContext(""Tests"")]
    [CerasSerializable]
    public class Root
    {
        public Ceras.Test.CrossAssemblySubtypes.IReferencedBase Value;
        public int After;
    }
}";

        [Fact]
        public void ReferencedAssemblyImplementation_IsNotDiscoveredAnymore()
        {
            // Before the subtype index was scoped to the source assembly, the scan over
            // every type in the compilation found ReferencedImpl (it lives in the
            // referenced test assembly) and generated a formatter and a registration for
            // it. The index only registers this compilation's own types now, so nothing
            // implements the slot from this compilation's side - the declaration the
            // runtime failure messages point at is the way to bring it back.
            var manifest = GeneratorTestHarness.GeneratedSourceContaining(Source, "RobustFormatters");
            Assert.NotNull(manifest);
            Assert.DoesNotContain("ReferencedImpl", manifest, StringComparison.Ordinal);
        }

        [Fact]
        public void SameAssemblyImplementation_IsStillDiscovered()
        {
            const string source = @"
using Ceras;
namespace T
{
    public class LocalImpl : Ceras.Test.CrossAssemblySubtypes.IReferencedBase
    {
        public int Y;
    }

    [CerasContext(""Tests"")]
    [CerasSerializable]
    public class Root
    {
        public Ceras.Test.CrossAssemblySubtypes.IReferencedBase Value;
        public int After;
    }
}";

            // An implementation declared in the compilation's own sources is discovered
            // through the subtype index exactly as the old scan discovered it.
            var manifest = GeneratorTestHarness.GeneratedSourceContaining(source, "RobustFormatters");
            Assert.NotNull(manifest);
            Assert.Contains("SchemaRegistry.Register(typeof(global::T.LocalImpl)", manifest, StringComparison.Ordinal);
        }
    }
}
