using System;
using System.Buffers;
using System.Collections.Generic;
using Ceras;
using Ceras.Exceptions;
using Ceras.Formatters;
using Xunit;

namespace Ceras.Test.Tests
{
	/// <summary>
	/// The interaction between the preparation rollback and the caches agents/ref-perf added to
	/// <see cref="ReferenceFormatter{T}"/>.
	/// <para>
	/// The rollback unwinds a refused preparation by taking back every cache cell a preparation
	/// published, through <c>IDispatcherEntryCache.ForgetDispatcherEntry</c>. ref-perf gave
	/// <see cref="ReferenceFormatter{T}"/> a second place a dispatcher can live - the
	/// <c>_selfEntry</c> field that answers for <c>typeof(T)</c> without a dictionary lookup - so
	/// removing the key from <c>_dispatchers</c> is no longer on its own enough to take one back.
	/// <para>
	/// Reachability, which the rollback's own docs called "not reachable": a factory installed
	/// through <c>OnResolveFormatter</c> is handed the <see cref="CerasSerializer"/>, so a
	/// formatter's <c>Initialize</c> can legitimately run a nested public <c>Serialize</c> on it.
	/// That nested write walks the ordinary caches and publishes dispatchers built over the
	/// formatter that is still being prepared - and the failure that follows (the injection of a
	/// member formatter further down the same preparation) must take them back.
	/// </para>
	/// <para>
	/// Raw opt-in only: nothing here carries a generator attribute or a context, so every type is
	/// served by the reflection fallback and no generated manifest is affected.
	/// </para>
	/// </summary>
	public class PreparationReentrancyTests
	{
		/// <summary>Shared by the two formatters so one list can record every preparation.</summary>
		interface INestedSerializer { int NestedSerializes { get; } }

		/// <summary>
		/// A self dispatcher published by a nested serialize during a preparation that then refuses
		/// must not survive it.
		/// </summary>
		[Fact]
		public void A_Nested_Serialize_During_Preparation_Leaves_No_Stale_Self_Dispatcher()
		{
			var ceras = NewSerializer(out var built);
			built.Clear();

			// Prime ReferenceFormatter<Root> without preparing Root's own formatter. Root is
			// unsealed, so ReferenceFormatter<Root>'s constructor resolves nothing of Root's, and
			// writing a null slot publishes the reference formatter while leaving its self entry
			// unbuilt. That primed instance is what survives a rollback - it was published before
			// the preparation, so nothing the preparation did to it is taken back - and it is the
			// one that would be left holding a stale self entry.
			ceras.Serialize(new Warm { R = null });

			// The preparation this refuses is the one whose Initialize runs the nested serialize.
			Assert.Throws<BannedTypeException>(() => ceras.Serialize(new Root()));
			Assert.Single(built);
			Assert.Equal(1, built[0].NestedSerializes);

			// And it must refuse again, through every entry point, rather than write with the
			// formatter that never finished. The Warm form is the one that reaches
			// ReferenceFormatter<Root>'s self cache; the plain Root form is the root door.
			AssertRefusedAgain(() => ceras.Serialize(new Warm { R = new Root() }));
			AssertRefusedAgain(() => ceras.Serialize(new Root()));

			// A third attempt, so a stale entry cannot have been replaced by a fresh one and then
			// refused again by accident: every attempt must be the refusal, not a write.
			AssertRefusedAgain(() => ceras.Serialize(new Warm { R = new Root() }));

			// Each refusal re-prepared, so the factory ran once per attempt and every attempt ran
			// its own nested serialize. Two refused attempts plus the priming one.
			Assert.Equal(4, built.Count);
			Assert.All(built, f => Assert.Equal(1, f.NestedSerializes));
		}

		/// <summary>
		/// The same transaction, one door over: a polymorphic slot publishes through the dispatcher
		/// dictionary rather than the self cache, and its typed slot is published by the root door.
		/// Both are recorded by the rollback, so a refusal has to reach them as well.
		/// </summary>
		[Fact]
		public void A_Nested_Serialize_Through_A_Polymorphic_Slot_Leaves_No_Stale_Dispatcher()
		{
			var ceras = NewSerializer(out var built);
			built.Clear();

			// Prime ReferenceFormatter<BaseRoot> the same way: a null through the polymorphic slot
			// publishes the reference formatter for the declared type without preparing the derived
			// one, so it too survives a rollback.
			ceras.Serialize(new Warm2 { B = null });

			Assert.Throws<BannedTypeException>(() => ceras.Serialize(new DerivedRoot()));

			// Both doors must refuse. The Warm2 form goes through ReferenceFormatter<BaseRoot>'s
			// dispatcher dictionary (DerivedRoot is not the declared type, so it is not the self
			// case); the plain DerivedRoot form goes through its typed slot.
			AssertRefusedAgain(() => ceras.Serialize(new Warm2 { B = new DerivedRoot() }));
			AssertRefusedAgain(() => ceras.Serialize(new DerivedRoot()));

			// One build per refusing attempt - the door above, the polymorphic member, and the root
			// door - so none of them was served by something a previous attempt left behind: each
			// reached the factory and prepared again.
			Assert.Equal(3, built.Count);
			Assert.All(built, f => Assert.Equal(1, f.NestedSerializes));
		}

