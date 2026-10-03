namespace Ceras.Formatters {
	using Ceras.Helpers;
	using Ceras.Format;
	using Resolvers;
	using System;
	using System.Buffers;
	using System.Collections.Generic;
	using System.Diagnostics;
	using System.Diagnostics.CodeAnalysis;
	using System.Runtime.CompilerServices;
	using System.Reflection;

	/// <summary>
	/// Implemented by a formatter that caches a per-runtime-type entry of its own while it runs, so
	/// that a failed preparation can unpublish one it published in flight.
	/// <para>
	/// <b>How a preparation can get here.</b> Ceras's own preparation resolves formatters and
	/// injects them, and does neither - so for every formatter Ceras builds itself this cache is
	/// written by a write or a read, never mid-preparation. A formatter of the *caller's* is
	/// different, and the difference is public API rather than anything exotic: a custom resolver or
	/// <c>OnResolveFormatter</c> callback may capture the serializer
	/// (<c>c.OnResolveFormatter((s, t) => new MyFormatter(s))</c> is the ordinary idiom), and a
	/// custom formatter's <c>Initialize</c> may serialize through it - to prime something, to compute
	/// a default, or simply because the caller wanted to. That write is a public
	/// <c>Serialize</c> call, it builds a dispatcher here, and if the value it writes is of a type
	/// whose formatter is the one still being prepared, the dispatcher captures that in-progress
	/// formatter. So this is a real route to a stale entry, not a theoretical one.
	/// </para>
	/// </summary>
	internal interface IDispatcherEntryCache
	{
		void ForgetDispatcherEntry(Type runtimeType);
	}

	public sealed class ReferenceFormatter<T> : IFormatter<T>, IDispatcherEntryCache
	where T : class {
		const int Null = Protocol.RefNull;
		const int NewValue = Protocol.RefNewValue;
		const int NewValueSameType = Protocol.RefNewValueSameType;
		const int InlineType = Protocol.RefInlineType;
		const int Bias = Protocol.RefBias;

		readonly CerasSerializer _ceras;
		readonly IFormatter<Type> _typeFormatter;
		readonly TypeDictionary<DispatcherEntry> _dispatchers = new TypeDictionary<DispatcherEntry>();

		// The dispatcher for typeof(T) itself - the runtime type of every value whose
		// type is exactly the declared slot type, which is the common case. It is
		// GetOrCreateEntry(typeof(T)) remembered: the dictionary lookup is a hash, a
		// bucket walk and a reference comparison per written value, and the answer for
		// this one type cannot change once the entry is published (every field of a
		// DispatcherEntry is readonly or is assigned exactly once, before publication).
		// ReferenceFormatter_KnownSealedType<T> resolves this one formatter in its
		// constructor, because a sealed T can never hold a different runtime type; this
		// cache gives the general formatter the same answer for the same case, without
		// that restriction.
		//
		// Set only from a fully built entry. GetOrCreateEntry publishes an entry only
		// once every field is assigned and throws without publishing anything if
		// building fails, so a failure here leaves this null - and the next value
		// reaches the same refusal again instead of a half-built dispatcher with a
		// null delegate in it.
		DispatcherEntry? _selfEntry;

		// The banned-type verdict for typeof(T), answered once. BannedTypes states
		// that its verdict is a pure function of the type - every ban comes from a
		// static list or from an attribute, and neither can change while the Type
		// object is alive - so the answer for T is stable for the life of this
		// formatter, and caching it returns the same answer BannedTypes' own per-Type
		// cache returns on every hit. Only the self case is cached: a polymorphic
		// value carries whatever runtime type the graph held, and those answers stay
		// in BannedTypes' cache, which is where the first answer for any type is
		// computed anyway.
		bool _selfBanChecked, _selfBanned;

		internal ReferenceFormatter(CerasSerializer ceras) {
			_ceras = ceras;
			if (typeof(T).IsStatic()) throw new InvalidOperationException("static");
			_typeFormatter = ceras.GetFormatter<Type>();
		}

		public void SerializeUntyped(IBufferWriter<byte> writer, object value) {
			Serialize(writer, (T)value);
		}

		public void DeserializeUntyped(ref SequenceReader<byte> reader, object container, MemberInfo member) {
			T value = default!;
			if (member is FieldInfo f) {
				var existing = f.GetValue(container);
				if (existing is T t) value = t;
				Deserialize(ref reader, ref value);
				f.SetValue(container, value);
			}
			else if (member is PropertyInfo p) {
				var existing = p.GetValue(container);
				if (existing is T t) value = t;
				Deserialize(ref reader, ref value);
				p.SetValue(container, value);
			}
		}

		public void Serialize(IBufferWriter<byte> writer, T value) {
			if (ReferenceEquals(value, null)) { SerializerBinary.WriteUInt32Bias(writer, Null, Bias); return; }
			var specificType = value.GetType();
			// The case worth optimizing for: the runtime type is the declared slot
			// type. Every guard below and the marker selection ask it, so it is
			// computed once here rather than per ask.
			bool isSelfType = ReferenceEquals(typeof(T), specificType);

			// A polymorphic slot is the one position a multidimensional array cannot survive: the slot
			// declares only a base type, so the concrete type is recorded as the type value written
			// behind the reference marker below, and that record has no array rank in it (see
			// RobustTypeFormatter). The save would be accepted and the value read back as a
			// one-dimensional array over the same flattened elements, so it is refused here instead.
			// Robust only: the raw serializer's TypeFormatter names the full CLR type, rank included, and
			// CerasFastSerializer round-trips int[,] through an object slot today (the guard is checked
			// only while a robust write context is pushed, exactly as RobustTypeFormatter tests it).
			// The check sits ahead of everything this method does to the operation — the dispatcher entry,
			// the object-cache registration, the marker byte and the type value — so a refused save leaves
			// no bytes and no per-save state behind for the next one to trip over. An array is never a
			// banned shape (the only inheritance ban is IEnumerator, which arrays do not implement), so
			// this does not overlap the banned-value refusal below.
			if (RobustContext.InternTable != null && MultidimensionalArrayGuard.IsMultidimensional(specificType))
				throw MultidimensionalArrayGuard.Reject(specificType,
					$"a polymorphic member declared as '{TypeIdentity.GetCanonicalName(typeof(T))}'",
					MultidimensionalArrayGuard.TypeValueReason);

			string? banReason;
			bool banned;
			if (isSelfType) {
				// The verdict for T itself is cached (see the fields above); the
				// reason is deliberately not, because it is only ever read on the
				// refusal path below, where BannedTypes answers it from its own
				// cache - so the message stays the one the uncached check produces.
				banned = IsSelfBanned();
				banReason = null;
			}
			else banned = BannedTypes.TryGetBanned(specificType, out banReason);

			if (banned) {
				if (banReason == null) BannedTypes.TryGetBanned(specificType, out banReason);
				// The declared slot says nothing about this value, so a banned runtime type here is
				// data the user put in a place Ceras cannot write. Writing the null marker instead
				// used to produce a save that looked fine and came back with a null, so the value is
				// rejected by name instead. A null value (handled above) is still a legal null.
				throw new BannedTypeException(
					$"A value of the banned type '{specificType.FriendlyName(true)}' was written through a slot declared as '{typeof(T).FriendlyName(true)}'. " +
					"Ceras cannot serialize that value and will not write it as null, because the loaded value would then silently differ from the saved one. " +
					"Keep the value out of the payload on purpose (mark the member [Exclude], or replace it with a serializable representation " +
					$"- for a delegate: store the target and the method identity yourself and re-attach it in an [OnAfterDeserialize] callback). " +
					$"Reason this type is banned: \"{banReason}\".");
			}

			var entry = isSelfType ? GetOrCreateSelfEntry() : GetOrCreateEntry(specificType);
			if (entry.IsType) { SerializerBinary.WriteUInt32Bias(writer, InlineType, Bias); _typeFormatter.Serialize(writer, (Type)(object)value); return; }
		// ExternalRootObject support removed

			if (_ceras.InstanceData.ObjectCache.TryGetExistingObjectId(value, out int id)) {
				SerializerBinary.WriteUInt32Bias(writer, id, Bias);
			}
			else {
				_ceras.InstanceData.ObjectCache.RegisterObject(value);
				SerializerBinary.WriteUInt32Bias(writer, isSelfType ? NewValueSameType : NewValue, Bias);
				if (!isSelfType) _typeFormatter.Serialize(writer, specificType);
				try { entry.SerializeDispatcher(writer, value); } catch (Ceras.Exceptions.CerasException) { throw; } catch (Exception e) { throw new Ceras.Exceptions.CerasException($"Error while serializing object of type '{specificType.FullName}'", e); }
			}
		}

		public void Deserialize(ref SequenceReader<byte> reader, ref T value) {
			var objId = SerializerBinary.ReadUInt32Bias(ref reader, Bias);
			// A null marker is a legal value in a reference slot, and IFormatter<T>'s out parameter is
			// deliberately not nullable: the null is a *value* here, so it is assigned with the
			// null-forgiving operator rather than pretended not to happen.
			if (objId == Null) { value = default!; return; }
			if (objId == InlineType) {
				// Serialize only writes the InlineType marker for a non-null Type instance, so the type
				// read back here is never null. The seed is what the non-nullable IFormatter contract
				// needs; the value itself is always overwritten by the deserialization.
				Type type = null!;
				_typeFormatter.Deserialize(ref reader, ref type);
				value = (T)(object)type;
				return;
			}
			if (objId >= 0) {
				value = _ceras.InstanceData.ObjectCache.GetExistingObject<T>(objId);
				return;
			}
		// ExternalRootObject support removed
			// A NewValue marker is always written together with the concrete runtime type (Serialize
			// writes the type right behind the marker), while NewValueSameType means "the declared T".
			Type specificType;
			if (objId == NewValue) {
				specificType = null!;
				_typeFormatter.Deserialize(ref reader, ref specificType);
			}
			else specificType = typeof(T);
			// The type a NewValueSameType marker names is T, which is the common
			// case here as well, so the same cache answers it.
			var entry = ReferenceEquals(typeof(T), specificType) ? GetOrCreateSelfEntry() : GetOrCreateEntry(specificType);

			if (!entry.IsValueType) {
				bool allocated = false;
				if (value != null) {
					if (value.GetType() != specificType) {
						value = (T)entry.Constructor();
						allocated = true;
					}
				}
				else {
					value = (T)entry.Constructor();
					allocated = true;
				}
				// Tell the specific formatter (if it is generated) whether it must run the
				// constructor exactly once (new instance) or must leave the reused instance alone.
				_ceras.SetCurrentObjectFresh(allocated);
			}

			var objectProxy = _ceras.InstanceData.ObjectCache.CreateDeserializationProxy<T>(specificType);
			objectProxy.Value = value;
			
			var oldProxy = _ceras.InstanceData.CurrentProxy;
			_ceras.InstanceData.CurrentProxy = objectProxy;
			
			var proxyValue = objectProxy.Value;
			try {
				entry.DeserializeDispatcher(ref reader, ref proxyValue);
			}
			catch (Ceras.Exceptions.CerasException) {
				// A Ceras refusal arrives as itself, for the same reason Ceras.Helpers.Instantiator does it:
				// a corruption report or a schema refusal raised by the inner formatter *is* the diagnosis,
				// and wrapping it turns a typed refusal a caller can catch into a generic one whose cause
				// is only an InnerException. The wrapper stays for everything else — a formatter of user
				// code throwing its own exception is a case the message here does describe.
				throw;
			}
			catch (Exception e) {
				throw new Exceptions.CerasException($"Error while deserializing object of type '{specificType?.FullName ?? typeof(T).FullName}'", e);
			}
			finally {
				_ceras.InstanceData.CurrentProxy = oldProxy;
				if (proxyValue == null && objectProxy.Value != null)
					proxyValue = (T)objectProxy.Value;
			}
			objectProxy.Value = proxyValue;
			value = objectProxy.Value;
		}

		/// <summary>
		/// The dispatcher for <paramref name="type"/>, creating it on first use. Never returns null: a
		/// type without a formatter is a configuration error and throws.
		/// </summary>
		DispatcherEntry GetOrCreateEntry(Type type) {
			if (type == null) throw new ArgumentNullException(nameof(type));

			ref var entry = ref _dispatchers.GetOrAddValueRef(type);
			if (entry != null) return entry;

			// Built locally and published only once it is whole. Publishing it first would leave an entry
			// with no dispatchers behind if anything below threw — and the next operation would then find
			// that entry, treat it as complete, and call a null dispatcher. Resolving the formatter is one
			// of the things below, and it can throw for reasons that have nothing to do with this formatter
			// (a robust context refusing a resolver selection is one), so "built" and "published" have to
			// be separate steps for a failure here to leave nothing behind.
			var built = new DispatcherEntry(type);
			if (built.IsType)
			{
				// Recorded like the publication below, and for the same reason. A Type entry is the
				// benign case - it holds no formatter at all (a Type value is written and read behind the
				// InlineType marker, which returns before any of the three fields below is reached), so
				// unwinding it cannot change a byte. It is recorded because "recorded in every case a
				// dispatcher is published" is a rule a later change can rely on, and because the cost of
				// being wrong here is the same as for any other entry: an entry that outlives the
				// preparation it was built in.
				_ceras.RecordDispatcherEntry(this, type);
				entry = built;
				return built;
			}

			var formatter = _ceras.GetSpecificFormatter(type);
			if (formatter == null) throw new InvalidOperationException($"Could not find specific formatter for type '{type.FullName}'");

			built.SerializeDispatcher = CreateSpecificSerializerDispatcher(type, formatter);
			built.DeserializeDispatcher = CreateSpecificDeserializerDispatcher(type, formatter);

			// Which construction builds a fresh instance:
			//   * a construction the application selected for this type is always honored. It exists
			//     precisely to replace the allocation — a pool, a factory handing out recycled
			//     instances — so it wins even over a generated formatter that would otherwise build the
			//     instance itself.
			//   * a construction Ceras picked by itself is honored only when nothing else builds the
			//     instance. Letting the default take that job away from generated code would silently
			//     change what every generated formatter does (a robust context's default is "uninitialized",
			//     which would skip the constructor the generated formatter was written to run).
			// The migration interpreter mirrors this in Format.CurrentObjectFactory.
			var typeConfig = _ceras.Config.GetTypeConfigForClosedType(type, false);
			// The placeholder hands back null: a formatter-constructed type is built by its own formatter,
			// so there is no constructor to call here and the dispatcher fills the instance in. The call
			// sites cast the result to T (a reference type), where null is a legal value, so the
			// null-forgiving operator is used rather than pretending Func<object> cannot return null.
			built.Constructor = _ceras.IsFormatterConstructedInstance(type) && !typeConfig.IsConstructionExplicit
				? () => null!
				: typeConfig.TypeConstruction.GetRefFormatterConstructor();

			// Every field above is assigned; only now is this a dispatcher rather than a shell.
			_ceras.RecordDispatcherEntry(this, type);
			entry = built;
			return built;
		}

		/// <summary>
		/// The dispatcher for <typeparamref name="T"/> itself, from the cache the
		/// <see cref="_selfEntry"/> field keeps. See that field for why the answer is
		/// stable and why a failed build is left uncached.
		/// </summary>
		DispatcherEntry GetOrCreateSelfEntry()
		{
			var entry = _selfEntry;
			if (entry != null) return entry;

			entry = GetOrCreateEntry(typeof(T));
			// GetOrCreateEntry hands back only a fully built entry and throws without
			// publishing anything, so this either stores a whole entry or stores nothing.
			_selfEntry = entry;
			return entry;
		}

		/// <summary>
		/// Whether <typeparamref name="T"/> itself is a banned type. See the field for
		/// the equivalence argument; the reason string is not cached, because only the
		/// refusal path reads it and BannedTypes answers it from its own cache there.
		/// </summary>
		bool IsSelfBanned()
		{
			if (!_selfBanChecked)
			{
				_selfBanned = BannedTypes.TryGetBanned(typeof(T), out _);
				_selfBanChecked = true;
			}
			return _selfBanned;
		}

		/// <summary>
		/// Drops a published dispatcher, so the next write builds it again. Removal and "set the
		/// value to null" are the same thing to <see cref="GetOrCreateEntry"/>, which is the only
		/// reader; removal is said because it is what actually happened - the entry never existed
		/// before the preparation that is being unwound, and leaving a null behind would grow the
		/// dictionary with keys whose value means "not built yet".
		/// <para>
		/// <b>Two places hold a dispatcher, not one.</b> <see cref="_selfEntry"/> is the cache the
		/// ref-perf work added: the answer for <c>typeof(T)</c> itself, kept beside the dictionary so
		/// the common case costs a field read instead of a hash lookup. Taking the key out of
		/// <c>_dispatchers</c> therefore leaves that one behind, and leaving it behind is the bug this
		/// closes: <see cref="GetOrCreateSelfEntry"/> returns a non-null <c>_selfEntry</c> without ever
		/// asking the dictionary, so the next write through this formatter would use a dispatcher built
		/// over a formatter whose preparation had already been abandoned - and would write, where the
		/// refusal the rollback is unwinding says it must refuse again.
		/// </para>
		/// <para>
		/// It is reachable, which the rollback's own note ("the entries are built by a write or a read,
		/// never by a preparation") did not allow for: a factory installed through
		/// <c>OnResolveFormatter</c> is handed the serializer, so a formatter's <c>Initialize</c> can
		/// legitimately run a nested public <c>Serialize</c> on it. That nested write publishes the
		/// self entry while the outer preparation is still in flight.
		/// </para>
		/// <para>
		/// Only the self entry is cleared, and only for its own type. <see cref="_selfBanned"/> is
		/// deliberately left alone: a ban verdict is a pure function of the type, answered from a
		/// static list built in the static constructor, so there is nothing about it that a failed
		/// preparation could have made stale - and it is the answer that produced the refusal in the
		/// first place.
		/// </para>
		/// </summary>
		void IDispatcherEntryCache.ForgetDispatcherEntry(Type runtimeType)
		{
			_dispatchers.Remove(runtimeType);
			if (ReferenceEquals(runtimeType, typeof(T))) _selfEntry = null;
		}

		
		// The dependency is stated on this method because it is the only place
		// ReflectionSerializationHelper<,> is ever closed: the closed type is a MakeGenericType
		// result over two runtime types, so no compilation names it, and an annotation on the
		// runtime `type` parameter could not be met anyway (see CerasSerializer.GetReferenceFormatter
		// for why the requirement goes on the open definition rather than on that type).
		//
		// Constructors, because that is what Instantiator.Create binds; and PublicMethods, because
		// the helper's only reason to exist is its interface implementation - `helper.Serialize` is a
		// call through IReflectionSerializer<TBase>, and nothing else in the assembly ever touches the
		// helper type. That is the difference from a FormatterBase<T> formatter, whose Serialize and
		// Deserialize are the overrides the non-generic IFormatter contract already roots: this one
		// overrides nothing, so it survives only because it is asked for.
		[DynamicDependency(
			DynamicallyAccessedMemberTypes.PublicConstructors
			| DynamicallyAccessedMemberTypes.NonPublicConstructors
			| DynamicallyAccessedMemberTypes.PublicMethods,
			typeof(ReflectionSerializationHelper<,>))]
		static SerializeDelegate<T> CreateSpecificSerializerDispatcher(Type type, IFormatter specificFormatter) {
			// The by-name lookup belongs to the branch that binds a delegate to what it finds, and to
			// nothing else. The branch below calls the formatter through IFormatter<T> instead, so it has
			// no use for a MethodInfo - and that is what keeps a formatter which implements the interface
			// explicitly usable through a base-typed slot: reflection names such a method after the
			// interface, so this lookup does not find it (and says exactly which method it wanted). Asking
			// for it where nothing binds it would refuse a dispatch that works.
			if (type == typeof(T))
			{
				var method = specificFormatter.GetType().ResolveSerializeMethod(type);
				return (SerializeDelegate<T>)Delegate.CreateDelegate(typeof(SerializeDelegate<T>), specificFormatter, method);
			}

			// Use a helper class to avoid boxing and object[] allocation
			var helperType = typeof(ReflectionSerializationHelper<,>).MakeGenericType(typeof(T), type);
			var helper = (IReflectionSerializer<T>)Instantiator.Create(helperType, specificFormatter);
			return helper.Serialize;
		}
		// The mirror of CreateSpecificSerializerDispatcher's dependency, for the same two reasons:
		// this is the only place ReflectionDeserializationHelper<,> is closed, and the method the
		// helper exists to provide is the implementation of IReflectionDeserializer<TBase> that the
		// `helper.Deserialize` call binds to.
		[DynamicDependency(
			DynamicallyAccessedMemberTypes.PublicConstructors
			| DynamicallyAccessedMemberTypes.NonPublicConstructors
			| DynamicallyAccessedMemberTypes.PublicMethods,
			typeof(ReflectionDeserializationHelper<,>))]
		static DeserializeDelegate<T> CreateSpecificDeserializerDispatcher(Type type, IFormatter specificFormatter) {
			// As in CreateSpecificSerializerDispatcher: the lookup is needed only where a delegate is bound
			// to it, and the interface-based branch below needs no MethodInfo at all.
			if (type == typeof(T))
			{
				var method = specificFormatter.GetType().ResolveDeserializeMethod(type);
				return (DeserializeDelegate<T>)Delegate.CreateDelegate(typeof(DeserializeDelegate<T>), specificFormatter, method);
			}

			// Use a helper class to avoid boxing ref struct
			var helperType = typeof(ReflectionDeserializationHelper<,>).MakeGenericType(typeof(T), type);
			var helper = (IReflectionDeserializer<T>)Instantiator.Create(helperType, specificFormatter);
			return helper.Deserialize;
		}

		class DispatcherEntry {
			public readonly Type Type;
			public readonly bool IsType, IsValueType;
			// GetOrCreateEntry fills these in for every entry it does not leave early. A Type entry is
			// written and read through the InlineType marker, which returns before any of the three is
			// reached, so they stay null for that one case instead of being allocated per Type.
			public SerializeDelegate<T> SerializeDispatcher = default!;
			public DeserializeDelegate<T> DeserializeDispatcher = default!;
			public Func<object> Constructor = default!;
			public DispatcherEntry(Type type) {
				Type = type;
				IsType = typeof(Type).IsAssignableFrom(type);
				IsValueType = type.IsValueType;
			}
		}
	}

	interface IReflectionSerializer<TBase> {
		void Serialize(IBufferWriter<byte> writer, TBase value);
	}

	class ReflectionSerializationHelper<TBase, TSpecific> : IReflectionSerializer<TBase>
		where TSpecific : TBase {
		// The instance handed to a specific formatter may be null: a reference type that the payload
		// marks as null, and a formatter-constructed type whose constructor placeholder produced null.
		readonly IFormatter<TSpecific?> _formatter;
		public ReflectionSerializationHelper(IFormatter specificFormatter) {
			_formatter = (IFormatter<TSpecific?>)specificFormatter;
		}

		public void Serialize(IBufferWriter<byte> writer, TBase value) {
			_formatter.Serialize(writer, (TSpecific?)value);
		}
	}

	interface IReflectionDeserializer<TBase> {
		void Deserialize(ref SequenceReader<byte> reader, ref TBase value);
	}

	class ReflectionDeserializationHelper<TBase, TSpecific> : IReflectionDeserializer<TBase>
		where TSpecific : TBase {
		// Nullable for the same reason as in ReflectionSerializationHelper: null goes in and null can
		// come out, because a null instance is a legal wire value and because the constructor
		// placeholder of a formatter-constructed type yields null.
		readonly IFormatter<TSpecific?> _formatter;
		public ReflectionDeserializationHelper(IFormatter specificFormatter) {
			_formatter = (IFormatter<TSpecific?>)specificFormatter;
		}

		public void Deserialize(ref SequenceReader<byte> reader, ref TBase value) {
			TSpecific? specific = value != null ? (TSpecific)value : default;
			_formatter.Deserialize(ref reader, ref specific);
			// The ref parameter of the deserialize contract is declared non-nullable, but a null instance
			// is a legal value here and the caller (ReferenceFormatter.Deserialize) handles it, so the
			// null-forgiving operator is used rather than pretending the formatter cannot return null.
			value = specific!;
		}
	}

	public sealed class ReferenceFormatter_KnownSealedType<T> : IFormatter<T> where T : class {
		const int Null = Protocol.RefNull, NewValueSameType = Protocol.RefNewValueSameType, Bias = Protocol.RefBias;
		readonly CerasSerializer _ceras; readonly IFormatter<T> _formatter; 
		readonly Func<object> _constructor;
		internal ReferenceFormatter_KnownSealedType(CerasSerializer ceras) {
			_ceras = ceras;
			var type = typeof(T);
			if (type.IsStatic()) throw new InvalidOperationException("static");
			if (!type.IsSealed) throw new InvalidOperationException("Not sealed");
			_formatter = (IFormatter<T>)ceras.GetSpecificFormatter(type);
			_constructor = _ceras.Config.GetTypeConfigForClosedType(type, false).TypeConstruction.GetRefFormatterConstructor();
			}

		
		public void SerializeUntyped(IBufferWriter<byte> writer, object value) {
			Serialize(writer, (T)value);
		}

		public void DeserializeUntyped(ref SequenceReader<byte> reader, object container, MemberInfo member) {
			T value = default!;
			if (member is FieldInfo f) {
				var existing = f.GetValue(container);
				if (existing is T t) value = t;
				Deserialize(ref reader, ref value);
				f.SetValue(container, value);
			}
			else if (member is PropertyInfo p) {
				var existing = p.GetValue(container);
				if (existing is T t) value = t;
				Deserialize(ref reader, ref value);
				p.SetValue(container, value);
			}
		}

		public void Serialize(IBufferWriter<byte> writer, T value) {
			if (ReferenceEquals(value, null)) { SerializerBinary.WriteUInt32Bias(writer, Null, Bias); return; }
			if (_ceras.InstanceData.ObjectCache.TryGetExistingObjectId(value, out int id)) SerializerBinary.WriteUInt32Bias(writer, id, Bias);
			else { _ceras.InstanceData.ObjectCache.RegisterObject(value); SerializerBinary.WriteUInt32Bias(writer, NewValueSameType, Bias); _formatter.Serialize(writer, value); }
		}

		public void Deserialize(ref SequenceReader<byte> reader, ref T value) {
			var objId = SerializerBinary.ReadUInt32Bias(ref reader, Bias);
			// As in ReferenceFormatter<T>.Deserialize: the wire's null marker is a value, and the
			// non-nullable IFormatter<T> out parameter is not changed to admit it.
			if (objId == Null) { value = default!; return; }
			if (objId >= 0) {
				value = _ceras.InstanceData.ObjectCache.GetExistingObject<T>(objId);
				return;
			}
			if (value == null) {
				_ceras.SetCurrentObjectFresh(true);
				value = (T)_constructor();
			}
			else {
				_ceras.SetCurrentObjectFresh(false);
			}
			var objectProxy = _ceras.InstanceData.ObjectCache.CreateDeserializationProxy<T>(typeof(T));
			objectProxy.Value = value;
			
			var oldProxy = _ceras.InstanceData.CurrentProxy;
			_ceras.InstanceData.CurrentProxy = objectProxy;
			
			var proxyValue = objectProxy.Value;
			try {
				_formatter.Deserialize(ref reader, ref proxyValue);
			}
			finally {
				_ceras.InstanceData.CurrentProxy = oldProxy;
				if (proxyValue == null && objectProxy.Value != null)
					proxyValue = (T)objectProxy.Value;
			}
			objectProxy.Value = proxyValue;
			value = objectProxy.Value;
		}
	}
}