		static CerasFastSerializer NewSerializer(out List<INestedSerializer> built)
		{
			var made = new List<INestedSerializer>();
			built = made;
			var config = new CerasRawConfig { AllowReflectionFallback = true };
			// The factory is handed the serializer, which is how a formatter comes to be able to
			// serialize from Initialize at all. OnResolveFormatter is a list the config hands out,
			// not a settable property.
			config.OnResolveFormatter.Add((s, t) =>
			{
				if (t == typeof(Root)) { var f = new RootFormatter(s); made.Add(f); return f; }
				if (t == typeof(DerivedRoot)) { var f = new DerivedRootFormatter(s); made.Add(f); return f; }
				return null;
			});
			return new CerasFastSerializer(config);
		}

		/// <summary>
		/// Asserts the operation refuses again - the point of every retry here - by finding the
		/// <see cref="BannedTypeException"/> in whatever exception came out.
		/// <para>
		/// The chain rather than an exact type, because where the re-preparation is reached from
		/// decides how the refusal is dressed. Asked at a door it is the bare
		/// <see cref="BannedTypeException"/>; reached from inside a member write it arrives through
		/// <c>ReflectionFallbackFormatter.SerializeMembers</c>, which wraps it in a
		/// <see cref="CerasException"/> naming the member. Both are the same refusal - the second is
		/// actually stronger evidence, since it shows the retry really did re-prepare from inside the
		/// write rather than reuse something already built. What must not happen is no exception at
		/// all, which is what a stale cache produces.
		/// </para>
		/// </summary>
		static void AssertRefusedAgain(Action operation)
		{
			var thrown = Record.Exception(operation);
			Assert.NotNull(thrown);
			for (Exception e = thrown; e != null; e = e.InnerException)
				if (e is BannedTypeException) return;
			Assert.Fail($"Expected a {nameof(BannedTypeException)} in the thrown exception chain, but got: {thrown}");
		}

		/// <summary>A holder whose member is a slot of exactly <see cref="Root"/>'s type.</summary>
		sealed class Warm { public Root R; }

		/// <summary>A holder whose member is a polymorphic slot of exactly <see cref="BaseRoot"/>'s type.</summary>
		sealed class Warm2 { public BaseRoot B; }

		/// <summary>
		/// Unsealed on purpose: ReferenceFormatter&lt;T&gt; resolves nothing of an unsealed T in its
		/// own constructor, so the reference formatter can be primed before the preparation under
		/// test - which is what leaves a surviving instance for the rollback to have missed.
		/// </summary>
		class Root { public int V; }

		class BaseRoot { public int W; }

		sealed class DerivedRoot : BaseRoot { public int V; }

		/// <summary>
		/// Private, unannotated, and carrying a banned member shape: building its fallback
		/// formatter is what refuses, with the <see cref="BannedTypeException"/> the tests assert.
		/// </summary>
		sealed class RefusedLeaf { public Action D; }

		sealed class RootFormatter : FormatterBase<Root>, INestedSerializer
		{
			// Injected after Initialize runs, and the injection is what refuses: the member type
			// cannot be formatted. The field is what makes the preparation fail *after* the nested
			// serialize in Initialize has already published things.
			IFormatter<RefusedLeaf> _refused;

			readonly CerasSerializer _ser;

			public RootFormatter(CerasSerializer ser) { _ser = ser; }

			public int NestedSerializes { get; private set; }

			protected override void Initialize()
			{
				NestedSerializes++;
				_ser.Serialize(new Warm { R = new Root { V = 1 } });
			}

			public override void Serialize(IBufferWriter<byte> writer, Root value)
				=> SerializerBinary.WriteInt32(writer, value.V);

			public override void Deserialize(ref SequenceReader<byte> reader, ref Root value)
				=> value = new Root { V = SerializerBinary.ReadInt32(ref reader) };
		}

		sealed class DerivedRootFormatter : FormatterBase<DerivedRoot>, INestedSerializer
		{
			IFormatter<RefusedLeaf> _refused;

			readonly CerasSerializer _ser;

			public DerivedRootFormatter(CerasSerializer ser) { _ser = ser; }

			public int NestedSerializes { get; private set; }

			protected override void Initialize()
			{
				NestedSerializes++;
				// One nested write through the polymorphic slot (BaseRoot) and one through the
				// derived type's own typed slot, so both caches are published before the
				// refusal that follows.
				_ser.Serialize(new Warm2 { B = new DerivedRoot { W = 2, V = 2 } });
				_ser.Serialize(new DerivedRoot { W = 3, V = 3 });
			}

			public override void Serialize(IBufferWriter<byte> writer, DerivedRoot value)
			{
				SerializerBinary.WriteInt32(writer, value.W);
				SerializerBinary.WriteInt32(writer, value.V);
			}

			public override void Deserialize(ref SequenceReader<byte> reader, ref DerivedRoot value)
			{
				int w = SerializerBinary.ReadInt32(ref reader);
				int v = SerializerBinary.ReadInt32(ref reader);
				value = new DerivedRoot { W = w, V = v };
			}
		}
	}
}